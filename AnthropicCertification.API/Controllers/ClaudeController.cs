using System.ComponentModel.DataAnnotations;
using AnthropicCertification.API.Claude;
using Microsoft.AspNetCore.Mvc;

namespace AnthropicCertification.API.Controllers;

/// <param name="Code">The code shown on the Claude sign-in page.</param>
public sealed record SubmitCodeRequest([Required, StringLength(2048)] string Code);

/// <param name="Model">One of the ids returned by GET /api/claude/models; empty = the CLI default.</param>
public sealed record SelectModelRequest([Required(AllowEmptyStrings = true)] string Model);

public sealed record ClaudeAccountResponse(
    bool CliFound,
    bool LoggedIn,
    string? Email,
    string? AuthMethod,
    string? SubscriptionType,
    string Message,
    ClaudeLoginResponse Login);

public sealed record ClaudeLoginResponse(ClaudeLoginState State, string? AuthUrl, string? Message);

public sealed record ClaudeModelsResponse(string Selected, IReadOnlyList<ClaudeModel> Models);

/// <summary>Sign in to Claude through the Claude Code CLI (OAuth in the browser) and choose the model.</summary>
[ApiController]
[Route("api/claude")]
[RejectCrossOriginWrites]
public sealed class ClaudeController(ClaudeCli cli, ClaudeLoginService login, ClaudeSettingsStore settings) : ControllerBase
{
    /// <summary>Whether the CLI is installed and signed in, plus the state of any sign-in in progress.</summary>
    [HttpGet("account")]
    public async Task<ClaudeAccountResponse> GetAccount(CancellationToken cancellationToken) =>
        ToResponse(await cli.GetAuthStatusAsync(cancellationToken), login.GetStatus());

    /// <summary>
    /// Starts <c>claude auth login</c>. The CLI opens the browser on the machine running this API; the response
    /// carries a fallback URL. Poll GET /api/claude/account until <c>login.state</c> leaves <c>Waiting</c>.
    /// </summary>
    [HttpPost("login")]
    public async Task<ActionResult<ClaudeLoginResponse>> StartLogin(CancellationToken cancellationToken)
    {
        try
        {
            return ToResponse(await login.StartAsync(cancellationToken));
        }
        catch (ClaudeCliNotFoundException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>Hands the code from the fallback sign-in page to the waiting CLI.</summary>
    [HttpPost("login/code")]
    public async Task<ActionResult> SubmitCode(SubmitCodeRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await login.SubmitCodeAsync(request.Code, cancellationToken)
                ? NoContent()
                : Problem("No sign-in is waiting for a code.", statusCode: StatusCodes.Status409Conflict);
        }
        catch (ArgumentException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>Cancels the sign-in in progress.</summary>
    [HttpPost("login/cancel")]
    public ActionResult<ClaudeLoginResponse> CancelLogin()
    {
        login.Cancel();
        return ToResponse(login.GetStatus());
    }

    /// <summary>Runs <c>claude auth logout</c>.</summary>
    [HttpPost("logout")]
    public async Task<ActionResult<ClaudeAccountResponse>> Logout(CancellationToken cancellationToken)
    {
        login.Cancel();
        try
        {
            var exitCode = await cli.LogoutAsync(cancellationToken);
            if (exitCode != 0)
            {
                return Problem($"Sign-out failed (exit code {exitCode}).", statusCode: StatusCodes.Status502BadGateway);
            }
        }
        catch (ClaudeCliNotFoundException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }

        return ToResponse(await cli.GetAuthStatusAsync(cancellationToken), login.GetStatus());
    }

    /// <summary>The models that can be selected, and the current selection.</summary>
    [HttpGet("models")]
    public ClaudeModelsResponse GetModels() => new(settings.Model, ClaudeModelCatalog.All);

    /// <summary>Selects the model passed to <c>claude --model</c>.</summary>
    [HttpPut("model")]
    public ActionResult<ClaudeModelsResponse> SelectModel(SelectModelRequest request)
    {
        if (!ClaudeModelCatalog.IsKnown(request.Model))
        {
            return Problem("Unknown model.", statusCode: StatusCodes.Status400BadRequest);
        }

        settings.SetModel(request.Model);
        return GetModels();
    }

    private static ClaudeLoginResponse ToResponse(ClaudeLoginStatus status) =>
        new(status.State, status.AuthUrl, status.Message);

    private static ClaudeAccountResponse ToResponse(ClaudeAuthStatus status, ClaudeLoginStatus loginStatus) =>
        new(status.CliFound, status.LoggedIn, status.Email, status.AuthMethod, status.SubscriptionType, status.Message,
            ToResponse(loginStatus));
}
