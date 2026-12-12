using System.Diagnostics;
using System.Text.Json;
using AnthropicCertification.API.Claude;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AnthropicCertification.API.ArchitectFoundation;

/// <summary>One runnable sample. <see cref="Unavailable"/> explains why a course topic has no runnable sample here.</summary>
public sealed record Sample(
    string Section, string Id, string Title, string Description, string DefaultInput,
    Func<SampleContext, string, CancellationToken, Task<string>>? Run, string? Unavailable = null);

public sealed record SampleResult(string Output, IReadOnlyList<string> Steps, long ElapsedMs, IReadOnlyList<TraceEvent> Trace, TraceTotals Totals);

/// <summary>Per-run helpers: Agent Framework agents on top of the Claude CLI chat client, plus a step log and a layer-by-layer trace shown in the UI.</summary>
public sealed class SampleContext(IChatClient chat, RagStore rag, ClaudeSettingsStore settings, string contentRoot, string mcpUrl, SampleTrace trace)
{
    private static readonly JsonSerializerOptions Pretty = new(JsonSerializerDefaults.Web) { WriteIndented = true };
    private readonly object _gate = new();
    private readonly List<string> _steps = [];

    /// <summary>Claude CLI chat client wrapped with automatic function invocation.</summary>
    public IChatClient Chat { get; } = chat;
    public RagStore Rag { get; } = rag;
    public ClaudeSettingsStore Settings { get; } = settings;
    public string ContentRoot { get; } = contentRoot;
    public string McpUrl { get; } = mcpUrl;
    public SampleTrace Trace { get; } = trace;
    public IReadOnlyList<string> Steps { get { lock (_gate) return [.. _steps]; } }

    public void Log(string step) { lock (_gate) _steps.Add(step); }

    public static string Trunc(string? text, int max = 140)
    {
        var one = (text ?? "").ReplaceLineEndings(" ").Trim();
        return one.Length <= max ? one : one[..max] + "…";
    }

    public static string Json<T>(T value) => JsonSerializer.Serialize(value, Pretty);

    public ChatClientAgent Agent(string? instructions, string name = "agent", params AITool[] tools) =>
        new(Chat, instructions, name, null, tools.Length == 0 ? null : [.. tools]);

    /// <summary>Runs a fresh agent once and logs the exchange.</summary>
    public async Task<string> Ask(string prompt, string? system = null, params AITool[] tools)
    {
        var sw = Stopwatch.StartNew();
        Trace.Add(TraceLayer.Agent, $"agent.RunAsync(\"{Trunc(prompt, 60)}\")", AgentDetail(prompt, system, tools));
        var reply = (await Agent(system, "agent", tools).RunAsync(prompt)).Text;
        Log($"{sw.ElapsedMilliseconds} ms  ▶ {Trunc(prompt, 90)}  ◀ {Trunc(reply, 90)}");
        Trace.Add(TraceLayer.Agent, "agent.RunAsync returned the final text", SampleTrace.Clip(reply, 800), sw.ElapsedMilliseconds);
        return reply;
    }

    /// <summary>Runs an agent whose reply is deserialised into <typeparamref name="T"/> (JSON-schema structured output).</summary>
    public async Task<T> AskAs<T>(string prompt, string? system = null)
    {
        var sw = Stopwatch.StartNew();
        Trace.Add(TraceLayer.Agent, $"agent.RunAsync<{typeof(T).Name}>(\"{Trunc(prompt, 60)}\")", AgentDetail(prompt, system, []));
        var result = (await Agent(system).RunAsync<T>(prompt)).Result;
        Log($"{sw.ElapsedMilliseconds} ms  ▶ {Trunc(prompt, 90)}  ◀ {Trunc(JsonSerializer.Serialize(result), 90)}");
        Trace.Add(TraceLayer.Agent, $"agent.RunAsync<{typeof(T).Name}> deserialised the JSON reply", SampleTrace.Clip(JsonSerializer.Serialize(result), 800), sw.ElapsedMilliseconds);
        return result;
    }

    private static string AgentDetail(string prompt, string? system, AITool[] tools) =>
        $"system prompt: {SampleTrace.Clip(system, 500)}\ntools: {(tools.Length == 0 ? "none" : string.Join(", ", tools.Select(t => t.Name)))}\nprompt: {SampleTrace.Clip(prompt, 800)}\n" +
        "The agent wraps these into chat messages and calls the chat pipeline (tool loop → tracing client → claude CLI).";
}
