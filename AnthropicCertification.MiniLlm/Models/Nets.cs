using TorchSharp;
using TorchSharp.Modules;
using static TorchSharp.torch;
using static TorchSharp.torch.nn;
using F = TorchSharp.torch.nn.functional;

namespace AnthropicCertification.MiniLlm.Models;

/// <summary>
/// Network 1: a learnable version of the counting table. Row = previous token, and the numbers in that row are "scores"
/// (logits) for every possible next token. Softmax turns scores into probabilities. Training nudges the scores.
/// </summary>
internal sealed class BigramNet : Module<Tensor, Tensor>
{
    private readonly Embedding _table;

    public BigramNet(int vocab) : base(nameof(BigramNet))
    {
        _table = Embedding(vocab, vocab);
        init.normal_(_table.weight, 0, 0.02); // start almost flat: every next token about equally likely
        RegisterComponents();
    }

    /// <summary>[batch, time] token ids in, [batch, time, vocab] scores out.</summary>
    public override Tensor forward(Tensor tokens) => _table.forward(tokens);
}

/// <summary>
/// One transformer block = "look back" (self-attention) then "think" (a small feed-forward network). Both are added
/// onto the running representation of each token (residual connection), and normalised first (LayerNorm) to keep numbers stable.
/// </summary>
internal sealed class Block : Module<Tensor, Tensor>
{
    private readonly LayerNorm _norm1, _norm2;
    private readonly Linear _qkv, _project, _expand, _contract;
    private readonly Tensor _causalMask;
    private readonly int _heads;

    /// <summary>When set, the attention of the last token is stored in <see cref="LastTokenAttention"/>.</summary>
    public bool Capture { get; set; }

    public float[]? LastTokenAttention { get; private set; }

    public Block(int embedding, int heads, int blockSize) : base(nameof(Block))
    {
        _heads = heads;
        _norm1 = LayerNorm(embedding);
        _norm2 = LayerNorm(embedding);
        _qkv = Linear(embedding, 3 * embedding);   // each token asks a question (query), advertises itself (key), carries content (value)
        _project = Linear(embedding, embedding);
        _expand = Linear(embedding, 4 * embedding);
        _contract = Linear(4 * embedding, embedding);
        // Lower-triangular mask: token i may look at tokens 0..i, never at the future.
        _causalMask = tril(ones(blockSize, blockSize)).view(1, 1, blockSize, blockSize);
        RegisterComponents();
        register_buffer("causal_mask", _causalMask);
    }

    public override Tensor forward(Tensor x)
    {
        x = x + Attend(_norm1.forward(x));
        return x + _contract.forward(F.gelu(_expand.forward(_norm2.forward(x))));
    }

    private Tensor Attend(Tensor x)
    {
        long batch = x.shape[0], time = x.shape[1], size = x.shape[2], headSize = size / _heads;

        var parts = _qkv.forward(x).chunk(3, dim: 2);
        Tensor SplitHeads(Tensor t) => t.view(batch, time, _heads, headSize).transpose(1, 2); // [batch, heads, time, headSize]
        Tensor q = SplitHeads(parts[0]), k = SplitHeads(parts[1]), v = SplitHeads(parts[2]);

        // How well does each token's question match every other token's key?
        var scores = q.matmul(k.transpose(-2, -1)) / Math.Sqrt(headSize);
        scores = scores.masked_fill(_causalMask.narrow(2, 0, time).narrow(3, 0, time).eq(0), float.NegativeInfinity);
        var attention = F.softmax(scores, -1); // each row now sums to 1: "how much do I listen to each earlier token?"

        if (Capture) LastTokenAttention = attention.select(2, time - 1)[0].mean([0L]).data<float>().ToArray();

        // Mix the values of the tokens we listen to.
        return _project.forward(attention.matmul(v).transpose(1, 2).contiguous().view(batch, time, size));
    }
}

/// <summary>Network 2: a tiny GPT. Token embeddings + position embeddings, a stack of blocks, then scores for the next token.</summary>
internal sealed class GptNet : Module<Tensor, Tensor>
{
    private readonly Embedding _tokens, _positions;
    private readonly LayerNorm _finalNorm;
    private readonly Linear _head;
    private readonly Block[] _blocks;

    public GptNet(int vocab, int blockSize, int embedding, int heads, int layers) : base(nameof(GptNet))
    {
        _tokens = Embedding(vocab, embedding);       // what each token is
        _positions = Embedding(blockSize, embedding); // where each token sits in the text
        _blocks = Enumerable.Range(0, layers).Select(_ => new Block(embedding, heads, blockSize)).ToArray();
        _finalNorm = LayerNorm(embedding);
        _head = Linear(embedding, vocab);
        RegisterComponents();
        for (var i = 0; i < _blocks.Length; i++) register_module($"block{i}", _blocks[i]);

        // Small random start so the untrained model is close to "every token equally likely".
        foreach (var module in modules())
        {
            switch (module)
            {
                case Linear linear:
                    init.normal_(linear.weight, 0, 0.02);
                    init.zeros_(linear.bias!);
                    break;
                case Embedding embeddingLayer:
                    init.normal_(embeddingLayer.weight, 0, 0.02);
                    break;
            }
        }
    }

    public override Tensor forward(Tensor tokens)
    {
        var positions = arange(tokens.shape[1], device: tokens.device);
        var x = _tokens.forward(tokens) + _positions.forward(positions);
        foreach (var block in _blocks) x = block.forward(x);
        return _head.forward(_finalNorm.forward(x));
    }

    /// <summary>Runs the text and returns, per block, the attention of the final token (averaged over heads).</summary>
    public float[][] LastTokenAttention(Tensor tokens)
    {
        foreach (var block in _blocks) block.Capture = true;
        try { forward(tokens); }
        finally { foreach (var block in _blocks) block.Capture = false; }
        return _blocks.Select(b => b.LastTokenAttention ?? []).ToArray();
    }
}
