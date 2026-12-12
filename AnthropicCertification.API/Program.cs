using System.Text.Json;
using System.Text.Json.Serialization;
using AnthropicCertification.API.ArchitectFoundation;
using AnthropicCertification.API.Claude;
using AnthropicCertification.API.LlmLab;
using Microsoft.EntityFrameworkCore;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers()
    .AddJsonOptions(options =>
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase)));
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen();

// Claude sign-in goes through the Claude Code CLI; see Claude/ClaudeCli.cs.
builder.Services.Configure<ClaudeOptions>(builder.Configuration.GetSection(ClaudeOptions.SectionName));
builder.Services.AddSingleton<ClaudeCli>();
builder.Services.AddSingleton<ClaudeLoginService>();
builder.Services.AddSingleton<ClaudeSettingsStore>();

// Architect Foundation samples: Claude CLI chat client for Agent Framework agents, EF Core/SQLite for RAG, a demo MCP server.
builder.Services.AddSingleton<ClaudeCliChatClient>();
var ragDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AnthropicCertification");
Directory.CreateDirectory(ragDirectory);
builder.Services.AddDbContext<RagDbContext>(o => o.UseSqlite($"Data Source={Path.Combine(ragDirectory, "rag.db")}"));
builder.Services.AddScoped<RagStore>();
builder.Services.AddMcpServer().WithHttpTransport().WithToolsFromAssembly().WithResourcesFromAssembly().WithPromptsFromAssembly();

// "Build your own LLM" lab: small models trained in this process with TorchSharp (see AnthropicCertification.MiniLlm).
builder.Services.AddSingleton<LabService>();

// Lets the AppHost hold the UI back until the API is ready.
builder.Services.AddHealthChecks();

var app = builder.Build();

// Configure the HTTP request pipeline.
if (app.Environment.IsDevelopment())
{
    app.UseSwagger();
    app.UseSwaggerUI();
    app.MapHealthChecks("/health");
}

// Health probes (the AppHost's WaitFor) must get a plain 200, not a redirect to https.
app.UseWhen(context => !context.Request.Path.StartsWithSegments("/health"),
    branch => branch.UseHttpsRedirection());

app.UseAuthorization();

app.MapControllers();
app.MapMcp("/mcp");

app.Run();
