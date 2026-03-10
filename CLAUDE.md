# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## What This Project Does

A .NET 8 ASP.NET Core service that:
1. Receives Jira webhooks when an issue moves to "In Progress"
2. Gathers codebase context via MCP (Model Context Protocol) servers
3. Generates code using the Claude API (two-phase: architecture plan → file generation)
4. Opens a GitHub or Azure DevOps pull request with the generated code

## Build & Run Commands

```bash
# Restore and build
dotnet restore src/JiraCodeGenAutomation.csproj
dotnet build src/JiraCodeGenAutomation.csproj

# Run locally (port 5000)
dotnet run --project src/JiraCodeGenAutomation.csproj

# Publish (used in Docker)
dotnet publish src/JiraCodeGenAutomation.csproj -c Release -o /out --no-restore
```

## Docker

```bash
# Build image
docker build -t ezoomcodegen.azurecr.io/jira-codegen:latest .

# Push to ACR (after az acr login --name ezoomcodegen)
docker push ezoomcodegen.azurecr.io/jira-codegen:latest
```

## Azure Deployment

```bash
# Redeploy after code changes (build + push + update container app)
bash redeploy-azure.sh

# Or manually update the running container app
az containerapp update \
  --name jira-codegen \
  --resource-group rg-ezoom-codegen \
  --image "ezoomcodegen.azurecr.io/jira-codegen:latest"

# Stream live logs
az containerapp logs show \
  --name jira-codegen \
  --resource-group rg-ezoom-codegen \
  --follow
```

## API Endpoints

| Endpoint | Description |
|----------|-------------|
| `POST /api/webhook/jira?token=SECRET` | Jira webhook receiver (fire-and-forget) |
| `POST /api/webhook/trigger/{issueKey}` | Manual synchronous trigger, returns full WorkflowRun JSON |
| `GET /api/webhook/mcp-test/{issueKey}` | Test MCP context gathering without code generation |
| `GET /api/webhook/list-tools/{serverName}` | List available tools on an MCP server |
| `GET /api/webhook/raw-tool/{serverName}/{toolName}` | Call an MCP tool and get raw response (debug) |
| `GET /health` | Health check with MCP server connection statuses |

Live app: `https://jira-codegen.calmdune-ed0bba0d.centralindia.azurecontainerapps.io`

## Architecture

```
JiraWebhook → WebhookController
                └── WorkflowEngine
                      ├── JiraService          (Jira REST API v3, ADF parsing)
                      ├── McpOrchestrator      (coordinates MCP servers)
                      │     ├── McpClientService    (connection pool, circuit breaker)
                      │     └── McpContextBuilder   (fetches repo structure, code samples, related issues)
                      ├── ClaudeCodeGenService (Anthropic API, two-phase generation)
                      └── GitService           (GitHub or Azure DevOps PR creation)
```

### Key Design Decisions

- **MCP servers run as child processes** via stdio transport: GitHub (`npx @modelcontextprotocol/server-github`) and Jira (`uvx mcp-atlassian`). The hosted Atlassian SSE server is disabled — it requires OAuth 2.1, not API tokens.
- **Circuit breaker**: 3 consecutive MCP failures → skip that server for 5 minutes, auto-reset.
- **Token budget**: MCP context is capped at 4000 tokens. Sections are priority-ordered; excess is truncated.
- **Two-phase code generation**: Architecture plan (4000 tokens) → full file generation (8000 tokens). Files are delimited by `### FILE: <path>` ... `### END FILE`.
- **Jira webhook security**: Jira Cloud does not send HMAC headers. Validation uses a URL token (`?token=SECRET`).
- **GitHub PR 422 handling**: If a PR already exists for the branch, the existing PR URL is returned instead of failing.
- **`JiraIssueFields.Description`** is typed as `JsonElement?` (not a strongly-typed class) because Jira's ADF format varies and the webhook description is not used — the full issue is re-fetched via REST API.

## Configuration

Settings are bound from `appsettings.json` and overridden by environment variables using `__` as separator (e.g., `Jira__ApiToken`).

In Azure Container Apps, secrets are stored as container secrets and referenced via `secretref:` in env vars.

Key config sections: `Jira`, `Claude`, `Git`, `MCP` (with nested `Servers` dict and `ContextGathering`).

**Do not commit real credentials** — `appsettings.json` currently contains real secrets for local dev. In production, all secrets are injected via Azure Container App environment variables.

## MCP Tool Names (confirmed working)

- GitHub server: `get_file_contents` (use `path: ""` for root directory listing), `search_code`
- Jira server (`mcp-atlassian`): `jira_search` (param: `jql`, `limit`), `jira_get_issue`
- mcp-atlassian returns issues with fields **flat on the issue object** (not nested under `fields`): `summary`, `status.name`