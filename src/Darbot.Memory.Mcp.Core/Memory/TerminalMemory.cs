using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Darbot.Memory.Mcp.Core.Graph;
using Microsoft.Data.Sqlite;

namespace Darbot.Memory.Mcp.Core.Memory;

/// <summary>Explicit, local-first terminal capture policy. Capturing is disabled by default.</summary>
public sealed class TerminalMemoryOptions
{
    public bool Enabled { get; set; }
    public string RootPath { get; set; } = "./data/terminal-memory";
    public int RetentionDays { get; set; } = 7;
    public int MaxEvents { get; set; } = 10000;
}

/// <summary>A bounded, redacted observation, not an automatically accepted memory or instruction.</summary>
public sealed record TerminalEvent
{
    public Guid Id { get; init; }
    public required string Scope { get; init; }
    public required string SessionId { get; init; }
    public required string Tool { get; init; }
    public string Command { get; init; } = "";
    public string Output { get; init; } = "";
    public int? ExitCode { get; init; }
    public bool? ToolSucceeded { get; init; }
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public bool Consent { get; init; }
    public bool Truncated { get; init; }
}

/// <summary>Best-effort secret scrubbing shared by the hook and the ingestion boundary.</summary>
public static class MemoryRedactor
{
    public const int MaxTextLength = 32768;
    private static readonly Regex[] Patterns =
    {
        Pattern(@"-----BEGIN [^\r\n]*PRIVATE KEY-----[\s\S]*?(?:-----END [^\r\n]*PRIVATE KEY-----|$)"),
        Pattern(@"\b(?:Bearer|Basic)\s+[A-Za-z0-9._~+/=-]+"),
        Pattern(@"\b(?:gh[pousr]_[A-Za-z0-9_]+|github_pat_[A-Za-z0-9_]+|sk-[A-Za-z0-9_-]{16,}|AKIA[A-Z0-9]{16}|eyJ[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+\.[A-Za-z0-9_-]+)"),
        Pattern("""(?i)\b(?:password|passwd|pwd|secret|client[_-]?secret|api[_-]?key|access[_-]?token|refresh[_-]?token|token|sig|authorization|connectionstring)\b["']?\s*[:=]\s*(?:"[^"]*(?:"|$)|'[^']*(?:'|$)|[^\s,;&}]+)"""),
        Pattern(@"(?i)https?://[^/\s:@]+:[^/\s@]+@")
    };

    private static Regex Pattern(string expression) => new(expression, RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    public static string Redact(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (value.Length > MaxTextLength) value = value[..MaxTextLength];
        try
        {
            foreach (var pattern in Patterns) value = pattern.Replace(value, "[REDACTED]");
            return value;
        }
        catch (RegexMatchTimeoutException)
        {
            return "[CONTENT OMITTED: redaction timed out]";
        }
    }

    public static void ValidateScope(string scope)
    {
        if (string.IsNullOrWhiteSpace(scope) || scope.Length > 200 ||
            !Regex.IsMatch(scope, @"^(?:repository:[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+|workspace:[a-f0-9]{64})$", RegexOptions.CultureInvariant))
            throw new ArgumentException("An explicit repository:owner/name or hashed workspace scope is required.");
    }

    public static string Hash(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();
}

/// <summary>Idempotent SQLite event journal with retention; it never executes stored content.</summary>
public sealed class TerminalEventStore(TerminalMemoryOptions options)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        if (!options.Enabled) throw new InvalidOperationException("Terminal capture is disabled.");
        Directory.CreateDirectory(options.RootPath);
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(options.RootPath, "events.db"),
            DefaultTimeout = 5
        }.ToString());
        try
        {
            await connection.OpenAsync(ct);
            using var command = connection.CreateCommand();
            command.CommandText = """
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS terminal_events (
                    id TEXT PRIMARY KEY, scope TEXT NOT NULL, received INTEGER NOT NULL,
                    digest TEXT NOT NULL, payload TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS terminal_events_scope ON terminal_events(scope, received);
                """;
            await command.ExecuteNonQueryAsync(ct);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }
    }

    public async Task<TerminalEvent> AppendAsync(TerminalEvent input, CancellationToken ct = default)
    {
        MemoryRedactor.ValidateScope(input.Scope);
        if (!input.Consent) throw new UnauthorizedAccessException("Terminal capture requires explicit consent.");
        if (input.Id == Guid.Empty || input.Command is null || input.Output is null ||
            string.IsNullOrWhiteSpace(input.SessionId) || input.SessionId.Length > 128 ||
            input.Tool is not ("powershell" or "bash" or "read_powershell" or "read_bash" or "Bash" or "PowerShell"))
            throw new ArgumentException("Invalid terminal event identity or tool.");
        var stored = input with
        {
            SessionId = MemoryRedactor.Hash(input.SessionId),
            Command = MemoryRedactor.Redact(input.Command),
            Output = MemoryRedactor.Redact(input.Output),
            Truncated = input.Truncated || input.Command.Length > MemoryRedactor.MaxTextLength || input.Output.Length > MemoryRedactor.MaxTextLength
        };
        var payload = JsonSerializer.Serialize(stored, Json);
        var digest = MemoryRedactor.Hash(payload);
        await using var connection = await OpenAsync(ct);
        using var transaction = connection.BeginTransaction();
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT digest FROM terminal_events WHERE id=$id";
        command.Parameters.AddWithValue("$id", input.Id.ToString("N"));
        var existing = await command.ExecuteScalarAsync(ct) as string;
        if (existing is not null && existing != digest)
            throw new InvalidOperationException("Event ID already exists with different content.");
        if (existing is null)
        {
            command.CommandText = "INSERT INTO terminal_events VALUES ($id,$scope,$received,$digest,$payload)";
            command.Parameters.AddWithValue("$scope", input.Scope);
            command.Parameters.AddWithValue("$received", DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            command.Parameters.AddWithValue("$digest", digest);
            command.Parameters.AddWithValue("$payload", payload);
            await command.ExecuteNonQueryAsync(ct);
        }
        command.Parameters.Clear();
        command.CommandText = """
            DELETE FROM terminal_events WHERE received < $cutoff;
            DELETE FROM terminal_events WHERE id IN (
                SELECT id FROM terminal_events ORDER BY received DESC, rowid DESC LIMIT -1 OFFSET $max);
            """;
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-Math.Clamp(options.RetentionDays, 1, 365)).ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$max", Math.Clamp(options.MaxEvents, 1, 100000));
        await command.ExecuteNonQueryAsync(ct);
        transaction.Commit();
        return stored;
    }

    public async Task<TerminalEvent?> GetAsync(Guid id, string scope, CancellationToken ct = default)
    {
        MemoryRedactor.ValidateScope(scope);
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM terminal_events WHERE id=$id AND scope=$scope AND received >= $cutoff";
        command.Parameters.AddWithValue("$id", id.ToString("N"));
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-Math.Clamp(options.RetentionDays, 1, 365)).ToUnixTimeSeconds());
        var payload = await command.ExecuteScalarAsync(ct) as string;
        return payload is null ? null : JsonSerializer.Deserialize<TerminalEvent>(payload, Json);
    }

    public async Task<IReadOnlyList<TerminalEvent>> ListAsync(string scope, CancellationToken ct = default)
    {
        MemoryRedactor.ValidateScope(scope);
        await using var connection = await OpenAsync(ct);
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT payload FROM terminal_events WHERE scope=$scope AND received >= $cutoff ORDER BY received DESC, rowid DESC LIMIT 10";
        command.Parameters.AddWithValue("$scope", scope);
        command.Parameters.AddWithValue("$cutoff", DateTimeOffset.UtcNow.AddDays(-Math.Clamp(options.RetentionDays, 1, 365)).ToUnixTimeSeconds());
        await using var reader = await command.ExecuteReaderAsync(ct);
        var results = new List<TerminalEvent>();
        while (await reader.ReadAsync(ct))
            results.Add(JsonSerializer.Deserialize<TerminalEvent>(reader.GetString(0), Json)!);
        return results;
    }
}

