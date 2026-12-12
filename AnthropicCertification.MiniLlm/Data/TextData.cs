namespace AnthropicCertification.MiniLlm.Data;

/// <summary>A question for the fact quiz: after <see cref="Prompt"/> the model should write <see cref="Answer"/> and then a full stop.</summary>
public sealed record QuizItem(string Prompt, string Answer);

/// <summary>
/// STEP 1 - the training text. It is turned into token ids and split in two: 90% to learn from (<see cref="Train"/>) and
/// 10% that the model never learns from (<see cref="Validation"/>), which is the honest test: can it handle text it has not memorised?
/// </summary>
public sealed class TextData
{
    public const int MinCharacters = 2_000;
    public const int MaxCharacters = 200_000;
    public const int MaxVocabulary = 96;

    private TextData(string name, string text, CharTokenizer tokenizer, int[] train, int[] validation, IReadOnlyList<QuizItem> quiz)
    {
        Name = name;
        Text = text;
        Tokenizer = tokenizer;
        Train = train;
        Validation = validation;
        Quiz = quiz;
        // Every prompt starts with a "start of text" token: the newline if the text has lines, otherwise a space.
        BeginToken = tokenizer.TryEncode("\n", out var nl, out _) ? nl[0] : tokenizer.TryEncode(" ", out var sp, out _) ? sp[0] : 0;
    }

    public string Name { get; }
    public string Text { get; }
    public CharTokenizer Tokenizer { get; }
    public int[] Train { get; }
    public int[] Validation { get; }
    public IReadOnlyList<QuizItem> Quiz { get; }
    public int BeginToken { get; }

    /// <summary>Cleans the raw text and builds the tokenizer and the train/validation split.</summary>
    public static TextData Create(string name, string rawText, IReadOnlyList<QuizItem>? quiz = null)
    {
        var text = Clean(rawText);
        if (text.Length < MinCharacters)
            throw new ArgumentException($"The text is too short ({text.Length:N0} characters). Use at least {MinCharacters:N0} so there is something to learn from and to test on.");
        if (text.Length > MaxCharacters)
            throw new ArgumentException($"The text is too long ({text.Length:N0} characters). This lab trains on a laptop CPU, so the limit is {MaxCharacters:N0}.");

        var tokenizer = CharTokenizer.FromText(text);
        if (tokenizer.Size > MaxVocabulary)
            throw new ArgumentException($"The text uses {tokenizer.Size} different characters; the limit is {MaxVocabulary}. Use mostly plain text.");

        var ids = tokenizer.Encode(text);
        var split = ids.Length - ids.Length / 10;
        return new TextData(name, text, tokenizer, ids[..split], ids[split..], quiz ?? []);
    }

    /// <summary>Normalises line endings and drops characters a character-level model should not have to learn.</summary>
    public static string Clean(string raw)
    {
        var text = raw.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ');
        if (text.Any(char.IsSurrogate))
            throw new ArgumentException("Emoji and other characters outside the basic plane are not supported. Remove them and try again.");
        return string.Concat(text.Where(c => c == '\n' || !char.IsControl(c)));
    }
}
