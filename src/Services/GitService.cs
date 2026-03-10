using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraCodeGenAutomation.Services;

public interface IGitService
{
    Task<PullRequestResult> CreatePullRequestAsync(JiraIssue issue, GeneratedCodeResult code, CancellationToken ct = default);
}

public class GitService : IGitService
{
    private readonly GitSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly ILogger<GitService> _logger;

    public GitService(
        IOptions<GitSettings> settings,
        IHttpClientFactory httpClientFactory,
        ILogger<GitService> logger)
    {
        _settings = settings.Value;
        _httpClient = httpClientFactory.CreateClient("git");
        _logger = logger;
    }

    public async Task<PullRequestResult> CreatePullRequestAsync(JiraIssue issue, GeneratedCodeResult code, CancellationToken ct = default)
    {
        return _settings.Provider.Equals("AzureDevOps", StringComparison.OrdinalIgnoreCase)
            ? await CreateAzureDevOpsPRAsync(issue, code, ct)
            : await CreateGitHubPRAsync(issue, code, ct);
    }

    // ── GitHub PR ───────────────────────────────────────────────────────────

    private async Task<PullRequestResult> CreateGitHubPRAsync(JiraIssue issue, GeneratedCodeResult code, CancellationToken ct)
    {
        try
        {
            var branchName = BuildBranchName(issue);
            var org = _settings.Organization;
            var repo = _settings.Repository;

            // Get default branch SHA
            var baseRef = await GetGitHubRefAsync(org, repo, _settings.DefaultBranch, ct);
            if (string.IsNullOrEmpty(baseRef))
                return new PullRequestResult { Success = false, ErrorMessage = "Could not get base branch SHA." };

            // Create feature branch
            await CreateGitHubBranchAsync(org, repo, branchName, baseRef, ct);

            // Commit all generated files
            foreach (var file in code.Files)
                await CommitFileToGitHubAsync(org, repo, branchName, file, ct);

            // Create PR
            var prBody = BuildPrDescription(issue, code);
            var prNumber = await CreateGitHubPullRequestAsync(org, repo, branchName, issue.Summary, prBody, ct);

            var prUrl = $"https://github.com/{org}/{repo}/pull/{prNumber}";
            return new PullRequestResult { Success = true, PullRequestUrl = prUrl, PullRequestNumber = prNumber };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create GitHub PR for {Key}.", issue.Key);
            return new PullRequestResult { Success = false, ErrorMessage = ex.Message };
        }
    }

    private async Task<string?> GetGitHubRefAsync(string org, string repo, string branch, CancellationToken ct)
    {
        var response = await _httpClient.GetAsync($"/repos/{org}/{repo}/git/refs/heads/{branch}", ct);
        if (!response.IsSuccessStatusCode) return null;
        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("object").GetProperty("sha").GetString();
    }

    private async Task CreateGitHubBranchAsync(string org, string repo, string branch, string sha, CancellationToken ct)
    {
        var body = JsonSerializer.Serialize(new { @ref = $"refs/heads/{branch}", sha });
        await _httpClient.PostAsync($"/repos/{org}/{repo}/git/refs",
            new StringContent(body, Encoding.UTF8, "application/json"), ct);
    }

    private async Task CommitFileToGitHubAsync(string org, string repo, string branch, GeneratedFile file, CancellationToken ct)
    {
        // Check if file exists to get SHA for update
        string? existingSha = null;
        var existing = await _httpClient.GetAsync($"/repos/{org}/{repo}/contents/{file.FilePath}?ref={branch}", ct);
        if (existing.IsSuccessStatusCode)
        {
            var existingJson = await existing.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(existingJson);
            existingSha = doc.RootElement.GetProperty("sha").GetString();
        }

        var contentBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(file.Content));
        var payload = new Dictionary<string, object?>
        {
            ["message"] = $"feat: {file.FilePath}",
            ["content"] = contentBase64,
            ["branch"] = branch
        };
        if (existingSha != null) payload["sha"] = existingSha;

