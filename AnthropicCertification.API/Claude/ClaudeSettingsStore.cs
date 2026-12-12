using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AnthropicCertification.API.Claude;

/// <summary>Remembers the selected model across restarts. Credentials are never stored here; the CLI owns those.</summary>
public sealed class ClaudeSettingsStore
{
    private sealed record Persisted(string Model);

    private readonly object _gate = new();
    private readonly string _path;
    private string _model = string.Empty;

    public ClaudeSettingsStore(IOptions<ClaudeOptions> options, ILogger<ClaudeSettingsStore> logger)
    {
        var configured = options.Value.SettingsPath;
        _path = string.IsNullOrWhiteSpace(configured)
            ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "AnthropicCertification",
                "claude-settings.json")
            : configured;

        try
        {
            if (File.Exists(_path)
                && JsonSerializer.Deserialize<Persisted>(File.ReadAllText(_path), JsonSerializerOptions.Web) is { } saved
                && ClaudeModelCatalog.IsKnown(saved.Model))
            {
                _model = saved.Model;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            logger.LogWarning(ex, "Could not read Claude settings from {Path}; using defaults.", _path);
        }
    }

    /// <summary>The selected model id; empty = the CLI's default.</summary>
    public string Model
    {
        get { lock (_gate) return _model; }
    }

    public void SetModel(string model)
    {
        if (!ClaudeModelCatalog.IsKnown(model))
        {
            throw new ArgumentException("Unknown model.", nameof(model));
        }

        lock (_gate)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            File.WriteAllText(_path, JsonSerializer.Serialize(new Persisted(model), JsonSerializerOptions.Web));
            _model = model;
        }
    }
}