/// <summary>Scoped recall and explicit, provenance-linked promotion of observations into the graph.</summary>
public sealed class GroundedMemoryService(IGraphMemoryService memory, IKnowledgeGraphStore graphs, TerminalEventStore events)
{
    public async Task<IReadOnlyList<GraphNode>> RecallAsync(string scope, string? query, string graph = "default", CancellationToken ct = default)
    {
        MemoryRedactor.ValidateScope(scope);
        var terms = Regex.Matches(MemoryRedactor.Redact(query), @"[\p{L}\p{N}_-]{3,}")
            .Select(m => m.Value).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();
        var matches = new Dictionary<string, GraphNode>();
        foreach (var term in terms.Length == 0 ? new[] { "" } : terms)
        {
            foreach (var node in await memory.SearchAsync(graph, new GraphQuery { Scope = scope, Text = term, Limit = 5 }, ct))
                if (node.Type != "terminal_evidence") matches[node.Id] = node;
        }
        return matches.Values.OrderByDescending(n => n.UpdatedAt).Take(5)
            .Select(n => new GraphNode
            {
                Id = n.Id,
                Scope = n.Scope,
                Source = MemoryRedactor.Redact(n.Source),
                Name = MemoryRedactor.Redact(n.Name),
                Content = MemoryRedactor.Redact(n.Content),
                Type = n.Type,
                CreatedAt = n.CreatedAt,
                UpdatedAt = n.UpdatedAt
            }).ToArray();
    }

    public async Task<GraphNode> PromoteAsync(Guid eventId, string scope, string fact, bool confirmed, string graph = "default", CancellationToken ct = default)
    {
        if (!confirmed) throw new UnauthorizedAccessException("Promotion requires explicit confirmation of the fact.");
        var observation = await events.GetAsync(eventId, scope, ct) ?? throw new KeyNotFoundException("Observation not found in this scope.");
        if (string.IsNullOrWhiteSpace(fact) || fact.Length > 4000) throw new ArgumentException("Provide a fact of 1-4000 characters.");
        var node = GraphMemoryService.CreateMemoryNode(MemoryRedactor.Redact(fact), scope: scope);
        var evidence = new GraphNode
        {
            Id = "terminal-" + eventId.ToString("N"),
            Name = "Terminal observation",
            Type = "terminal_evidence",
            Scope = scope,
            Source = "terminal-event:" + eventId.ToString("N"),
            Properties = new()
            {
                ["tool"] = System.Text.Json.Nodes.JsonValue.Create(observation.Tool),
                ["observedAt"] = System.Text.Json.Nodes.JsonValue.Create(observation.Timestamp.ToString("O"))
            }
        };
        node = node with { Source = evidence.Source, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow };
        var merged = await graphs.MergeAsync(graph, new KnowledgeGraph
        {
            Name = graph,
            Nodes = [node, evidence],
            Edges = [new GraphEdge
            {
                Id = "edge-" + MemoryRedactor.Hash($"{node.Id}\u001fsupported_by\u001f{evidence.Id}")[..16],
                SourceId = node.Id, TargetId = evidence.Id, Type = "supported_by"
            }]
        }, ct);
        return merged.Nodes.Single(n => n.Id == node.Id);
    }
}
