using System.Net.Http.Headers;
using AnthopicCertification.UI.Services;
using Microsoft.AspNetCore.Mvc;

namespace AnthopicCertification.UI.Controllers;

/// <summary>
/// Same-origin JSON endpoints used by the nav bar (login button and model drop-down). Each one forwards to the
/// API's /api/claude/* endpoint, which drives the Claude Code CLI. POST/PUT calls need the antiforgery token
/// (header <c>RequestVerificationToken</c>), so another website cannot sign the user in or out.
/// </summary>
[Route("claude")]
[AutoValidateAntiforgeryToken]
public sealed class ClaudeController(IHttpClientFactory httpClientFactory, ILogger<ClaudeController> logger) : Controller
{
    [HttpGet("account")]
    public Task<IActionResult> Account(CancellationToken ct) => Forward(HttpMethod.Get, "api/claude/account", false, ct);

    [HttpPost("login")]
    public Task<IActionResult> Login(CancellationToken ct) => Forward(HttpMethod.Post, "api/claude/login", false, ct);

    [HttpPost("login/code")]
    [RequestSizeLimit(4096)]
    public Task<IActionResult> LoginCode(CancellationToken ct) => Forward(HttpMethod.Post, "api/claude/login/code", true, ct);

    [HttpPost("login/cancel")]
    public Task<IActionResult> CancelLogin(CancellationToken ct) => Forward(HttpMethod.Post, "api/claude/login/cancel", false, ct);

    [HttpPost("logout")]
    public Task<IActionResult> Logout(CancellationToken ct) => Forward(HttpMethod.Post, "api/claude/logout", false, ct);

    [HttpGet("models")]
    public Task<IActionResult> Models(CancellationToken ct) => Forward(HttpMethod.Get, "api/claude/models", false, ct);

    [HttpPut("model")]
    [RequestSizeLimit(1024)]
    public Task<IActionResult> SelectModel(CancellationToken ct) => Forward(HttpMethod.Put, "api/claude/model", true, ct);

    private async Task<IActionResult> Forward(HttpMethod method, string path, bool withBody, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (withBody)
        {
            request.Content = new StreamContent(Request.Body);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        }

        try
        {
            using var response = await httpClientFactory.CreateClient(ClaudeApi.HttpClientName).SendAsync(request, ct);
            return new ContentResult
            {
                StatusCode = (int)response.StatusCode,
                Content = await response.Content.ReadAsStringAsync(ct),
                ContentType = "application/json",
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Claude API call {Method} {Path} failed.", method, path);
            return StatusCode(StatusCodes.Status502BadGateway, new { title = "The API is not reachable." });
        }
    }
}
