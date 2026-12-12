using System.Diagnostics;
using AnthropicCertification.MiniLlm.Data;
using AnthropicCertification.MiniLlm.Models;

namespace AnthropicCertification.API.LlmLab;

/// <summary>
/// Holds the lab's texts and models in memory (they are tiny) and runs every operation one at a time: TorchSharp's random
/// generator is process-wide, and this is a single-user teaching tool. Nothing is written to disk; restarting the API forgets everything.
/// Only the newest <see cref="MaxModels"/> models are kept; older ones are disposed to free their native memory.
/// </summary>
public sealed class LabService : IDisposable
{
    public const int MaxStepsPerCall = 200;
    public const int MaxStepsPerModel = 3000;
    public const int MaxModels = 6;
    private const int MaxCustomTexts = 6;
    private const int SampleLength = 110;
    private const int SampleSeed = 7;
    private const int PreviewLength = 400;
    private const int TopChoices = 8;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Dictionary<string, TextData> _texts = [];
    private readonly List<string> _customTexts = [];
    private readonly Dictionary<string, (string DataId, LanguageModel Model)> _models = [];
    private readonly List<string> _modelOrder = [];

    public Task<DataInfo> CreateDataAsync(CreateDataRequest request, CancellationToken cancellationToken) => Locked(() =>
    {
        if (request.Source == TinyWorld.Id)
        {
            if (!_texts.TryGetValue(TinyWorld.Id, out var tiny)) _texts[TinyWorld.Id] = tiny = TinyWorld.Create();
            return Describe(TinyWorld.Id, tiny);
        }

        if (string.IsNullOrWhiteSpace(request.Text)) throw new ArgumentException("Paste some text to train on.");
        var data = TextData.Create("Your text", request.Text);
        var id = NewId();
        _texts[id] = data;
        _customTexts.Add(id);
        while (_customTexts.Count > MaxCustomTexts)
        {
            _texts.Remove(_customTexts[0]);
            _customTexts.RemoveAt(0);
        }

        return Describe(id, data);
    }, cancellationToken);

    public Task<ModelInfo> CreateModelAsync(CreateModelRequest request, CancellationToken cancellationToken) => Locked(() =>
    {
        if (!_texts.TryGetValue(request.DataId, out var data)) throw new KeyNotFoundException("That text is no longer on the server. Load the data again.");

        var model = ModelFactory.Create(request.Kind, data);
        var id = NewId();
        _models[id] = (request.DataId, model);
        _modelOrder.Add(id);
        while (_modelOrder.Count > MaxModels)
        {
            _models[_modelOrder[0]].Model.Dispose();
            _models.Remove(_modelOrder[0]);
            _modelOrder.RemoveAt(0);
        }

        var maxSteps = request.Kind == ModelKind.Counting ? 0 : MaxStepsPerModel;
        return new ModelInfo(id, request.DataId, model.Kind, model.Architecture, model.ParameterCount, model.ContextSize, model.RandomGuessLoss, maxSteps, Snapshot(model, null));
    }, cancellationToken);

    public Task<TrainReply> TrainAsync(string modelId, int steps, CancellationToken cancellationToken) => Locked(() =>
    {
        var model = Find(modelId);
        if (model.Kind != ModelKind.Counting) steps = Math.Min(steps, MaxStepsPerModel - model.Step);
        if (steps <= 0) throw new InvalidOperationException($"This model has had all the training the lab allows ({MaxStepsPerModel:N0} steps). Build a new one to try again.");

        var timer = Stopwatch.StartNew();
        var result = model.Train(steps, cancellationToken);
        var recent = result.StepLosses.TakeLast(20).ToArray();
        var trainLoss = recent.Length > 0 ? recent.Average() : (double?)null;
        var snapshot = Snapshot(model, trainLoss);
        return new TrainReply(result.FirstStep, result.StepLosses.Select(l => Math.Round(l, 4)).ToArray(), result.Finished, timer.ElapsedMilliseconds, snapshot);
    }, cancellationToken);

    public Task<GenerateReply> GenerateAsync(string modelId, GenerateRequest request, CancellationToken cancellationToken) => Locked(() =>
    {
        var model = Find(modelId);
        var prompt = TextData.Clean(request.Prompt ?? "");
        var seed = request.Seed ?? Random.Shared.Next();
        var text = TextGenerator.Generate(model, prompt, request.MaxTokens, request.Temperature, request.TopK, seed);
        return new GenerateReply(prompt, text, seed);
    }, cancellationToken);

    public Task<InspectReply> InspectAsync(string modelId, InspectRequest request, CancellationToken cancellationToken) => Locked(() =>
    {
        var model = Find(modelId);
        var tokenizer = model.Data.Tokenizer;
        var context = TextGenerator.PromptTokens(model.Data, TextData.Clean(request.Prompt ?? ""));
        if (context.Count > model.ContextSize) context = context.GetRange(context.Count - model.ContextSize, model.ContextSize);

        var probabilities = model.NextTokenProbabilities(context.ToArray());
        var next = Enumerable.Range(0, probabilities.Length)
            .OrderByDescending(i => probabilities[i])
            .Take(TopChoices)
            .Select(i => new NextToken(tokenizer.Vocabulary[i].ToString(), i, probabilities[i]))
            .ToList();

        return new InspectReply(
            context.Select(id => new TokenView(tokenizer.Vocabulary[id].ToString(), id)).ToList(),
            next,
            model.LastTokenAttention(context.ToArray())?.Select(layer => (IReadOnlyList<float>)layer).ToList(),
            request.IncludeTable ? model.BigramTable()?.Select(row => (IReadOnlyList<float>)row).ToList() : null);
    }, cancellationToken);

    private static string NewId() => Guid.NewGuid().ToString("N");

    private LanguageModel Find(string modelId) =>
        _models.TryGetValue(modelId, out var entry)
            ? entry.Model
            : throw new KeyNotFoundException($"That model is gone: the lab keeps only the newest {MaxModels}, and restarting the API forgets all of them. Build it again.");

    private static DataInfo Describe(string id, TextData data) => new(
        id, data.Name, data.Text.Length, data.Train.Length, data.Validation.Length,
        data.Tokenizer.Vocabulary.Select(c => c.ToString()).ToList(),
        data.Text.Length > PreviewLength ? data.Text[..PreviewLength] : data.Text,
        data.Quiz.Count > 0);

    private static Snapshot Snapshot(LanguageModel model, double? trainLoss)
    {
        var validation = model.Evaluate();
        QuizSummary? quiz = null;
        if (model.Data.Quiz.Count > 0)
        {
            var items = TextGenerator.RunQuiz(model).Select(q => new QuizItemResult(q.Prompt, q.Expected, q.Got, q.Correct)).ToList();
            quiz = new QuizSummary(items.Count(i => i.Correct), items.Count, items);
        }

        var sample = TextGenerator.Generate(model, "", SampleLength, temperature: 0.8, topK: 0, SampleSeed);
        return new Snapshot(model.Step, trainLoss, validation, Math.Exp(validation), quiz, sample);
    }

    private async Task<T> Locked<T>(Func<T> work, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken);
        try { return work(); }
        finally { _gate.Release(); }
    }

    public void Dispose()
    {
        foreach (var (_, model) in _models.Values) model.Dispose();
        _models.Clear();
        _gate.Dispose();
    }
}
