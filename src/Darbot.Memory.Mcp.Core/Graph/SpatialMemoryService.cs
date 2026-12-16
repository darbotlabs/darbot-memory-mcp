using Darbot.Memory.Mcp.Core.Memory;

namespace Darbot.Memory.Mcp.Core.Graph;

/// <summary>Exact-scope graph evidence and spatial views. Layout distance is not semantic evidence.</summary>
public sealed class SpatialMemoryService(IKnowledgeGraphStore store)
{
    public async Task<KnowledgeGraph> SnapshotAsync(string graphName, string scope, CancellationToken ct = default)
    {
        MemoryRedactor.ValidateScope(scope);
        var graph = await store.GetAsync(graphName, ct) ?? throw new KeyNotFoundException("Graph not found.");
        var now = DateTimeOffset.UtcNow;
        var nodes = graph.Nodes.Where(n => n.Scope == scope && n.IsLatest &&
            (n.ValidFrom is null || n.ValidFrom <= now) && (n.ValidTo is null || n.ValidTo > now)).ToList();
        if (nodes.Count > 500) throw new ArgumentException("Spatial evidence views are limited to 500 nodes per scope.");
        var ids = nodes.Select(n => n.Id).ToHashSet(StringComparer.Ordinal);
        // Metadata and clusters may contain other scopes, so return only the scoped projection.
        return new KnowledgeGraph
        {
            Id = graph.Id,
            Name = graph.Name,
            CreatedAt = graph.CreatedAt,
            UpdatedAt = graph.UpdatedAt,
            Nodes = nodes,
            Edges = graph.Edges.Where(e => ids.Contains(e.SourceId) && ids.Contains(e.TargetId) &&
                (e.Scope is null || e.Scope == scope) && (e.ValidFrom is null || e.ValidFrom <= now) &&
                (e.ValidTo is null || e.ValidTo > now) && (e.ExpiredAt is null || e.ExpiredAt > now)).ToList()
        };
    }

    public async Task<KnowledgeGraph> LayoutAsync(string graphName, string scope, bool confirmed, CancellationToken ct = default)
    {
        MemoryRedactor.ValidateScope(scope);
        if (!confirmed) throw new UnauthorizedAccessException("Layout changes require explicit confirmation.");
        if (store is not DdbKnowledgeGraphStore ddb) throw new NotSupportedException("Persistent spatial layout requires the DDB backend.");
        await ddb.LayoutAsync(graphName, scope, ct);
        return await SnapshotAsync(graphName, scope, ct);
    }

    public async Task<IReadOnlyList<SpatialMatch>> NearestAsync(string graphName, string scope, double x, double y, double z, int limit = 5, CancellationToken ct = default)
    {
        if (!double.IsFinite(x) || !double.IsFinite(y) || !double.IsFinite(z)) throw new ArgumentException("Finite coordinates are required.");
        var graph = await SnapshotAsync(graphName, scope, ct);
        return graph.Nodes.Where(n => n.Position is { } p && double.IsFinite(p.X) && double.IsFinite(p.Y) && double.IsFinite(p.Z))
            .Select(n => new SpatialMatch(n, Math.Sqrt(Math.Pow(n.Position!.Value.X - x, 2) +
                Math.Pow(n.Position.Value.Y - y, 2) + Math.Pow(n.Position.Value.Z - z, 2))))
            .OrderBy(m => m.Distance).ThenBy(m => m.Node.Id, StringComparer.Ordinal).Take(Math.Clamp(limit, 1, 25)).ToArray();
    }

    public async Task<EvidencePath> PathAsync(string graphName, string scope, string fromId, string toId, int maxHops = 4, CancellationToken ct = default)
    {
        var graph = await SnapshotAsync(graphName, scope, ct);
        var nodes = graph.Nodes.ToDictionary(n => n.Id);
        if (!nodes.ContainsKey(fromId) || !nodes.ContainsKey(toId)) throw new KeyNotFoundException("Both nodes must exist in the requested scope.");
        var queue = new Queue<(string Id, List<GraphEdge> Edges, List<string> Nodes)>();
        queue.Enqueue((fromId, [], [fromId]));
        var visited = new HashSet<string> { fromId };
        while (queue.TryDequeue(out var step))
        {
            if (step.Id == toId)
                return new(true, step.Nodes.Select(id => nodes[id]).ToArray(), step.Edges);
            if (step.Edges.Count >= Math.Clamp(maxHops, 0, 8)) continue;
            foreach (var edge in graph.Edges.Where(e => e.SourceId == step.Id || (e.Bidirectional && e.TargetId == step.Id)).OrderBy(e => e.Id, StringComparer.Ordinal))
            {
                var target = edge.SourceId == step.Id ? edge.TargetId : edge.SourceId;
                if (visited.Add(target)) queue.Enqueue((target, [.. step.Edges, edge], [.. step.Nodes, target]));
            }
        }
        return new(false, [], []);
    }
}

public sealed record SpatialMatch(GraphNode Node, double Distance);
public sealed record EvidencePath(bool Found, IReadOnlyList<GraphNode> Nodes, IReadOnlyList<GraphEdge> Edges);
