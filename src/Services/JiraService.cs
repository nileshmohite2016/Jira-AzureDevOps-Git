using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JiraCodeGenAutomation.Services;

public interface IJiraService
{
    Task<JiraIssue?> GetIssueAsync(string issueKey, CancellationToken ct = default);
    Task AddCommentAsync(string issueKey, string comment, CancellationToken ct = default);
}

public class JiraService : IJiraService
{
    private readonly JiraSettings _settings;
    private readonly HttpClient _httpClient;
    private readonly ILogger<JiraService> _logger;

    public JiraService(
        IOptions<JiraSettings> settings,
        IHttpClientFactory httpClientFactory,
        ILogger<JiraService> logger)
    {
        _settings = settings.Value;
        _httpClient = httpClientFactory.CreateClient("jira");
        _logger = logger;
    }

    public async Task<JiraIssue?> GetIssueAsync(string issueKey, CancellationToken ct = default)
    {
        try
        {
            var response = await _httpClient.GetAsync($"/rest/api/3/issue/{issueKey}?expand=renderedFields,names", ct);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarning("Jira returned {Status} for issue {Key}.", response.StatusCode, issueKey);
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(ct);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            var fields = root.GetProperty("fields");

            var issue = new JiraIssue
            {
                Key = root.GetProperty("key").GetString() ?? issueKey,
                ProjectKey = _settings.ProjectKey,
                Summary = GetString(fields, "summary") ?? string.Empty,
                IssueType = fields.TryGetProperty("issuetype", out var it) && it.TryGetProperty("name", out var itn)
                    ? itn.GetString() ?? string.Empty : string.Empty,
                Status = fields.TryGetProperty("status", out var st) && st.TryGetProperty("name", out var stn)
                    ? stn.GetString() ?? string.Empty : string.Empty,
                Priority = fields.TryGetProperty("priority", out var pr) && pr.TryGetProperty("name", out var prn)
                    ? prn.GetString() : null,
                Assignee = fields.TryGetProperty("assignee", out var ass) && ass.ValueKind != JsonValueKind.Null
                    && ass.TryGetProperty("displayName", out var dn) ? dn.GetString() : null,
                Reporter = fields.TryGetProperty("reporter", out var rep) && rep.ValueKind != JsonValueKind.Null
                    && rep.TryGetProperty("displayName", out var rdn) ? rdn.GetString() : null,
                Description = ExtractDescription(fields),
                Labels = ExtractStringArray(fields, "labels"),
                Components = ExtractComponentNames(fields)
            };

            // Epic link
            if (fields.TryGetProperty("parent", out var parent) && parent.ValueKind != JsonValueKind.Null)
                issue.EpicKey = GetString(parent, "key");

            return issue;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to fetch Jira issue {Key}.", issueKey);
            return null;
        }
    }

    public async Task AddCommentAsync(string issueKey, string comment, CancellationToken ct = default)
    {
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                body = new
                {
                    type = "doc",
                    version = 1,
                    content = new[]
                    {
                        new
                        {
                            type = "paragraph",
                            content = new[] { new { type = "text", text = comment } }
                        }
                    }
                }
            });

            var response = await _httpClient.PostAsync(
                $"/rest/api/3/issue/{issueKey}/comment",
                new StringContent(body, Encoding.UTF8, "application/json"),
                ct);

            if (!response.IsSuccessStatusCode)
                _logger.LogWarning("Failed to add comment to {Key}: {Status}", issueKey, response.StatusCode);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to add comment to {Key}.", issueKey);
        }
    }

    private static string? ExtractDescription(JsonElement fields)
    {
        if (!fields.TryGetProperty("description", out var desc) || desc.ValueKind == JsonValueKind.Null)
            return null;

        if (desc.ValueKind == JsonValueKind.String)
            return desc.GetString();

        // Atlassian Document Format
        if (desc.TryGetProperty("content", out var content))
            return ExtractTextFromAdf(content);

        return null;
    }

    private static string ExtractTextFromAdf(JsonElement content)
    {
        var sb = new StringBuilder();
        foreach (var node in content.EnumerateArray())
        {
            if (node.TryGetProperty("text", out var text))
                sb.Append(text.GetString());
            if (node.TryGetProperty("content", out var children))
                sb.Append(ExtractTextFromAdf(children));
            sb.AppendLine();
        }
        return sb.ToString().Trim();
    }

    private static List<string> ExtractStringArray(JsonElement fields, string propertyName)
    {
        if (!fields.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return [.. arr.EnumerateArray()
            .Where(e => e.ValueKind == JsonValueKind.String)
            .Select(e => e.GetString()!)
            .Where(s => !string.IsNullOrEmpty(s))];
    }

    private static List<string> ExtractComponentNames(JsonElement fields)
    {
        if (!fields.TryGetProperty("components", out var arr) || arr.ValueKind != JsonValueKind.Array)
            return [];
        return [.. arr.EnumerateArray()
            .Where(e => e.TryGetProperty("name", out _))
            .Select(e => e.GetProperty("name").GetString()!)
            .Where(s => !string.IsNullOrEmpty(s))];
    }

    private static string? GetString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var prop) && prop.ValueKind != JsonValueKind.Null
            ? prop.GetString()
            : null;
}
