using System.Net.Http.Headers;
using AnthopicCertification.UI.Services;
using Microsoft.AspNetCore.Mvc;

namespace AnthopicCertification.UI.Controllers;

/// <summary>The Architect Foundation samples page and its same-origin JSON endpoints (forwarded to the API).</summary>
[Route("architect")]
[AutoValidateAntiforgeryToken]
public sealed class ArchitectController(IHttpClientFactory httpClientFactory, ILogger<ArchitectController> logger) : Controller
{
    [HttpGet("")]
    public IActionResult Index() => View();

    [HttpGet("samples")]
    public Task<IActionResult> Samples(CancellationToken ct) => Forward(HttpMethod.Get, "api/architect-foundation/samples", false, ct);

    [HttpPost("samples/{id}/run")]
    [RequestSizeLimit(8192)]
    public Task<IActionResult> Run(string id, CancellationToken ct) =>
        Forward(HttpMethod.Post, $"api/architect-foundation/samples/{Uri.EscapeDataString(id)}/run", true, ct);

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
            return new ContentResult { StatusCode = (int)response.StatusCode, Content = await response.Content.ReadAsStringAsync(ct), ContentType = "application/json" };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Architect API call {Method} {Path} failed.", method, path);
            return StatusCode(StatusCodes.Status502BadGateway, new { title = "The API is not reachable." });
        }
    }
}
