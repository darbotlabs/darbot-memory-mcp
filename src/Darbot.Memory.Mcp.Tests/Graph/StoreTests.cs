using Darbot.Memory.Mcp.Core.Graph;
using FluentAssertions;
using Xunit;

namespace Darbot.Memory.Mcp.Tests.Graph;

public sealed class TempDir : IDisposable
{
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "darbot-graph-" + Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}

public class KnowledgeGraphStoreTests : IDisposable
{
    private readonly TempDir _dir = new();

    public void Dispose() => _dir.Dispose();

    private JsonFileKnowledgeGraphStore NewStore() => new(_dir.Path);

    private static GraphNode Node(string id, string name) => new() { Id = id, Name = name };

    [Fact]
    public async Task Persists_AcrossInstances_AndWritesAtomicFile()
    {
        var store = NewStore();
        await store.UpsertNodeAsync("My Graph", Node("a", "Alpha"));
        await store.UpsertNodeAsync("My Graph", Node("b", "Beta"));
        await store.UpsertEdgeAsync("My Graph", new GraphEdge { Id = "e", SourceId = "a", TargetId = "b" });

        File.Exists(Path.Combine(_dir.Path, "my_graph.kg.json")).Should().BeTrue();
        Directory.GetFiles(_dir.Path, "*.tmp").Should().BeEmpty();

        var reloaded = await NewStore().GetAsync("my graph");
        reloaded.Should().NotBeNull();
        reloaded!.Name.Should().Be("My Graph");
        reloaded.Nodes.Should().HaveCount(2);
        reloaded.Edges.Should().ContainSingle().Which.Type.Should().Be("related_to");
        (await NewStore().ListAsync()).Should().HaveCount(1);
    }

    [Fact]
    public async Task ConcurrentUpserts_AreThreadSafe()
    {
        var store = NewStore();
        await Task.WhenAll(Enumerable.Range(0, 60).Select(i => Task.Run(() => store.UpsertNodeAsync("g", Node($"n{i}", $"N{i}")))));
        (await store.GetAsync("g"))!.Nodes.Should().HaveCount(60);
        (await NewStore().GetAsync("g"))!.Nodes.Should().HaveCount(60);
    }

}
