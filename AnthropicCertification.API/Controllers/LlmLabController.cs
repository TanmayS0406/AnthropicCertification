using AnthropicCertification.API.Claude;
using AnthropicCertification.API.LlmLab;
using Microsoft.AspNetCore.Mvc;

namespace AnthropicCertification.API.Controllers;

/// <summary>
/// The "build your own LLM" lab: load text, build a small model, teach it a few steps at a time, then test it.
/// Everything runs locally in this process (no Claude, no network); see the AnthropicCertification.MiniLlm project for the model code.
/// </summary>
[ApiController]
[Route("api/llm-lab")]
[RejectCrossOriginWrites]
public sealed class LlmLabController(LabService lab) : ControllerBase
{
    [HttpPost("data")]
    [RequestSizeLimit(1_500_000)] // 250,000 characters even if every one is escaped in JSON
    public Task<ActionResult<DataInfo>> CreateData(CreateDataRequest request, CancellationToken ct) =>
        Run(() => lab.CreateDataAsync(request, ct));

    [HttpPost("models")]
    public Task<ActionResult<ModelInfo>> CreateModel(CreateModelRequest request, CancellationToken ct) =>
        Run(() => lab.CreateModelAsync(request, ct));

    [HttpPost("models/{id}/train")]
    public Task<ActionResult<TrainReply>> Train(string id, TrainRequest request, CancellationToken ct) =>
        Run(() => lab.TrainAsync(id, request.Steps, ct));

    [HttpPost("models/{id}/generate")]
    public Task<ActionResult<GenerateReply>> Generate(string id, GenerateRequest request, CancellationToken ct) =>
        Run(() => lab.GenerateAsync(id, request, ct));

    [HttpPost("models/{id}/inspect")]
    public Task<ActionResult<InspectReply>> Inspect(string id, InspectRequest request, CancellationToken ct) =>
        Run(() => lab.InspectAsync(id, request, ct));

    /// <summary>Turns the lab's "expected" failures into friendly status codes; anything else is a real bug and stays a 500.</summary>
    private async Task<ActionResult<T>> Run<T>(Func<Task<T>> action)
    {
        try
        {
            return await action();
        }
        catch (ArgumentException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (KeyNotFoundException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status404NotFound);
        }
        catch (InvalidOperationException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }
}
