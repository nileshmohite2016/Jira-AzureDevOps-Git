using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Models;
using JiraCodeGenAutomation.Services;
using JiraCodeGenAutomation.Services.MCP;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

namespace JiraCodeGenAutomation.Controllers;

[ApiController]
[Route("api/webhook")]
public class WebhookController : ControllerBase
{
    private readonly IWorkflowEngine _workflow;
    private readonly IJiraService _jira;
    private readonly IMcpOrchestrator _mcp;
    private readonly JiraSettings _jiraSettings;
    private readonly ILogger<WebhookController> _logger;

    public WebhookController(
        IWorkflowEngine workflow,
        IJiraService jira,
        IMcpOrchestrator mcp,
        IOptions<JiraSettings> jiraSettings,
        ILogger<WebhookController> logger)
    {
        _workflow = workflow;
        _jira = jira;
        _mcp = mcp;
        _jiraSettings = jiraSettings.Value;
        _logger = logger;
    }

    // ── Jira Webhook ────────────────────────────────────────────────────────

    [HttpPost("jira")]
    public async Task<IActionResult> HandleJiraWebhook(CancellationToken ct)
    {
        // Read raw body for HMAC verification
        Request.EnableBuffering();
        var body = await new StreamReader(Request.Body).ReadToEndAsync(ct);
        Request.Body.Position = 0;

        if (!ValidateWebhookSignature(body))
        {
            _logger.LogWarning("Webhook signature validation failed.");
            return Unauthorized("Invalid webhook signature.");
        }

        JiraWebhookPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<JiraWebhookPayload>(body,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to parse Jira webhook payload.");
            return BadRequest("Invalid JSON payload.");
        }

        if (payload?.Issue == null)
        {
            _logger.LogDebug("Webhook received but no issue in payload. Event: {Event}", payload?.WebhookEvent);
            return Ok("No issue to process.");
        }

        // Only process issue_updated events with the trigger status
        if (!ShouldProcess(payload))
        {
            _logger.LogDebug("Skipping webhook: event={Event}, issue={Key}", payload.WebhookEvent, payload.Issue.Key);
            return Ok("Event not eligible for processing.");
        }

        _logger.LogInformation("Processing Jira webhook for issue {Key} (event: {Event})",
            payload.Issue.Key, payload.WebhookEvent);

        // Fire and forget — webhook must return quickly
        _ = Task.Run(() => _workflow.ExecuteAsync(payload.Issue.Key), CancellationToken.None);

        return Accepted(new { message = $"Workflow started for {payload.Issue.Key}", issueKey = payload.Issue.Key });
    }

    // ── Manual Trigger ──────────────────────────────────────────────────────

    [HttpPost("trigger/{issueKey}")]
    public async Task<IActionResult> TriggerManually(string issueKey, CancellationToken ct)
    {
        _logger.LogInformation("Manual trigger for issue {Key}.", issueKey);
        var run = await _workflow.ExecuteAsync(issueKey, ct);
        return Ok(run);
    }

    // ── MCP Test Endpoint ───────────────────────────────────────────────────

    /// <summary>
    /// Fetches a Jira issue, runs full MCP context gathering, and returns the result.
    /// Does NOT trigger code generation. Used for testing MCP integration.
    /// </summary>
    [HttpGet("mcp-test/{issueKey}")]
    public async Task<IActionResult> TestMcpContext(string issueKey, CancellationToken ct)
    {
        _logger.LogInformation("MCP test requested for issue {Key}.", issueKey);

        var issue = await _jira.GetIssueAsync(issueKey, ct);
        if (issue == null)
            return NotFound(new { error = $"Jira issue {issueKey} not found." });

        if (!_mcp.IsEnabled)
            return Ok(new { mcpEnabled = false, message = "MCP is disabled in configuration." });

        var mcpContext = await _mcp.GatherContextAsync(issue, ct);

        return Ok(new
        {
            issueKey,
            issueSummary = issue.Summary,
            mcpEnabled = true,
            context = new
            {
                repoStructure = mcpContext.RepoStructure != null ? "[fetched]" : null,
                existingPatterns = mcpContext.ExistingPatterns.Select(p => new { p.FilePath, p.Relevance }),
                relatedIssues = mcpContext.RelatedIssues,
                tokenEstimate = mcpContext.TokenEstimate,
                toolCallsMade = mcpContext.ToolCallsMade,
                gatheringDurationMs = mcpContext.GatheringDuration.TotalMilliseconds,
                errors = mcpContext.Errors,
                promptText = mcpContext.ContextPromptText
            }
        });
    }

