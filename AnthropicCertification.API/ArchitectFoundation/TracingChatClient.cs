using System.Diagnostics;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.AI;

namespace AnthropicCertification.API.ArchitectFoundation;

/// <summary>
/// The trace for one model round trip. <see cref="TracingChatClient"/> attaches it to the <see cref="ChatOptions"/> it forwards,
/// and <see cref="ClaudeCliChatClient"/> picks it up to add the process-level rows under the same call number.
/// </summary>
public sealed class TraceScope(SampleTrace trace, int call)
{
    public const string Key = "sample.trace";

    public int Call { get; } = call;

    public static TraceScope? From(ChatOptions? options) => options?.AdditionalProperties?.GetValueOrDefault(Key) as TraceScope;

    public ChatOptions Attach(ChatOptions? options)
    {
        var copy = options?.Clone() ?? new ChatOptions();
        copy.AdditionalProperties ??= new();
        copy.AdditionalProperties[Key] = this;
        return copy;
    }

    public void Add(string layer, string title, string? detail = null, long? ms = null,
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        trace.Record(layer, title, detail, ms, Call, SampleTrace.Where(file, member, line));
}

/// <summary>
/// Sits directly above <see cref="ClaudeCliChatClient"/> and records every request and reply, which is what makes the
/// tool loop visible: a request, a reply asking for tools, the tool runs, then the next request carrying their results.
/// </summary>
public sealed class TracingChatClient(IChatClient inner, SampleTrace trace) : DelegatingChatClient(inner)
{
    public override async Task<ChatResponse> GetResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var scope = trace.BeginCall();
        scope.Add(TraceLayer.Model, $"Model call #{scope.Call}: send {list.Count} message(s) to Claude", SampleTrace.Describe(list, options));

        var timer = Stopwatch.StartNew();
        try
        {
            var response = await base.GetResponseAsync(list, scope.Attach(options), cancellationToken);
            trace.CountUsage(response.Usage);
            var (title, detail) = SampleTrace.Describe(response);
            scope.Add(TraceLayer.Model, $"Model call #{scope.Call} answered: {title}", detail, timer.ElapsedMilliseconds);
            return response;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            scope.Add(TraceLayer.Model, $"Model call #{scope.Call} failed", ex.Message, timer.ElapsedMilliseconds);
            throw;
        }
    }

    public override async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var list = messages.ToList();
        var scope = trace.BeginCall();
        scope.Add(TraceLayer.Model, $"Model call #{scope.Call}: send {list.Count} message(s) to Claude (streaming)", SampleTrace.Describe(list, options));

        var timer = Stopwatch.StartNew();
        long? firstChunk = null;
        int chunks = 0, characters = 0;
        UsageDetails? usage = null;
        await foreach (var update in base.GetStreamingResponseAsync(list, scope.Attach(options), cancellationToken))
        {
            if (update.Text.Length > 0)
            {
                firstChunk ??= timer.ElapsedMilliseconds;
                chunks++;
                characters += update.Text.Length;
            }

            // Token usage arrives once, as a UsageContent update after the last text chunk.
            usage = update.Contents.OfType<UsageContent>().FirstOrDefault()?.Details ?? usage;
            yield return update;
        }

        trace.CountUsage(usage);
        scope.Add(TraceLayer.Model, $"Model call #{scope.Call} finished streaming: {chunks} chunk(s), {characters} characters",
            $"first text after {firstChunk?.ToString() ?? "-"} ms; the UI could already be showing text from then on\n" +
            $"tokens: input {usage?.InputTokenCount}, output {usage?.OutputTokenCount}", timer.ElapsedMilliseconds);
    }
}
