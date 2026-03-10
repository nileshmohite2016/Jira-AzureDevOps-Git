using JiraCodeGenAutomation.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol.Transport;

namespace JiraCodeGenAutomation.Services.MCP;

public interface IMcpClientService : IAsyncDisposable
{
    Task InitializeAsync(CancellationToken ct = default);
    Task<IList<McpClientTool>> ListToolsAsync(string serverName, CancellationToken ct = default);
    Task<string> CallToolAsync(string serverName, string toolName, Dictionary<string, object?> arguments, CancellationToken ct = default);
    bool IsServerConnected(string serverName);
    IReadOnlyDictionary<string, bool> GetConnectionStatuses();
    Task<int> GetToolCountAsync(string serverName, CancellationToken ct = default);
}

public class McpClientService : IMcpClientService
{
    private readonly McpSettings _settings;
    private readonly ILogger<McpClientService> _logger;
    private readonly Dictionary<string, IMcpClient> _clients = new();
    private readonly Dictionary<string, int> _failureCounts = new();
    private readonly Dictionary<string, DateTimeOffset> _circuitOpenedAt = new();
    private const int CircuitBreakerThreshold = 3;
    private static readonly TimeSpan CircuitBreakerCooldown = TimeSpan.FromMinutes(5);
    private bool _initialized;

    public McpClientService(IOptions<McpSettings> settings, ILogger<McpClientService> logger)
    {
        _settings = settings.Value;
        _logger = logger;
    }

    public async Task InitializeAsync(CancellationToken ct = default)
    {
        if (_initialized) return;

        var enabledServers = _settings.Servers
            .Where(kvp => kvp.Value.Enabled)
            .ToList();

        if (!enabledServers.Any())
        {
            _logger.LogInformation("No MCP servers configured or enabled.");
            _initialized = true;
            return;
        }

        var tasks = enabledServers.Select(kvp => ConnectServerAsync(kvp.Key, kvp.Value, ct));
        await Task.WhenAll(tasks);
        _initialized = true;

        _logger.LogInformation("MCP initialization complete. Connected: {Count}/{Total} servers.",
            _clients.Count, enabledServers.Count);
    }

    private async Task ConnectServerAsync(string key, McpServerConfig config, CancellationToken ct)
    {
        try
        {
            _logger.LogInformation("Connecting to MCP server '{Name}' ({Transport})...", config.Name, config.Transport);

            IMcpClient client = config.Transport switch
            {
                McpTransportType.Sse => await CreateSseClientAsync(config, ct),
                McpTransportType.Stdio => await CreateStdioClientAsync(config, ct),
                _ => throw new InvalidOperationException($"Unknown transport: {config.Transport}")
            };

            _clients[key] = client;
            _failureCounts[key] = 0;

            var tools = await client.ListToolsAsync(cancellationToken: ct);
            _logger.LogInformation("  Connected to '{Name}': {Count} tools available.", config.Name, tools.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to connect to MCP server '{Name}'. It will be skipped.", config.Name);
        }
    }

    private async Task<IMcpClient> CreateSseClientAsync(McpServerConfig config, CancellationToken ct)
    {
        var options = new SseClientTransportOptions
        {
            Endpoint = new Uri(config.Url ?? throw new InvalidOperationException($"URL required for SSE transport on server '{config.Name}'")),
            Name = config.Name,
            AdditionalHeaders = string.IsNullOrEmpty(config.AuthToken)
                ? null
                : new Dictionary<string, string> { ["Authorization"] = $"Bearer {config.AuthToken}" }
        };

        var transport = new SseClientTransport(options);
        return await McpClientFactory.CreateAsync(transport, cancellationToken: ct);
    }

    private async Task<IMcpClient> CreateStdioClientAsync(McpServerConfig config, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(config.Command))
            throw new InvalidOperationException($"Command required for Stdio transport on server '{config.Name}'");

        var options = new StdioClientTransportOptions
        {
            Name = config.Name,
            Command = config.Command,
            Arguments = config.Arguments,
            EnvironmentVariables = config.EnvironmentVariables
        };

        var transport = new StdioClientTransport(options);
        return await McpClientFactory.CreateAsync(transport, cancellationToken: ct);
    }

