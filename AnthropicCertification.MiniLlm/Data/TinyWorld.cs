namespace AnthropicCertification.MiniLlm.Data;

/// <summary>
/// A built-in training text about a tiny world of ten animals. It is generated (not downloaded), so the lab works offline and
/// every run sees the same text. Two kinds of lines are mixed on purpose:
/// <list type="bullet">
/// <item><b>Facts</b> that are always the same ("the cat lives in the house."). A model that has understood the text can be quizzed on them.</item>
/// <item><b>Stories</b> with random parts ("the sleepy fox went to the park and sang."). Nobody can predict the random parts, so even a
/// perfect model keeps some uncertainty. That is why the loss never reaches zero.</item>
/// </list>
/// </summary>
public static class TinyWorld
{
    private static readonly string[] Animals = ["cat", "dog", "fox", "owl", "fish", "frog", "bee", "cow", "duck", "bear"];
    private static readonly string[] Homes = ["house", "yard", "den", "tree", "lake", "pond", "hive", "barn", "river", "cave"];
    private static readonly string[] Foods = ["milk", "bones", "eggs", "mice", "worms", "flies", "pollen", "grass", "bread", "berries"];
    private static readonly string[] Sounds = ["meow", "woof", "yip", "hoot", "blub", "ribbit", "buzz", "moo", "quack", "growl"];

    private static readonly string[] Adjectives = ["small", "big", "old", "young", "happy", "sleepy", "brave", "quiet"];
    private static readonly string[] Places = ["park", "market", "hill", "road", "field", "town", "school", "beach"];
    private static readonly string[] Verbs = ["slept", "played", "sang", "jumped", "ran", "waited", "smiled", "rested"];
    private static readonly string[] Names = ["tom", "anna", "ben", "lily", "sam", "mia", "max", "zoe"];

    public const string Id = "tiny-world";

    public static TextData Create(int lines = 3000, int seed = 1)
    {
        var random = new Random(seed);
        var text = string.Join('\n', Enumerable.Range(0, lines).Select(_ => Sentence(random))) + "\n";
        return TextData.Create("Tiny world", text, BuildQuiz());
    }

    private static string Sentence(Random r)
    {
        var a = r.Next(Animals.Length);
        return r.Next(10) switch
        {
            0 or 1 => $"the {Animals[a]} lives in the {Homes[a]}.",
            2 or 3 => $"the {Animals[a]} eats {Foods[a]}.",
            4 or 5 => $"the {Animals[a]} says {Sounds[a]}.",
            6 or 7 => $"the {Pick(r, Adjectives)} {Animals[a]} went to the {Pick(r, Places)} and {Pick(r, Verbs)}.",
            8 => $"{Pick(r, Names)} saw the {Animals[a]} near the {Pick(r, Places)}.",
            _ => $"the {Animals[a]} and the {Animals[r.Next(Animals.Length)]} {Pick(r, Verbs)} together.",
        };
    }

    private static string Pick(Random r, string[] items) => items[r.Next(items.Length)];

    /// <summary>Twelve questions about facts that are in the text: where animals live, what they eat, what sound they make.</summary>
    private static List<QuizItem> BuildQuiz()
    {
        var quiz = new List<QuizItem>();
        for (var i = 0; i < 12; i++)
        {
            var a = i % Animals.Length;
            quiz.Add((i % 3) switch
            {
                0 => new QuizItem($"the {Animals[a]} lives in the ", Homes[a]),
                1 => new QuizItem($"the {Animals[a]} eats ", Foods[a]),
                _ => new QuizItem($"the {Animals[a]} says ", Sounds[a]),
            });
        }

        return quiz;
    }
}
