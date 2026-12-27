# Darbot Memory MCP documentation

This is the repository-owned documentation entry point. It is Markdown-first
because no native documentation renderer is configured in this revision. The
[static preview](index.html) is a presentation aid, not a generated documentation
site.

> **Evidence snapshot:** revision
> `335a84405ec9be32c46d23a1c0a2b36e134f3c0a`. Claims marked **Extracted** map to
> files in that revision; claims marked **Inferred** summarize those extracted
> relationships but are not runtime guarantees.

## Quick start

### Prerequisites

**Extracted:** The API targets .NET 10, and the development bootstrap expects
.NET 10 plus PowerShell 7. Docker is optional for the container workflow.

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- PowerShell 7 for repository scripts
- Git
- Docker, only for container-based deployment

Sources: [`../src/Darbot.Memory.Mcp.Api/Darbot.Memory.Mcp.Api.csproj`](../src/Darbot.Memory.Mcp.Api/Darbot.Memory.Mcp.Api.csproj),
[`../scripts/bootstrap.ps1`](../scripts/bootstrap.ps1), and
[`../Dockerfile`](../Dockerfile).

### Set up from source

```bash
git clone https://github.com/darbotlabs/darbot-memory-mcp.git
cd darbot-memory-mcp
dotnet restore
dotnet build --configuration Release
dotnet test --configuration Release --no-build
```

**Extracted:** `dotnet test` is the native test command. Contributors can use
`pwsh ./scripts/bootstrap.ps1` for tool installation, restore, build, and a test
run, then `pwsh ./scripts/pre-commit.ps1` before committing.

Sources: [`../scripts/bootstrap.ps1`](../scripts/bootstrap.ps1),
[`../scripts/pre-commit.ps1`](../scripts/pre-commit.ps1), and
[`../.github/workflows/ci.yml`](../.github/workflows/ci.yml).

### Run the API

```bash
dotnet run --project src/Darbot.Memory.Mcp.Api
```

The configured HTTP address is `http://localhost:5093`. In Development,
Swagger UI is available at `http://localhost:5093/swagger`; the OpenAPI document
is at `/openapi/v1.json`.

```bash
curl http://localhost:5093/health/live
curl http://localhost:5093/health/ready
curl http://localhost:5093/info
```

Sources: [`../src/Darbot.Memory.Mcp.Api/appsettings.json`](../src/Darbot.Memory.Mcp.Api/appsettings.json),
[`../src/Darbot.Memory.Mcp.Api/Properties/launchSettings.json`](../src/Darbot.Memory.Mcp.Api/Properties/launchSettings.json),
and [`../src/Darbot.Memory.Mcp.Api/Program.cs`](../src/Darbot.Memory.Mcp.Api/Program.cs).

### Persist and retrieve a turn

The default `Auth:Mode` is `None`, so the following request works for a local
default server. Every turn requires an ISO 8601 `utcTimestamp`.

```bash
curl -X POST http://localhost:5093/v1/messages:write \
  -H "Content-Type: application/json" \
  -d '{
    "conversationId": "docs-example",
    "turnNumber": 1,
    "utcTimestamp": "2026-12-27T02:16:20Z",
    "prompt": "What did we store?",
    "model": "example-model",
    "response": "A tamper-evident Markdown conversation turn.",
    "toolsUsed": ["documentation_example"]
  }'

curl http://localhost:5093/v1/conversations/docs-example
```

**Extracted:** `ConversationTurn` defines the required fields, the
`ConversationService` calculates or validates the SHA256-derived hash, and the
workspace storage provider persists the result.

Sources: [`../src/Darbot.Memory.Mcp.Core/Models.cs`](../src/Darbot.Memory.Mcp.Core/Models.cs),
[`../src/Darbot.Memory.Mcp.Core/ConversationService.cs`](../src/Darbot.Memory.Mcp.Core/ConversationService.cs),
and [`../src/Darbot.Memory.Mcp.Storage/Providers/WorkspaceFileSystemStorageProvider.cs`](../src/Darbot.Memory.Mcp.Storage/Providers/WorkspaceFileSystemStorageProvider.cs).

