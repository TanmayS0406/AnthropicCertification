using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using AnthropicCertification.API.ArchitectFoundation;
using AnthropicCertification.API.Claude;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.AI;

namespace AnthropicCertification.API.Controllers;

public sealed record ChatTurn([Required, RegularExpression("^(user|assistant)$")] string Role, [Required, StringLength(8000)] string Content);

public sealed record ChatRequest([Required, MinLength(1), MaxLength(40)] List<ChatTurn> Messages, [StringLength(2000)] string? System);

/// <param name="PromptTokens">Everything Claude read, including tokens served from the prompt cache.</param>
public sealed record ChatReply(string Reply, string Model, long ElapsedMs, long PromptTokens, long OutputTokens);

/// <summary>
/// A plain chat with Claude on the signed-in Claude CLI and the model picked in the nav bar. Claude keeps no state between
/// calls, so the browser sends the whole conversation every turn; nothing is stored here.
/// </summary>
[ApiController]
[Route("api/llm")]
[RejectCrossOriginWrites]
public sealed class LlmController(ClaudeCliChatClient claude, ILogger<LlmController> logger) : ControllerBase
{
    private const int MaxTotalCharacters = 40_000;
    private const string DefaultSystem = "You are a helpful assistant. Be clear and concise.";

    [HttpPost("chat")]
    public async Task<ActionResult<ChatReply>> Chat(ChatRequest request, CancellationToken cancellationToken)
    {
        var turns = request.Messages;
        if (turns[^1].Role != "user") return Problem("The last message must come from the user.", statusCode: StatusCodes.Status400BadRequest);
        if (turns.Any(t => string.IsNullOrWhiteSpace(t.Content))) return Problem("Messages cannot be empty.", statusCode: StatusCodes.Status400BadRequest);
        if (turns.Sum(t => t.Content.Length) > MaxTotalCharacters) return Problem("This conversation is too long. Start a new chat.", statusCode: StatusCodes.Status400BadRequest);

        var messages = turns.Select(t => new ChatMessage(t.Role == "user" ? ChatRole.User : ChatRole.Assistant, t.Content)).ToList();
        var options = new ChatOptions { Instructions = string.IsNullOrWhiteSpace(request.System) ? DefaultSystem : request.System };

        var timer = Stopwatch.StartNew();
        try
        {
            var response = await claude.GetResponseAsync(messages, options, cancellationToken);
            long cached = 0, written = 0;
            response.Usage?.AdditionalCounts?.TryGetValue("cache_read_input_tokens", out cached);
            response.Usage?.AdditionalCounts?.TryGetValue("cache_creation_input_tokens", out written);
            return new ChatReply(response.Text, response.ModelId ?? "default", timer.ElapsedMilliseconds,
                (response.Usage?.InputTokenCount ?? 0) + cached + written, response.Usage?.OutputTokenCount ?? 0);
        }
        catch (ClaudeCliNotFoundException ex)
        {
            return Problem(ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "LLM chat call failed.");
            return Problem(SampleContext.Trunc(ex.Message, 500), statusCode: StatusCodes.Status502BadGateway);
        }
    }
}
