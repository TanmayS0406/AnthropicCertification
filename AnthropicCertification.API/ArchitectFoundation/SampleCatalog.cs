using System.Diagnostics;
using System.Text;
using AnthropicCertification.API.Claude;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AnthropicCertification.API.ArchitectFoundation;

public sealed record MovieReview(string Title, int Rating, string[] Pros, string[] Cons);
public sealed record TestCase(string Question, string ExpectedKeyword);
public sealed record TestSet(List<TestCase> Cases);
public sealed record Grade(int Score, string Reason);

/// <summary>
/// Runnable samples that follow the course outlines (Claude with the API, AI Fluency), built with Microsoft Agent Framework
/// agents running on the Claude CLI chat client. Topics that cannot run on a Claude subscription are listed with the reason.
/// </summary>
public static partial class SampleCatalog
{
    public const string Overview = "Anthropic overview";
    public const string Api = "Accessing Claude with the API";
    public const string Evals = "Prompt evaluation";
    public const string Prompting = "Prompt engineering techniques";
    public const string ToolUse = "Tool use with Claude";
    public const string RagSection = "RAG and agentic search";
    public const string Features = "Features of Claude";
    public const string McpSection = "Model Context Protocol";
    public const string Apps = "Anthropic apps: Claude Code and computer use";
    public const string AgentsSection = "Agents and workflows";
    public const string Fluency = "AI Fluency: the 4D framework";

    public static IReadOnlyList<Sample> All { get; } = Build();

    private static List<Sample> Build()
    {
        var l = new List<Sample>();
        ApiSamples(l); EvalSamples(l); PromptingSamples(l);
        ToolSamples(l); RagSamples(l); FeatureSamples(l);
        McpSamples(l); AppSamples(l); AgentSamples(l); FluencySamples(l);
        return l;
    }

    private static void Add(List<Sample> l, string section, string id, string title, string description, string input,
        Func<SampleContext, string, CancellationToken, Task<string>> run) => l.Add(new(section, id, title, description, input, run));

    private static void Missing(List<Sample> l, string section, string id, string title, string reason) =>
        l.Add(new(section, id, title, "", "", null, reason));

    // ───────────────────────── Anthropic overview + Accessing Claude with the API ─────────────────────────

    private static void ApiSamples(List<Sample> l)
    {
        Add(l, Overview, "request-flow", "Follow one request end to end (live trace)",
            "Claude needs two tools to answer, the second depending on the first, so you see several round trips. The panel under the answer lists every layer it passed through, in order: sample code, agent, tool loop, chat client, the claude process and its raw JSON.",
            "What is the weather in Paris, and what is that temperature in Fahrenheit?",
            (c, i, _) => c.Ask(i, "Use tools for facts and arithmetic. Answer in one sentence.", WeatherTool(c), CalculatorTool(c)));

        Add(l, Overview, "models-overview", "Overview of Claude models",
            "Lists the models selectable in the nav bar (the CLI cannot list a plan's models) and asks Claude to advise on choosing one.",
            "Which model alias suits a latency-sensitive support chatbot, and which a deep code-review job?",
            async (c, i, _) => $"Selectable: {string.Join(", ", ClaudeModelCatalog.All.Select(m => m.Label))}\nSelected now: {(c.Settings.Model is { Length: > 0 } m ? m : "Default")}\n\n"
                               + await c.Ask(i, "You are an Anthropic model advisor. Aliases: opus (most capable), sonnet (balanced), haiku (fastest, cheapest). Be concise."));

        Add(l, Api, "making-a-request", "Making a request",
            "One prompt through a Microsoft Agent Framework ChatClientAgent running on the Claude CLI chat client.",
            "In two sentences, what is Microsoft Agent Framework?", (c, i, _) => c.Ask(i));

        Add(l, Api, "multi-turn", "Multi-turn conversations",
            "An AgentSession keeps the history; the agent resends it with every turn (Claude is stateless).",
            "Hi, I'm Sam and I love sailing.",
            async (c, i, _) =>
            {
                var agent = c.Agent("You are a friendly assistant. Keep replies short.");
                var session = await agent.CreateSessionAsync();
                var text = new StringBuilder();
                foreach (var q in new[] { i, "What did I just tell you about myself?", "Suggest one weekend activity for me." })
                    text.AppendLine($"You: {q}\nClaude: {(await agent.RunAsync(q, session)).Text}\n");
                return text.ToString();
            });

        Add(l, Api, "system-prompts", "System prompts",
            "Agent instructions become the system prompt: here a Socratic tutor that must not give the answer.",
            "Solve 12x + 7 = 55", (c, i, _) => c.Ask(i, "You are a patient math tutor. Never state the final answer; guide the student with questions."));

        Missing(l, Api, "temperature", "Temperature", "The Claude Code CLI has no temperature setting; this needs the Messages API with an API key.");

        Add(l, Api, "streaming", "Response streaming",
            "GetStreamingResponseAsync over stream-json; every chunk is timestamped in the steps.",
            "Explain what an agent loop is in about 60 words.",
            async (c, i, ct) =>
            {
                var sw = Stopwatch.StartNew();
                var text = new StringBuilder();
                var n = 0;
                await foreach (var u in c.Chat.GetStreamingResponseAsync(i, new ChatOptions { Instructions = "Be concise." }, ct))
                {
                    if (u.Text.Length == 0) continue;
                    text.Append(u.Text);
                    if (++n <= 30) c.Log($"chunk {n} @ {sw.ElapsedMilliseconds} ms: {SampleContext.Trunc(u.Text, 50)}");
                }

                c.Log($"{n} chunks in {sw.ElapsedMilliseconds} ms");
                return text.ToString();
            });

        Add(l, Api, "structured-data", "Structured data",
            "agent.RunAsync<T>() asks for JSON matching T's schema (--json-schema) and deserialises it.",
            "Review the movie Inception", async (c, i, _) => SampleContext.Json(await c.AskAs<MovieReview>(i, "You are a film critic. Rating is 1-10.")));
    }

