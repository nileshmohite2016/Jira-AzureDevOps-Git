using System.Text.Json;

namespace JiraCodeGenAutomation.Models;

// ── Jira Domain ────────────────────────────────────────────────────────────

public class JiraIssue
{
    public string Key { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string? Description { get; set; }
    public string IssueType { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Priority { get; set; }
    public string? Assignee { get; set; }
    public string? Reporter { get; set; }
    public string ProjectKey { get; set; } = string.Empty;
    public string? EpicKey { get; set; }
    public string? SprintName { get; set; }
    public List<string> Labels { get; set; } = [];
    public List<string> Components { get; set; } = [];
    public List<JiraComment> Comments { get; set; } = [];
    public List<string> AcceptanceCriteria { get; set; } = [];
}

public class JiraComment
{
    public string Author { get; set; } = string.Empty;
    public string Body { get; set; } = string.Empty;
    public DateTimeOffset Created { get; set; }
}

public class JiraWebhookPayload
{
    public string WebhookEvent { get; set; } = string.Empty;
    public JiraIssuePayload? Issue { get; set; }
}

public class JiraIssuePayload
{
    public string Id { get; set; } = string.Empty;
    public string Key { get; set; } = string.Empty;
    public JiraIssueFields? Fields { get; set; }
}

public class JiraIssueFields
{
    public string? Summary { get; set; }
    public JiraIssueType? Issuetype { get; set; }
    public JiraStatus? Status { get; set; }
    public JiraProject? Project { get; set; }
    public JsonElement? Description { get; set; }
}

public class JiraIssueType
{
    public string? Name { get; set; }
}

public class JiraStatus
{
    public string? Name { get; set; }
}

public class JiraProject
{
    public string? Key { get; set; }
}

public class JiraDescription
{
    public string? Type { get; set; }
    public List<JiraDescriptionContent>? Content { get; set; }
}

public class JiraDescriptionContent
{
    public string? Type { get; set; }
    public string? Text { get; set; }
    public List<JiraDescriptionContent>? Content { get; set; }
}

// ── MCP Context ────────────────────────────────────────────────────────────

public class McpContext
{
    public string? RepoStructure { get; set; }
    public List<CodeSample> ExistingPatterns { get; set; } = [];
    public List<RelatedIssue> RelatedIssues { get; set; } = [];
    public string? ProjectConventions { get; set; }
    public string ContextPromptText { get; set; } = string.Empty;
    public int TokenEstimate { get; set; }
    public TimeSpan GatheringDuration { get; set; }
    public int ToolCallsMade { get; set; }
    public List<string> Errors { get; set; } = [];
}

public class CodeSample
{
    public string FilePath { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? Relevance { get; set; }
}

public class RelatedIssue
{
    public string Key { get; set; } = string.Empty;
    public string Summary { get; set; } = string.Empty;
    public string Status { get; set; } = string.Empty;
    public string? Description { get; set; }
}

public class McpServerStatus
{
    public string ServerName { get; set; } = string.Empty;
    public bool Connected { get; set; }
    public int ToolCount { get; set; }
    public string? Error { get; set; }
    public DateTimeOffset LastChecked { get; set; }
}

// ── Code Generation ────────────────────────────────────────────────────────

public class GeneratedCodeResult
{
    public bool Success { get; set; }
    public List<GeneratedFile> Files { get; set; } = [];
    public string? ArchitecturePlan { get; set; }
    public string? ErrorMessage { get; set; }
    public int PromptTokensUsed { get; set; }
    public int CompletionTokensUsed { get; set; }
}

public class GeneratedFile
{
    public string FilePath { get; set; } = string.Empty;
    public string Content { get; set; } = string.Empty;
    public string? Description { get; set; }
}

// ── Workflow ───────────────────────────────────────────────────────────────

public enum WorkflowStatus
{
    Pending,
    FetchingIssue,
    GatheringContext,
    GeneratingCode,
    CreatingPullRequest,
    Completed,
    Failed
}

public class WorkflowRun
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string JiraIssueKey { get; set; } = string.Empty;
    public WorkflowStatus Status { get; set; } = WorkflowStatus.Pending;
    public List<string> Logs { get; set; } = [];
    public DateTimeOffset StartedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? CompletedAt { get; set; }
    public string? PullRequestUrl { get; set; }
    public string? ErrorMessage { get; set; }
}

// ── Git / PR ───────────────────────────────────────────────────────────────

public class PullRequestResult
{
    public bool Success { get; set; }
    public string? PullRequestUrl { get; set; }
    public string? PullRequestNumber { get; set; }
    public string? ErrorMessage { get; set; }
}
