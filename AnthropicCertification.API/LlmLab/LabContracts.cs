using System.ComponentModel.DataAnnotations;
using AnthropicCertification.MiniLlm.Data;
using AnthropicCertification.MiniLlm.Models;

namespace AnthropicCertification.API.LlmLab;

// ---- Requests ------------------------------------------------------------------------------------------------------

/// <param name="Source">"tiny-world" (built in) or "custom" (the text in <paramref name="Text"/>).</param>
public sealed record CreateDataRequest([Required, RegularExpression("^(tiny-world|custom)$")] string Source, [StringLength(250_000)] string? Text);

public sealed record CreateModelRequest([Required, StringLength(64)] string DataId, [EnumDataType(typeof(ModelKind))] ModelKind Kind);

public sealed record TrainRequest([Range(1, LabService.MaxStepsPerCall)] int Steps);

/// <param name="Temperature">0 = always the most likely token; higher = riskier.</param>
/// <param name="TopK">Only choose among this many most likely tokens (0 = no limit).</param>
public sealed record GenerateRequest(
    [StringLength(500)] string? Prompt,
    [Range(1, 400)] int MaxTokens = 120,
    [Range(0, 2)] double Temperature = 0.8,
    [Range(0, 100)] int TopK = 0,
    int? Seed = null);

public sealed record InspectRequest([StringLength(500)] string? Prompt, bool IncludeTable = false);

// ---- Replies -------------------------------------------------------------------------------------------------------

public sealed record DataInfo(
    string Id,
    string Name,
    int Characters,
    int TrainCharacters,
    int ValidationCharacters,
    IReadOnlyList<string> Vocabulary,
    string Preview,
    bool HasQuiz);

public sealed record QuizItemResult(string Prompt, string Expected, string Got, bool Correct);

public sealed record QuizSummary(int Correct, int Total, IReadOnlyList<QuizItemResult> Items);

/// <summary>How good the model is right now.</summary>
/// <param name="TrainLoss">Average loss of the most recent learning steps (null before any learning).</param>
/// <param name="ValidationLoss">Loss on text the model never learns from. Lower is better; ln(vocabulary) is a random guess.</param>
/// <param name="Perplexity">exp(loss): "as unsure as choosing between this many equally likely characters".</param>
/// <param name="Sample">What the model writes when left alone (fixed seed, so samples are comparable between checkpoints).</param>
public sealed record Snapshot(int Step, double? TrainLoss, double ValidationLoss, double Perplexity, QuizSummary? Quiz, string Sample);

public sealed record ModelInfo(
    string Id,
    string DataId,
    ModelKind Kind,
    string Architecture,
    long Parameters,
    int ContextSize,
    double RandomGuessLoss,
    int MaxSteps,
    Snapshot Initial);

public sealed record TrainReply(int FirstStep, double[] StepLosses, bool Finished, long ElapsedMs, Snapshot Snapshot);

public sealed record GenerateReply(string Prompt, string Text, int Seed);

public sealed record TokenView(string Token, int Id);

public sealed record NextToken(string Token, int Id, double Probability);

/// <param name="Tokens">The tokens the model actually looked at (a start token plus the prompt, cut to what fits in its memory).</param>
/// <param name="Next">The most likely next tokens.</param>
/// <param name="Attention">Transformer only: for each layer, how much the last token listens to each token of <paramref name="Tokens"/>.</param>
/// <param name="Table">Table models only: row = previous token, column = probability of each next token.</param>
public sealed record InspectReply(
    IReadOnlyList<TokenView> Tokens,
    IReadOnlyList<NextToken> Next,
    IReadOnlyList<IReadOnlyList<float>>? Attention,
    IReadOnlyList<IReadOnlyList<float>>? Table);
