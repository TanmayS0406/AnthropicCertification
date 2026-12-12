using AnthopicCertification.UI.Services;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.
builder.Services.AddControllersWithViews();

// The browser only talks to this app; ClaudeController forwards to the API (no CORS, API stays server-side).
// Under the Aspire AppHost, WithReference(api) supplies the API address as services__anthropiccertification-api__{scheme}__0;
// Api:BaseUrl is the fallback when the UI runs on its own.
builder.Services.AddHttpClient(ClaudeApi.HttpClientName, client =>
{
    var config = builder.Configuration;
    var address = config["services:anthropiccertification-api:https:0"]
                  ?? config["services:anthropiccertification-api:http:0"]
                  ?? config["Api:BaseUrl"]
                  ?? throw new InvalidOperationException("Configure Api:BaseUrl or run under the AppHost.");
    client.BaseAddress = new Uri(address);
    client.Timeout = TimeSpan.FromMinutes(10); // sample runs make several Claude calls; login also waits briefly for its URL
});

var app = builder.Build();

// Configure the HTTP request pipeline.
if (!app.Environment.IsDevelopment())
{
    app.UseExceptionHandler("/Home/Error");
    // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
    app.UseHsts();
}

app.UseHttpsRedirection();
app.UseRouting();

app.UseAuthorization();

app.MapStaticAssets();

// The pages (/ and /llm, /architect) and their JSON endpoints use attribute routes; this conventional route only serves /Home/Error.
app.MapControllerRoute(
    name: "default",
    pattern: "{controller}/{action}/{id?}")
    .WithStaticAssets();


app.Run();
