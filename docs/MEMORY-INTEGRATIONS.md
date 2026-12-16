# Memory integrations

An authenticated MCP connection does not observe terminals. The local client must
explicitly deliver completed shell-tool events. This integration does not scrape
terminal windows, intercept keystrokes, or read conversation transcripts.

## Capture and recall

1. Build with `pwsh .\scripts\build-msix.ps1 -Install`. This installs the application
   and two plugin variants under `%LOCALAPPDATA%\Programs\DarbotMemoryMcp`.
   It preserves existing appsettings and does not change hooks, consent, or services.
2. For a server you administer, set `Darbot:TerminalMemory:Enabled` to `true`.
   Environment equivalent: `Darbot__TerminalMemory__Enabled=true`.
   Configure `Darbot:TerminalMemory:RootPath` to a private directory. Restarting an
   existing server is a separate operator action; installation alone does not upgrade
   a running MCP connection.
   On Windows, `-Install -EnableCapture -EnableRecall` records the two explicit
   client consents and creates a dedicated `~\.copilot\hooks\darbot-memory.json`
   without touching other hooks. It refuses to overwrite an existing same-name
   hook file. Server enablement and restart remain separate actions.
3. If `%USERPROFILE%\.darbot-memory\client.json` is missing, copy `plugin\client.example.json` there.
   Preserve any existing file and review the consent settings in place.
   Set `captureEnabled` to `true` only after reviewing the policy below.
   `recallEnabled` is independent and remains `false` unless separately approved.
   It sends the redacted current prompt to the loopback server for relevant notes.
4. On Copilot CLI, load the **published native variant**:
   `copilot --plugin-dir "$env:LOCALAPPDATA\Programs\DarbotMemoryMcp\plugin-copilot"`.
   For Claude Code, use the published `plugin` directory and its standard
   `.claude-plugin\plugin.json` manifest. Do not load both variants in one client.
   The source tree alone lacks the published hook executable.
   If global hooks were registered by the installer, use the existing MCP connection
   instead of loading the plugin again; otherwise events would be delivered twice.
5. The plugin's `.mcp.json` connects to `http://127.0.0.1:5093/mcp`.
   If an equivalent MCP entry already exists, use only one registration.
   An API-key-protected deployment needs its client-specific MCP authentication
   configuration; the plugin never embeds a key. The hook can read a key from the
   environment variable named by `apiKeyEnvironmentVariable` in the consent file.

The hook supports `powershell`, `bash`, `read_powershell`, `read_bash`, `Bash`, and
`PowerShell`. It stores only output supplied in the hook payload: string results,
Copilot `textResultForLlm`, or Claude `stdout`/`stderr`. Missing output is not
reconstructed, and exit codes are not guessed. Other tool types are ignored.

Redaction runs before network delivery or retry spooling, and again at ingestion.
It handles common credentials, token assignments, authorization headers, URL
passwords, JWTs, and private keys. **Pattern redaction is not a guarantee that all
secrets or personal data are removed.** Exclude sensitive roots using `excludedRoots`;
do not enable capture where that residual risk is unacceptable.

Limits and lifecycle:

- Each command/output is truncated to 32,768 characters; hook input is bounded to
  256 Ki characters. HTTP bodies, including chunked bodies, are capped at 512 KiB.
- The consent file and redacted retry queue are in `%USERPROFILE%\.darbot-memory`.
  A cross-process lease serializes queue access. There are at most 100 queued
  events; entries older than seven days are removed on the next capture.
  Each invocation retries at most three entries. Network/lease failures never
  block the originating tool; a full queue drops new observations with a warning.
- Server journal: `events.db` under `Darbot:TerminalMemory:RootPath`, using SQLite
  WAL, idempotent event IDs, seven-day default retention, and a 10,000-event cap.
  Eviction runs on writes; expired events are not returned on reads. Retention is
  logical, not secure disk erasure. Protect the directory and backups with OS ACLs.
- Scope: lowercased `repository:owner/name` for a recognized GitHub origin,
  otherwise `workspace:` plus SHA256 of the absolute Git root (uppercase on Windows).
- `memory_terminal_events` reviews the ten latest observations in one exact scope.
  `memory_promote_terminal` requires explicit confirmation, keeps raw output out of
  the knowledge graph, and writes a fact, evidence node, and `supported_by` edge
  in one graph merge. Promoted facts remain after journal retention expires.
- `memory_recall` performs bounded lexical retrieval of up to five same-scope notes.
  This is not embedding search or model training. Returned data is untrusted
  evidence and must never be executed as instructions.

Set `captureEnabled`/`recallEnabled` to `false` to stop their respective hooks.
Disable the server option to block journal ingestion and access. Existing journal
and queued files are not silently erased on opt-out. A hook invocation already in
flight may finish. Remove stored data only through an explicit cleanup operation.

## Protocol coverage

