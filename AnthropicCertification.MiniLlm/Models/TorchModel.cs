using AnthropicCertification.MiniLlm.Data;
using TorchSharp;
using static TorchSharp.torch;
using F = TorchSharp.torch.nn.functional;

namespace AnthropicCertification.MiniLlm.Models;

/// <summary>
/// A neural language model (bigram or transformer) and the loop that teaches it. One learning step:
/// <list type="number">
/// <item>Take a random batch of text windows and the "next token" answer for every position.</item>
/// <item>Forward pass: the network guesses; the loss says how wrong the guesses were.</item>
/// <item>Backward pass: autograd works out, for every number inside the network, which way to nudge it to reduce the loss.</item>
/// <item>The optimiser (Adam) takes a small step in that direction.</item>
/// </list>
/// </summary>
public sealed class TorchModel : LanguageModel
{
    private const int BatchSize = 32;
    private const int EvalBatchSize = 64;

    private readonly nn.Module<Tensor, Tensor> _net;
    private readonly optim.Optimizer _optimizer;
    private readonly Random _random;
    private readonly int _vocab;
    private readonly int _blockSize;
    private readonly ModelKind _kind;
    private readonly string _architecture;

    private TorchModel(TextData data, ModelKind kind, nn.Module<Tensor, Tensor> net, double learningRate, int blockSize, int contextSize, string architecture, int seed)
        : base(data)
    {
        _kind = kind;
        _net = net;
        _vocab = data.Tokenizer.Size;
        _blockSize = blockSize;
        ContextSize = contextSize;
        _architecture = architecture;
        _random = new Random(seed);
        ParameterCount = net.parameters().Sum(p => p.numel());
        _optimizer = optim.Adam(net.parameters(), lr: learningRate);
    }

    public override ModelKind Kind => _kind;
    public override string Architecture => _architecture;
    public override long ParameterCount { get; }
    public override int ContextSize { get; }

    /// <summary>Scores every next token from only the previous token, as a learnable table.</summary>
    public static TorchModel CreateBigram(TextData data, int seed)
    {
        manual_seed(seed);
        var net = new BigramNet(data.Tokenizer.Size);
        return new TorchModel(data, ModelKind.NeuralBigram, net, learningRate: 0.05, blockSize: 64, contextSize: 1,
            "The same table as the counting model, but stored as numbers that gradient descent nudges. It sees only the single previous character.", seed);
    }

    /// <summary>A tiny GPT that can look back over the last <c>blockSize</c> characters.</summary>
    public static TorchModel CreateTransformer(TextData data, int seed, int embedding = 64, int heads = 4, int layers = 2, int blockSize = 48)
    {
        manual_seed(seed);
        var net = new GptNet(data.Tokenizer.Size, blockSize, embedding, heads, layers);
        return new TorchModel(data, ModelKind.Transformer, net, learningRate: 3e-3, blockSize, contextSize: blockSize,
            $"A tiny GPT: {layers} transformer blocks, {heads} attention heads, {embedding} numbers per character. It looks back over the last {blockSize} characters.", seed);
    }

    public override TrainResult Train(int steps, CancellationToken cancellationToken = default)
    {
        var first = Step;
        var losses = new double[steps];

        for (var s = 0; s < steps; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var scope = NewDisposeScope(); // frees every temporary tensor of this step

            var (x, y) = NextBatch();
            var logits = _net.forward(x);                                    // 1. guess
            var loss = F.cross_entropy(logits.reshape(-1, _vocab), y.reshape(-1)); //    and score the guesses
            _optimizer.zero_grad();
            loss.backward();                                                 // 2. which way should every number move?
            nn.utils.clip_grad_norm_(_net.parameters(), 1.0);                //    (guard against one huge, unlucky step)
            _optimizer.step();                                               // 3. move them a little
            losses[s] = loss.item<float>();
            Step++;
        }

        return new TrainResult(first, losses, Finished: false);
    }

    public override double Evaluate()
    {
        using var noGrad = no_grad();
        var ids = Data.Validation;
        var window = Math.Min(_blockSize, ids.Length - 1);
        var starts = Enumerable.Range(0, (ids.Length - 1) / window).Select(i => i * window).ToArray();

        double total = 0;
        foreach (var chunk in starts.Chunk(EvalBatchSize))
        {
            using var scope = NewDisposeScope();
            var (x, y) = MakeBatch(ids, chunk, window);
            var loss = F.cross_entropy(_net.forward(x).reshape(-1, _vocab), y.reshape(-1));
            total += loss.item<float>() * chunk.Length * window;
        }

        return total / (starts.Length * window);
    }

    public override float[] NextTokenProbabilities(ReadOnlySpan<int> context)
    {
        using var noGrad = no_grad();
        using var scope = NewDisposeScope();
        var logits = _net.forward(ContextTensor(context));
        return F.softmax(logits[0, -1], 0).data<float>().ToArray();
    }

    public override float[][]? BigramTable()
    {
        if (_net is not BigramNet) return null;
        using var noGrad = no_grad();
        using var scope = NewDisposeScope();
        // Ask the table about every possible previous token at once.
        var probabilities = F.softmax(_net.forward(arange(_vocab, dtype: ScalarType.Int64).view(_vocab, 1)), -1).view(_vocab, _vocab);
        var flat = probabilities.data<float>().ToArray();
        return Enumerable.Range(0, _vocab).Select(row => flat[(row * _vocab)..((row + 1) * _vocab)]).ToArray();
    }

    public override float[][]? LastTokenAttention(ReadOnlySpan<int> context)
    {
        if (_net is not GptNet gpt) return null;
        using var noGrad = no_grad();
        using var scope = NewDisposeScope();
        return gpt.LastTokenAttention(ContextTensor(context));
    }

    private Tensor ContextTensor(ReadOnlySpan<int> context)
    {
        if (context.Length > ContextSize) context = context[^ContextSize..];
        var ids = new long[context.Length];
        for (var i = 0; i < ids.Length; i++) ids[i] = context[i];
        return tensor(ids, dtype: ScalarType.Int64).view(1, ids.Length);
    }

    private (Tensor x, Tensor y) NextBatch()
    {
        var train = Data.Train;
        var starts = new int[BatchSize];
        for (var b = 0; b < BatchSize; b++) starts[b] = _random.Next(0, train.Length - _blockSize - 1);
        return MakeBatch(train, starts, _blockSize);
    }

    /// <summary>x = windows of text, y = the same windows shifted by one: at every position the right answer is the next token.</summary>
    private static (Tensor x, Tensor y) MakeBatch(int[] ids, int[] starts, int window)
    {
        var x = new long[starts.Length * window];
        var y = new long[starts.Length * window];
        for (var b = 0; b < starts.Length; b++)
        {
            for (var t = 0; t < window; t++)
            {
                x[b * window + t] = ids[starts[b] + t];
                y[b * window + t] = ids[starts[b] + t + 1];
            }
        }

        return (tensor(x, dtype: ScalarType.Int64).view(starts.Length, window), tensor(y, dtype: ScalarType.Int64).view(starts.Length, window));
    }

    public override void Dispose()
    {
        _net.Dispose();
        base.Dispose();
    }
}
