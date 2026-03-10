# MCP Integration Implementation Plan

## For: Jira → AI Code Generation → PR Automation Pipeline

> **Purpose**: This document is a complete blueprint for implementing full MCP (Model Context Protocol) integration into the existing .NET 8 solution. Hand this entire document to Sonnet or any coding model for implementation.

---

## 1. WHAT WE'RE BUILDING

### Current State (without MCP)
The existing pipeline works like this:
```
Jira Webhook → Direct Jira REST API fetch → Claude API (blind) → Git API → PR
```
Claude generates code with ONLY the Jira story text as context. It has zero knowledge of the existing codebase, patterns, naming conventions, or related work.

### Target State (with MCP)
```
Jira Webhook → MCP servers query Jira + GitHub/AzDO for rich context →
Claude API (with codebase awareness) → Git API → PR
```
Claude receives the Jira story PLUS:
- Existing code patterns from the repo (interfaces, base classes, folder structure)
- Related Jira stories in the same epic/sprint for domain context
- Repo file tree so it knows where to place new files
- Existing service implementations to match conventions

### Architecture Decision: TWO approaches to implement (both needed)

**Approach A — Pre-fetch MCP Context (primary)**
Before calling Claude API, our .NET service acts as an MCP client, connects to MCP servers, calls their tools, and injects the results into the Claude prompt as additional context.

**Approach B — Claude-native MCP (Anthropic API `mcp_servers` param)**
Pass MCP server configs directly to the Anthropic Messages API so Claude can call MCP tools itself during generation. This is the simpler approach but requires Anthropic API support for the `mcp_servers` parameter (currently available).

We implement **Approach A as the primary path** (reliable, fully in our control) and **Approach B as an optional enhancement** (less code, but depends on Anthropic API feature availability).

---

## 2. MCP SERVERS TO USE

### 2A. Jira MCP Server

**Option 1 — Official Atlassian Rovo MCP Server (recommended for Cloud)**
- Endpoint: `https://mcp.atlassian.com/v1/sse`  (SSE transport)
- Also supports: `https://mcp.atlassian.com/v1/mcp` (Streamable HTTP)
- Auth: OAuth 2.1 or API token (API token is simpler for server-to-server)
- 25 tools available including: `jira_search_issues`, `jira_get_issue`, `jira_update_issue`, `jira_create_issue`, `jira_get_comments`, etc.
- Repo: https://github.com/atlassian/atlassian-mcp-server

**Option 2 — Community `mcp-atlassian` (recommended for self-hosted)**
- Runs locally via `npx` or Docker
- Command: `uvx mcp-atlassian` (Python) or `npx @aashari/mcp-server-atlassian-jira` (Node)
- Supports both Cloud and Server/Data Center
- Tools: `jira_ls_issues`, `jira_get_issue`, `jira_search_issues`, `jira_create_issue`, `jira_add_comment`, `jira_ls_statuses`
- Repos:
  - https://github.com/sooperset/mcp-atlassian (Python, most popular)
  - https://github.com/aashari/mcp-server-atlassian-jira (Node.js)

### 2B. GitHub MCP Server

- **Official GitHub MCP Server**: https://github.com/github/github-mcp-server
- Can run locally via `npx` or as a remote SSE server
- Tools include: `search_code`, `get_file_contents`, `list_repository_tree`, `search_issues`, `get_pull_request`, etc.
- Auth: GitHub PAT (same one we already have)

### 2C. Azure DevOps MCP Server

- No official MCP server yet from Microsoft
- **Best option**: Build a thin custom MCP server OR use the Azure DevOps REST API directly in our MCP orchestrator (Approach A)
- Alternative: Use the community `@anthropics/azure-devops-mcp` if available

### Recommendation for your setup:
| Provider | MCP Server | Transport |
|----------|-----------|-----------|
| Jira Cloud | Official Atlassian (`mcp.atlassian.com`) | SSE/HTTP |
| Jira Server/DC | `sooperset/mcp-atlassian` self-hosted | Stdio |
| GitHub | Official `github/github-mcp-server` | Stdio |
| Azure DevOps | Custom via REST API in Approach A | N/A |

