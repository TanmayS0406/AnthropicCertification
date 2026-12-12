using AnthropicCertification.MiniLlm.Data;

namespace AnthropicCertification.MiniLlm.Models;

public sealed record QuizResult(string Prompt, string Expected, string Got, bool Correct);

/// <summary>
/// Using a model: "generation" is just the next-token game played over and over. Predict, pick one token, append it, repeat.
/// </summary>
public static class TextGenerator
{
    /// <summary>The tokens a prompt turns into: a start-of-text token followed by the prompt's own tokens.</summary>
    public static List<int> PromptTokens(TextData data, string prompt)
    {
        var tokens = new List<int> { data.BeginToken };
        tokens.AddRange(data.Tokenizer.Encode(prompt));
        return tokens;
    }

    /// <summary>
    /// Writes <paramref name="maxNewTokens"/> more characters after <paramref name="prompt"/>.
    /// Temperature 0 always takes the most likely token; higher temperatures take more risks.
    /// <paramref name="topK"/> restricts the choice to that many most likely tokens (0 = no limit).
    /// </summary>
    public static string Generate(LanguageModel model, string prompt, int maxNewTokens, double temperature, int topK, int seed)
    {
        var context = PromptTokens(model.Data, prompt);
        var random = new Random(seed);
        var written = new List<int>(maxNewTokens);

        for (var i = 0; i < maxNewTokens; i++)
        {
            var window = context.Count > model.ContextSize ? context.GetRange(context.Count - model.ContextSize, model.ContextSize) : context;
            var probabilities = model.NextTokenProbabilities(window.ToArray());
            var next = Pick(probabilities, temperature, topK, random);
            context.Add(next);
            written.Add(next);
        }

        return model.Data.Tokenizer.Decode(written);
    }

    /// <summary>The fixed question the quiz asks: complete each fact greedily and check the answer.</summary>
    public static List<QuizResult> RunQuiz(LanguageModel model)
    {
        var results = new List<QuizResult>();
        foreach (var item in model.Data.Quiz)
        {
            var expected = item.Answer + ".";
            var got = Generate(model, item.Prompt, expected.Length, temperature: 0, topK: 0, seed: 0);
            results.Add(new QuizResult(item.Prompt, item.Answer, got.TrimEnd('.'), got == expected));
        }

        return results;
    }

    private static int Pick(float[] probabilities, double temperature, int topK, Random random)
    {
        var order = Enumerable.Range(0, probabilities.Length).OrderByDescending(i => probabilities[i]).ToArray();
        if (temperature <= 0) return order[0];

        var keep = topK > 0 ? Math.Min(topK, order.Length) : order.Length;
        // Temperature reshapes the probabilities: p ^ (1 / temperature), then renormalise.
        var weights = new double[keep];
        double total = 0;
        for (var i = 0; i < keep; i++)
        {
            weights[i] = Math.Pow(Math.Max(probabilities[order[i]], 1e-12), 1.0 / temperature);
            total += weights[i];
        }

        var roll = random.NextDouble() * total;
        for (var i = 0; i < keep; i++)
        {
            roll -= weights[i];
            if (roll <= 0) return order[i];
        }

        return order[keep - 1];
    }
}
