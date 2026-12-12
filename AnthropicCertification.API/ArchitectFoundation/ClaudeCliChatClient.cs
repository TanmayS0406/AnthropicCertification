using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AnthropicCertification.API.Claude;
using Microsoft.Extensions.AI;

namespace AnthropicCertification.API.ArchitectFoundation;

/// <summary>
/// <see cref="IChatClient"/> on top of the signed-in Claude Code CLI (<c>claude -p</c>), so Microsoft Agent Framework
/// agents run on the user's Claude subscription and the model picked in the nav bar. No API key is involved.
/// Mapped: system prompt, multi-turn transcript, model, usage (incl. cache tokens), streaming, JSON-schema output,
/// and tool calling (tools are described to Claude and its tool_calls come back as <see cref="FunctionCallContent"/>,
/// which <c>FunctionInvokingChatClient</c> executes). Not available through the CLI: temperature, top_p, max_tokens.
/// <see cref="ChatOptions.AdditionalProperties"/> keys: <c>claude.effort</c>, <c>claude.tools</c> (built-in Claude Code
/// tools such as "WebSearch" or "Read,Glob,Grep") and <c>claude.cwd</c>.
/// </summary>
public sealed class ClaudeCliChatClient(ClaudeCli cli, ClaudeSettingsStore settings) : IChatClient
{
    private static readonly SemaphoreSlim Gate = new(4); // cap concurrent CLI processes
    private static readonly string Scratch = Path.Combine(Path.GetTempPath(), "AnthropicCertification", "workspace");

    private const string ToolSchema = """
        {"type":"object","properties":{"answer":{"type":"string"},"tool_calls":{"type":"array","items":{"type":"object","properties":{"name":{"type":"string"},"arguments":{"type":"object"}},"required":["name","arguments"]}}},"required":["answer","tool_calls"]}
        """;