---

## 3. NUGET PACKAGES NEEDED

### Add to `.csproj`:
```xml
<!-- Official MCP C# SDK (client) -->
<PackageReference Include="ModelContextProtocol" Version="1.0.0" />

<!-- For SSE transport to remote MCP servers -->
<!-- Already included in ModelContextProtocol package -->

<!-- Microsoft.Extensions.AI for IChatClient integration -->
<PackageReference Include="Microsoft.Extensions.AI" Version="9.*" />

<!-- Keep existing packages, remove the old placeholder -->
```

### Key SDK types you'll use:
```
ModelContextProtocol.Client.McpClientFactory    — Creates MCP client instances
ModelContextProtocol.Client.McpClient           — The client that talks to MCP servers
ModelContextProtocol.Client.McpClientTool       — Tool definitions from servers
ModelContextProtocol.Protocol.Transport.SseClientTransport       — For remote SSE servers
ModelContextProtocol.Protocol.Transport.SseClientTransportOptions — Config for SSE
ModelContextProtocol.Protocol.Transport.StdioClientTransport     — For local stdio servers
ModelContextProtocol.Protocol.Transport.StdioClientTransportOptions — Config for stdio
ModelContextProtocol.Protocol.TextContentBlock  — Tool result content
```

---

## 4. FILES TO CREATE / MODIFY

### New Files:
```
src/Services/MCP/McpClientService.cs         — Low-level MCP client lifecycle management
src/Services/MCP/McpContextBuilder.cs        — Builds enriched context from MCP tool results
src/Services/MCP/McpOrchestrator.cs          — REWRITE: Full MCP orchestration (replaces stub)
src/Configuration/McpSettings.cs             — Dedicated MCP configuration model (extract from Settings.cs)
```

### Files to Modify:
```
src/Configuration/Settings.cs                — Add McpSettings section, update ClaudeSettings
src/Services/ClaudeCodeGenService.cs         — Accept MCP context, inject into prompts, optionally pass mcp_servers
src/Services/WorkflowEngine.cs               — Wire MCP into the pipeline with proper logging
src/Program.cs                               — Register new MCP services in DI
src/appsettings.json                         — Add full MCP configuration block
src/JiraCodeGenAutomation.csproj             — Update package references
docker-compose.yml                           — Add MCP server sidecars (optional)
```

---

## 5. DETAILED IMPLEMENTATION SPECS

### 5A. `McpSettings.cs` — Configuration Model

```
Location: src/Configuration/McpSettings.cs
```

Create a dedicated settings class:

```
McpSettings
├── Enabled: bool (default: true)
├── TimeoutSeconds: int (default: 30)
├── Servers: Dictionary<string, McpServerConfig>
│   ├── Each entry:
│   │   ├── Name: string
│   │   ├── Transport: enum { Sse, Stdio }
│   │   ├── Url: string (for SSE transport)
│   │   ├── Command: string (for Stdio transport, e.g., "npx")
│   │   ├── Arguments: string[] (for Stdio, e.g., ["-y", "@modelcontextprotocol/server-github"])
│   │   ├── EnvironmentVariables: Dictionary<string, string> (e.g., GITHUB_TOKEN)
│   │   ├── AuthToken: string? (for SSE Bearer auth)
│   │   └── Enabled: bool (per-server toggle)
├── ContextGathering:
│   ├── FetchRelatedJiraIssues: bool (default: true)
│   ├── FetchRepoStructure: bool (default: true)
│   ├── FetchExistingPatterns: bool (default: true)
│   ├── MaxRelatedIssues: int (default: 5)
│   ├── MaxCodeSamples: int (default: 3)
│   └── MaxFileTreeDepth: int (default: 3)
```

### 5B. `McpClientService.cs` — MCP Client Lifecycle

```
Location: src/Services/MCP/McpClientService.cs
Lifetime: Singleton (manages long-lived connections)
```