## Architecture

```text
clients
  |-- REST / minimal API --------\
  |-- MCP Streamable HTTP -------|--> API host --> core services --> workspace/filesystem storage
  |-- ACP stdio / WebSocket -----/
  \-- Microsoft Activity ------/

core services
  |-- conversation persistence and search
  |-- workspace capture and restore
  |-- knowledge graph and adapters
  |-- terminal/grounded memory
  `-- browser history (when enabled)
```

**Extracted:** the solution contains API, Core, Storage, and Tests projects.
**Inferred:** the diagram groups those projects and their registered services by
runtime responsibility; `Program.cs` is the authoritative dependency wiring.

Sources: [`../Darbot.Memory.Mcp.sln`](../Darbot.Memory.Mcp.sln) and
[`../src/Darbot.Memory.Mcp.Api/Program.cs`](../src/Darbot.Memory.Mcp.Api/Program.cs).

### Storage support boundary

**Extracted:** Git, Azure Blob, and FileSystem provider implementations exist in
the Storage project. At this revision the API's workspace-provider registration
selects the FileSystem implementation and throws `NotImplementedException` for
Git and Azure Blob workspace selection. Do not assume those options are
runtime-ready from the class names alone.

Sources: [`../src/Darbot.Memory.Mcp.Api/Program.cs`](../src/Darbot.Memory.Mcp.Api/Program.cs)
and [`../src/Darbot.Memory.Mcp.Storage/Providers`](../src/Darbot.Memory.Mcp.Storage/Providers).

## Configuration

Configuration uses the ASP.NET Core `Darbot` section and supports environment
variables with double underscores, for example
`DARBOT__STORAGE__FILESYSTEM__ROOTPATH=/private/path`.

| Area | Default or verified behavior | Source |
| --- | --- | --- |
| Listening address | `http://localhost:5093` | [`appsettings.json`](../src/Darbot.Memory.Mcp.Api/appsettings.json) |
| Storage | `FileSystem`; root path `./conversations` | [`Configuration.cs`](../src/Darbot.Memory.Mcp.Core/Configuration.cs) |
| Authentication | `None`; `ApiKey` accepts `X-API-Key`; `AAD` is not implemented by this handler | [`ApiKeyAuthenticationHandler.cs`](../src/Darbot.Memory.Mcp.Api/Authentication/ApiKeyAuthenticationHandler.cs) |
| CORS | `*` by default | [`Program.cs`](../src/Darbot.Memory.Mcp.Api/Program.cs) |
| Browser history | enabled, Edge, up to 10,000 entries per sync, no automatic startup sync | [`appsettings.json`](../src/Darbot.Memory.Mcp.Api/appsettings.json) |
| Terminal memory | disabled by default | [`appsettings.json`](../src/Darbot.Memory.Mcp.Api/appsettings.json) |
| Microsoft Activity | disabled by default | [`appsettings.json`](../src/Darbot.Memory.Mcp.Api/appsettings.json) |
| Knowledge graph | default services are registered; graph root defaults to `./data/graphs` in graph configuration | [`GraphMemoryConfiguration.cs`](../src/Darbot.Memory.Mcp.Core/Graph/GraphMemoryConfiguration.cs) |

Keep API keys, connection strings, and client secrets outside source control.
For production, replace wildcard CORS and disabled authentication with an
explicit reviewed policy.

## Main APIs and workflows

### Conversation and search REST API

| Method | Path | Purpose |
| --- | --- | --- |
| `POST` | `/v1/messages:write` | Persist one conversation turn |
| `POST` | `/v1/messages:batchWrite` | Persist multiple turns |
| `POST` | `/v1/conversations:search` | Search persisted turns |
| `POST` | `/v1/conversations:list` | List conversation summaries |
| `GET` | `/v1/conversations/{conversationId}` | Retrieve a conversation |
| `GET` | `/v1/conversations/{conversationId}/turns/{turnNumber}` | Retrieve one turn |
| `POST` | `/api/v1/Search/enhanced` | Enhanced, scored search |
| `GET` | `/api/v1/Search/health` | Search subsystem health |

