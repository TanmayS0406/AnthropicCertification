using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.AI;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace AnthropicCertification.API.ArchitectFoundation;

public sealed record Route(string Category, string Reason);
public sealed record DelegationItem(string Task, string Owner, string Rationale);
public sealed record DelegationPlan(List<DelegationItem> Items, string Summary);
public sealed record PromptDescription(string ProductDescription, string ProcessDescription, string PerformanceDescription, string ImprovedPrompt);
public sealed record Discernment(int Accuracy, int Reasoning, int Relevance, List<string> Issues, string Verdict);

public static partial class SampleCatalog
{
    // ───────────────────────── Model Context Protocol (client talks to the MCP server this API hosts at /mcp) ─────────────────────────

    private static Task<McpClient> Connect(SampleContext c, CancellationToken ct) =>
        McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(c.McpUrl) }), cancellationToken: ct);

    private static string Text(IEnumerable<ContentBlock> blocks) => string.Join(" ", blocks.OfType<TextContentBlock>().Select(b => b.Text));

    private static void McpSamples(List<Sample> l)
    {
        Add(l, McpSection, "mcp-tools", "Defining tools with MCP / implementing a client", "An MCP client connects to this API's /mcp server, lists its tools and calls two of them.",
            "model context protocol",
            async (c, i, ct) =>
            {
                await using var client = await Connect(c, ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                var reversed = await client.CallToolAsync("reverse", new Dictionary<string, object?> { ["text"] = i }, cancellationToken: ct);
                var count = await client.CallToolAsync("word_count", new Dictionary<string, object?> { ["text"] = i }, cancellationToken: ct);
                return $"Tools: {string.Join(", ", tools.Select(t => $"{t.Name} ({t.Description})"))}\n\nreverse → {Text(reversed.Content)}\nword_count → {Text(count.Content)}";
            });

        Add(l, McpSection, "mcp-resources", "Defining and accessing resources", "Lists resource templates and reads demo://docs/{name} (try readme or policy).",
            "policy",
            async (c, i, ct) =>
            {
                await using var client = await Connect(c, ct);
                var templates = await client.ListResourceTemplatesAsync(cancellationToken: ct);
                var read = await client.ReadResourceAsync($"demo://docs/{i}", cancellationToken: ct);
                return $"Templates: {string.Join(", ", templates.Select(t => t.UriTemplate))}\n\ndemo://docs/{i} → {string.Join(" ", read.Contents.OfType<TextResourceContents>().Select(r => r.Text))}";
            });

        Add(l, McpSection, "mcp-prompts", "Defining prompts / prompts in the client", "Fetches the server's 'summarize' prompt, fills in the text and runs it on Claude.",
            "MCP standardises how applications give models tools, resources and prompts. Servers expose them; clients such as Claude Code connect and use them.",
            async (c, i, ct) =>
            {
                await using var client = await Connect(c, ct);
                var prompts = await client.ListPromptsAsync(cancellationToken: ct);
                var prompt = await client.GetPromptAsync("summarize", new Dictionary<string, object?> { ["text"] = i }, cancellationToken: ct);
                var message = string.Join("\n", prompt.Messages.Select(m => Text([m.Content])));
                return $"Prompts: {string.Join(", ", prompts.Select(p => p.Name))}\n\nPrompt from server:\n{message}\n\nClaude:\n{await c.Ask(message)}";
            });

        Add(l, McpSection, "mcp-agent", "MCP tools inside an agent", "The MCP server's tools are handed to an Agent Framework agent as AITools.",
            "Reverse the word 'architect' and tell me how many words are in 'one two three four'.",
            async (c, i, ct) =>
            {
                await using var client = await Connect(c, ct);
                var tools = await client.ListToolsAsync(cancellationToken: ct);
                return await c.Ask(i, "Use the tools for exact string and counting work.", [.. tools]);
            });
    }

    // ───────────────────────── Anthropic apps: Claude Code and computer use ─────────────────────────

    private static void AppSamples(List<Sample> l)
    {
        Add(l, Apps, "claude-code-headless", "Claude Code in action (headless)", "Runs Claude Code itself with read-only tools (Read, Glob, Grep) inside this API's project folder.",
            "List the controllers in this project and summarize each in one line.",
            async (c, i, ct) => (await c.Chat.GetResponseAsync(i, new ChatOptions
            {
                Instructions = "You are Claude Code working in a .NET project. Use only read-only tools. Be concise.",
                AdditionalProperties = new() { ["claude.tools"] = "Read,Glob,Grep", ["claude.cwd"] = c.ContentRoot },
            }, ct)).Text);

        Missing(l, Apps, "computer-use", "Computer use", "A Messages API beta tool that needs a sandboxed desktop and an API key; not available through the CLI.");
    }

    // ───────────────────────── Agents and workflows ─────────────────────────

    private static void AgentSamples(List<Sample> l)
    {
        Add(l, AgentsSection, "chaining", "Chaining workflows", "Fixed sequence: outliner → writer → editor, each an agent whose output feeds the next.",
            "Why prompt caching saves money",
            async (c, i, _) =>
            {
                var outline = await c.Ask($"Topic: {i}", "You are an outliner. Reply with a 4-point outline only.");
                var draft = await c.Ask(outline, "You are a writer. Expand the outline into a 120-word article.");
                var final = await c.Ask(draft, "You are an editor. Tighten the article to under 90 words. Reply with the final text only.");
                return $"Outline:\n{outline}\n\nDraft:\n{draft}\n\nEdited:\n{final}";
            });

        Add(l, AgentsSection, "parallelization", "Parallelization workflows", "Three reviewer agents run concurrently on the same code, then an aggregator merges them.",
            "string sql = \"SELECT * FROM Users WHERE Name = '\" + name + \"'\";\nforeach (var u in users) foreach (var o in orders) if (o.UserId == u.Id) total += o.Amount;",
            async (c, i, _) =>
            {
                string[] lenses = ["security", "performance", "readability"];
                var reviews = await Task.WhenAll(lenses.Select(lens => c.Ask($"Review this code:\n{i}", $"You are a {lens} reviewer. Give at most 3 bullet findings.")));
                var merged = await c.Ask(string.Join("\n\n", lenses.Zip(reviews, (lens, r) => $"[{lens}]\n{r}")), "You are a tech lead. Merge the reviews into at most 5 prioritised actions.");
                return string.Join("\n\n", lenses.Zip(reviews, (lens, r) => $"── {lens} ──\n{r}")) + $"\n\n── Aggregated ──\n{merged}";
            });

        Add(l, AgentsSection, "routing", "Routing workflows", "A classifier agent returns a structured route; the request goes to the matching specialist agent.",
            "I was charged twice for my subscription this month.",
            async (c, i, _) =>
            {
                var route = await c.AskAs<Route>(i, "Classify the support request as billing, technical or general. Return the lowercase category and a short reason.");
                var specialist = route.Category.ToLowerInvariant() switch
                {
                    "billing" => "You are a billing specialist. Explain refund and invoice steps briefly.",
                    "technical" => "You are a technical support engineer. Give troubleshooting steps.",
                    _ => "You are a friendly general support agent.",
                };
                return $"Route: {route.Category} ({route.Reason})\n\n{await c.Ask(i, specialist)}";
            });

        Add(l, AgentsSection, "environment-inspection", "Agents and tools: environment inspection", "An agent explores this project with sandboxed read-only tools (list_directory, read_file, runtime_info) and reports.",
            "What kind of project is this and which controllers does it expose?",
            async (c, i, _) =>
            {
                string Safe(string path, Func<string, string> action)
                {
                    var full = Path.GetFullPath(Path.Combine(c.ContentRoot, path));
                    return full.StartsWith(c.ContentRoot, StringComparison.OrdinalIgnoreCase) ? action(full) : "outside the sandbox";
                }

                AITool[] tools =
                [
                    AIFunctionFactory.Create((string path) => { c.Log($"tool list_directory({path})"); return Safe(path, f => Directory.Exists(f) ? string.Join("\n", Directory.EnumerateFileSystemEntries(f).Select(Path.GetFileName).Where(n => n is not ("bin" or "obj" or ".vs"))) : "not a directory"); }, "list_directory", "Lists a folder relative to the project root ('.' for the root)."),
                    AIFunctionFactory.Create((string path) => { c.Log($"tool read_file({path})"); return Safe(path, f => File.Exists(f) && Path.GetExtension(f) is ".cs" or ".csproj" or ".json" ? File.ReadAllText(f)[..Math.Min(4000, (int)new FileInfo(f).Length)] : "not readable"); }, "read_file", "Reads a .cs, .csproj or .json file (first 4000 chars)."),
                    AIFunctionFactory.Create(() => { c.Log("tool runtime_info()"); return $"{RuntimeInformation.OSDescription}, .NET {Environment.Version}"; }, "runtime_info", "Returns the OS and .NET version."),
                ];
                return await c.Ask(i, "You inspect the environment by requesting the functions before answering. Be concise.", tools);
            });
    }

    // ───────────────────────── AI Fluency: the 4D framework ─────────────────────────

    private static void FluencySamples(List<Sample> l)
    {
        Add(l, Fluency, "capabilities-limitations", "Generative AI fundamentals: capabilities and limitations", "Claude explains where generative AI is strong and where it is unreliable for a given task.",
            "Reviewing a legal contract", (c, i, _) => c.Ask($"Task: {i}", "You are an AI-fluency coach. Give a two-column list: 'Good at' and 'Unreliable at', 3 items each, then one sentence of advice."));

        Add(l, Fluency, "delegation", "Delegation: project planning", "Splits a project into tasks and decides who does what (human, AI or together) with the reason.",
            "Launch a customer newsletter next week",
            async (c, i, _) => SampleContext.Json(await c.AskAs<DelegationPlan>($"Project: {i}", "You are a delegation advisor. List 5 tasks. Owner is Human, AI or Together. Give a one-line rationale for each.")));

        Add(l, Fluency, "description", "Description: product, process, performance", "Rewrites a vague request into the three kinds of description plus an improved prompt.",
            "Write something about our new feature",
            async (c, i, _) => SampleContext.Json(await c.AskAs<PromptDescription>($"Vague request: {i}", "Improve the request with three descriptions: product (what output), process (how to work), performance (how Claude should behave). Then write the improved prompt.")));

        Add(l, Fluency, "discernment", "Discernment: evaluating AI output", "Scores an AI answer for accuracy, reasoning and relevance (1-10) and lists issues.",
            "The Great Wall of China is visible from space with the naked eye, which proves ancient engineering was far ahead of modern techniques.",
            async (c, i, _) => SampleContext.Json(await c.AskAs<Discernment>($"AI-generated statement to evaluate:\n{i}", "You are a sceptical reviewer. Score accuracy, reasoning and relevance 1-10, list concrete issues, give a one-line verdict.")));

        Add(l, Fluency, "description-discernment-loop", "The Description-Discernment loop", "Generate → discern → improve the description → regenerate, for two rounds.",
            "Write a tweet announcing our new coffee subscription",
            async (c, i, _) =>
            {
                var prompt = i;
                var text = new StringBuilder();
                for (var round = 1; round <= 2; round++)
                {
                    var output = await c.Ask(prompt);
                    var review = await c.AskAs<Discernment>($"Request: {prompt}\nOutput: {output}", "Review how well the output fits the request. Score 1-10, list issues, give a verdict.");
                    text.AppendLine($"Round {round}\n  prompt: {prompt}\n  output: {SampleContext.Trunc(output, 200)}\n  discernment: {review.Verdict} (accuracy {review.Accuracy}, reasoning {review.Reasoning}, relevance {review.Relevance})\n");
                    prompt = await c.Ask($"Original request: {i}\nOutput so far: {output}\nIssues: {string.Join("; ", review.Issues)}", "Rewrite the request as a better, more specific prompt that avoids these issues. Return the prompt only.");
                }

                return text.ToString();
            });

        Add(l, Fluency, "diligence", "Diligence: disclosure and verification", "Drafts an AI-use disclosure statement and a verification checklist for a deliverable.",
            "A market-analysis report drafted with AI assistance and sent to a client",
            (c, i, _) => c.Ask($"Deliverable: {i}", "You are an AI-fluency coach on diligence. Produce: 1) a two-sentence AI-use disclosure, 2) a five-item verification checklist, 3) two privacy or ethics risks."));
    }
}