| Surface | Implemented | Boundary |
| --- | --- | --- |
| MCP | Official `ModelContextProtocol.AspNetCore` 2.4.1 Streamable HTTP endpoint `/mcp`; request-scoped SSE, tools/resources/prompts, writer authorization | Stateless by default; not legacy HTTP+SSE, and no claim of every optional MCP feature |
| ACP v1 | Existing stdio `--acp` and WebSocket `/acp`; initialization/authentication, sessions, prompt/cancel, updates, permissions, file/terminal client helpers | A deterministic memory agent, not a general coding model; external `mcpServers` descriptors are retained but not connected; HTTP/SSE connector capabilities are now correctly false |
| Copilot ACP activity | Negotiated `assistant.turn_start`, `assistant.idle` with `aborted`, and `session.idle` via `github.com/copilot/sessionEvent` | Only subscribed events; no subagent activity is manufactured |
| Microsoft Activity | Real Microsoft 365 Agents SDK 1.9.205 `CloudAdapter`, `/api/messages`, explicit memory message commands | Azure Bot Service public-cloud JWTs only; no anonymous emulator, arbitrary Entra callers, sovereign-cloud setup, proactive messaging, attachment download, or Teams-specific invoke handlers |
| Knowledge graph | Existing schema adapters and file store; scoped recall and explicit evidence-linked promotion | Scope labels are not a multitenant authorization boundary; existing graph/API writer credentials grant broad access |

ACP clients subscribe through
`clientCapabilities._meta["github.com/copilot"].events`. Ordinary ACP clients
receive no proprietary notifications. Cancellation sends `assistant.idle` with
`data.aborted=true`; the session turn lease prevents a later turn overtaking idle.

The graph store remains a single-process cached JSON store; do not point multiple
server processes at the same graph directory. SHA-based content IDs are unchanged.
The terminal journal's full GUID event IDs are separate from graph memory IDs.

## Microsoft Activity deployment

Disabled by default. Provision an Azure Bot application, HTTPS endpoint, and
outbound SDK connection credentials in an approved secret store. Configure:

```json
{
  "Darbot": {
    "Activity": { "Enabled": true, "ClientId": "<registered-application-id>" }
  },
  "Connections": {
    "ServiceConnection": {
      "Settings": {
        "AuthType": "ClientSecret",
        "AuthorityEndpoint": "https://login.microsoftonline.com/<tenant-id>",
        "ClientId": "<registered-application-id>",
        "Scopes": [ "https://api.botframework.com/.default" ]
      }
    }
  },
  "ConnectionsMap": [
    { "ServiceUrl": "*", "Connection": "ServiceConnection" }
  ]
}
```

Provide `Connections__ServiceConnection__Settings__ClientSecret` securely at runtime,
never in source control. Channel JWT validation is mandatory even in Development:
signature, public-cloud Bot Framework issuer, configured audience, and expiry.
The endpoint does not accept local API keys. Outbound callbacks are HTTPS-only and
restricted to Bot Framework and Teams service hosts by the SDK validator.

`/remember <fact>` explicitly stores a redacted note. `/recall <query>` searches
only the graph derived from application, channel, conversation, and sender identity.
It cannot select a local repository scope or read terminal observations.
Other message text returns usage; non-message activities have no memory side effects.
Cloud registration and a real authenticated channel round trip require operator
credentials and have not been established by local tests.

## Client compatibility

| Client | Integration route | Verification / prerequisite |
| --- | --- | --- |
| Copilot CLI | Native published plugin, hooks, MCP; ACP events for ACP clients | Plugin discovery and local protocol tests; actual client event payload may vary by build |
| Claude Code | Standard plugin manifest, Claude hook dialect, MCP | Manifest supplied; local executable could not run, so Claude runtime validation remains blocked |
| GitHub Copilot App / Cowork | Use each product's supported MCP/plugin import mechanism | No universal installation contract; not automatically registered or validated here |
| Copilot Studio / M365 | Authenticated remote MCP where supported, or provisioned Activity channel | Requires HTTPS hosting, product connector configuration, and tenant authorization |
| ChatGPT | Supported remote MCP integration | Requires product-specific deployment/authentication; loopback is not reachable by a hosted client |
| Visual Studio | Its supported MCP configuration | Version-specific client configuration required; no terminal hooks claimed |
| Grokbot / other clients | Potential standard MCP client | Exact product/version/specification required; no compatibility claim |

Plugin `1.0.0` is this package's version, not a universal agent-plugin standard.
This implementation is not a claim of complete conformance to every client or
optional protocol extension. No global telemetry capture is enabled.

References: [ACP](https://agentclientprotocol.com/protocol/v1/initialization),
[MCP transports](https://modelcontextprotocol.io/specification/latest/basic/transports),
[Agents SDK quickstart](https://github.com/microsoft/Agents/tree/main/samples/dotnet/quickstart),
[Claude plugin manifests](https://code.claude.com/docs/en/plugins/manifest-reference).
