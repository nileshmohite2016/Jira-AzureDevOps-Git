using System.Text;
using System.Text.Json;
using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraCodeGenAutomation.Services.MCP;

public interface IMcpContextBuilder
{
    Task<McpContext> BuildContextAsync(JiraIssue issue, CancellationToken ct = default);
}

public class McpContextBuilder : IMcpContextBuilder
{
    private readonly IMcpClientService _mcpClient;
    private readonly McpSettings _mcpSettings;
    private readonly GitSettings _gitSettings;
    private readonly ILogger<McpContextBuilder> _logger;

    public McpContextBuilder(
        IMcpClientService mcpClient,
        IOptions<McpSettings> mcpSettings,
        IOptions<GitSettings> gitSettings,
        ILogger<McpContextBuilder> logger)
    {
        _mcpClient = mcpClient;
        _mcpSettings = mcpSettings.Value;
        _gitSettings = gitSettings.Value;
        _logger = logger;
    }

    public async Task<McpContext> BuildContextAsync(JiraIssue issue, CancellationToken ct = default)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var context = new McpContext();
        var settings = _mcpSettings.ContextGathering;

        // Run independent gathering tasks in parallel
        var tasks = new List<Task>();

        Task<string?>? repoStructureTask = null;
        Task<List<CodeSample>>? codePatternsTask = null;
        Task<List<RelatedIssue>>? relatedIssuesTask = null;
        Task<List<RelatedIssue>>? sprintIssuesTask = null;

        if (settings.FetchRepoStructure && _mcpClient.IsServerConnected("github"))
        {
            repoStructureTask = FetchRepoStructureAsync(ct);
            tasks.Add(repoStructureTask);
        }

        if (settings.FetchExistingPatterns && _mcpClient.IsServerConnected("github"))
        {
            codePatternsTask = FetchCodePatternsAsync(issue, settings.MaxCodeSamples, ct);
            tasks.Add(codePatternsTask);
        }

        if (settings.FetchRelatedJiraIssues &&
            (_mcpClient.IsServerConnected("jira") || _mcpClient.IsServerConnected("jira-local")))
        {
            relatedIssuesTask = FetchRelatedJiraIssuesAsync(issue, settings.MaxRelatedIssues, ct);
            tasks.Add(relatedIssuesTask);
            sprintIssuesTask = FetchSprintIssuesAsync(issue, ct);
            tasks.Add(sprintIssuesTask);
        }

        await Task.WhenAll(tasks);

        context.RepoStructure = repoStructureTask?.Result;
        context.ExistingPatterns = codePatternsTask?.Result ?? [];
        context.RelatedIssues = relatedIssuesTask?.Result ?? [];
        context.ToolCallsMade = tasks.Count;

        // Detect conventions from code samples
        if (context.ExistingPatterns.Any())
            context.ProjectConventions = DetectConventions(context.ExistingPatterns);

        // Build the prompt text (respecting token budget)
        context.ContextPromptText = BuildPromptText(context, settings.MaxContextTokens);
        context.TokenEstimate = EstimateTokens(context.ContextPromptText);

        sw.Stop();
        context.GatheringDuration = sw.Elapsed;

        _logger.LogInformation(
            "MCP context built in {Ms}ms: repo={HasRepo}, patterns={Patterns}, related={Related}, tokens~{Tokens}",
            sw.ElapsedMilliseconds,
            context.RepoStructure != null,
            context.ExistingPatterns.Count,
            context.RelatedIssues.Count,
            context.TokenEstimate);