Responsibilities:
1. **Connect to MCP servers** on application startup (or lazily on first use)
2. **Maintain a pool of `IMcpClient` instances**, one per configured server
3. **Expose tool discovery**: `ListToolsAsync(serverName)` → returns available tools
4. **Expose tool invocation**: `CallToolAsync(serverName, toolName, arguments)` → returns result
5. **Handle reconnection** if a server connection drops
6. **Implement `IAsyncDisposable`** to clean up connections on shutdown

Key implementation details:

**For SSE (remote) servers:**
```csharp
var transport = new SseClientTransport(new SseClientTransportOptions
{
    Endpoint = new Uri(serverConfig.Url),
    Name = serverConfig.Name,
    AdditionalHeaders = new Dictionary<string, string>
    {
        ["Authorization"] = $"Bearer {serverConfig.AuthToken}"
    }
});
IMcpClient client = await McpClientFactory.CreateAsync(transport);
```

**For Stdio (local) servers:**
```csharp
var transport = new StdioClientTransport(new StdioClientTransportOptions
{
    Name = serverConfig.Name,
    Command = serverConfig.Command,           // e.g., "npx"
    Arguments = serverConfig.Arguments,       // e.g., ["-y", "@modelcontextprotocol/server-github"]
    EnvironmentVariables = serverConfig.EnvironmentVariables
});
IMcpClient client = await McpClientFactory.CreateAsync(transport);
```

**Calling a tool:**
```csharp
var result = await client.CallToolAsync(
    toolName,                                  // e.g., "search_code"
    new Dictionary<string, object?>
    {
        ["query"] = "interface IOrderService",
        ["repo"] = "myorg/myrepo"
    },
    cancellationToken
);
// Extract text from result
string text = string.Join("\n",
    result.Content.OfType<TextContentBlock>().Select(b => b.Text));
```

**Error handling:**
- Wrap every MCP call in try/catch — MCP failures should NEVER break the main workflow
- Log warnings on failure, return empty context, and continue
- Implement a circuit breaker pattern: if a server fails 3 times in a row, skip it for 5 minutes

### 5C. `McpContextBuilder.cs` — Context Gathering Logic

```
Location: src/Services/MCP/McpContextBuilder.cs
Lifetime: Scoped or Transient
Depends on: McpClientService, GitSettings, JiraSettings
```

This is the "brain" that knows WHAT to ask MCP servers. It orchestrates multiple tool calls and assembles a structured context string.

**Method: `BuildContextAsync(JiraIssue issue)` → `McpContext`**

The `McpContext` return model:
```
McpContext
├── RepoStructure: string          — File tree of the repository
├── ExistingPatterns: List<CodeSample>  — Similar code found in repo
│   └── CodeSample { FilePath, Content, Relevance }
├── RelatedIssues: List<RelatedIssue>   — Related Jira stories
│   └── RelatedIssue { Key, Summary, Status, Description }
├── ProjectConventions: string     — Detected patterns (naming, DI, etc.)
├── ContextPromptText: string      — Pre-formatted text ready for Claude prompt injection
├── TokenEstimate: int             — Rough token count of context
├── GatheringDuration: TimeSpan
├── ToolCallsMade: int
└── Errors: List<string>           — Non-fatal errors during gathering
```

**Step-by-step gathering (run in parallel where possible):**

**Step 1 — Repo file tree** (GitHub MCP or Azure DevOps API)
```
Tool: "list_repository_tree" (GitHub MCP)
Input: { owner, repo, branch: "main", depth: 3 }
Purpose: So Claude knows where to place new files
```

**Step 2 — Search for similar code** (GitHub MCP)
```
Tool: "search_code"
Input: { query: "<keywords from story summary>", repo: "org/repo" }
Purpose: Find existing services/interfaces that the new code should follow

Also do a second search specifically for interfaces:
Tool: "search_code"
Input: { query: "interface I<relevant-name>Service", repo: "org/repo" }
```

