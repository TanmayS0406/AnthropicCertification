using System.ComponentModel;
using ModelContextProtocol.Server;

namespace AnthropicCertification.API.ArchitectFoundation;

// A small MCP server hosted by this API at /mcp. The MCP samples connect to it with an MCP client.

[McpServerToolType]
public static class DemoMcpTools
{
    [McpServerTool(Name = "add"), Description("Adds two numbers.")]
    public static double Add(double a, double b) => a + b;

    [McpServerTool(Name = "reverse"), Description("Reverses a piece of text.")]
    public static string Reverse(string text) => new([.. text.Reverse()]);

    [McpServerTool(Name = "word_count"), Description("Counts the words in a piece of text.")]
    public static int WordCount(string text) => text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;
}

[McpServerResourceType]
public static class DemoMcpResources
{
    private static readonly Dictionary<string, string> Docs = new()
    {
        ["readme"] = "Demo MCP server hosted by the AnthropicCertification API.",
        ["policy"] = "Policy: expenses over 500 USD need manager approval.",
    };

    [McpServerResource(UriTemplate = "demo://docs/{name}", Name = "demo_document", MimeType = "text/plain"), Description("A demo document by name (readme, policy).")]
    public static string Document(string name) => Docs.GetValueOrDefault(name, "Unknown document.");
}

[McpServerPromptType]
public static class DemoMcpPrompts
{
    [McpServerPrompt(Name = "summarize"), Description("Asks for a short summary of some text.")]
    public static string Summarize([Description("The text to summarize")] string text) => $"Summarize the following in exactly three bullet points:\n\n{text}";
}
