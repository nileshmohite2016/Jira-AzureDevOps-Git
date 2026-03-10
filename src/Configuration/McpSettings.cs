namespace JiraCodeGenAutomation.Configuration;

public class McpSettings
{
    public bool Enabled { get; set; } = true;
    public int TimeoutSeconds { get; set; } = 30;
    public Dictionary<string, McpServerConfig> Servers { get; set; } = new();
    public McpContextGatheringSettings ContextGathering { get; set; } = new();
}

public class McpServerConfig
{
    public string Name { get; set; } = string.Empty;
    public McpTransportType Transport { get; set; } = McpTransportType.Sse;
    public string? Url { get; set; }
    public string? Command { get; set; }
    public string[] Arguments { get; set; } = [];
    public Dictionary<string, string> EnvironmentVariables { get; set; } = new();
    public string? AuthToken { get; set; }
    public bool Enabled { get; set; } = true;
}

public enum McpTransportType
{
    Sse,
    Stdio
}

public class McpContextGatheringSettings
{
    public bool FetchRelatedJiraIssues { get; set; } = true;
    public bool FetchRepoStructure { get; set; } = true;
    public bool FetchExistingPatterns { get; set; } = true;
    public int MaxRelatedIssues { get; set; } = 5;
    public int MaxCodeSamples { get; set; } = 3;
    public int MaxFileTreeDepth { get; set; } = 3;
    public int MaxContextTokens { get; set; } = 4000;
}