    // ── Tools List ──────────────────────────────────────────────────────────

    [HttpGet("list-tools/{serverName}")]
    public async Task<IActionResult> ListTools(string serverName, CancellationToken ct)
    {
        var tools = await _mcp.ListToolsAsync(serverName, ct);
        return Ok(new { serverName, toolCount = tools.Count, tools = tools.Select(t => new { t.Name, t.Description }) });
    }

    // ── Raw Tool Call (debug) ────────────────────────────────────────────────

    [HttpGet("raw-tool/{serverName}/{toolName}")]
    public async Task<IActionResult> RawToolCall(string serverName, string toolName,
        [FromQuery] string? jql, [FromQuery] string? path, CancellationToken ct)
    {
        var args = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(jql)) args["jql"] = jql;
        if (!string.IsNullOrEmpty(path)) args["path"] = path;
        var raw = await _mcp.CallToolRawAsync(serverName, toolName, args, ct);
        return Content(raw, "text/plain");
    }

    // ── Health Check ────────────────────────────────────────────────────────

    [HttpGet("/health")]
    public IActionResult Health()
    {
        var serverStatuses = _mcp.GetServerStatuses();

        return Ok(new
        {
            status = "healthy",
            timestamp = DateTimeOffset.UtcNow,
            mcp = new
            {
                enabled = _mcp.IsEnabled,
                servers = serverStatuses.ToDictionary(
                    s => s.ServerName,
                    s => new { connected = s.Connected, toolCount = s.ToolCount, error = s.Error })
            }
        });
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private bool ValidateWebhookSignature(string body)
    {
        if (string.IsNullOrEmpty(_jiraSettings.WebhookSecret))
            return true; // No secret configured — open endpoint (acceptable for dev / IP-restricted deployments)

        // Jira Cloud does not send HMAC headers — validate via URL token instead
        // Configure Jira webhook URL as: /api/webhook/jira?token=YOUR_WEBHOOK_SECRET
        if (Request.Query.TryGetValue("token", out var queryToken))
        {
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(_jiraSettings.WebhookSecret),
                Encoding.UTF8.GetBytes(queryToken.ToString()));
        }

        // Fallback: try GitHub-style HMAC header (for other webhook sources)
        if (Request.Headers.TryGetValue("X-Hub-Signature-256", out var signature))
        {
            var key = Encoding.UTF8.GetBytes(_jiraSettings.WebhookSecret);
            var hash = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(body));
            var computed = "sha256=" + Convert.ToHexString(hash).ToLowerInvariant();
            return CryptographicOperations.FixedTimeEquals(
                Encoding.UTF8.GetBytes(computed),
                Encoding.UTF8.GetBytes(signature.ToString()));
        }

        return false;
    }

    private bool ShouldProcess(JiraWebhookPayload payload)
    {
        var isUpdateEvent = payload.WebhookEvent is "jira:issue_updated" or "jira:issue_created";
        if (!isUpdateEvent) return false;

        var status = payload.Issue?.Fields?.Status?.Name;
        if (string.IsNullOrEmpty(status)) return false;

        return status.Equals(_jiraSettings.TriggerStatus, StringComparison.OrdinalIgnoreCase);
    }
}
