using AnthropicCertification.MiniLlm.Data;

namespace AnthropicCertification.MiniLlm.Models;

/// <summary>
/// The simplest "language model" there is: a table of how often each character follows each other character.
/// Learning is only counting. Each step reads another chunk of the training text; before counting it, the model is asked
/// to predict that chunk, which is the loss we report (it has not seen the chunk yet, so it is an honest score).
/// Add-one smoothing means a pair that was never seen still gets a small probability instead of zero.
/// </summary>
public sealed class CountModel : LanguageModel
{
    private const int ChunkSize = 2048;

    private readonly int _vocab;
    private readonly double[,] _counts;
    private readonly double[] _rowTotals;
    private int _position;

    public CountModel(TextData data) : base(data)
    {
        _vocab = data.Tokenizer.Size;
        _counts = new double[_vocab, _vocab];
        _rowTotals = new double[_vocab];
    }

    public override ModelKind Kind => ModelKind.Counting;
    public override string Architecture => "A table with one row per character and one column per next character. It sees only the single previous character.";
    public override long ParameterCount => (long)_vocab * _vocab;
    public override int ContextSize => 1;

    private double Probability(int previous, int next) => (_counts[previous, next] + 1) / (_rowTotals[previous] + _vocab);

    public override float[] NextTokenProbabilities(ReadOnlySpan<int> context)
    {
        var previous = context[^1];
        var row = new float[_vocab];
        for (var next = 0; next < _vocab; next++) row[next] = (float)Probability(previous, next);
        return row;
    }

    public override TrainResult Train(int steps, CancellationToken cancellationToken = default)
    {
        var first = Step;
        var losses = new List<double>();
        var train = Data.Train;

        for (var s = 0; s < steps && _position < train.Length - 1; s++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = Math.Min(_position + ChunkSize, train.Length - 1);

            double loss = 0;
            for (var i = _position; i < end; i++) loss -= Math.Log(Probability(train[i], train[i + 1]));
            losses.Add(loss / (end - _position));

            // "Learning": count what followed what.
            for (var i = _position; i < end; i++)
            {
                _counts[train[i], train[i + 1]]++;
                _rowTotals[train[i]]++;
            }

            _position = end;
            Step++;
        }

        return new TrainResult(first, losses.ToArray(), _position >= train.Length - 1);
    }

    public override double Evaluate()
    {
        var validation = Data.Validation;
        double loss = 0;
        for (var i = 0; i < validation.Length - 1; i++) loss -= Math.Log(Probability(validation[i], validation[i + 1]));
        return loss / (validation.Length - 1);
    }

    public override float[][] BigramTable()
    {
        var table = new float[_vocab][];
        for (var previous = 0; previous < _vocab; previous++)
        {
            table[previous] = new float[_vocab];
            for (var next = 0; next < _vocab; next++) table[previous][next] = (float)Probability(previous, next);
        }

        return table;
    }
}
