using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.AI;

namespace AnthropicCertification.API.ArchitectFoundation;

/// <summary>Layers a request passes through, outermost first. The UI indents trace rows by layer.</summary>
public static class TraceLayer
{
    /// <summary>Controller and sample code.</summary>
    public const string App = "app";

    /// <summary>Microsoft Agent Framework <c>ChatClientAgent</c>.</summary>
    public const string Agent = "agent";

    /// <summary><c>FunctionInvokingChatClient</c>: runs the tools Claude asks for and loops.</summary>
    public const string Tools = "tools";

    /// <summary><see cref="TracingChatClient"/>: one <see cref="IChatClient"/> round trip.</summary>
    public const string Model = "model";

    /// <summary><see cref="ClaudeCliChatClient"/>: the <c>claude</c> process itself.</summary>
    public const string Cli = "cli";
}

/// <summary>One thing that happened while a sample ran. <paramref name="Where"/> is the C# method and line that recorded it.</summary>
public sealed record TraceEvent(int Seq, long AtMs, string Layer, string Title, string? Detail, string Where, long? DurationMs, int? Call);

public sealed record TraceTotals(int ModelCalls, int ToolCalls, long InputTokens, long OutputTokens, long CacheReadTokens, long CacheWriteTokens);

/// <summary>
/// A timeline of everything a sample run does, from the controller down to the <c>claude</c> process, so the UI can show
/// how the code flows. One instance per run. The trace reaches the CLI client through <see cref="ChatOptions.AdditionalProperties"/>
/// (see <see cref="TraceScope"/>), so there is no ambient state.
/// </summary>
public sealed class SampleTrace
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly object _gate = new();
    private readonly List<TraceEvent> _events = [];
    private int _calls, _toolCalls;
    private long _input, _output, _cacheRead, _cacheWrite;

    public IReadOnlyList<TraceEvent> Events { get { lock (_gate) return [.. _events]; } }

    public TraceTotals Totals { get { lock (_gate) return new(_calls, _toolCalls, _input, _output, _cacheRead, _cacheWrite); } }

    /// <summary>Records an event. The calling method and line are filled in by the compiler.</summary>
    public void Add(string layer, string title, string? detail = null, long? ms = null,
        [CallerMemberName] string member = "", [CallerFilePath] string file = "", [CallerLineNumber] int line = 0) =>
        Record(layer, title, detail, ms, null, Where(file, member, line));

    internal void Record(string layer, string title, string? detail, long? ms, int? call, string where)
    {
        lock (_gate) _events.Add(new(_events.Count + 1, _clock.ElapsedMilliseconds, layer, title, detail, where, ms, call));
    }

    internal static string Where(string file, string member, int line) => $"{Path.GetFileNameWithoutExtension(file)}.{member}:{line}";

    internal TraceScope BeginCall()
    {
        lock (_gate) return new TraceScope(this, ++_calls);
    }

    internal void CountUsage(UsageDetails? usage)
    {
        if (usage is null) return;
        long read = 0, write = 0;
        usage.AdditionalCounts?.TryGetValue("cache_read_input_tokens", out read);
        usage.AdditionalCounts?.TryGetValue("cache_creation_input_tokens", out write);
        lock (_gate)
        {
            _input += usage.InputTokenCount ?? 0;
            _output += usage.OutputTokenCount ?? 0;
            _cacheRead += read;
            _cacheWrite += write;
        }
    }

    /// <summary>
    /// Builds the chat pipeline a sample runs on. Outermost first:
    /// <c>FunctionInvokingChatClient</c> (tool loop) → <see cref="TracingChatClient"/> (one row per round trip) → <paramref name="claude"/>.
    /// </summary>
    public IChatClient Pipeline(IChatClient claude) =>
        new ChatClientBuilder(claude)
            .UseFunctionInvocation(configure: f =>
            {
                f.MaximumIterationsPerRequest = 8;
                f.FunctionInvoker = RunToolAsync;
            })
            .Use(inner => new TracingChatClient(inner, this))
            .Build();

    private async ValueTask<object?> RunToolAsync(FunctionInvocationContext context, CancellationToken cancellationToken)
    {
        var name = context.Function.Name;
        lock (_gate) _toolCalls++;
        var arguments = JsonSerializer.Serialize(context.Arguments.ToDictionary(a => a.Key, a => a.Value));
        Add(TraceLayer.Tools, $"Run tool {name} (tool loop pass {context.Iteration + 1})",
            $"arguments: {arguments}\nClaude cannot run code. This .NET delegate runs here, inside the API process.");

        var timer = Stopwatch.StartNew();
        try
        {
            var result = await context.Function.InvokeAsync(context.Arguments, cancellationToken);
            Add(TraceLayer.Tools, $"Tool {name} returned", $"{Clip(result?.ToString(), 800)}\nThe result goes back to Claude in the next model call.", timer.ElapsedMilliseconds);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Add(TraceLayer.Tools, $"Tool {name} failed", ex.Message, timer.ElapsedMilliseconds);
            throw;
        }
    }

    public static string Clip(string? text, int max)
    {
        text ??= "";
        return text.Length <= max ? text : $"{text[..max]}… (+{text.Length - max} more characters)";
    }

    internal static string Describe(IList<ChatMessage> messages, ChatOptions? options)
    {
        var text = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(options?.Instructions))
            text.AppendLine($"instructions (become the system prompt): {Clip(options.Instructions, 500)}");
        if (options?.Tools is { Count: > 0 } tools)
            text.AppendLine($"tools offered: {string.Join(", ", tools.Select(t => t.Name))}");
        if (options?.ResponseFormat is ChatResponseFormatJson)
            text.AppendLine("response format: JSON schema (structured output)");

        text.AppendLine("conversation sent (Claude keeps no state, so the whole history is sent every time):");
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                text.AppendLine(content switch
                {
                    TextContent t => $"  [{message.Role}] {Clip(t.Text, 600)}",
                    FunctionCallContent call => $"  [{message.Role}] asked for tool {call.Name}({JsonSerializer.Serialize(call.Arguments)}) id={call.CallId}",
                    FunctionResultContent result => $"  [{message.Role}] tool result id={result.CallId}: {Clip(result.Result?.ToString(), 400)}",
                    _ => $"  [{message.Role}] {content.GetType().Name}",
                });
            }
        }

        return text.ToString().TrimEnd();
    }

    internal static (string Title, string Detail) Describe(ChatResponse response)
    {
        var contents = response.Messages.SelectMany(m => m.Contents).ToList();
        var calls = contents.OfType<FunctionCallContent>().ToList();
        var title = calls.Count > 0
            ? $"Claude asks the app to run {calls.Count} tool(s): {string.Join(", ", calls.Select(c => c.Name))}"
            : $"Claude answers with text ({response.Text.Length} characters)";

        var text = new StringBuilder();
        foreach (var content in contents)
        {
            text.AppendLine(content switch
            {
                TextContent t => $"text: {Clip(t.Text, 800)}",
                FunctionCallContent call => $"tool call: {call.Name}({JsonSerializer.Serialize(call.Arguments)}) id={call.CallId}",
                _ => content.GetType().Name,
            });
        }

        if (response.Usage is { } usage)
        {
            long read = 0, write = 0;
            usage.AdditionalCounts?.TryGetValue("cache_read_input_tokens", out read);
            usage.AdditionalCounts?.TryGetValue("cache_creation_input_tokens", out write);
            text.AppendLine($"tokens: input {usage.InputTokenCount}, output {usage.OutputTokenCount}, cache read {read}, cache written {write}");
        }

        return (title, text.ToString().TrimEnd());
    }
}