    public async Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default)
    {
        var scope = TraceScope.From(options);
        var request = Build(messages, options, stream: false);
        scope?.Add(TraceLayer.Cli, "Translate the request into a claude command line", DescribeCommand(request));
        await WaitForSlotAsync(scope, cancellationToken);
        try
        {
            var timer = Stopwatch.StartNew();
            using var process = cli.StartPrompt(request.Args, request.Cwd);
            scope?.Add(TraceLayer.Cli, $"Started claude process (pid {process.Id}); prompt written to stdin",
                $"{request.Prompt.Length} characters on stdin (not on the command line, so no length or quoting limits):\n{SampleTrace.Clip(request.Prompt, 3000)}");
            await process.StandardInput.WriteAsync(request.Prompt.AsMemory(), cancellationToken);
            process.StandardInput.Close();
            var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using (cancellationToken.Register(() => ClaudeCli.KillTree(process)))
            {
                await process.WaitForExitAsync(CancellationToken.None);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var (output, errors) = (await stdout, await stderr);
            scope?.Add(TraceLayer.Cli, $"claude exited with code {process.ExitCode}; raw JSON read from stdout",
                SampleTrace.Clip(PrettyJson(output), 6000) + (errors.Trim().Length > 0 ? $"\n\nstderr:\n{SampleTrace.Clip(errors.Trim(), 1000)}" : ""), timer.ElapsedMilliseconds);
            return Parse(output, errors, request, scope);
        }
        finally
        {
            Gate.Release();
        }
    }

    public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
        IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var scope = TraceScope.From(options);
        var request = Build(messages, options, stream: true);
        if (request.HasTools || request.HasSchema)
        {
            scope?.Add(TraceLayer.Cli, "Streaming skipped: this call is buffered",
                "Tool calls and JSON-schema replies come back as one structured_output value in the final result, so the call runs like GetResponseAsync and is replayed as updates.");
            foreach (var update in (await GetResponseAsync(messages, options, cancellationToken)).ToChatResponseUpdates()) yield return update;
            yield break;
        }

        scope?.Add(TraceLayer.Cli, "Translate the request into a claude command line (stream-json)", DescribeCommand(request));
        await WaitForSlotAsync(scope, cancellationToken);
        try
        {
            var timer = Stopwatch.StartNew();
            using var process = cli.StartPrompt(request.Args, request.Cwd);
            scope?.Add(TraceLayer.Cli, $"Started claude process (pid {process.Id}); prompt written to stdin",
                $"{request.Prompt.Length} characters on stdin:\n{SampleTrace.Clip(request.Prompt, 3000)}");
            await process.StandardInput.WriteAsync(request.Prompt.AsMemory(), cancellationToken);
            process.StandardInput.Close();
            var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            using var _ = cancellationToken.Register(() => ClaudeCli.KillTree(process));

            string? error = null;
            long? firstText = null;
            var seen = new SortedDictionary<string, int>();
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                JsonNode? node;
                try { node = JsonNode.Parse(line); } catch (JsonException) { continue; }

                var type = node?["type"]?.GetValue<string>();
                var delta = node?["event"]?["delta"];
                var kind = type == "stream_event" ? $"stream_event / {node?["event"]?["type"]?.GetValue<string>()}" : type ?? "?";
                seen[kind] = seen.GetValueOrDefault(kind) + 1;
                if (type == "stream_event" && delta?["type"]?.GetValue<string>() == "text_delta")
                {
                    firstText ??= timer.ElapsedMilliseconds;
                    yield return new ChatResponseUpdate(ChatRole.Assistant, delta["text"]?.GetValue<string>());
                }
                else if (type == "result")
                {
                    if (node?["is_error"]?.GetValue<bool>() == true) error = node["result"]?.GetValue<string>() ?? "Claude returned an error.";
                    else yield return new ChatResponseUpdate { Role = ChatRole.Assistant, Contents = [new UsageContent(ReadUsage(node?["usage"]))] };
                }
            }

            await process.WaitForExitAsync(CancellationToken.None);
            scope?.Add(TraceLayer.Cli, $"claude exited with code {process.ExitCode}; stream finished",
                $"first text delta after {firstText?.ToString() ?? "-"} ms. Each stdout line is one JSON event; counts by type:\n"
                + string.Join("\n", seen.Select(s => $"  {s.Key}: {s.Value}")), timer.ElapsedMilliseconds);
            if (error is not null) throw new InvalidOperationException(error);
            if (process.ExitCode != 0)
            {
                var message = (await stderr).Trim();
                throw new InvalidOperationException(message.Length > 0 ? message : $"claude exited with code {process.ExitCode}.");
            }
        }
        finally
        {
            Gate.Release();
        }
    }

    public object? GetService(Type serviceType, object? serviceKey = null) => serviceKey is null && serviceType.IsInstanceOfType(this) ? this : null;

    public void Dispose()
    {
    }

    private sealed record Request(List<string> Args, string Prompt, string Cwd, bool HasTools, bool HasSchema);

    /// <summary>What each flag we pass does (value flags first). Shown in the trace so the command line explains itself.</summary>
    private static readonly Dictionary<string, (bool TakesValue, string Note)> FlagNotes = new()
    {
        ["-p"] = (false, "print mode: read one prompt from stdin, write one answer, exit (no interactive UI)"),
        ["--tools"] = (true, "built-in Claude Code tools Claude may use; empty means none, so it is just a language model"),
        ["--allowedTools"] = (true, "pre-approves those built-in tools so no permission prompt blocks the run"),
        ["--no-session-persistence"] = (false, "do not save this conversation to disk; the app resends the history itself"),
        ["--strict-mcp-config"] = (false, "ignore the MCP servers configured for the user; fewer tokens, nothing unexpected"),
        ["--disable-slash-commands"] = (false, "no skills or slash commands in the prompt"),
        ["--system-prompt"] = (true, "replaces Claude Code's long default system prompt with this one (agent instructions + tool list)"),
        ["--output-format"] = (true, "json = one result object at the end; stream-json = one JSON event per line while it is generated"),
        ["--verbose"] = (false, "required by stream-json"),
        ["--include-partial-messages"] = (false, "emit text deltas as they are generated"),
        ["--model"] = (true, "the model chosen in the nav bar"),
        ["--effort"] = (true, "reasoning effort"),
        ["--json-schema"] = (true, "forces the final answer to match this JSON schema (structured output / emulated tool calls)"),
    };

    private static string DescribeCommand(Request request)
    {
        var text = new StringBuilder($"working directory: {request.Cwd}\n(an empty scratch folder, so Claude cannot see any project files)\n\nclaude");
        for (var i = 0; i < request.Args.Count; i++)
        {
            var flag = request.Args[i];
            var known = FlagNotes.GetValueOrDefault(flag);
            var value = known.TakesValue && i + 1 < request.Args.Count ? request.Args[++i] : null;
            text.Append($"\n  {flag}");
            if (value is not null) text.Append($" \"{SampleTrace.Clip(value.ReplaceLineEndings(" ⏎ "), 300)}\"");
            if (known.Note is not null) text.Append($"\n      ↳ {known.Note}");
        }

        return text.ToString();
    }

    private static string PrettyJson(string raw)
    {
        try { return JsonNode.Parse(raw)?.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) ?? raw; }
        catch (JsonException) { return raw; }
    }

    /// <summary>At most four claude processes run at once; the trace says so when a call had to queue.</summary>
    private static async Task WaitForSlotAsync(TraceScope? scope, CancellationToken cancellationToken)
    {
        var timer = Stopwatch.StartNew();
        await Gate.WaitAsync(cancellationToken);
        if (timer.ElapsedMilliseconds >= 50)
            scope?.Add(TraceLayer.Cli, $"Waited {timer.ElapsedMilliseconds} ms for a free slot", "A semaphore caps concurrent claude processes at 4.", timer.ElapsedMilliseconds);
    }

    private Request Build(IEnumerable<ChatMessage> messages, ChatOptions? options, bool stream)
    {
        var all = messages.ToList();
        var system = new StringBuilder(options?.Instructions);
        foreach (var m in all.Where(m => m.Role == ChatRole.System)) system.AppendLine(m.Text);

        var tools = options?.Tools?.OfType<AIFunctionDeclaration>().ToList() ?? [];
        var schema = (options?.ResponseFormat as ChatResponseFormatJson)?.Schema is { } raw ? WithoutDialect(raw) : null;
        var hasTools = tools.Count > 0;
        if (hasTools)
        {
            system.AppendLine().AppendLine("The functions below are NOT native tools in this session: calling them natively fails with 'No such tool available'. " +
                                           "The ONLY way to run one is to list it in the tool_calls field of your structured (StructuredOutput) reply; the host runs it and sends the result in the next message. " +
                                           "Functions (name, description, JSON schema of arguments):");
            foreach (var t in tools) system.AppendLine($"- {t.Name}: {t.Description} | {t.JsonSchema.GetRawText()}");
            system.AppendLine("If you need function results, put the requests in tool_calls and leave answer empty. " +
                              "Once you have every result you need, set answer to your final reply and tool_calls to []. Never invent results.");
        }

        var model = string.IsNullOrWhiteSpace(options?.ModelId) ? settings.Model : options!.ModelId;
        var extra = options?.AdditionalProperties;
        var builtIn = extra?.GetValueOrDefault("claude.tools") as string ?? string.Empty;

        var args = new List<string>
        {
            "-p", "--tools", builtIn, "--no-session-persistence", "--strict-mcp-config", "--disable-slash-commands",
            "--system-prompt", system.Length > 0 ? system.ToString() : "You are a helpful assistant.",
        };
        if (stream) args.AddRange(["--output-format", "stream-json", "--verbose", "--include-partial-messages"]);
        else args.AddRange(["--output-format", "json"]);
        if (builtIn.Length > 0) args.AddRange(["--allowedTools", builtIn]);
        if (!string.IsNullOrWhiteSpace(model)) args.AddRange(["--model", model]);
        if (extra?.GetValueOrDefault("claude.effort") is string effort) args.AddRange(["--effort", effort]);
        if (hasTools) args.AddRange(["--json-schema", ToolSchema]);
        else if (schema is not null) args.AddRange(["--json-schema", schema]);

        Directory.CreateDirectory(Scratch);
        return new Request(args, Transcript(all.Where(m => m.Role != ChatRole.System).ToList()),
            extra?.GetValueOrDefault("claude.cwd") as string ?? Scratch, hasTools, schema is not null);
    }

    /// <summary>The CLI's schema validator does not know the 2020-12 dialect URI that .NET's schema exporter adds.</summary>
    private static string WithoutDialect(JsonElement schema)
    {
        var node = JsonNode.Parse(schema.GetRawText())!.AsObject();
        node.Remove("$schema");
        return node.ToJsonString();
    }

    /// <summary>One user message is sent as is; longer conversations (and tool results) become a plain transcript.</summary>
    private static string Transcript(List<ChatMessage> messages)
    {
        if (messages is [{ Role.Value: "user" } only] && only.Contents.All(c => c is TextContent)) return only.Text;

        var names = new Dictionary<string, string>();
        var text = new StringBuilder();
        foreach (var message in messages)
        {
            foreach (var content in message.Contents)
            {
                switch (content)
                {
                    case TextContent t:
                        text.AppendLine($"{(message.Role == ChatRole.User ? "User" : "Assistant")}: {t.Text}");
                        break;
                    case FunctionCallContent call:
                        names[call.CallId] = call.Name;
                        text.AppendLine($"Assistant called tool {call.Name} with arguments {JsonSerializer.Serialize(call.Arguments)}");
                        break;
                    case FunctionResultContent result:
                        text.AppendLine($"Result of tool {names.GetValueOrDefault(result.CallId, "?")}: {result.Result}");
                        break;
                }
            }
        }

        return text.AppendLine("(Write only the assistant's next reply, without a role prefix.)").ToString();
    }

    /// <summary>The <c>usage</c> object of a CLI result, including the prompt-cache counters.</summary>
    private static UsageDetails ReadUsage(JsonNode? usage) => new()
    {
        InputTokenCount = (long?)usage?["input_tokens"],
        OutputTokenCount = (long?)usage?["output_tokens"],
        AdditionalCounts = new()
        {
            ["cache_creation_input_tokens"] = (long?)usage?["cache_creation_input_tokens"] ?? 0,
            ["cache_read_input_tokens"] = (long?)usage?["cache_read_input_tokens"] ?? 0,
        },
    };

    private ChatResponse Parse(string stdout, string stderr, Request request, TraceScope? scope)
    {
        JsonNode? root;
        try { root = JsonNode.Parse(stdout); }
        catch (JsonException)
        {
            throw new InvalidOperationException(stderr.Trim().Length > 0 ? stderr.Trim() : "Claude returned no result. Is the CLI signed in?");
        }

        if ((bool?)root?["is_error"] == true) throw new InvalidOperationException((string?)root["result"] ?? "Claude returned an error.");

        var details = ReadUsage(root?["usage"]);

        var contents = new List<AIContent>();
        var structured = root?["structured_output"];
        if (request.HasTools && structured is not null)
        {
            foreach (var call in structured["tool_calls"]?.AsArray() ?? [])
            {
                var arguments = JsonSerializer.Deserialize<Dictionary<string, object?>>(call?["arguments"]?.ToJsonString() ?? "{}");
                contents.Add(new FunctionCallContent(Guid.NewGuid().ToString("N")[..8], (string?)call?["name"] ?? "", arguments));
            }

            if (contents.Count == 0) contents.Add(new TextContent((string?)structured["answer"] ?? ""));
        }
        else
        {
            contents.Add(new TextContent(request.HasSchema && structured is not null ? structured.ToJsonString() : (string?)root?["result"] ?? ""));
        }

        if (scope is not null)
        {
            var resultText = (string?)root?["result"];
            var functionCalls = contents.OfType<FunctionCallContent>().Count();
            scope.Add(TraceLayer.Cli, "Parsed the CLI JSON into a ChatResponse",
                $"""
                 result: {(resultText is null ? "none" : $"{resultText.Length} characters of text")}
                 structured_output: {(structured is null ? "absent" : "present (JSON schema reply or tool_calls)")}
                 function calls found: {functionCalls}{(functionCalls > 0 ? " → the tool loop will run them" : "")}
                 tokens: input {details.InputTokenCount}, output {details.OutputTokenCount}, cache read {details.AdditionalCounts?["cache_read_input_tokens"]}, cache written {details.AdditionalCounts?["cache_creation_input_tokens"]}
                 CLI timing: {(double?)root?["duration_ms"]} ms in total, {(double?)root?["duration_api_ms"]} ms waiting for the API, {(double?)root?["num_turns"]} turn(s)
                 CLI cost estimate: ${(double?)root?["total_cost_usd"]} (an estimate at API prices; a subscription is not billed per token)
                 """);
        }

        return new ChatResponse(new ChatMessage(ChatRole.Assistant, contents)) { Usage = details, ModelId = request.Args.SkipWhile(a => a != "--model").Skip(1).FirstOrDefault() };
    }
}