**Step 3 — Fetch key files** (GitHub MCP)
```
Tool: "get_file_contents"
Input: { path: "<path from search results>", repo: "org/repo" }
Purpose: Get actual code content of similar implementations
Limit: Top 3 most relevant files, max 200 lines each (truncate)
```

**Step 4 — Related Jira issues** (Jira MCP)
```
Tool: "jira_search_issues" or "search_issues"
Input: { jql: "project = {projectKey} AND (component in ({components}) OR labels in ({labels})) AND status != Done ORDER BY updated DESC", maxResults: 5 }
Purpose: Get context about related work in the same area
```

**Step 5 — Sprint context** (Jira MCP, optional)
```
Tool: "jira_search_issues"
Input: { jql: "sprint in openSprints() AND project = {projectKey}", maxResults: 10 }
Purpose: Understand what else is being worked on in the current sprint
```

**Building the prompt text:**
Assemble all gathered data into a structured block:
```
=== CODEBASE CONTEXT (gathered via MCP) ===

## Repository Structure
{file tree, truncated to relevant directories}

## Existing Code Patterns
The following existing implementations show the project's conventions:

### File: src/Services/PaymentService.cs
{code content}

### File: src/Interfaces/IPaymentService.cs
{code content}

## Related Jira Stories
- PROJ-30: Add payment processing [Done] — Established the Payment domain model
- PROJ-42: Add refund validation [In Progress] — Working on validation patterns

## Detected Conventions
- Repository pattern with IRepository<T> base
- Controllers inherit from BaseApiController
- Services use ILogger<T> constructor injection
- Response wrapper: Result<T> with Success/Failure
=== END CODEBASE CONTEXT ===

IMPORTANT: Follow the patterns shown above. Match naming conventions,
folder structure, and architectural decisions from the existing codebase.
```

**Token budget management:**
- Set a max context budget (configurable, default: 4000 tokens ~= 16,000 chars)
- Prioritize: repo structure (500 tokens) > existing patterns (2000) > related issues (1000) > sprint context (500)
- Truncate code samples to fit within budget
- Include a rough token estimate in the result for logging

### 5D. `McpOrchestrator.cs` — FULL REWRITE

```
Location: src/Services/MCP/McpOrchestrator.cs
Lifetime: Singleton
Depends on: McpClientService, McpContextBuilder, McpSettings
```

This replaces the current stub. New interface:
```csharp
public interface IMcpOrchestrator
{
    bool IsEnabled { get; }
    Task InitializeAsync(CancellationToken ct = default);
    Task<McpContext> GatherContextAsync(JiraIssue issue, CancellationToken ct = default);
    McpServerStatus[] GetServerStatuses();

    // For Approach B: get configs for Anthropic API mcp_servers param
    List<object> GetAnthropicMcpServerConfigs();
}
```

Implementation:
- `InitializeAsync()` — called on app startup, connects to all enabled MCP servers via `McpClientService`
- `GatherContextAsync()` — delegates to `McpContextBuilder`, wraps with timeout (30s default), returns `McpContext`
- `GetServerStatuses()` — returns connection status of each configured server (for health endpoint)
- `GetAnthropicMcpServerConfigs()` — returns the `mcp_servers` array format for Anthropic API:
  ```json
  [
    { "type": "url", "url": "https://mcp.atlassian.com/v1/sse", "name": "jira-mcp" },
    { "type": "url", "url": "https://github-mcp-server.example.com/sse", "name": "github-mcp" }
  ]
  ```

### 5E. `ClaudeCodeGenService.cs` — MODIFICATIONS

**Change the interface:**
```csharp
public interface IClaudeCodeGenService
{
    Task<GeneratedCodeResult> GenerateCodeAsync(JiraIssue issue, McpContext? mcpContext = null);
}
```

**Modify `GetArchitecturePlanAsync`:**
- Accept `McpContext?` parameter
- If mcpContext is not null, append `mcpContext.ContextPromptText` to the user prompt
- This gives Claude the codebase awareness during planning

**Modify `GenerateFilesAsync`:**
- Also inject MCP context so Claude maintains awareness during code generation
- Include the repo structure so Claude uses correct file paths

