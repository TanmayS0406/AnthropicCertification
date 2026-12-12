using AnthropicCertification.MiniLlm.Data;

namespace AnthropicCertification.MiniLlm.Models;

public static class ModelFactory
{
    /// <summary>Builds an untrained model. TorchSharp's random generator is global, so callers must not build models concurrently.</summary>
    public static LanguageModel Create(ModelKind kind, TextData data, int seed = 1234) => kind switch
    {
        ModelKind.Counting => new CountModel(data),
        ModelKind.NeuralBigram => TorchModel.CreateBigram(data, seed),
        ModelKind.Transformer => TorchModel.CreateTransformer(data, seed),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };
}
