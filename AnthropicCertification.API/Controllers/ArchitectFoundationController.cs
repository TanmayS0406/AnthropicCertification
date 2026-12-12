using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using AnthropicCertification.API.ArchitectFoundation;
using AnthropicCertification.API.Claude;
using Microsoft.AspNetCore.Mvc;

namespace AnthropicCertification.API.Controllers;

public sealed record SampleInfo(string Id, string Title, string Description, string DefaultInput, string? Unavailable);
public sealed record SectionInfo(string Section, List<SampleInfo> Samples);
public sealed record RunSampleRequest([StringLength(4000)] string? Input);

/// <summary>Course samples (Claude with the API, AI Fluency) built with Microsoft Agent Framework on the signed-in Claude CLI.</summary>
[ApiController]
[Route("api/architect-foundation")]
[RejectCrossOriginWrites]
public sealed class ArchitectFoundationController(
    ClaudeCliChatClient claude, RagStore rag, ClaudeSettingsStore settings, IWebHostEnvironment env, ILogger<ArchitectFoundationController> logger) : ControllerBase
{
    /// <summary>All samples grouped by course section, in course order.</summary>
    [HttpGet("samples")]
    public List<SectionInfo> GetSamples() =>
        [.. SampleCatalog.All.GroupBy(s => s.Section)
            .Select(g => new SectionInfo(g.Key, [.. g.Select(s => new SampleInfo(s.Id, s.Title, s.Description, s.DefaultInput, s.Unavailable))]))];

    /// <summary>Runs one sample. Uses the signed-in Claude CLI and the model selected in the nav bar.</summary>
    [HttpPost("samples/{id}/run")]
    public async Task<ActionResult<SampleResult>> Run(string id, RunSampleRequest request, CancellationToken cancellationToken)
    {
        var sample = SampleCatalog.All.FirstOrDefault(s => s.Id == id);
        if (sample is null) return NotFound();
        if (sample.Run is null) return Problem(sample.Unavailable, statusCode: StatusCodes.Status409Conflict);

        // Chat pipeline for this run, outermost first: tool loop → tracing client → Claude CLI client (see SampleTrace.Pipeline).
        var trace = new SampleTrace();
        var chat = trace.Pipeline(claude);
        var context = new SampleContext(chat, rag, settings, env.ContentRootPath, $"{Request.Scheme}://{Request.Host}/mcp", trace);
        var input = string.IsNullOrWhiteSpace(request.Input) ? sample.DefaultInput : request.Input;
        trace.Add(TraceLayer.App, $"POST samples/{id}/run → sample \"{sample.Title}\"",
            $"input: {SampleTrace.Clip(input, 500)}\nmodel: {(settings.Model is { Length: > 0 } model ? model : "CLI default")} (picked in the nav bar)\n" +
            "The UI posts to its own /architect/samples/{id}/run, which forwards to this API; the sample's C# delegate then runs.");
        var timer = Stopwatch.StartNew();
        try
        {
            var output = await sample.Run(context, input, cancellationToken);
            trace.Add(TraceLayer.App, "Sample finished", $"{output.Length} characters of output", timer.ElapsedMilliseconds);
            return new SampleResult(output, context.Steps, timer.ElapsedMilliseconds, trace.Events, trace.Totals);
        }
        catch (ClaudeCliNotFoundException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Sample {Sample} failed.", id);
            return Problem(SampleContext.Trunc(ex.Message, 500), statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
