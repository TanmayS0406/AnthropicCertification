using AnthropicCertification.MiniLlm.Data;

namespace AnthropicCertification.MiniLlm.Models;

public enum ModelKind
{
    /// <summary>Learns by counting which character follows which. No neural network at all.</summary>
    Counting,

    /// <summary>The same "which character follows which" table, but learned by nudging numbers downhill (gradient descent).</summary>
    NeuralBigram,

    /// <summary>A tiny GPT: attention lets every character look back over the text so far, so it can learn words and facts.</summary>
    Transformer,
}

/// <param name="FirstStep">The step number before this call started.</param>
/// <param name="StepLosses">The loss measured on each step's batch, before that step's update.</param>
/// <param name="Finished">True when the model has nothing left to learn from (only the counting model reaches this).</param>
public sealed record TrainResult(int FirstStep, double[] StepLosses, bool Finished);

/// <summary>
/// Every model plays one game: given the tokens so far, give a probability for each possible next token.
/// Learning means adjusting the model so the real next token gets a higher probability. The score for that is the
/// <b>loss</b> (cross-entropy): -ln(probability given to the right answer). Guessing at random over V tokens costs ln(V).
/// Not thread-safe: callers must serialise access.
/// </summary>
public abstract class LanguageModel : IDisposable
{
    protected LanguageModel(TextData data) => Data = data;

    public TextData Data { get; }
    public abstract ModelKind Kind { get; }
    public abstract string Architecture { get; }
    public abstract long ParameterCount { get; }

    /// <summary>How many of the most recent tokens the model can look at when it predicts the next one.</summary>
    public abstract int ContextSize { get; }

    /// <summary>How many learning steps have happened so far.</summary>
    public int Step { get; protected set; }

    /// <summary>The loss of a model that guesses at random: ln(vocabulary size).</summary>
    public double RandomGuessLoss => Math.Log(Data.Tokenizer.Size);

    /// <summary>Probability of every token being the next one, given the tokens so far (the last token is the most recent).</summary>
    public abstract float[] NextTokenProbabilities(ReadOnlySpan<int> context);

    /// <summary>Does <paramref name="steps"/> learning steps.</summary>
    public abstract TrainResult Train(int steps, CancellationToken cancellationToken = default);

    /// <summary>Average loss over the validation text, which the model never learns from.</summary>
    public abstract double Evaluate();

    /// <summary>For models that only look at the previous token: row = previous token, column = probability of each next token.</summary>
    public virtual float[][]? BigramTable() => null;

    /// <summary>For the transformer: for each layer, how much attention the last token pays to every token of the context.</summary>
    public virtual float[][]? LastTokenAttention(ReadOnlySpan<int> context) => null;

    public virtual void Dispose() { }
}