Most write/search routes require the `DarbotMemoryWriter` policy. With
`Darbot:Auth:Mode=ApiKey`, send `X-API-Key: <configured value>`. Browser-history
routes are mapped only when that feature is enabled.

Sources: [`Program.cs`](../src/Darbot.Memory.Mcp.Api/Program.cs) and
[`SearchController.cs`](../src/Darbot.Memory.Mcp.Api/Controllers/SearchController.cs).

### Other protocol surfaces

| Workflow | Entry point | Notes/source |
| --- | --- | --- |
| Stateless MCP | `POST /mcp` | [`McpServerExtensions.cs`](../src/Darbot.Memory.Mcp.Api/Mcp/McpServerExtensions.cs) |
| ACP over WebSocket | `GET /acp` and `GET /acp/info` | [`AcpExtensions.cs`](../src/Darbot.Memory.Mcp.Api/Acp/AcpExtensions.cs) |
| ACP over stdio | `dotnet run --no-launch-profile --project src/Darbot.Memory.Mcp.Api -- --acp` | [`AcpStdioHost.cs`](../src/Darbot.Memory.Mcp.Api/Acp/AcpStdioHost.cs) |
| Knowledge graph | `/v1/graphs`, schemas, import, export, search, remember, relate, forget | [`GraphEndpoints.cs`](../src/Darbot.Memory.Mcp.Api/Graph/GraphEndpoints.cs) |
| Terminal memory | `/api/v1/memory/events`, `/api/v1/memory/recall` when enabled | [`MemoryEndpoints.cs`](../src/Darbot.Memory.Mcp.Api/Memory/MemoryEndpoints.cs) |
| Activity protocol | `POST /api/messages` when enabled | [`ActivityEndpoints.cs`](../src/Darbot.Memory.Mcp.Api/Activity/ActivityEndpoints.cs) |

For consent and client-specific memory integration boundaries, continue with
[`MEMORY-INTEGRATIONS.md`](MEMORY-INTEGRATIONS.md).

## Development validation

**Extracted:** CI restores, builds Release, runs tests, enforces 1-64 executed and
passed cases from TRX, verifies formatting, scans, and builds the container.

```bash
dotnet build --configuration Release
dotnet test --configuration Release --no-build
dotnet format --verify-no-changes
pwsh ./scripts/pre-commit.ps1
```

Sources: [`../.github/workflows/ci.yml`](../.github/workflows/ci.yml) and
[`../scripts/pre-commit.ps1`](../scripts/pre-commit.ps1).

## Troubleshooting

### The service is not on port 8080

Source runs use the configured Kestrel URL, currently `http://localhost:5093`.
The container workflow publishes port 80 in the image; map a host port explicitly
when running Docker.

### A write returns 401 or 403

Check `Darbot:Auth:Mode`. In `ApiKey` mode, configure the server key and send the
`X-API-Key` header. `AAD` is declared in the configuration model but is rejected
by the current authentication handler as not implemented.

### Swagger is unavailable

OpenAPI and Swagger are mapped only in the `Development` environment. Set
`ASPNETCORE_ENVIRONMENT=Development` for a local Swagger preview, or consume the
REST API and repository docs without enabling it in production.

### Storage readiness fails

`/health/ready` checks the registered storage provider. Confirm that
`Darbot:Storage:FileSystem:RootPath` is writable and that the API process can
create its `conversations` directories.

### Git or Azure Blob storage is selected but the process fails

That workspace-provider selection is explicitly unsupported at this revision.
Use `FileSystem`, or treat Git/Azure Blob runtime support as an implementation
change requiring tests and updated documentation.

### A version command fails in a shallow clone

Nerdbank.GitVersioning may need the repository history used to calculate version
height. CI checks out full history; a shallow clone does not change API runtime
behavior.

## Documentation maintenance

Update this page when source behavior changes, refresh the evidence revision, and
keep claims linked to the source that establishes them. Public Pages publication,
site configuration, and private-documentation exposure require separate
authorization; this revision only supplies repository-local Markdown and a static
fallback preview.
