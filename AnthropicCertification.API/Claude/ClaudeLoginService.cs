using System.Diagnostics;
using System.Text.RegularExpressions;

namespace AnthropicCertification.API.Claude;

public enum ClaudeLoginState
{
    /// <summary>No sign-in in progress.</summary>
    Idle,

    /// <summary>The CLI is waiting for the user to finish signing in in the browser.</summary>
    Waiting,

    Completed,
    Failed,
    Cancelled,
}

/// <param name="State">Where the sign-in attempt is.</param>
/// <param name="AuthUrl">Fallback sign-in page; only set while <see cref="ClaudeLoginState.Waiting"/>.</param>
/// <param name="Message">Human-readable status.</param>
public sealed record ClaudeLoginStatus(ClaudeLoginState State, string? AuthUrl, string? Message);

/// <summary>
/// Runs <c>claude auth login</c> (OAuth in the browser) as a background process. At most one attempt runs at a time.
/// The CLI opens the browser itself and finishes on its own when the browser returns. If the browser cannot reach it,
/// the user opens the fallback URL the CLI prints and pastes the code shown there, which is forwarded to its stdin.
/// </summary>
public sealed partial class ClaudeLoginService(ClaudeCli cli, ILogger<ClaudeLoginService> logger)
{
    private static readonly TimeSpan LoginTimeout = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan UrlWait = TimeSpan.FromSeconds(5);
    private const int MaxCodeLength = 2048;

    private readonly object _gate = new();
    private Attempt? _attempt;

    private sealed class Attempt(Process process)
    {
        public Process Process { get; } = process;
        public TaskCompletionSource Ready { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ClaudeLoginState State { get; set; } = ClaudeLoginState.Waiting;
        public string? AuthUrl { get; set; }
        public string? LastLine { get; set; }
        public bool CancelRequested { get; set; }
        public bool TimedOut { get; set; }
        public string? Failure { get; set; }
    }

    public ClaudeLoginStatus GetStatus()
    {
        lock (_gate) return Snapshot(_attempt);
    }

    /// <summary>Starts a sign-in (or returns the one already running) and waits briefly for the fallback URL.</summary>
    /// <exception cref="ClaudeCliNotFoundException">The CLI is not installed.</exception>
    public async Task<ClaudeLoginStatus> StartAsync(CancellationToken cancellationToken)
    {
        Attempt attempt;
        lock (_gate)
        {
            if (_attempt is { State: ClaudeLoginState.Waiting })
            {
                return Snapshot(_attempt);
            }

            attempt = _attempt = new Attempt(cli.StartLogin());
        }

        logger.LogInformation("Claude sign-in started.");
        _ = Task.Run(() => PumpAsync(attempt), CancellationToken.None);

        await Task.WhenAny(attempt.Ready.Task, Task.Delay(UrlWait, cancellationToken));
        lock (_gate) return Snapshot(attempt);
    }

    /// <summary>Forwards the code the user copied from the sign-in page. Returns false when no sign-in is waiting.</summary>
    public async Task<bool> SubmitCodeAsync(string code, CancellationToken cancellationToken)
    {
        code = code.Trim();
        if (code.Length is 0 or > MaxCodeLength || code.AsSpan().ContainsAny('\r', '\n'))
        {
            throw new ArgumentException("The code must be a single line of at most 2048 characters.", nameof(code));
        }

        Attempt attempt;
        lock (_gate)
        {
            if (_attempt is not { State: ClaudeLoginState.Waiting } current) return false;
            attempt = current;
        }

        try
        {
            // Never log the code: it is a one-time credential.
            await attempt.Process.StandardInput.WriteLineAsync(code.AsMemory(), cancellationToken);
            await attempt.Process.StandardInput.FlushAsync(cancellationToken);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ObjectDisposedException)
        {
            return false; // the CLI exited in the meantime
        }
    }

    /// <summary>Cancels the sign-in in progress. Returns false when none is.</summary>
    public bool Cancel()
    {
        Attempt attempt;
        lock (_gate)
        {
            if (_attempt is not { State: ClaudeLoginState.Waiting } current) return false;
            current.CancelRequested = true;
            current.State = ClaudeLoginState.Cancelled;
            attempt = current;
        }

        ClaudeCli.KillTree(attempt.Process);
        return true;
    }