    public async Task<IList<McpClientTool>> ListToolsAsync(string serverName, CancellationToken ct = default)
    {
        if (!TryGetClient(serverName, out var client))
            return [];

        try
        {
            return await client!.ListToolsAsync(cancellationToken: ct);
        }
        catch (Exception ex)
        {
            RecordFailure(serverName);
            _logger.LogWarning(ex, "Failed to list tools on server '{Server}'.", serverName);
            return [];
        }
    }

    public async Task<string> CallToolAsync(string serverName, string toolName, Dictionary<string, object?> arguments, CancellationToken ct = default)
    {
        if (!TryGetClient(serverName, out var client))
            return string.Empty;

        var sw = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            var result = await client!.CallToolAsync(toolName, arguments, cancellationToken: ct);
            sw.Stop();

            var text = string.Join("\n", result.Content
                .Where(c => c.Type == "text")
                .Select(c => c.Text ?? string.Empty));

            _logger.LogDebug("MCP [{Server}].{Tool} completed in {Ms}ms, result: {Chars} chars.",
                serverName, toolName, sw.ElapsedMilliseconds, text.Length);

            _failureCounts[serverName] = 0;
            return text;
        }
        catch (Exception ex)
        {
            sw.Stop();
            RecordFailure(serverName);
            _logger.LogWarning(ex, "MCP [{Server}].{Tool} failed after {Ms}ms.",
                serverName, toolName, sw.ElapsedMilliseconds);
            return string.Empty;
        }
    }

    public bool IsServerConnected(string serverName) => _clients.ContainsKey(serverName);

    public IReadOnlyDictionary<string, bool> GetConnectionStatuses() =>
        _settings.Servers.ToDictionary(
            kvp => kvp.Key,
            kvp => _clients.ContainsKey(kvp.Key));

    public async Task<int> GetToolCountAsync(string serverName, CancellationToken ct = default)
    {
        var tools = await ListToolsAsync(serverName, ct);
        return tools.Count;
    }

    private bool TryGetClient(string serverName, out IMcpClient? client)
    {
        client = null;

        if (IsCircuitOpen(serverName))
        {
            _logger.LogDebug("Circuit breaker open for server '{Server}', skipping.", serverName);
            return false;
        }

        if (!_clients.TryGetValue(serverName, out client))
        {
            _logger.LogDebug("Server '{Server}' not connected.", serverName);
            return false;
        }

        return true;
    }

    private bool IsCircuitOpen(string serverName)
    {
        if (!_circuitOpenedAt.TryGetValue(serverName, out var openedAt))
            return false;

        if (DateTimeOffset.UtcNow - openedAt > CircuitBreakerCooldown)
        {
            _circuitOpenedAt.Remove(serverName);
            _failureCounts[serverName] = 0;
            _logger.LogInformation("Circuit breaker reset for server '{Server}'.", serverName);
            return false;
        }

        return true;
    }

    private void RecordFailure(string serverName)
    {
        _failureCounts.TryGetValue(serverName, out var count);
        _failureCounts[serverName] = count + 1;

        if (_failureCounts[serverName] >= CircuitBreakerThreshold && !_circuitOpenedAt.ContainsKey(serverName))
        {
            _circuitOpenedAt[serverName] = DateTimeOffset.UtcNow;
            _logger.LogWarning("Circuit breaker opened for server '{Server}' after {Count} consecutive failures. Will retry in {Minutes} minutes.",
                serverName, CircuitBreakerThreshold, CircuitBreakerCooldown.TotalMinutes);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var (key, client) in _clients)
        {
            try
            {
                await client.DisposeAsync();
                _logger.LogDebug("Disconnected from MCP server '{Key}'.", key);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Error disposing MCP client '{Key}'.", key);
            }
        }
        _clients.Clear();
    }
}
