using System.Data;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;

namespace AnthropicCertification.API.ArchitectFoundation;

public static partial class SampleCatalog
{
    // ───────────────────────── Tool use with Claude ─────────────────────────

    private static AIFunction WeatherTool(SampleContext c) => AIFunctionFactory.Create((string city) =>
    {
        var seed = city.ToLowerInvariant().Sum(ch => ch);
        var result = $"{8 + seed % 20} °C, {new[] { "sunny", "cloudy", "raining", "windy" }[seed % 4]}";
        c.Log($"tool get_weather(city: {city}) → {result}");
        return result;
    }, "get_weather", "Gets the current weather for a city.");

    private static AIFunction TimeTool(SampleContext c) => AIFunctionFactory.Create((string timeZone) =>
    {
        string result;
        try { result = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, TimeZoneInfo.FindSystemTimeZoneById(timeZone)).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture); }
        catch (TimeZoneNotFoundException) { result = "unknown time zone"; }
        c.Log($"tool get_time(timeZone: {timeZone}) → {result}");
        return result;
    }, "get_time", "Gets the current time in an IANA time zone such as Asia/Tokyo.");

    private static AIFunction CalculatorTool(SampleContext c) => AIFunctionFactory.Create((string expression) =>
    {
        string result;
        try { result = Regex.IsMatch(expression, @"^[0-9+\-*/(). ]+$") ? Convert.ToString(new DataTable().Compute(expression, null), CultureInfo.InvariantCulture)! : "unsupported expression"; }
        catch (Exception ex) when (ex is EvaluateException or SyntaxErrorException or DivideByZeroException) { result = "invalid expression"; }
        c.Log($"tool calculate(expression: {expression}) → {result}");
        return result;
    }, "calculate", "Evaluates an arithmetic expression using + - * / and parentheses.");

    private static void ToolSamples(List<Sample> l)
    {
        Add(l, ToolUse, "tool-functions", "Tool functions and schemas",
            "A .NET delegate becomes a tool (name, description, JSON schema from its parameters). Claude's tool calls are executed and the results fed back.",
            "What's the weather like in Paris and in Tokyo? Which is warmer?", (c, i, _) => c.Ask(i, "Use tools for facts.", WeatherTool(c)));

        Add(l, ToolUse, "multiple-tools", "Using multiple tools", "Claude picks among weather, time and calculator tools in one request.",
            "What time is it in Asia/Tokyo, what is 17.5% of 2480, and is it raining in Tokyo?",
            (c, i, _) => c.Ask(i, "Use tools for facts and arithmetic.", WeatherTool(c), TimeTool(c), CalculatorTool(c)));

        Add(l, ToolUse, "multi-turn-tools", "Multi-turn conversations with tools", "The second turn relies on the first turn's tool results via the session history.",
            "What's the weather in Berlin?",
            async (c, i, _) =>
            {
                var agent = c.Agent("Use tools for facts. Keep answers short.", "agent", WeatherTool(c), CalculatorTool(c));
                var session = await agent.CreateSessionAsync();
                var text = new StringBuilder();
                foreach (var q in new[] { i, "Convert that temperature to Fahrenheit.", "Is that warmer than Madrid?" })
                    text.AppendLine($"You: {q}\nClaude: {(await agent.RunAsync(q, session)).Text}\n");
                return text.ToString();
            });

        Missing(l, ToolUse, "fine-grained-tool-calling", "Fine grained tool calling", "A Messages API beta (tool arguments streamed without buffering); the CLI does not expose it.");

        Add(l, ToolUse, "text-edit-tool", "The text edit tool", "view / str_replace / create tools over an in-memory file, the same shape as Anthropic's text editor tool.",
            "Fix the bug in app.py so add() really adds.",
            async (c, i, _) =>
            {
                var files = new Dictionary<string, string> { ["app.py"] = "def add(a, b):\n    return a - b\n\nprint(add(2, 3))\n" };
                AITool[] tools =
                [
                    AIFunctionFactory.Create((string path) => { c.Log($"tool view_file({path})"); return files.GetValueOrDefault(path, "file not found"); }, "view_file", "Shows a file."),
                    AIFunctionFactory.Create((string path, string oldText, string newText) =>
                    {
                        c.Log($"tool str_replace({path}) '{SampleContext.Trunc(oldText, 30)}' → '{SampleContext.Trunc(newText, 30)}'");
                        if (!files.TryGetValue(path, out var text) || !text.Contains(oldText)) return "no match";
                        files[path] = text.Replace(oldText, newText);
                        return "ok";
                    }, "str_replace", "Replaces exact text in a file."),
                    AIFunctionFactory.Create((string path, string content) => { c.Log($"tool create_file({path})"); files[path] = content; return "ok"; }, "create_file", "Creates or overwrites a file."),
                ];
                var reply = await c.Ask(i, "You edit files by requesting the functions. View a file before editing it.", tools);
                return $"{reply}\n\n── app.py now ──\n{files["app.py"]}";
            });

        Add(l, ToolUse, "web-search", "The web search tool", "Enables Claude Code's built-in WebSearch tool for this call (--tools WebSearch).",
            "What are the headline features of the latest .NET release?",
            async (c, i, ct) => (await c.Chat.GetResponseAsync(i, new ChatOptions { Instructions = "Search the web, answer in 4 bullets and name your sources.", AdditionalProperties = new() { ["claude.tools"] = "WebSearch" } }, ct)).Text);
    }

    // ───────────────────────── RAG and agentic search ─────────────────────────

    private static string Show(IEnumerable<Hit> hits) => string.Join("\n", hits.Select(h => $"  {h.Score:0.000}  [{h.Chunk.Source}] {SampleContext.Trunc(h.Chunk.Text.Split('\n').Skip(1).FirstOrDefault(), 80)}"));

    private static string Context(IEnumerable<Hit> hits) => string.Join("\n\n", hits.Select(h => $"<chunk source=\"{h.Chunk.Source}\">{h.Chunk.Text}</chunk>"));

    private const string RagSystem = "Answer using only the provided chunks and name the source section. If the answer is not there, say you don't know.";

    private static void RagSamples(List<Sample> l)
    {
        Add(l, RagSection, "chunking", "Text chunking strategies", "Splits the handbook by size (with overlap), by sentences and by section headings. No model call.",
            "(uses the built-in employee handbook)",
            (_, _, _) => Task.FromResult(string.Join("\n\n", new (string, List<string>)[] { ("By size (300 chars, 60 overlap)", RagStore.BySize(RagStore.Corpus)), ("By sentences (3 per chunk)", RagStore.BySentences(RagStore.Corpus)), ("By section", RagStore.BySections(RagStore.Corpus)) }
                .Select(s => $"{s.Item1}: {s.Item2.Count} chunks\n  first: {SampleContext.Trunc(s.Item2[0], 110)}"))));

        Add(l, RagSection, "embeddings", "Text embeddings", "Embeds the input and compares it to reference phrases by cosine similarity. The stand-in embedding only matches shared words (a real embedding model also matches synonyms); Claude has no embeddings API.",
            "What is the annual leave allowance and policy?",
            (_, i, _) =>
            {
                var q = RagStore.Embed(i);
                var phrases = new[] { "home office equipment budget", "annual leave policy", "password and VPN rules", "flight and hotel booking" };
                return Task.FromResult($"{q.Length}-dimensional vectors\n" + string.Join("\n", phrases.Select(p => (p, s: RagStore.Cosine(q, RagStore.Embed(p)))).OrderByDescending(x => x.s).Select(x => $"  {x.s:0.000}  {x.p}")));
            });

        Add(l, RagSection, "rag-flow", "The full RAG flow", "Chunks live in SQLite via EF Core. Retrieve top 3 by cosine similarity, then ask Claude to answer from them.",
            "How much can I expense for a standing desk?",
            async (c, i, _) =>
            {
                var hits = await c.Rag.VectorSearchAsync(i, 3);
                return $"Retrieved:\n{Show(hits)}\n\nAnswer:\n{await c.Ask($"<chunks>\n{Context(hits)}\n</chunks>\nQuestion: {i}", RagSystem)}";
            });

        Add(l, RagSection, "bm25", "BM25 lexical search", "Classic keyword ranking (k1 1.5, b 0.75) over the same chunks. No model call.",
            "VPN password rotation days",
            async (c, i, _) => $"BM25 top 3:\n{Show(await c.Rag.Bm25SearchAsync(i, 3))}");

        Add(l, RagSection, "multi-index", "A multi-index RAG pipeline", "Vector and BM25 rankings are merged with reciprocal rank fusion before answering.",
            "What is the hotel limit per night for international trips?",
            async (c, i, _) =>
            {
                var (vector, bm25) = (await c.Rag.VectorSearchAsync(i, 3), await c.Rag.Bm25SearchAsync(i, 3));
                var fused = RagStore.Fuse(3, vector, bm25);
                return $"Vector index:\n{Show(vector)}\n\nBM25 index:\n{Show(bm25)}\n\nFused (RRF):\n{Show(fused)}\n\nAnswer:\n{await c.Ask($"<chunks>\n{Context(fused)}\n</chunks>\nQuestion: {i}", RagSystem)}";
            });
    }

    // ───────────────────────── Features of Claude ─────────────────────────

    private static void FeatureSamples(List<Sample> l)
    {
        Add(l, Features, "extended-thinking", "Extended thinking", "Raises reasoning effort (--effort high). The CLI returns only the final answer, not the thinking text.",
            "A bat and a ball cost 1.10 USD in total. The bat costs 1.00 USD more than the ball. How much does the ball cost? Then, if 5 machines take 5 minutes to make 5 widgets, how long do 100 machines take to make 100 widgets?",
            async (c, i, ct) =>
            {
                var r = await c.Chat.GetResponseAsync(i, new ChatOptions { AdditionalProperties = new() { ["claude.effort"] = "high" } }, ct);
                return $"{r.Text}\n\n(output tokens: {r.Usage?.OutputTokenCount})";
            });

        Add(l, Features, "prompt-caching", "Prompt caching in action", "Two calls share a long system prompt. The second should read it from the cache (see cache_read tokens).",
            "(uses a long handbook as the cached prefix)",
            async (c, _, ct) =>
            {
                var system = "Answer questions about this handbook:\n" + string.Concat(Enumerable.Repeat(RagStore.Corpus + "\n", 14));
                var text = new StringBuilder();
                foreach (var q in new[] { "How many days of annual leave do employees get?", "What is the nightly hotel cap?" })
                {
                    var r = await c.Chat.GetResponseAsync([new ChatMessage(ChatRole.System, system), new ChatMessage(ChatRole.User, q)], null, ct);
                    var u = r.Usage!;
                    var line = $"{q} → {SampleContext.Trunc(r.Text, 60)}\n   input {u.InputTokenCount}, cache_creation {u.AdditionalCounts!["cache_creation_input_tokens"]}, cache_read {u.AdditionalCounts["cache_read_input_tokens"]}, output {u.OutputTokenCount}";
                    c.Log(line);
                    text.AppendLine(line);
                }

                return text.AppendLine("\nCaching is automatic in Claude Code; the usage counters show whether the prefix was written or read.").ToString();
            });

        Missing(l, Features, "image-support", "Image support", "Not wired yet: Claude Code can read images through its Read tool, but this pass ships no sample image to attach.");
        Missing(l, Features, "pdf-support", "PDF support", "Not wired yet: Claude Code can read PDFs through its Read tool, but this pass ships no sample PDF to attach.");
        Missing(l, Features, "citations", "Citations", "Needs the Messages API citations feature (document blocks); the CLI does not expose it.");
        Missing(l, Features, "code-execution-files-api", "Code execution and the Files API", "API server tools that need an API key; not available through the CLI.");
    }
}
