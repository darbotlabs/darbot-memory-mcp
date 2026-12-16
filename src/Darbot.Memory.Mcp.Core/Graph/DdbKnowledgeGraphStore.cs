using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;

namespace Darbot.Memory.Mcp.Core.Graph;

/// <summary>Canonical graphs persisted by the local DDB API, with optimistic transactional writes.</summary>
public sealed class DdbKnowledgeGraphStore : IKnowledgeGraphStore, IDisposable
{
    private readonly HttpClient _http;
    private readonly int _maxBytes;

    public DdbKnowledgeGraphStore(GraphMemoryConfiguration config)
    {
        var uri = new Uri(config.DdbEndpoint);
        if (!uri.IsLoopback || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0 || uri.AbsolutePath != "/")
            throw new ArgumentException("DDB must use a loopback HTTP origin.");
        var token = Environment.GetEnvironmentVariable(config.DdbTokenEnvironmentVariable);
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("DDB memory credential is not configured.");
        _http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false, UseCookies = false })
        {
            BaseAddress = uri,
            Timeout = TimeSpan.FromSeconds(30)
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        _maxBytes = config.MaxImportBytes;
    }

    public void Dispose() => _http.Dispose();

    private static string PathFor(string name) => "/v1/knowledge/" + Uri.EscapeDataString(JsonFileKnowledgeGraphStore.SafeName(name));

    private async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken ct)
    {
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"DDB graph operation returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[8192];
        int count;
        while ((count = await stream.ReadAsync(chunk, ct)) > 0)
        {
            if (buffer.Length + count > _maxBytes) throw new InvalidOperationException("DDB response exceeds the graph size limit.");
            buffer.Write(chunk, 0, count);
        }
        return JsonSerializer.Deserialize<T>(buffer.GetBuffer().AsSpan(0, (int)buffer.Length), GraphJson.Options)
            ?? throw new InvalidOperationException("DDB returned an empty graph response.");
    }

    private async Task<(KnowledgeGraph? Graph, string? Revision)> LoadAsync(string name, CancellationToken ct)
    {
        using var response = await _http.GetAsync(PathFor(name), HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.NotFound) return (null, null);
        var graph = await ReadAsync<KnowledgeGraph>(response, ct);
        return (graph, response.Headers.ETag?.ToString() ?? throw new InvalidOperationException("DDB revision is missing."));
    }

    public async Task<IReadOnlyList<KnowledgeGraph>> ListAsync(CancellationToken ct = default)
    {
        using var response = await _http.GetAsync("/v1/knowledge", HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadAsync<List<KnowledgeGraph>>(response, ct);
    }

    public async Task<KnowledgeGraph?> GetAsync(string name, CancellationToken ct = default) => (await LoadAsync(name, ct)).Graph;

    private async Task<KnowledgeGraph?> ChangeAsync(string name, Func<KnowledgeGraph?, KnowledgeGraph?> change, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 12; attempt++)
        {
            var (current, revision) = await LoadAsync(name, ct);
            var next = change(current);
            if (current is null && next is null) return null;
            using var request = new HttpRequestMessage(next is null ? HttpMethod.Delete : HttpMethod.Put, PathFor(name));
            request.Headers.TryAddWithoutValidation(revision is null ? "If-None-Match" : "If-Match", revision ?? "*");
            if (next is not null)
            {
                var bytes = JsonSerializer.SerializeToUtf8Bytes(next, GraphJson.Options);
                if (bytes.Length > _maxBytes) throw new ArgumentException("Graph exceeds the configured size limit.");
                request.Content = new ByteArrayContent(bytes);
                request.Content.Headers.ContentType = new("application/json");
            }
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            if (response.StatusCode == HttpStatusCode.PreconditionFailed)
            {
                await Task.Delay(10 * (attempt + 1), ct);
                continue;
            }
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"DDB graph write returned HTTP {(int)response.StatusCode}.", null, response.StatusCode);
            return next;
        }
        throw new InvalidOperationException("DDB graph changed too frequently; retry the operation.");
    }

    public async Task SaveAsync(KnowledgeGraph graph, CancellationToken ct = default) =>
        await ChangeAsync(graph.Name, _ => graph, ct);

    public async Task<KnowledgeGraph> MergeAsync(string name, KnowledgeGraph incoming, CancellationToken ct = default) =>
        (await ChangeAsync(name, existing =>
        {
            var graph = existing ?? new KnowledgeGraph { Name = name, Namespace = incoming.Namespace };
            return graph with
            {
                Nodes = graph.Nodes.Concat(incoming.Nodes).GroupBy(n => n.Id).Select(g => g.Last()).ToList(),
                Edges = graph.Edges.Concat(incoming.Edges).GroupBy(e => e.Id).Select(g => g.Last()).ToList(),
                Clusters = graph.Clusters.Concat(incoming.Clusters).GroupBy(c => c.Id).Select(g => g.Last()).ToList(),
                Metadata = graph.Metadata.Concat(incoming.Metadata).GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.Last().Value),
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }, ct))!;

    public async Task<bool> DeleteAsync(string name, CancellationToken ct = default)
    {
        var existed = false;
        await ChangeAsync(name, graph => { existed = graph is not null; return null; }, ct);
        return existed;
    }

    public async Task<GraphNode> UpsertNodeAsync(string graphName, GraphNode node, CancellationToken ct = default)
    {
        var graph = await ChangeAsync(graphName, existing =>
        {
            var current = existing ?? new KnowledgeGraph { Name = graphName };
            var previous = current.Nodes.FirstOrDefault(n => n.Id == node.Id);
            var now = DateTimeOffset.UtcNow;
            var stored = node with { CreatedAt = previous?.CreatedAt ?? node.CreatedAt ?? now, UpdatedAt = now };
            return current with { Nodes = current.Nodes.Where(n => n.Id != node.Id).Append(stored).ToList(), UpdatedAt = now };
        }, ct);
        return graph!.Nodes.Single(n => n.Id == node.Id);
    }

    public async Task<GraphEdge> UpsertEdgeAsync(string graphName, GraphEdge edge, CancellationToken ct = default)
    {
        var graph = await ChangeAsync(graphName, existing =>
        {
            var current = existing ?? new KnowledgeGraph { Name = graphName };
            var previous = current.Edges.FirstOrDefault(e => e.Id == edge.Id);
            var stored = edge with { CreatedAt = previous?.CreatedAt ?? edge.CreatedAt ?? DateTimeOffset.UtcNow };
            return current with { Edges = current.Edges.Where(e => e.Id != edge.Id).Append(stored).ToList(), UpdatedAt = DateTimeOffset.UtcNow };
        }, ct);
        return graph!.Edges.Single(e => e.Id == edge.Id);
    }

    public async Task<bool> DeleteNodeAsync(string graphName, string nodeId, CancellationToken ct = default)
    {
        var existed = false;
        await ChangeAsync(graphName, graph =>
        {
            existed = graph?.Nodes.Any(n => n.Id == nodeId) == true;
            return !existed ? graph : graph! with
            {
                Nodes = graph.Nodes.Where(n => n.Id != nodeId).ToList(),
                Edges = graph.Edges.Where(e => e.SourceId != nodeId && e.TargetId != nodeId).ToList(),
                Clusters = graph.Clusters.Select(c => c with { NodeIds = c.NodeIds.Where(id => id != nodeId).ToList() }).ToList(),
                UpdatedAt = DateTimeOffset.UtcNow
            };
        }, ct);
        return existed;
    }

    public async Task<IReadOnlyList<GraphNode>> SearchNodesAsync(string graphName, GraphQuery query, CancellationToken ct = default)
    {
        var graph = await GetAsync(graphName, ct);
        var terms = (query.Text ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return (graph?.Nodes ?? []).Where(n => JsonFileKnowledgeGraphStore.Matches(n, query))
            .Select(n => (Node: n, Score: JsonFileKnowledgeGraphStore.Score(n, terms))).Where(r => r.Score >= 0)
            .OrderByDescending(r => r.Score).ThenByDescending(r => r.Node.UpdatedAt ?? DateTimeOffset.MinValue)
            .ThenBy(r => r.Node.Name, StringComparer.OrdinalIgnoreCase)
            .Take(query.Limit <= 0 ? 25 : Math.Min(query.Limit, 1000)).Select(r => r.Node).ToArray();
    }

    public async Task<GraphNeighborhood?> GetNeighborhoodAsync(string graphName, string nodeId, int depth = 1, CancellationToken ct = default)
    {
        var graph = await GetAsync(graphName, ct);
        var root = graph?.Nodes.FirstOrDefault(n => n.Id == nodeId);
        if (root is null) return null;
        var ids = graph!.Nodes.Select(n => n.Id).ToHashSet();
        var visited = new HashSet<string> { nodeId };
        for (var level = 0; level < Math.Clamp(depth, 0, 4); level++)
        {
            var next = graph.Edges.Where(e => visited.Contains(e.SourceId) || visited.Contains(e.TargetId))
                .SelectMany(e => new[] { e.SourceId, e.TargetId }).Where(ids.Contains).ToArray();
            visited.UnionWith(next);
        }
        return new(root, graph.Nodes.Where(n => n.Id != nodeId && visited.Contains(n.Id)).ToList(),
            graph.Edges.Where(e => visited.Contains(e.SourceId) && visited.Contains(e.TargetId)).ToList());
    }

    /// <summary>Run DDB's actual force-directed layout and persist positions transactionally.</summary>
    public async Task<KnowledgeGraph> LayoutAsync(string graphName, string scope, CancellationToken ct)
    {
        var (_, revision) = await LoadAsync(graphName, ct);
        if (revision is null) throw new KeyNotFoundException("Graph not found.");
        using var request = new HttpRequestMessage(HttpMethod.Post, PathFor(graphName) + "/layout");
        request.Headers.TryAddWithoutValidation("If-Match", revision);
        request.Content = JsonContent.Create(new { scope });
        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        return await ReadAsync<KnowledgeGraph>(response, ct);
    }
}
