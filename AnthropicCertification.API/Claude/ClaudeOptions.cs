namespace AnthropicCertification.API.Claude;

/// <summary>Settings for the Claude Code CLI integration (section <c>Claude</c> in configuration).</summary>
public sealed class ClaudeOptions
{
    public const string SectionName = "Claude";

    /// <summary>Full path to claude.exe / claude.cmd. Empty = search PATH and the default install folders.</summary>
    public string CliPath { get; set; } = string.Empty;

    /// <summary>Where the selected model is stored. Empty = %LOCALAPPDATA%\AnthropicCertification\claude-settings.json.</summary>
    public string SettingsPath { get; set; } = string.Empty;
}
