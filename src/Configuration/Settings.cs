namespace JiraCodeGenAutomation.Configuration;

public class JiraSettings
{
    public string BaseUrl { get; set; } = string.Empty;
    public string Username { get; set; } = string.Empty;
    public string ApiToken { get; set; } = string.Empty;
    public string ProjectKey { get; set; } = string.Empty;
    public string WebhookSecret { get; set; } = string.Empty;
    /// <summary>Jira status that triggers code generation (e.g. "In Development")</summary>
    public string TriggerStatus { get; set; } = "In Development";
}

public class ClaudeSettings
{
    public string ApiKey { get; set; } = string.Empty;
    public string Model { get; set; } = "claude-sonnet-4-6";
    public string BaseUrl { get; set; } = "https://api.anthropic.com";
    public string ApiVersion { get; set; } = "2023-06-01";
    public int MaxTokensArchitecturePlan { get; set; } = 4000;
    public int MaxTokensCodeGeneration { get; set; } = 8000;
    public bool EnableMcpServersParam { get; set; } = false;
    public string SystemPrompt { get; set; } = """
        You are an expert .NET software engineer. When asked to implement a feature, you:
        1. Follow the existing codebase patterns exactly
        2. Write clean, production-ready C# code
        3. Include XML documentation for public APIs
        4. Follow SOLID principles
        5. Use dependency injection throughout
        6. Match existing naming conventions precisely
        """;
}

public class GitSettings
{
    public string Provider { get; set; } = "GitHub"; // GitHub | AzureDevOps
    public string BaseUrl { get; set; } = "https://api.github.com";
    public string PersonalAccessToken { get; set; } = string.Empty;
    public string Organization { get; set; } = string.Empty;
    public string Repository { get; set; } = string.Empty;
    public string DefaultBranch { get; set; } = "main";
    public string BranchPrefix { get; set; } = "feature/";
    // Azure DevOps specific
    public string? AzureDevOpsProject { get; set; }
}
