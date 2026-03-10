using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Models;
using JiraCodeGenAutomation.Services.MCP;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraCodeGenAutomation.Services;

public interface IWorkflowEngine
{
    Task<WorkflowRun> ExecuteAsync(string jiraIssueKey, CancellationToken ct = default);
}

public class WorkflowEngine : IWorkflowEngine
{
    private readonly IJiraService _jira;
    private readonly IMcpOrchestrator _mcp;
    private readonly IClaudeCodeGenService _claude;
    private readonly IGitService _git;
    private readonly ILogger<WorkflowEngine> _logger;

    public WorkflowEngine(
        IJiraService jira,
        IMcpOrchestrator mcp,
        IClaudeCodeGenService claude,
        IGitService git,
        ILogger<WorkflowEngine> logger)
    {
        _jira = jira;
        _mcp = mcp;
        _claude = claude;
        _git = git;
        _logger = logger;
    }

    public async Task<WorkflowRun> ExecuteAsync(string jiraIssueKey, CancellationToken ct = default)
    {
        var run = new WorkflowRun { JiraIssueKey = jiraIssueKey };
        Log(run, $"Workflow started for {jiraIssueKey}");

        try
        {
            // ── Step 1: Fetch Jira Issue ───────────────────────────────────
            run.Status = WorkflowStatus.FetchingIssue;
            Log(run, "Step 1: Fetching Jira issue...");

            var issue = await _jira.GetIssueAsync(jiraIssueKey, ct);
            if (issue == null)
            {
                run.Status = WorkflowStatus.Failed;
                run.ErrorMessage = $"Jira issue {jiraIssueKey} not found.";
                Log(run, $"ERROR: {run.ErrorMessage}");
                return run;
            }

            Log(run, $"  Issue: [{issue.IssueType}] {issue.Summary}");
            Log(run, $"  Project: {issue.ProjectKey} | Status: {issue.Status}");

            // ── Step 2: Gather MCP Context ─────────────────────────────────
            run.Status = WorkflowStatus.GatheringContext;
            Log(run, "Step 2: Gathering codebase context via MCP...");

            McpContext? mcpContext = null;
            if (_mcp.IsEnabled)
            {
                mcpContext = await _mcp.GatherContextAsync(issue, ct);
                Log(run, $"  Repo structure: {(mcpContext.RepoStructure != null ? "fetched" : "skipped")}");
                Log(run, $"  Code patterns: {mcpContext.ExistingPatterns.Count} samples found");
                Log(run, $"  Related issues: {mcpContext.RelatedIssues.Count} found");
                Log(run, $"  Context size: ~{mcpContext.TokenEstimate} tokens");
                Log(run, $"  MCP calls: {mcpContext.ToolCallsMade} in {mcpContext.GatheringDuration.TotalSeconds:F1}s");

                if (mcpContext.Errors.Any())
                    Log(run, $"  Non-fatal MCP errors: {string.Join(", ", mcpContext.Errors)}");
            }
            else
            {
                Log(run, "  MCP disabled, generating without codebase context");
            }

            // ── Step 3: Generate Code ──────────────────────────────────────
            run.Status = WorkflowStatus.GeneratingCode;
            Log(run, "Step 3: Generating code with Claude...");

            var codeResult = await _claude.GenerateCodeAsync(issue, mcpContext);
            if (!codeResult.Success)
            {
                run.Status = WorkflowStatus.Failed;
                run.ErrorMessage = $"Code generation failed: {codeResult.ErrorMessage}";
                Log(run, $"ERROR: {run.ErrorMessage}");
                return run;
            }

            Log(run, $"  Generated {codeResult.Files.Count} file(s):");
            foreach (var file in codeResult.Files)
                Log(run, $"    - {file.FilePath}");

            // ── Step 4: Create Pull Request ────────────────────────────────
            run.Status = WorkflowStatus.CreatingPullRequest;
            Log(run, "Step 4: Creating pull request...");

            var prResult = await _git.CreatePullRequestAsync(issue, codeResult, ct);
            if (!prResult.Success)
            {
                run.Status = WorkflowStatus.Failed;
                run.ErrorMessage = $"PR creation failed: {prResult.ErrorMessage}";
                Log(run, $"ERROR: {run.ErrorMessage}");
                return run;
            }

            run.PullRequestUrl = prResult.PullRequestUrl;
            Log(run, $"  PR created: {prResult.PullRequestUrl}");

            // ── Complete ───────────────────────────────────────────────────
            run.Status = WorkflowStatus.Completed;
            run.CompletedAt = DateTimeOffset.UtcNow;
            Log(run, $"Workflow completed successfully in {(run.CompletedAt - run.StartedAt).Value.TotalSeconds:F1}s.");
        }
        catch (OperationCanceledException)
        {
            run.Status = WorkflowStatus.Failed;
            run.ErrorMessage = "Workflow was cancelled.";
            Log(run, "Workflow cancelled.");
        }
        catch (Exception ex)
        {
            run.Status = WorkflowStatus.Failed;
            run.ErrorMessage = ex.Message;
            Log(run, $"UNHANDLED ERROR: {ex.Message}");
            _logger.LogError(ex, "Unhandled exception in workflow for {Key}.", jiraIssueKey);
        }

        return run;
    }

    private void Log(WorkflowRun run, string message)
    {
        var stamped = $"[{DateTimeOffset.UtcNow:HH:mm:ss}] {message}";
        run.Logs.Add(stamped);
        _logger.LogInformation("[{Key}] {Message}", run.JiraIssueKey, message);
    }
}
