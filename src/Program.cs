using System.Net.Http.Headers;
using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Services;
using JiraCodeGenAutomation.Services.MCP;

var builder = WebApplication.CreateBuilder(args);

// ── Configuration ──────────────────────────────────────────────────────────
builder.Services.Configure<JiraSettings>(builder.Configuration.GetSection("Jira"));
builder.Services.Configure<ClaudeSettings>(builder.Configuration.GetSection("Claude"));
builder.Services.Configure<GitSettings>(builder.Configuration.GetSection("Git"));
builder.Services.Configure<McpSettings>(builder.Configuration.GetSection("MCP"));

// ── HTTP Clients ───────────────────────────────────────────────────────────
var jiraSettings = builder.Configuration.GetSection("Jira").Get<JiraSettings>()!;
var claudeSettings = builder.Configuration.GetSection("Claude").Get<ClaudeSettings>()!;
var gitSettings = builder.Configuration.GetSection("Git").Get<GitSettings>()!;

builder.Services.AddHttpClient("jira", client =>
{
    client.BaseAddress = new Uri(jiraSettings.BaseUrl);
    var credentials = Convert.ToBase64String(
        System.Text.Encoding.ASCII.GetBytes($"{jiraSettings.Username}:{jiraSettings.ApiToken}"));
    client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", credentials);
    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
});

builder.Services.AddHttpClient("claude", client =>
{
    client.BaseAddress = new Uri(claudeSettings.BaseUrl);
    client.DefaultRequestHeaders.Add("x-api-key", claudeSettings.ApiKey);
    client.DefaultRequestHeaders.Add("anthropic-version", claudeSettings.ApiVersion);
    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
    client.Timeout = TimeSpan.FromMinutes(5);
});

builder.Services.AddHttpClient("git", client =>
{
    if (gitSettings.Provider.Equals("AzureDevOps", StringComparison.OrdinalIgnoreCase))
    {
        client.BaseAddress = new Uri($"https://dev.azure.com");
        var pat = Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($":{gitSettings.PersonalAccessToken}"));
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", pat);
    }
    else
    {
        client.BaseAddress = new Uri(gitSettings.BaseUrl);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", gitSettings.PersonalAccessToken);
        client.DefaultRequestHeaders.UserAgent.ParseAdd("JiraCodeGenAutomation/1.0");
    }
    client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
});

// ── Application Services ───────────────────────────────────────────────────
builder.Services.AddScoped<IJiraService, JiraService>();
builder.Services.AddScoped<IGitService, GitService>();
builder.Services.AddScoped<IClaudeCodeGenService, ClaudeCodeGenService>();
builder.Services.AddScoped<IWorkflowEngine, WorkflowEngine>();

// ── MCP Services ───────────────────────────────────────────────────────────
builder.Services.AddSingleton<IMcpClientService, McpClientService>();
builder.Services.AddTransient<IMcpContextBuilder, McpContextBuilder>();
builder.Services.AddSingleton<IMcpOrchestrator, McpOrchestrator>();

// ── Web / API ──────────────────────────────────────────────────────────────
builder.Services.AddControllers();
builder.Services.AddEndpointsApiExplorer();

var app = builder.Build();

app.MapControllers();

// Warm up MCP connections in background after startup
_ = Task.Run(async () =>
{
    await Task.Delay(2000); // Let the app finish starting
    try
    {
        var mcp = app.Services.GetRequiredService<IMcpOrchestrator>();
        if (mcp.IsEnabled)
        {
            var logger = app.Services.GetRequiredService<ILogger<Program>>();
            logger.LogInformation("Warming up MCP connections...");
            await mcp.InitializeAsync();
        }
    }
    catch (Exception ex)
    {
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        logger.LogError(ex, "MCP warm-up failed. MCP will connect lazily.");
    }
});

app.Run();
