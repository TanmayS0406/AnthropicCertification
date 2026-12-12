namespace AnthropicCertification.MiniLlm.Data;

/// <summary>
/// STEP 2 - a model can only do maths on numbers, so text is first cut into "tokens" and every token gets an id.
/// This tokenizer is the simplest possible one: every distinct character is a token ("a" = 3, "b" = 4, ...).
/// Real LLMs use bigger tokens (word pieces, e.g. "learn" + "ing") so a sentence is fewer tokens, but the idea is identical.
/// </summary>
public sealed class CharTokenizer
{
    private readonly Dictionary<char, int> _ids;

    private CharTokenizer(char[] vocabulary)
    {
        Vocabulary = vocabulary;
        _ids = new Dictionary<char, int>(vocabulary.Length);
        for (var i = 0; i < vocabulary.Length; i++) _ids[vocabulary[i]] = i;
    }

    /// <summary>The token list; the position of a character in it is its id.</summary>
    public IReadOnlyList<char> Vocabulary { get; }

    public int Size => Vocabulary.Count;

    /// <summary>Builds the vocabulary from every distinct character of the training text.</summary>
    public static CharTokenizer FromText(string text) => new(text.Distinct().Order().ToArray());

    public bool TryEncode(string text, out int[] ids, out string unknown)
    {
        var result = new int[text.Length];
        var missing = new SortedSet<char>();
        for (var i = 0; i < text.Length; i++)
        {
            if (_ids.TryGetValue(text[i], out var id)) result[i] = id;
            else missing.Add(text[i]);
        }

        ids = result;
        unknown = string.Concat(missing);
        return missing.Count == 0;
    }

    public int[] Encode(string text) =>
        TryEncode(text, out var ids, out var unknown)
            ? ids
            : throw new ArgumentException($"The model has never seen these characters: {Describe(unknown)}. It only knows the characters of its training text.");

    public string Decode(IEnumerable<int> ids) => string.Concat(ids.Select(id => Vocabulary[id]));

    private static string Describe(string chars) => string.Join(" ", chars.Select(c => c == '\n' ? "newline" : $"'{c}'"));
}