        var body = JsonSerializer.Serialize(payload);
        var response = await _httpClient.PutAsync($"/repos/{org}/{repo}/contents/{file.FilePath}",
            new StringContent(body, Encoding.UTF8, "application/json"), ct);

        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("Failed to commit {Path}: {Status} {Err}", file.FilePath, response.StatusCode, err);
        }
    }

    private async Task<string> CreateGitHubPullRequestAsync(
        string org, string repo, string branch, string title, string body, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            title,
            body,
            head = branch,
            @base = _settings.DefaultBranch
        });

        var response = await _httpClient.PostAsync($"/repos/{org}/{repo}/pulls",
            new StringContent(payload, Encoding.UTF8, "application/json"), ct);

        // 422 = PR already exists for this branch — find and return it
        if (response.StatusCode == System.Net.HttpStatusCode.UnprocessableEntity)
        {
            var existing = await _httpClient.GetAsync(
                $"/repos/{org}/{repo}/pulls?head={org}:{branch}&state=open", ct);
            if (existing.IsSuccessStatusCode)
            {
                var existingJson = await existing.Content.ReadAsStringAsync(ct);
                using var existingDoc = JsonDocument.Parse(existingJson);
                var arr = existingDoc.RootElement;
                if (arr.GetArrayLength() > 0)
                    return arr[0].GetProperty("number").GetInt32().ToString();
            }
        }

        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("number").GetInt32().ToString();
    }

    // ── Azure DevOps PR ─────────────────────────────────────────────────────

    private async Task<PullRequestResult> CreateAzureDevOpsPRAsync(JiraIssue issue, GeneratedCodeResult code, CancellationToken ct)
    {
        try
        {
            var org = _settings.Organization;
            var project = _settings.AzureDevOpsProject ?? throw new InvalidOperationException("AzureDevOpsProject not configured.");
            var repo = _settings.Repository;
            var branchName = BuildBranchName(issue);

            // Get default branch ref
            var baseRef = await GetAzureDevOpsRefAsync(org, project, repo, _settings.DefaultBranch, ct);
            if (baseRef == null)
                return new PullRequestResult { Success = false, ErrorMessage = "Could not get base branch ref." };

            // Create feature branch
            await CreateAzureDevOpsBranchAsync(org, project, repo, branchName, baseRef, ct);

            // Push files
            await PushFilesToAzureDevOpsAsync(org, project, repo, branchName, code.Files, ct);

            // Create PR
            var prBody = BuildPrDescription(issue, code);
            var prId = await CreateAzureDevOpsPullRequestAsync(org, project, repo, branchName, issue.Summary, prBody, ct);
            var prUrl = $"https://dev.azure.com/{org}/{project}/_git/{repo}/pullrequest/{prId}";

            return new PullRequestResult { Success = true, PullRequestUrl = prUrl, PullRequestNumber = prId };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create Azure DevOps PR for {Key}.", issue.Key);
            return new PullRequestResult { Success = false, ErrorMessage = ex.Message };
        }
    }

    private async Task<string?> GetAzureDevOpsRefAsync(string org, string project, string repo, string branch, CancellationToken ct)
    {
        var response = await _httpClient.GetAsync(
            $"/{org}/{project}/_apis/git/repositories/{repo}/refs?filter=heads/{branch}&api-version=7.1", ct);
        if (!response.IsSuccessStatusCode) return null;
        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        var values = doc.RootElement.GetProperty("value");
        if (values.GetArrayLength() == 0) return null;
        return values[0].GetProperty("objectId").GetString();
    }

    private async Task CreateAzureDevOpsBranchAsync(string org, string project, string repo,
        string branch, string baseRef, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new[]
        {
            new { name = $"refs/heads/{branch}", newObjectId = baseRef, oldObjectId = "0000000000000000000000000000000000000000" }
        });
        await _httpClient.PostAsync(
            $"/{org}/{project}/_apis/git/repositories/{repo}/refs?api-version=7.1",
            new StringContent(payload, Encoding.UTF8, "application/json"), ct);
    }

    private async Task PushFilesToAzureDevOpsAsync(string org, string project, string repo,
        string branch, List<GeneratedFile> files, CancellationToken ct)
    {
        // Get branch tip
        var tip = await GetAzureDevOpsRefAsync(org, project, repo, branch, ct);

        var changes = files.Select(f => new
        {
            changeType = "add",
            item = new { path = $"/{f.FilePath}" },
            newContent = new { content = f.Content, contentType = "rawText" }
        }).ToArray<object>();

        var payload = JsonSerializer.Serialize(new
        {
            refUpdates = new[] { new { name = $"refs/heads/{branch}", oldObjectId = tip ?? "0000000000000000000000000000000000000000" } },
            commits = new[]
            {
                new
                {
                    comment = $"feat: AI-generated code",
                    changes
                }
            }
        });

        var response = await _httpClient.PostAsync(
            $"/{org}/{project}/_apis/git/repositories/{repo}/pushes?api-version=7.1",
            new StringContent(payload, Encoding.UTF8, "application/json"), ct);

        if (!response.IsSuccessStatusCode)
        {
            var err = await response.Content.ReadAsStringAsync(ct);
            _logger.LogWarning("Azure DevOps push failed: {Status} {Err}", response.StatusCode, err);
        }
    }

    private async Task<string> CreateAzureDevOpsPullRequestAsync(string org, string project, string repo,
        string branch, string title, string description, CancellationToken ct)
    {
        var payload = JsonSerializer.Serialize(new
        {
            title,
            description,
            sourceRefName = $"refs/heads/{branch}",
            targetRefName = $"refs/heads/{_settings.DefaultBranch}"
        });

        var response = await _httpClient.PostAsync(
            $"/{org}/{project}/_apis/git/repositories/{repo}/pullrequests?api-version=7.1",
            new StringContent(payload, Encoding.UTF8, "application/json"), ct);
        response.EnsureSuccessStatusCode();

        var json = await response.Content.ReadAsStringAsync(ct);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.GetProperty("pullRequestId").GetInt32().ToString();
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private string BuildBranchName(JiraIssue issue)
    {
        var slug = issue.Summary
            .ToLowerInvariant()
            .Replace(' ', '-')
            .Where(c => char.IsLetterOrDigit(c) || c == '-')
            .Take(50)
            .ToArray();

        return $"{_settings.BranchPrefix}{issue.Key}-{new string(slug)}";
    }

    private static string BuildPrDescription(JiraIssue issue, GeneratedCodeResult code)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"## {issue.Key}: {issue.Summary}");
        sb.AppendLine();
        if (!string.IsNullOrEmpty(issue.Description))
        {
            sb.AppendLine("### Story Description");
            sb.AppendLine(issue.Description);
            sb.AppendLine();
        }

        sb.AppendLine("### Architecture Plan");
        sb.AppendLine(code.ArchitecturePlan);
        sb.AppendLine();

        sb.AppendLine("### Generated Files");
        foreach (var file in code.Files)
            sb.AppendLine($"- `{file.FilePath}`");
        sb.AppendLine();

        sb.AppendLine("---");
        sb.AppendLine("*This PR was auto-generated by the Jira Code Generation Pipeline.*");

        return sb.ToString();
    }
}
