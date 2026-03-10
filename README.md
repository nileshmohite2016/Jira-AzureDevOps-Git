# Jira → AI Code Generation → PR Automation Pipeline

A .NET 8 service that listens to Jira webhooks, gathers codebase context via MCP (Model Context Protocol), generates code with Claude, and opens a pull request automatically.

## Architecture

```
Jira Webhook
    │
    ▼
WorkflowEngine
    ├── Step 1: Fetch Jira Issue (Jira REST API)
    ├── Step 2: Gather MCP Context
    │           ├── GitHub MCP → repo structure + code search
    │           └── Jira MCP  → related issues + sprint context
    ├── Step 3: Generate Code (Claude API + MCP context)
    └── Step 4: Create Pull Request (GitHub / Azure DevOps API)
```

## MCP Integration

Two approaches are implemented:

**Approach A (primary)** — Pre-fetch context: Before calling Claude, the service connects to MCP servers, fetches repo structure, similar code, and related Jira stories, then injects that context into Claude's prompt.

**Approach B (optional)** — Native MCP: Pass `mcp_servers` param directly to the Anthropic API so Claude calls MCP tools itself during generation. Enable with `Claude:EnableMcpServersParam: true`.

## Setup

### 1. Prerequisites

- .NET 8 SDK
- Node.js 20+ (for GitHub MCP stdio server)
- Python + `uvx` (optional, for local Jira MCP server)

### 2. Configuration

Copy `.env.example` to `.env` and fill in your credentials.

Or edit `src/appsettings.json` directly (not recommended for secrets).

Key configuration sections:

| Section | Purpose |
|---------|---------|
| `Jira` | Jira Cloud credentials and webhook secret |
| `Claude` | Anthropic API key and model selection |
| `Git` | GitHub or Azure DevOps PAT and repo details |
| `MCP` | MCP server configuration (see below) |

### 3. MCP Server Configuration

#### Option A: Official Atlassian MCP (Cloud Jira)

```json
"jira": {
  "Transport": "Sse",
  "Url": "https://mcp.atlassian.com/v1/sse",
  "AuthToken": "YOUR_ATLASSIAN_API_TOKEN"
}
```

#### Option B: mcp-atlassian (self-hosted / Jira Server)

```json
"jira-local": {
  "Transport": "Stdio",
  "Command": "uvx",
  "Arguments": ["mcp-atlassian"],
  "EnvironmentVariables": {
    "JIRA_URL": "https://your-company.atlassian.net",
    "JIRA_USERNAME": "you@company.com",
    "JIRA_API_TOKEN": "token"
  },
  "Enabled": true
}
```

#### GitHub MCP Server

```json
"github": {
  "Transport": "Stdio",
  "Command": "npx",
  "Arguments": ["-y", "@modelcontextprotocol/server-github"],
  "EnvironmentVariables": {
    "GITHUB_PERSONAL_ACCESS_TOKEN": "YOUR_PAT"
  }
}
```

### 4. Jira Webhook Setup

In Jira: **Settings → System → WebHooks → Create**

- URL: `https://your-server/api/webhook/jira`
- Events: `Issue Updated`
- JQL Filter: `project = PROJ AND status = "In Development"`

### 5. Run

```bash
cd src
dotnet run
```

Or with Docker:

```bash
cp .env.example .env
# Edit .env
docker compose up -d
```

## API Endpoints

| Method | Path | Description |
|--------|------|-------------|
| `POST` | `/api/webhook/jira` | Jira webhook receiver |
| `POST` | `/api/webhook/trigger/{issueKey}` | Manual workflow trigger |
| `GET`  | `/api/webhook/mcp-test/{issueKey}` | Test MCP context gathering (no codegen) |
| `GET`  | `/health` | Health check with MCP server statuses |

### Test MCP Context

```bash
curl http://localhost:8080/api/webhook/mcp-test/PROJ-123
```

Returns the full MCP context that would be injected into Claude's prompt.

### Health Check

```bash
curl http://localhost:8080/health
```

```json
{
  "status": "healthy",
  "mcp": {
    "enabled": true,
    "servers": {
      "Atlassian Jira": { "connected": true, "toolCount": 25 },
      "GitHub":         { "connected": true, "toolCount": 15 }
    }
  }
}
```

## Project Structure

```
src/
├── Configuration/
│   ├── Settings.cs          # Jira, Claude, Git config models
│   └── McpSettings.cs       # MCP config model
├── Controllers/
│   └── WebhookController.cs # Webhook + health + MCP test endpoints
├── Models/
│   └── Models.cs            # All domain models
├── Services/
│   ├── MCP/
│   │   ├── McpClientService.cs    # MCP connection pool + tool invocation
│   │   ├── McpContextBuilder.cs   # Context gathering logic
│   │   └── McpOrchestrator.cs     # Orchestrates MCP; public interface
│   ├── ClaudeCodeGenService.cs    # Claude API integration
│   ├── JiraService.cs             # Jira REST API client
│   ├── GitService.cs              # GitHub / Azure DevOps PR creation
│   └── WorkflowEngine.cs          # Main pipeline orchestration
├── Program.cs               # DI registration + startup
├── appsettings.json         # Configuration
└── JiraCodeGenAutomation.csproj
```

## Key Design Decisions

- **MCP failures never break the pipeline** — every MCP call is wrapped in try/catch; the workflow continues without context if MCP fails.
- **Circuit breaker** — if a server fails 3 times in a row, it's skipped for 5 minutes.
- **Token budget** — MCP context is limited to ~4000 tokens (configurable). Code samples are truncated to fit.
- **Parallel context gathering** — repo structure, code search, and Jira queries run concurrently via `Task.WhenAll`.
- **Singleton MCP connections** — `McpClientService` is a singleton; connections are created once and reused.
