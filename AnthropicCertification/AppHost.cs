var builder = DistributedApplication.CreateBuilder(args);

// The API starts first. The UI is held back until the API's /health endpoint reports healthy.
var api = builder.AddDotnetProject("anthropiccertification-api", "../AnthropicCertification.API/AnthropicCertification.API.csproj")
    .WithHttpHealthCheck("/health");

// WithReference gives the UI the API's address (services__anthropiccertification-api__*), see the UI's Program.cs.
builder.AddDotnetProject("anthopiccertification-ui", "../AnthopicCertification.UI/AnthopicCertification.UI.csproj")
    .WithReference(api)
    .WaitFor(api);

builder.Build().Run();
