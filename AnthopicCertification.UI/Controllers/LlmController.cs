using System.Net.Http.Headers;
using AnthopicCertification.UI.Services;
using Microsoft.AspNetCore.Mvc;

namespace AnthopicCertification.UI.Controllers;

/// <summary>
/// The LLM page (also the landing page) with its two tabs, and their same-origin JSON endpoints, forwarded to the API:
/// <c>/llm/chat</c> (a chat with Claude) and <c>/llm/lab/*</c> (the "build your own LLM" lab).
/// </summary>
[Route("llm")]
[AutoValidateAntiforgeryToken]
public sealed class LlmController(IHttpClientFactory httpClientFactory, ILogger<LlmController> logger) : Controller
{
    [HttpGet("")]
    [HttpGet("~/")]
    public IActionResult Index() => View();

    [HttpPost("chat")]
    [RequestSizeLimit(262_144)] // 40,000 characters of conversation, even if every one is escaped or multi-byte
    public Task<IActionResult> Chat(CancellationToken ct) => Forward("api/llm/chat", ct);

    // ---- Build your own LLM -----------------------------------------------------------------------------------------

    [HttpPost("lab/data")]
    [RequestSizeLimit(1_500_000)] // up to 250,000 pasted characters, even if every one is escaped in JSON
    public Task<IActionResult> LabData(CancellationToken ct) => Forward("api/llm-lab/data", ct);

    [HttpPost("lab/models")]
    [RequestSizeLimit(8192)]
    public Task<IActionResult> LabCreateModel(CancellationToken ct) => Forward("api/llm-lab/models", ct);

    [HttpPost("lab/models/{id:length(1,64)}/train")]
    [RequestSizeLimit(8192)]
    public Task<IActionResult> LabTrain(string id, CancellationToken ct) => Forward($"api/llm-lab/models/{Uri.EscapeDataString(id)}/train", ct);

    [HttpPost("lab/models/{id:length(1,64)}/generate")]
    [RequestSizeLimit(8192)]
    public Task<IActionResult> LabGenerate(string id, CancellationToken ct) => Forward($"api/llm-lab/models/{Uri.EscapeDataString(id)}/generate", ct);

    [HttpPost("lab/models/{id:length(1,64)}/inspect")]
    [RequestSizeLimit(8192)]
    public Task<IActionResult> LabInspect(string id, CancellationToken ct) => Forward($"api/llm-lab/models/{Uri.EscapeDataString(id)}/inspect", ct);

    /// <summary>Passes the JSON body on to the API and returns its status and JSON answer unchanged.</summary>
    private async Task<IActionResult> Forward(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StreamContent(Request.Body),
        };
        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");

        try
        {
            using var response = await httpClientFactory.CreateClient(ClaudeApi.HttpClientName).SendAsync(request, ct);
            return new ContentResult { StatusCode = (int)response.StatusCode, Content = await response.Content.ReadAsStringAsync(ct), ContentType = "application/json" };
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "LLM call {Path} failed.", path);
            return StatusCode(StatusCodes.Status502BadGateway, new { title = "The API is not reachable." });
        }
    }
}
