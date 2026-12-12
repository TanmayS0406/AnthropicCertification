using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;

namespace AnthropicCertification.API.Claude;

/// <summary>Result of <c>claude auth status</c>. Only fields the UI needs are kept (no org ids or token details).</summary>
public sealed record ClaudeAuthStatus(
    bool CliFound,
    bool LoggedIn,
    string? Email,
    string? AuthMethod,
    string? SubscriptionType,
    string Message);

/// <summary>
/// Thin wrapper around the official Claude Code CLI. This app never handles Claude credentials itself:
/// OAuth sign-in, token storage and refresh all happen inside the CLI.
/// </summary>
public sealed class ClaudeCli(IOptions<ClaudeOptions> options)
{
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Resolves the CLI path from configuration, PATH, or the default install folders. Null when not found.</summary>
    public string? Locate()
    {
        var configured = options.Value.CliPath;
        if (!string.IsNullOrWhiteSpace(configured))
        {
            return File.Exists(configured) ? configured : null;
        }

        string[] names = OperatingSystem.IsWindows() ? ["claude.exe", "claude.cmd"] : ["claude"];
        var candidates = new List<string>();

        foreach (var dir in (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            candidates.AddRange(names.Select(name => Path.Combine(dir, name)));
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        candidates.AddRange(names.Select(name => Path.Combine(home, ".local", "bin", name))); // native installer
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            candidates.Add(Path.Combine(appData, "npm", "claude.cmd")); // npm -g install
        }

        foreach (var candidate in candidates)
        {
            try
            {
                if (File.Exists(candidate)) return candidate;
            }
            catch (ArgumentException)
            {
                // Malformed PATH entry.
            }
        }

        return null;
    }

    /// <summary>Runs <c>claude auth status</c>.</summary>
    public async Task<ClaudeAuthStatus> GetAuthStatusAsync(CancellationToken cancellationToken)
    {
        var cliPath = Locate();
        if (cliPath is null)
        {
            return new ClaudeAuthStatus(false, false, null, null, null, "Claude Code CLI not found. Install it, or set Claude:CliPath.");
        }

        int exitCode;
        string output;
        try
        {
            (exitCode, output) = await RunAsync(cliPath, ["auth", "status"], cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return new ClaudeAuthStatus(true, false, null, null, null, "Timed out checking sign-in.");
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new ClaudeAuthStatus(true, false, null, null, null, ex.Message);
        }

        try
        {
            using var json = JsonDocument.Parse(output.Trim());
            var root = json.RootElement;
            var loggedIn = root.TryGetProperty("loggedIn", out var flag) && flag.ValueKind is JsonValueKind.True or JsonValueKind.False
                ? flag.GetBoolean()
                : exitCode == 0;

            return new ClaudeAuthStatus(
                true,
                loggedIn,
                loggedIn ? GetString(root, "email") : null,
                loggedIn ? GetString(root, "authMethod") : null,
                loggedIn ? GetString(root, "subscriptionType") : null,
                loggedIn ? "Signed in to Claude." : "Not signed in to Claude.");
        }
        catch (JsonException)
        {
            // Plain-text output (older CLI): rely on the exit code.
            return new ClaudeAuthStatus(true, exitCode == 0, null, null, null,
                exitCode == 0 ? "Signed in to Claude." : "Not signed in to Claude.");
        }
    }

    /// <summary>Runs <c>claude auth logout</c>. Returns the CLI's exit code.</summary>
    public async Task<int> LogoutAsync(CancellationToken cancellationToken)
    {
        var cliPath = Locate() ?? throw new ClaudeCliNotFoundException();
        var (exitCode, _) = await RunAsync(cliPath, ["auth", "logout"], cancellationToken);
        return exitCode;
    }

    /// <summary>
    /// Starts <c>claude auth login --claudeai</c> with redirected input and output, so the caller can read the
    /// fallback sign-in URL and forward a pasted code. The CLI opens the browser itself.
    /// </summary>
    public Process StartLogin()
    {
        var cliPath = Locate() ?? throw new ClaudeCliNotFoundException();
        var process = new Process { StartInfo = CreateStartInfo(cliPath, ["auth", "login", "--claudeai"]) };
        process.Start();
        return process;
    }

    /// <summary>
    /// Starts the CLI with arbitrary arguments for prompt-style calls (the prompt itself goes through stdin).
    /// Arguments are passed without a shell, so they need the native claude.exe, not an npm .cmd shim.
    /// </summary>
    public Process StartPrompt(IEnumerable<string> arguments, string workingDirectory)
    {
        var cliPath = Locate() ?? throw new ClaudeCliNotFoundException();
        if (OperatingSystem.IsWindows() && !cliPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            throw new NotSupportedException("Samples need the native claude.exe; npm .cmd shims cannot take arbitrary arguments safely.");
        }

        var info = new ProcessStartInfo(cliPath)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
            StandardErrorEncoding = new UTF8Encoding(false),
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        return Process.Start(info)!;
    }

    /// <summary>Kills the process and its children (the CLI may spawn node / shell processes).</summary>
    public static void KillTree(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // Already gone.
        }
    }

    private static string? GetString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    /// <summary>
    /// Builds a hidden, redirected process for the CLI. <c>.cmd</c> shims (npm installs) must go through cmd.exe,
    /// so arguments are limited to plain words; everything passed here is a fixed literal, never user input.
    /// </summary>
    private static ProcessStartInfo CreateStartInfo(string cliPath, string[] arguments)
    {
        if (arguments.Any(a => a.Length == 0 || !a.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_')))
        {
            throw new ArgumentException("CLI arguments must be plain words.", nameof(arguments));
        }

        var isShim = cliPath.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase)
                     || cliPath.EndsWith(".bat", StringComparison.OrdinalIgnoreCase);

        var info = isShim
            ? new ProcessStartInfo("cmd.exe", $"/d /s /c \"\"{cliPath}\" {string.Join(' ', arguments)}\"")
            : new ProcessStartInfo(cliPath);

        if (!isShim)
        {
            foreach (var argument in arguments) info.ArgumentList.Add(argument);
        }

        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        info.StandardOutputEncoding = new UTF8Encoding(false);
        info.StandardErrorEncoding = new UTF8Encoding(false);
        info.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return info;
    }

    private static async Task<(int ExitCode, string Output)> RunAsync(string cliPath, string[] arguments, CancellationToken cancellationToken)
    {
        using var process = new Process { StartInfo = CreateStartInfo(cliPath, arguments) };
        process.Start();
        process.StandardInput.Close();

        var stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
        var stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            throw;
        }

        return (process.ExitCode, await stdout + await stderr);
    }
}

public sealed class ClaudeCliNotFoundException()
    : InvalidOperationException("Claude Code CLI not found. Install it (https://claude.com/claude-code), or set Claude:CliPath.");
