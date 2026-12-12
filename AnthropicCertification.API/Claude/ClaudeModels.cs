namespace AnthropicCertification.API.Claude;

/// <summary>A model the user can pick. <see cref="Id"/> is the value passed to <c>claude --model</c>.</summary>
public sealed record ClaudeModel(string Id, string Label, string Description);

/// <summary>
/// Models offered in the UI. The Claude CLI has no command that lists the models a subscription includes,
/// so these are the aliases <c>--model</c> accepts; an alias the plan does not include is reported by the CLI
/// when it is used. Only ids from this list are ever accepted, so the value is safe to pass on the command line.
/// </summary>
public static class ClaudeModelCatalog
{
    public static IReadOnlyList<ClaudeModel> All { get; } =
    [
        new("", "Default", "Let Claude Code choose the default model for your plan."),
        new("opus", "Opus", "Latest Opus model."),
        new("sonnet", "Sonnet", "Latest Sonnet model."),
        new("haiku", "Haiku", "Latest Haiku model."),
        new("fable", "Fable", "Latest Fable model."),
    ];

    public static bool IsKnown(string? id) => All.Any(m => m.Id == (id ?? string.Empty));
}