**Optional Approach B — Add `mcp_servers` to API call:**
If enabled in config, add to the request body:
```csharp
var requestBody = new
{
    model = _settings.Model,
    max_tokens = maxTokens,
    system = _settings.SystemPrompt,
    messages = new[] { new { role = "user", content = prompt } },
    // Approach B: let Claude call MCP tools directly
    mcp_servers = mcpOrchestrator.GetAnthropicMcpServerConfigs()
};
```

### 5F. `WorkflowEngine.cs` — MODIFICATIONS

Update the `ExecuteAsync` method, specifically around Step 2:

```
Current:
    var mcpContext = await _mcp.EnhancePromptWithContextAsync(issue);  // stub
    var codeResult = await _claude.GenerateCodeAsync(issue);           // no context

New:
    // NEW: Add dedicated MCP step with proper status tracking
    run.Status = WorkflowStatus.GatheringContext;  // new enum value
    Log(run, "🔍 Gathering codebase context via MCP...");

    McpContext? mcpContext = null;
    if (_mcp.IsEnabled)
    {
        mcpContext = await _mcp.GatherContextAsync(issue);
        Log(run, $"   ✓ Repo structure: {(mcpContext.RepoStructure != null ? "fetched" : "skipped")}");
        Log(run, $"   ✓ Code patterns: {mcpContext.ExistingPatterns.Count} samples found");
        Log(run, $"   ✓ Related issues: {mcpContext.RelatedIssues.Count} found");
        Log(run, $"   ✓ Context size: ~{mcpContext.TokenEstimate} tokens");
        Log(run, $"   ✓ MCP calls: {mcpContext.ToolCallsMade} in {mcpContext.GatheringDuration.TotalSeconds:F1}s");
        if (mcpContext.Errors.Any())
            Log(run, $"   ⚠ Non-fatal errors: {string.Join(", ", mcpContext.Errors)}");
    }
    else
    {
        Log(run, "   ⏭ MCP disabled, generating without codebase context");
    }

    // Pass context to code generation
    run.Status = WorkflowStatus.GeneratingCode;
    var codeResult = await _claude.GenerateCodeAsync(issue, mcpContext);
```

Also add `GatheringContext` to the `WorkflowStatus` enum in Models.cs.

### 5G. `Program.cs` — DI Registration Updates

```csharp
// ── MCP Services ──────────────────────────────────────────────────
builder.Services.Configure<McpSettings>(builder.Configuration.GetSection("MCP"));
builder.Services.AddSingleton<IMcpClientService, McpClientService>();
builder.Services.AddTransient<IMcpContextBuilder, McpContextBuilder>();
builder.Services.AddSingleton<IMcpOrchestrator, McpOrchestrator>();

// Initialize MCP connections after build
var app = builder.Build();

// Warm up MCP connections in background
_ = Task.Run(async () =>
{
    var mcp = app.Services.GetRequiredService<IMcpOrchestrator>();
    if (mcp.IsEnabled)
        await mcp.InitializeAsync();
});
```

### 5H. `appsettings.json` — Full MCP Configuration

```json
{
  "MCP": {
    "Enabled": true,
    "TimeoutSeconds": 30,
    "Servers": {
      "jira": {
        "Name": "Atlassian Jira",
        "Transport": "Sse",
        "Url": "https://mcp.atlassian.com/v1/sse",
        "AuthToken": "YOUR_ATLASSIAN_API_TOKEN",
        "Enabled": true
      },
      "github": {
        "Name": "GitHub",
        "Transport": "Stdio",
        "Command": "npx",
        "Arguments": ["-y", "@modelcontextprotocol/server-github"],
        "EnvironmentVariables": {
          "GITHUB_PERSONAL_ACCESS_TOKEN": "YOUR_GITHUB_PAT"
        },
        "Enabled": true
      },
      "jira-local": {
        "Name": "Jira Local (alternative to Atlassian hosted)",
        "Transport": "Stdio",
        "Command": "uvx",
        "Arguments": ["mcp-atlassian"],
        "EnvironmentVariables": {
          "JIRA_URL": "https://your-company.atlassian.net",
          "JIRA_USERNAME": "your-email@company.com",
          "JIRA_API_TOKEN": "YOUR_JIRA_TOKEN"
        },
        "Enabled": false
      }
    },
    "ContextGathering": {
      "FetchRelatedJiraIssues": true,
      "FetchRepoStructure": true,
      "FetchExistingPatterns": true,
      "MaxRelatedIssues": 5,
      "MaxCodeSamples": 3,
      "MaxFileTreeDepth": 3,
      "MaxContextTokens": 4000
    }
  }
}
```