    private async Task PumpAsync(Attempt attempt)
    {
        var process = attempt.Process;
        var readers = Task.WhenAll(
            ReadLinesAsync(process.StandardOutput, attempt, isError: false),
            ReadLinesAsync(process.StandardError, attempt, isError: true));

        try
        {
            using var timeout = new CancellationTokenSource(LoginTimeout);
            try
            {
                await process.WaitForExitAsync(timeout.Token);
            }
            catch (OperationCanceledException)
            {
                lock (_gate) attempt.TimedOut = true;
                ClaudeCli.KillTree(process);
                await process.WaitForExitAsync(CancellationToken.None);
            }

            // Child processes can keep the pipes open after the CLI exits, so do not wait for them forever.
            await Task.WhenAny(readers, Task.Delay(TimeSpan.FromSeconds(2)));

            lock (_gate)
            {
                if (attempt.CancelRequested)
                {
                    attempt.State = ClaudeLoginState.Cancelled;
                }
                else if (attempt.TimedOut)
                {
                    attempt.State = ClaudeLoginState.Failed;
                    attempt.Failure = "Sign-in timed out. Try again.";
                }
                else if (process.ExitCode == 0)
                {
                    attempt.State = ClaudeLoginState.Completed;
                }
                else
                {
                    attempt.State = ClaudeLoginState.Failed;
                    attempt.Failure = attempt.LastLine is { Length: > 0 }
                        ? Truncate(attempt.LastLine, 300)
                        : $"Sign-in failed (exit code {process.ExitCode}).";
                }
            }

            logger.LogInformation("Claude sign-in finished: {State}.", attempt.State);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Claude sign-in monitoring failed.");
            lock (_gate)
            {
                attempt.State = ClaudeLoginState.Failed;
                attempt.Failure = "Sign-in failed unexpectedly.";
            }
        }
        finally
        {
            attempt.Ready.TrySetResult();
            process.Dispose();
        }
    }

    /// <summary>
    /// Reads CLI output. stdout carries progress and the fallback URL (plus a prompt with no line ending), so only
    /// stderr lines are kept as the failure reason.
    /// </summary>
    private async Task ReadLinesAsync(StreamReader reader, Attempt attempt, bool isError)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } raw)
            {
                var line = raw.Trim();
                if (line.Length == 0) continue;

                lock (_gate)
                {
                    if (isError)
                    {
                        attempt.LastLine = line;
                    }
                    else if (attempt.AuthUrl is null && HttpsUrl().Match(line) is { Success: true } match)
                    {
                        attempt.AuthUrl = match.Value;
                        attempt.Ready.TrySetResult();
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // The process was killed or disposed.
        }
    }

    private static ClaudeLoginStatus Snapshot(Attempt? attempt)
    {
        if (attempt is null) return new ClaudeLoginStatus(ClaudeLoginState.Idle, null, null);

        return attempt.State switch
        {
            ClaudeLoginState.Waiting => new ClaudeLoginStatus(
                ClaudeLoginState.Waiting,
                attempt.AuthUrl,
                "Finish signing in in the browser window that opened. If it did not open, use the link below."),
            ClaudeLoginState.Completed => new ClaudeLoginStatus(ClaudeLoginState.Completed, null, "Signed in."),
            ClaudeLoginState.Cancelled => new ClaudeLoginStatus(ClaudeLoginState.Cancelled, null, "Sign-in cancelled."),
            ClaudeLoginState.Failed => new ClaudeLoginStatus(ClaudeLoginState.Failed, null, attempt.Failure ?? "Sign-in failed."),
            _ => new ClaudeLoginStatus(ClaudeLoginState.Idle, null, null),
        };
    }

    private static string Truncate(string value, int max) => value.Length <= max ? value : value[..max] + "...";

    [GeneratedRegex(@"https://\S+", RegexOptions.CultureInvariant)]
    private static partial Regex HttpsUrl();
}
