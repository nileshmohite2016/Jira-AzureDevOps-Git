using JiraCodeGenAutomation.Configuration;
using JiraCodeGenAutomation.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;

namespace JiraCodeGenAutomation.Services.MCP;

public interface IMcpOrchestrator
{
    bool IsEnabled { get; }
    Task InitializeAsync(CancellationToken ct = default);
    Task<McpContext> GatherContextAsync(JiraIssue issue, CancellationToken ct = default);
    McpServerStatus[] GetServerStatuses();
    List<object> GetAnthropicMcpServerConfigs();
    Task<IList<McpClientTool>> ListToolsAsync(string serverName, CancellationToken ct = default);
    Task<string> CallToolRawAsync(string serverName, string toolName, Dictionary<string, object?> args, CancellationToken ct = default);
}

public class McpOrchestrator : IMcpOrchestrator
{
    private readonly IMcpClientService _clientService;
    private readonly IMcpContextBuilder _contextBuilder;
    private readonly McpSettings _settings;
    private readonly ILogger<McpOrchestrator> _logger;

    public bool IsEnabled => _settings.Enabled;

    public McpOrchestrator(
        IMcpClientService clientService,
        IMcpContextBuilder contextBuilder,
        IOptions<McpSettings> settings,
        ILogger<McpOrchestrator> logger)
    {
        _clientService = clientService;
        _contextBuilder = contextBuilder;
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            _logger.LogInformation("MCP is disabled. Skipping initialization.");
            return;
        }

        _logger.LogInformation("Initializing MCP connections...");
        await _clientService.InitializeAsync(ct);
        _logger.LogInformation("MCP initialization complete.");
    }

    public async Task<McpContext> GatherContextAsync(JiraIssue issue, CancellationToken ct = default)
    {
        if (!IsEnabled)
        {
            return new McpContext
            {
                ContextPromptText = string.Empty,
                Errors = ["MCP is disabled"]
            };
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(_settings.TimeoutSeconds));

        try
        {
            _logger.LogInformation("Gathering MCP context for issue {Key}...", issue.Key);
            var context = await _contextBuilder.BuildContextAsync(issue, timeoutCts.Token);
            return context;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("MCP context gathering timed out after {Seconds}s for issue {Key}.",
                _settings.TimeoutSeconds, issue.Key);
            return new McpContext
            {
                ContextPromptText = string.Empty,
                Errors = [$"MCP context gathering timed out after {_settings.TimeoutSeconds}s"]
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Unexpected error during MCP context gathering for issue {Key}.", issue.Key);
            return new McpContext
            {
                ContextPromptText = string.Empty,
                Errors = [$"MCP error: {ex.Message}"]
            };
        }
    }

    public Task<IList<McpClientTool>> ListToolsAsync(string serverName, CancellationToken ct = default) =>
        _clientService.ListToolsAsync(serverName, ct);

    public Task<string> CallToolRawAsync(string serverName, string toolName, Dictionary<string, object?> args, CancellationToken ct = default) =>
        _clientService.CallToolAsync(serverName, toolName, args, ct);

    public McpServerStatus[] GetServerStatuses()
    {
        var statuses = new List<McpServerStatus>();
        var connectionStatuses = _clientService.GetConnectionStatuses();

        foreach (var (key, config) in _settings.Servers)
        {
            connectionStatuses.TryGetValue(key, out var connected);
            statuses.Add(new McpServerStatus
            {
                ServerName = config.Name,
                Connected = connected,
                ToolCount = 0, // Populated lazily to avoid blocking
                LastChecked = DateTimeOffset.UtcNow
            });
        }

        return [.. statuses];
    }

    /// <summary>
    /// Returns mcp_servers array for the Anthropic API (Approach B).
    /// Only includes SSE servers that are accessible via URL.
    /// </summary>
    public List<object> GetAnthropicMcpServerConfigs()
    {
        var configs = new List<object>();

        foreach (var (key, config) in _settings.Servers)
        {
            if (!config.Enabled || config.Transport != McpTransportType.Sse || string.IsNullOrEmpty(config.Url))
                continue;

            var serverConfig = new Dictionary<string, object>
            {
                ["type"] = "url",
                ["url"] = config.Url,
                ["name"] = key
            };

            if (!string.IsNullOrEmpty(config.AuthToken))
            {
                serverConfig["authorization_token"] = config.AuthToken;
            }

            configs.Add(serverConfig);
        }

        return configs;
    }
}