---

## 6. IMPORTANT IMPLEMENTATION RULES

1. **MCP failures must NEVER break the pipeline.** Every MCP call should be wrapped in try/catch. If MCP fails, log a warning and continue with code generation without context. The workflow must be resilient.

2. **Use `Task.WhenAll` for parallel gathering.** Repo structure, code search, and Jira queries are independent — run them concurrently.

3. **Respect token budgets.** The MCP context injected into Claude's prompt should not exceed ~4000 tokens. Truncate aggressively. Code samples should be max 100-150 lines each.

4. **MCP client connections are expensive.** Create them once (singleton) and reuse. The `McpClientService` should maintain a connection pool.

5. **Stdio MCP servers require Node.js/Python.** For Docker deployment, the container needs `node` (for GitHub MCP) and `python`/`uvx` (for Jira MCP if using the local option). Update the Dockerfile accordingly.

6. **For Azure DevOps users without an MCP server:** Implement the code search and file tree fetching directly in `McpContextBuilder` using the Azure DevOps REST API instead of MCP tools. Same interface, different backing implementation.

7. **Log everything.** Every MCP tool call should be logged with: server name, tool name, duration, success/failure, and truncated result size.

8. **Timeout per MCP call: 10 seconds. Total MCP gathering timeout: 30 seconds.** Use `CancellationTokenSource` with timeout.

---

## 7. TESTING STRATEGY

### Manual testing endpoint:
Add a new endpoint to `WebhookController.cs`:
```
GET /api/webhook/mcp-test/{issueKey}
```
This should:
1. Fetch the Jira issue
2. Run the full MCP context gathering
3. Return the `McpContext` as JSON (including the prompt text)
4. NOT trigger code generation

### Health endpoint enhancement:
Update the `/health` endpoint to include MCP server statuses:
```json
{
  "status": "healthy",
  "mcp": {
    "enabled": true,
    "servers": {
      "jira": { "connected": true, "tools": 25 },
      "github": { "connected": true, "tools": 15 }
    }
  }
}
```

---

## 8. DOCKER UPDATES

For Stdio-based MCP servers running as subprocesses:
```dockerfile
FROM mcr.microsoft.com/dotnet/sdk:8.0 AS build
# ... existing build steps ...

FROM mcr.microsoft.com/dotnet/aspnet:8.0 AS runtime
WORKDIR /app

# Install Node.js for GitHub MCP server (stdio transport)
RUN apt-get update && apt-get install -y curl && \
    curl -fsSL https://deb.nodesource.com/setup_20.x | bash - && \
    apt-get install -y nodejs && \
    npm install -g @modelcontextprotocol/server-github && \
    apt-get clean && rm -rf /var/lib/apt/lists/*

# Optional: Install Python for mcp-atlassian (only if using local Jira MCP)
# RUN apt-get install -y python3 python3-pip && pip3 install mcp-atlassian

COPY --from=build /out .
ENTRYPOINT ["dotnet", "JiraCodeGenAutomation.dll"]
```

**Alternative (recommended for production):** Use SSE transport for all servers instead of Stdio, avoiding the need for Node.js/Python in the container. Run MCP servers as separate Docker containers or use hosted endpoints.

---

## 9. EXECUTION ORDER FOR SONNET

Implement in this order:

1. **McpSettings.cs** — Configuration model
2. **Update `.csproj`** — Add `ModelContextProtocol` package
3. **Update `appsettings.json`** — Full MCP config block
4. **McpClientService.cs** — Connection management and tool invocation
5. **McpContext model** — Add to Models.cs
6. **McpContextBuilder.cs** — Context gathering logic
7. **McpOrchestrator.cs** — Full rewrite replacing the stub
8. **Update `ClaudeCodeGenService.cs`** — Accept and inject MCP context
9. **Update `WorkflowEngine.cs`** — Wire MCP gathering step
10. **Update `Program.cs`** — DI registration
11. **Update `WebhookController.cs`** — Add test endpoint
12. **Update `WorkflowStatus` enum** — Add `GatheringContext`
13. **Update `Dockerfile`** — Add Node.js if using Stdio transport
14. **Update `README.md`** — Document MCP setup

---

## 10. REFERENCE: KEY SDK PATTERNS

### Creating an SSE MCP client:
```csharp
await using var client = await McpClientFactory.CreateAsync(
    new SseClientTransport(new SseClientTransportOptions
    {
        Endpoint = new Uri("https://mcp.atlassian.com/v1/sse"),
        Name = "jira",
        AdditionalHeaders = new Dictionary<string, string>
        {
            ["Authorization"] = $"Bearer {token}"
        }
    })
);
```

### Creating a Stdio MCP client:
```csharp
await using var client = await McpClientFactory.CreateAsync(
    new StdioClientTransport(new StdioClientTransportOptions
    {
        Name = "github",
        Command = "npx",
        Arguments = ["-y", "@modelcontextprotocol/server-github"],
        EnvironmentVariables = new Dictionary<string, string?>
        {
            ["GITHUB_PERSONAL_ACCESS_TOKEN"] = pat
        }
    })
);
```

### Listing tools:
```csharp
IList<McpClientTool> tools = await client.ListToolsAsync();
foreach (var tool in tools)
    Console.WriteLine($"{tool.Name}: {tool.Description}");
```

### Calling a tool:
```csharp
var result = await client.CallToolAsync(
    "search_code",
    new Dictionary<string, object?>
    {
        ["query"] = "interface IPaymentService",
        ["repo"] = "myorg/myrepo"
    }
);

string content = string.Join("\n",
    result.Content.OfType<TextContentBlock>().Select(b => b.Text));
```

### Registering as DI singleton:
```csharp
builder.Services.AddSingleton<IMcpClient>(sp =>
{
    var transport = new SseClientTransport(new SseClientTransportOptions
    {
        Endpoint = new Uri(config["MCP:Servers:jira:Url"]!)
    });
    return McpClientFactory.CreateAsync(transport).GetAwaiter().GetResult();
});
```

---

## 11. EXISTING CODE REFERENCE

The following files already exist and need modification (provide these files to Sonnet along with this plan):

| File | Action |
|------|--------|
| `src/Program.cs` | Modify — add MCP DI registrations |
| `src/Configuration/Settings.cs` | Modify — can keep or extract McpSettings |
| `src/Models/Models.cs` | Modify — add McpContext model, update WorkflowStatus enum |
| `src/Services/MCP/McpOrchestrator.cs` | **Full rewrite** — replace stub with real implementation |
| `src/Services/ClaudeCodeGenService.cs` | Modify — accept McpContext, inject into prompts |
| `src/Services/WorkflowEngine.cs` | Modify — add MCP gathering step |
| `src/Controllers/WebhookController.cs` | Modify — add MCP test endpoint |
| `src/appsettings.json` | Modify — add full MCP config |
| `src/JiraCodeGenAutomation.csproj` | Modify — update packages |
| `Dockerfile` | Modify — add Node.js if needed |
| `docker-compose.yml` | Modify — optional MCP server sidecars |

New files to create:
| File | Description |
|------|-------------|
| `src/Services/MCP/McpClientService.cs` | MCP connection pool and tool invocation |
| `src/Services/MCP/McpContextBuilder.cs` | Context gathering logic |
| `src/Configuration/McpSettings.cs` | Dedicated config model (optional, can stay in Settings.cs) |