        return context;
    }

    // ── Step 1: Repo File Tree ──────────────────────────────────────────────

    private async Task<string?> FetchRepoStructureAsync(CancellationToken ct)
    {
        try
        {
            var org = _gitSettings.Organization;
            var repo = _gitSettings.Repository;
            var branch = _gitSettings.DefaultBranch;

            // get_file_contents on a directory path returns a JSON array of entries
            var result = await _mcpClient.CallToolAsync("github", "get_file_contents", new()
            {
                ["owner"] = org,
                ["repo"] = repo,
                ["path"] = "",
                ["branch"] = branch
            }, ct);

            if (string.IsNullOrWhiteSpace(result)) return null;

            // Convert JSON directory listing to a readable tree string
            try
            {
                using var doc = JsonDocument.Parse(result);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    var sb = new StringBuilder();
                    foreach (var entry in doc.RootElement.EnumerateArray())
                    {
                        var name = entry.TryGetProperty("name", out var n) ? n.GetString() : null;
                        var type = entry.TryGetProperty("type", out var t) ? t.GetString() : null;
                        if (name != null)
                            sb.AppendLine(type == "dir" ? $"{name}/" : name);
                    }
                    return sb.Length > 0 ? sb.ToString() : null;
                }
            }
            catch { /* fall through to raw result */ }

            return result;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch repo structure.");
            return null;
        }
    }

    // ── Step 2 + 3: Search for Similar Code and Fetch Files ────────────────

    private async Task<List<CodeSample>> FetchCodePatternsAsync(JiraIssue issue, int maxSamples, CancellationToken ct)
    {
        var samples = new List<CodeSample>();
        var org = _gitSettings.Organization;
        var repo = _gitSettings.Repository;
        var repoFull = $"{org}/{repo}";

        try
        {
            // Extract keywords from story summary for code search
            var keywords = ExtractSearchKeywords(issue.Summary);

            // Search 1: general code search
            var codeSearchResult = await _mcpClient.CallToolAsync("github", "search_code", new()
            {
                ["query"] = $"{keywords} repo:{repoFull}",
                ["repo"] = repoFull
            }, ct);

            // Search 2: interface search
            var interfaceKeyword = ExtractDomainNoun(issue.Summary);
            var interfaceSearchResult = await _mcpClient.CallToolAsync("github", "search_code", new()
            {
                ["query"] = $"interface I{interfaceKeyword}Service repo:{repoFull}",
                ["repo"] = repoFull
            }, ct);

            // Parse file paths from search results and fetch content
            var filePaths = ParseFilePathsFromSearchResult(codeSearchResult)
                .Concat(ParseFilePathsFromSearchResult(interfaceSearchResult))
                .Distinct()
                .Take(maxSamples)
                .ToList();

            var fetchTasks = filePaths.Select(path => FetchFileContentAsync(org, repo, path, ct));
            var contents = await Task.WhenAll(fetchTasks);

            for (int i = 0; i < filePaths.Count; i++)
            {
                if (!string.IsNullOrEmpty(contents[i]))
                {
                    samples.Add(new CodeSample
                    {
                        FilePath = filePaths[i],
                        Content = TruncateCode(contents[i], maxLines: 150),
                        Relevance = "Found via code search"
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch code patterns.");
        }

        return samples;
    }

    private async Task<string> FetchFileContentAsync(string org, string repo, string path, CancellationToken ct)
    {
        try
        {
            return await _mcpClient.CallToolAsync("github", "get_file_contents", new()
            {
                ["owner"] = org,
                ["repo"] = repo,
                ["path"] = path
            }, ct);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch file '{Path}'.", path);
            return string.Empty;
        }
    }

    // ── Step 4: Related Jira Issues ─────────────────────────────────────────

    private async Task<List<RelatedIssue>> FetchRelatedJiraIssuesAsync(JiraIssue issue, int max, CancellationToken ct)
    {
        var issues = new List<RelatedIssue>();
        try
        {
            var serverName = _mcpClient.IsServerConnected("jira") ? "jira" : "jira-local";
            var components = issue.Components.Any()
                ? $"component in ({string.Join(",", issue.Components.Select(c => $"\"{c}\""))})"
                : string.Empty;
            var labels = issue.Labels.Any()
                ? $"labels in ({string.Join(",", issue.Labels.Select(l => $"\"{l}\""))})"
                : string.Empty;

            var conditions = new List<string> { $"project = {issue.ProjectKey}", "status != Done" };
            if (!string.IsNullOrEmpty(components)) conditions.Add(components);
            if (!string.IsNullOrEmpty(labels)) conditions.Add(labels);

            var jql = string.Join(" AND ", conditions) + " ORDER BY updated DESC";

            var result = await _mcpClient.CallToolAsync(serverName, "jira_search", new()
            {
                ["jql"] = jql,
                ["limit"] = max
            }, ct);

            issues = ParseJiraSearchResults(result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch related Jira issues.");
        }
        return issues;
    }

    // ── Step 5: Sprint Issues ───────────────────────────────────────────────

    private async Task<List<RelatedIssue>> FetchSprintIssuesAsync(JiraIssue issue, CancellationToken ct)
    {
        var issues = new List<RelatedIssue>();
        try
        {
            var serverName = _mcpClient.IsServerConnected("jira") ? "jira" : "jira-local";
            var jql = $"sprint in openSprints() AND project = {issue.ProjectKey} ORDER BY updated DESC";

            var result = await _mcpClient.CallToolAsync(serverName, "jira_search", new()
            {
                ["jql"] = jql,
                ["limit"] = 10
            }, ct);

            issues = ParseJiraSearchResults(result);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to fetch sprint issues.");
        }
        return issues;
    }

    // ── Prompt Assembly ─────────────────────────────────────────────────────

    private string BuildPromptText(McpContext context, int maxTokens)
    {
        var sb = new StringBuilder();
        var budgetChars = maxTokens * 4; // ~4 chars per token
        var used = 0;

        sb.AppendLine("=== CODEBASE CONTEXT (gathered via MCP) ===");
        sb.AppendLine();

        // Repo structure (priority 1, ~500 tokens = 2000 chars)
        if (!string.IsNullOrEmpty(context.RepoStructure))
        {
            var section = BuildRepoStructureSection(context.RepoStructure);
            if (used + section.Length < budgetChars * 0.5)
            {
                sb.Append(section);
                used += section.Length;
            }
        }

        // Existing code patterns (priority 2, ~2000 tokens = 8000 chars)
        if (context.ExistingPatterns.Any())
        {
            sb.AppendLine("## Existing Code Patterns");
            sb.AppendLine("The following existing implementations show the project's conventions:");
            sb.AppendLine();

            foreach (var sample in context.ExistingPatterns)
            {
                var sampleText = $"### File: {sample.FilePath}\n```csharp\n{sample.Content}\n```\n\n";
                if (used + sampleText.Length > budgetChars * 0.85)
                {
                    sb.AppendLine("... (additional files truncated for token budget) ...");
                    break;
                }
                sb.Append(sampleText);
                used += sampleText.Length;
            }
        }

        // Related Jira issues (priority 3, ~1000 tokens = 4000 chars)
        if (context.RelatedIssues.Any())
        {
            var section = BuildRelatedIssuesSection(context.RelatedIssues);
            if (used + section.Length < budgetChars * 0.95)
            {
                sb.Append(section);
                used += section.Length;
            }
        }

        // Detected conventions (priority 4)
        if (!string.IsNullOrEmpty(context.ProjectConventions))
        {
            var section = $"## Detected Conventions\n{context.ProjectConventions}\n\n";
            if (used + section.Length < budgetChars)
                sb.Append(section);
        }

        sb.AppendLine("=== END CODEBASE CONTEXT ===");
        sb.AppendLine();
        sb.AppendLine("IMPORTANT: Follow the patterns shown above. Match naming conventions,");
        sb.AppendLine("folder structure, and architectural decisions from the existing codebase.");

        return sb.ToString();
    }

    private static string BuildRepoStructureSection(string tree)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Repository Structure");
        sb.AppendLine("```");

        // Limit tree output to first 80 lines
        var lines = tree.Split('\n').Take(80);
        sb.AppendLine(string.Join('\n', lines));
        if (tree.Split('\n').Length > 80)
            sb.AppendLine("... (truncated)");

        sb.AppendLine("```");
        sb.AppendLine();
        return sb.ToString();
    }

    private static string BuildRelatedIssuesSection(List<RelatedIssue> issues)
    {
        var sb = new StringBuilder();
        sb.AppendLine("## Related Jira Stories");
        foreach (var issue in issues.Take(5))
            sb.AppendLine($"- {issue.Key}: {issue.Summary} [{issue.Status}]");
        sb.AppendLine();
        return sb.ToString();
    }

    private static string DetectConventions(List<CodeSample> samples)
    {
        var conventions = new List<string>();

        var allContent = string.Join("\n", samples.Select(s => s.Content));

        if (allContent.Contains("IRepository<")) conventions.Add("- Repository pattern with IRepository<T> base");
        if (allContent.Contains("BaseApiController") || allContent.Contains(": ControllerBase"))
            conventions.Add("- Controllers inherit from ControllerBase (or BaseApiController)");
        if (allContent.Contains("ILogger<")) conventions.Add("- Services use ILogger<T> constructor injection");
        if (allContent.Contains("Result<") || allContent.Contains("Result.Success"))
            conventions.Add("- Response wrapper: Result<T> with Success/Failure pattern");
        if (allContent.Contains("IOptions<")) conventions.Add("- Configuration via IOptions<T> pattern");
        if (allContent.Contains("CancellationToken")) conventions.Add("- All async methods accept CancellationToken");

        return conventions.Any() ? string.Join("\n", conventions) : string.Empty;
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static string ExtractSearchKeywords(string summary)
    {
        var stopWords = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "a", "an", "the", "as", "to", "in", "of", "for", "and", "or",
            "add", "create", "implement", "update", "fix", "build", "make", "allow"
        };

        return string.Join(" ", summary
            .Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Where(w => w.Length > 2 && !stopWords.Contains(w))
            .Take(5));
    }

    private static string ExtractDomainNoun(string summary)
    {
        var words = summary.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Return the first capitalized noun or the first meaningful word
        return words.FirstOrDefault(w => char.IsUpper(w[0]) && w.Length > 3)
            ?? words.FirstOrDefault(w => w.Length > 3)
            ?? "Domain";
    }

    private static List<string> ParseFilePathsFromSearchResult(string searchResult)
    {
        if (string.IsNullOrWhiteSpace(searchResult)) return [];

        var paths = new List<string>();

        // Try JSON format: GitHub search_code returns [{path, repository...}, ...]
        try
        {
            using var doc = JsonDocument.Parse(searchResult);
            var root = doc.RootElement;
            var arr = root.ValueKind == JsonValueKind.Array ? root
                : root.TryGetProperty("items", out var items) ? items
                : root.TryGetProperty("files", out var files) ? files
                : default;

            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    if (item.TryGetProperty("path", out var p) && p.GetString() is string path
                        && path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                        paths.Add(path);
                }
                return paths.Distinct().Take(5).ToList();
            }
        }
        catch { /* not JSON, fall through */ }

        // Plain text fallback: lines containing .cs paths
        return searchResult
            .Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Where(line => line.Contains('/') && (line.TrimEnd().EndsWith(".cs") || line.Contains(".cs:")))
            .Select(line => { var c = line.IndexOf(':'); return c > 0 ? line[..c].Trim() : line.Trim(); })
            .Where(p => p.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
            .Distinct()
            .Take(5)
            .ToList();
    }

    private static List<RelatedIssue> ParseJiraSearchResults(string result)
    {
        if (string.IsNullOrWhiteSpace(result)) return [];

        var issues = new List<RelatedIssue>();

        // mcp-atlassian returns: { issues: [{key, summary, status: {name}, ...}] }
        // fields are directly on the issue object (not nested under "fields")
        try
        {
            using var doc = JsonDocument.Parse(result);
            var root = doc.RootElement;
            var arr = root.TryGetProperty("issues", out var iss) ? iss
                : root.ValueKind == JsonValueKind.Array ? root
                : default;

            if (arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in arr.EnumerateArray())
                {
                    var key = item.TryGetProperty("key", out var k) ? k.GetString() : null;
                    if (string.IsNullOrEmpty(key)) continue;

                    // mcp-atlassian: summary is directly on item
                    var summary = item.TryGetProperty("summary", out var s) ? s.GetString() : null;

                    // mcp-atlassian: status is {name, category, color}
                    string? status = null;
                    if (item.TryGetProperty("status", out var st))
                        status = st.TryGetProperty("name", out var stn) ? stn.GetString() : null;

                    issues.Add(new RelatedIssue
                    {
                        Key = key,
                        Summary = summary ?? "(no summary)",
                        Status = status ?? "Unknown"
                    });
                }
                return issues;
            }
        }
        catch { /* not JSON, fall through */ }

        // Plain text fallback: "PROJ-123: Summary [Status]"
        foreach (var line in result.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var match = System.Text.RegularExpressions.Regex.Match(
                line, @"^([A-Z]+-\d+)[:\s]+(.+?)(?:\s+\[(.+?)\])?$");
            if (match.Success)
                issues.Add(new RelatedIssue
                {
                    Key = match.Groups[1].Value,
                    Summary = match.Groups[2].Value.Trim(),
                    Status = match.Groups[3].Success ? match.Groups[3].Value : "Unknown"
                });
        }
        return issues;
    }

    private static string TruncateCode(string code, int maxLines)
    {
        var lines = code.Split('\n');
        if (lines.Length <= maxLines) return code;
        return string.Join('\n', lines.Take(maxLines)) + $"\n... ({lines.Length - maxLines} more lines truncated)";
    }

    private static int EstimateTokens(string text) => text.Length / 4;
}
