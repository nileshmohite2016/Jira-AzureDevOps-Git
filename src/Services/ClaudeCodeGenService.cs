using System.Text;
using System.Text.Json;
using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Models;
using JiraCodeGenAutomation.Services.MCP;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraCodeGenAutomation.Services;

public interface IClaudeCodeGenService
{
    Task<GeneratedCodeResult> GenerateCodeAsync(JiraIssue issue, McpContext? mcpContext = null);
}

public class ClaudeCodeGenService : IClaudeCodeGenService
{
    private readonly ClaudeSettings _settings;
    private readonly IMcpOrchestrator _mcp;
    private readonly HttpClient _httpClient;
    private readonly ILogger<ClaudeCodeGenService> _logger;

    public ClaudeCodeGenService(
        IOptions<ClaudeSettings> settings,
        IMcpOrchestrator mcp,
        IHttpClientFactory httpClientFactory,
        ILogger<ClaudeCodeGenService> logger)
    {
        _settings = settings.Value;
        _mcp = mcp;
        _httpClient = httpClientFactory.CreateClient("claude");
        _logger = logger;
    }

    public async Task<GeneratedCodeResult> GenerateCodeAsync(JiraIssue issue, McpContext? mcpContext = null)
    {
        try
        {
            _logger.LogInformation("Starting code generation for {Key}: {Summary}", issue.Key, issue.Summary);

            // Step 1: Architecture planning
            var plan = await GetArchitecturePlanAsync(issue, mcpContext);
            if (string.IsNullOrEmpty(plan))
                return new GeneratedCodeResult { Success = false, ErrorMessage = "Failed to generate architecture plan." };

            _logger.LogInformation("Architecture plan generated for {Key}.", issue.Key);

            // Step 2: Code generation
            var files = await GenerateFilesAsync(issue, plan, mcpContext);

            return new GeneratedCodeResult
            {
                Success = true,
                Files = files,
                ArchitecturePlan = plan
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Code generation failed for {Key}.", issue.Key);
            return new GeneratedCodeResult { Success = false, ErrorMessage = ex.Message };
        }
    }

    // ── Architecture Planning ───────────────────────────────────────────────

    private async Task<string> GetArchitecturePlanAsync(JiraIssue issue, McpContext? mcpContext)
    {
        var prompt = new StringBuilder();

        prompt.AppendLine($"You are implementing the following Jira story:");
        prompt.AppendLine();
        prompt.AppendLine($"**Issue**: {issue.Key}");
        prompt.AppendLine($"**Summary**: {issue.Summary}");
        if (!string.IsNullOrEmpty(issue.Description))
        {
            prompt.AppendLine($"**Description**: {issue.Description}");
        }
        if (issue.AcceptanceCriteria.Any())
        {
            prompt.AppendLine("**Acceptance Criteria**:");
            foreach (var ac in issue.AcceptanceCriteria)
                prompt.AppendLine($"- {ac}");
        }
        prompt.AppendLine();

        // Inject MCP context (codebase awareness)
        if (mcpContext != null && !string.IsNullOrEmpty(mcpContext.ContextPromptText))
        {
            prompt.AppendLine(mcpContext.ContextPromptText);
            prompt.AppendLine();
        }

        prompt.AppendLine("Create a detailed architecture plan for implementing this story.");
        prompt.AppendLine("Include:");
        prompt.AppendLine("1. List of files to create or modify (with exact file paths)");
        prompt.AppendLine("2. For each file: purpose, key classes/interfaces/methods");
        prompt.AppendLine("3. Dependencies between files");
        prompt.AppendLine("4. Any configuration or migration changes needed");
        prompt.AppendLine();
        prompt.AppendLine("Output the plan as structured markdown. Be specific about file paths, class names, and method signatures.");

        return await CallClaudeAsync(prompt.ToString(), _settings.MaxTokensArchitecturePlan);
    }

    // ── Code File Generation ────────────────────────────────────────────────

    private async Task<List<GeneratedFile>> GenerateFilesAsync(JiraIssue issue, string architecturePlan, McpContext? mcpContext)
    {
        var prompt = new StringBuilder();

        prompt.AppendLine($"Implement the following Jira story: {issue.Key} - {issue.Summary}");
        prompt.AppendLine();

        if (mcpContext != null && !string.IsNullOrEmpty(mcpContext.ContextPromptText))
        {
            prompt.AppendLine(mcpContext.ContextPromptText);
            prompt.AppendLine();
        }

        prompt.AppendLine("## Architecture Plan");
        prompt.AppendLine(architecturePlan);
        prompt.AppendLine();
        prompt.AppendLine("## Instructions");
        prompt.AppendLine("Generate the complete implementation for ALL files listed in the architecture plan above.");
        prompt.AppendLine("For each file, output in this EXACT format:");
        prompt.AppendLine();
        prompt.AppendLine("```");
        prompt.AppendLine("### FILE: <relative-path-from-repo-root>");
        prompt.AppendLine("<complete file content>");
        prompt.AppendLine("### END FILE");
        prompt.AppendLine("```");
        prompt.AppendLine();
        prompt.AppendLine("Rules:");
        prompt.AppendLine("- Write complete, production-ready code (no TODO placeholders)");
        prompt.AppendLine("- Follow all patterns shown in the codebase context above");
        prompt.AppendLine("- Include all necessary using statements");
        prompt.AppendLine("- Use the exact file paths from the architecture plan");

        var rawResponse = await CallClaudeAsync(prompt.ToString(), _settings.MaxTokensCodeGeneration);
        return ParseGeneratedFiles(rawResponse);
    }

    // ── Anthropic API Call ──────────────────────────────────────────────────

    private async Task<string> CallClaudeAsync(string userPrompt, int maxTokens)
    {
        var requestBody = BuildRequestBody(userPrompt, maxTokens);
        var json = JsonSerializer.Serialize(requestBody);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        _logger.LogDebug("Calling Claude API (model={Model}, maxTokens={Max})...", _settings.Model, maxTokens);

        var response = await _httpClient.PostAsync("/v1/messages", content);
        var responseBody = await response.Content.ReadAsStringAsync();

        if (!response.IsSuccessStatusCode)
        {
            _logger.LogError("Claude API error {Status}: {Body}", response.StatusCode, responseBody);
            throw new HttpRequestException($"Claude API returned {response.StatusCode}: {responseBody}");
        }

        using var doc = JsonDocument.Parse(responseBody);
        var text = doc.RootElement
            .GetProperty("content")[0]
            .GetProperty("text")
            .GetString() ?? string.Empty;

        var usage = doc.RootElement.GetProperty("usage");
        _logger.LogInformation("Claude API: input={In} tokens, output={Out} tokens.",
            usage.GetProperty("input_tokens").GetInt32(),
            usage.GetProperty("output_tokens").GetInt32());

        return text;
    }

    private object BuildRequestBody(string userPrompt, int maxTokens)
    {
        // Approach B: optionally pass mcp_servers to Anthropic API
        if (_settings.EnableMcpServersParam)
        {
            var mcpConfigs = _mcp.GetAnthropicMcpServerConfigs();
            if (mcpConfigs.Any())
            {
                return new
                {
                    model = _settings.Model,
                    max_tokens = maxTokens,
                    system = _settings.SystemPrompt,
                    messages = new[] { new { role = "user", content = userPrompt } },
                    mcp_servers = mcpConfigs
                };
            }
        }

        return new
        {
            model = _settings.Model,
            max_tokens = maxTokens,
            system = _settings.SystemPrompt,
            messages = new[] { new { role = "user", content = userPrompt } }
        };
    }

    // ── File Parsing ────────────────────────────────────────────────────────

    private static List<GeneratedFile> ParseGeneratedFiles(string rawResponse)
    {
        var files = new List<GeneratedFile>();
        var lines = rawResponse.Split('\n');

        string? currentFilePath = null;
        var currentContent = new StringBuilder();
        bool inFile = false;

        foreach (var line in lines)
        {
            if (line.StartsWith("### FILE:"))
            {
                currentFilePath = line["### FILE:".Length..].Trim();
                currentContent.Clear();
                inFile = true;
            }
            else if (line.TrimStart().StartsWith("### END FILE") && inFile)
            {
                if (!string.IsNullOrEmpty(currentFilePath))
                {
                    files.Add(new GeneratedFile
                    {
                        FilePath = currentFilePath,
                        Content = currentContent.ToString().TrimEnd()
                    });
                }
                currentFilePath = null;
                currentContent.Clear();
                inFile = false;
            }
            else if (inFile)
            {
                currentContent.AppendLine(line);
            }
        }

        return files;
    }
}