    // ───────────────────────── Prompt evaluation ─────────────────────────

    private static void EvalSamples(List<Sample> l)
    {
        Add(l, Evals, "generate-dataset", "Generating test datasets",
            "Claude writes an eval dataset (question + keyword the answer must contain) as structured data.",
            "A trivia assistant that answers general-knowledge questions briefly",
            async (c, i, _) => SampleContext.Json(await c.AskAs<TestSet>($"Create 4 test cases for evaluating this assistant: {i}. Each has a question and one keyword the correct answer must contain.")));

        Add(l, Evals, "run-eval", "Running the eval: code-based and model-based grading",
            "The input is the prompt under test. Each case is answered, graded by code (keyword match) and by an LLM judge (score 1-10).",
            "Answer in one short sentence.",
            async (c, i, _) =>
            {
                (string Q, string Expected)[] dataset = [("What is the capital of Australia?", "Canberra"), ("What is 15 * 4?", "60"), ("Which planet is known as the Red Planet?", "Mars"), ("Who wrote Hamlet?", "Shakespeare")];
                var rows = await Task.WhenAll(dataset.Select(async t =>
                {
                    var answer = await c.Ask(t.Q, i);
                    var grade = await c.AskAs<Grade>($"Question: {t.Q}\nExpected keyword: {t.Expected}\nAnswer: {answer}\nScore the answer 1-10 for correctness and concision.", "You are a strict grader.");
                    return (t, answer, pass: answer.Contains(t.Expected, StringComparison.OrdinalIgnoreCase), grade);
                }));

                var text = new StringBuilder();
                foreach (var r in rows) text.AppendLine($"{(r.pass ? "PASS" : "FAIL")}  judge {r.grade.Score}/10  {r.t.Q}\n      → {SampleContext.Trunc(r.answer, 100)}\n      judge: {r.grade.Reason}");
                return text.AppendLine($"\nCode-based pass rate: {rows.Count(r => r.pass)}/{rows.Length}   Model-based average: {rows.Average(r => r.grade.Score):0.0}/10").ToString();
            });
    }

    // ───────────────────────── Prompt engineering techniques ─────────────────────────

    private static async Task<string> Compare(SampleContext c, string basic, string better, string? system = null)
    {
        var r = await Task.WhenAll(c.Ask(basic, system), c.Ask(better, system));
        return $"── Basic prompt ──\n{basic}\n\n{r[0]}\n\n── Improved prompt ──\n{better}\n\n{r[1]}";
    }

    private static void PromptingSamples(List<Sample> l)
    {
        Add(l, Prompting, "clear-direct", "Being clear and direct", "Vague request vs. a direct instruction with a format.",
            "ocean tides", (c, i, _) => Compare(c, $"Tell me about {i}", $"Write exactly three bullet points explaining why {i} matter. Start each with a verb. Max 15 words each."));

        Add(l, Prompting, "specific", "Being specific", "Adds audience, length, structure and tone guidelines.",
            "zero-trust security", (c, i, _) => Compare(c, $"Write about {i}", $"Write a 60-word summary of {i} for busy executives: 1) what it is, 2) the main risk, 3) one recommended action. Formal tone, no jargon."));

        Add(l, Prompting, "xml-tags", "Structure with XML tags", "Documents and the question are separated with XML tags, and the answer must cite the document id.",
            "What is the refund window for annual plans?",
            (c, i, _) => Compare(c,
                $"Pricing: monthly 10 USD, annual 100 USD. Refunds: monthly plans 7 days, annual plans 30 days. Support hours: 9-5 weekdays. Question: {i}",
                "<document id=\"1\">Pricing: monthly 10 USD, annual 100 USD.</document>\n<document id=\"2\">Refunds: monthly plans 7 days, annual plans 30 days.</document>\n<document id=\"3\">Support hours: 9-5 weekdays.</document>\n" +
                $"<question>{i}</question>\nAnswer using only the documents and cite the document id."));

        Add(l, Prompting, "examples", "Providing examples (few-shot)", "Zero-shot vs. three labelled examples that fix the output format.",
            "The checkout page keeps crashing and support never replied.",
            (c, i, _) => Compare(c, $"Classify the sentiment: {i}",
                $"Classify the sentiment. Reply as `label (confidence%)`.\n\nText: Love the new dashboard!\nAnswer: positive (95%)\nText: It works, I guess.\nAnswer: neutral (60%)\nText: The app deleted my data.\nAnswer: negative (98%)\n\nText: {i}\nAnswer:"));
    }
}
