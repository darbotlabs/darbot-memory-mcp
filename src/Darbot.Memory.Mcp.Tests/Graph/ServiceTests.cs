using Darbot.Memory.Mcp.Core.Graph;
using Darbot.Memory.Mcp.Core.Memory;
using Darbot.Memory.Mcp.Api.Memory;
using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Darbot.Memory.Mcp.Tests.Graph;

public class GraphMemoryServiceTests : IDisposable
{
    private readonly TempDir _dir = new();
    private readonly GraphMemoryConfiguration _config;
    private readonly GraphMemoryService _service;

    public GraphMemoryServiceTests()
    {
        _config = new GraphMemoryConfiguration { RootPath = _dir.Path, MaxImportBytes = 5_000 };
        _service = new GraphMemoryService(new GraphSchemaRegistry(GraphServiceCollectionExtensions.CreateAdapters()), new JsonFileKnowledgeGraphStore(_dir.Path), _config);
    }

    public void Dispose() => _dir.Dispose();

    [Fact]
    public async Task Relate_ValidatesNodesAndIsIdempotent()
    {
        var a = await _service.RememberAsync("g", "one");
        var b = await _service.RememberAsync("g", "two");
        var e1 = await _service.RelateAsync("g", a.Id, b.Id, "updates", "two replaces one");
        var e2 = await _service.RelateAsync("g", a.Id, b.Id, "updates");
        e1.Id.Should().Be(e2.Id);
        e1.Fact.Should().Be("two replaces one");
        (await _service.GetGraphAsync("g"))!.Edges.Should().ContainSingle();
        await _service.Invoking(s => s.RelateAsync("g", a.Id, "ghost", "x")).Should().ThrowAsync<KeyNotFoundException>();
        await _service.Invoking(s => s.RelateAsync("g", "ghost", b.Id, "x")).Should().ThrowAsync<KeyNotFoundException>();
        await _service.Invoking(s => s.RelateAsync("g", a.Id, b.Id, " ")).Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task EvidencePath_RespectsDirectionScopeAndHopLimit()
    {
        const string scope = "repository:example/one";
        var store = new JsonFileKnowledgeGraphStore(_dir.Path);
        await store.SaveAsync(new KnowledgeGraph
        {
            Name = "g",
            Nodes = [
                new() { Id = "a", Name = "A", Scope = scope, Position = new(0, 0, 0) },
                new() { Id = "b", Name = "B", Scope = scope, Position = new(4, 0, 0) },
                new() { Id = "c", Name = "C", Scope = scope, Position = new(9, 0, 0) },
                new() { Id = "private", Name = "Other", Scope = "repository:example/two", Position = new(0, 0, 0) }
            ],
            Edges = [
                new() { Id = "ab", SourceId = "a", TargetId = "b", Type = "requires", Fact = "A requires B", Source = "source:ab" },
                new() { Id = "bc", SourceId = "b", TargetId = "c", Type = "requires" },
                new() { Id = "ap", SourceId = "a", TargetId = "private", Type = "requires" },
                new() { Id = "pc", SourceId = "private", TargetId = "c", Type = "requires" }
            ]
        });
        var spatial = new SpatialMemoryService(store);
        (await spatial.PathAsync("g", scope, "a", "c", 1)).Found.Should().BeFalse();
        var path = await spatial.PathAsync("g", scope, "a", "c", 2);
        path.Nodes.Select(n => n.Id).Should().Equal("a", "b", "c");
        path.Edges[0].Source.Should().Be("source:ab");
        (await spatial.PathAsync("g", scope, "c", "a")).Found.Should().BeFalse();
        await spatial.Invoking(s => s.PathAsync("g", scope, "a", "private")).Should().ThrowAsync<KeyNotFoundException>();
        var nearest = await spatial.NearestAsync("g", scope, 0, 0, 0);
        nearest.Select(n => n.Node.Id).Should().Equal("a", "b", "c");
        nearest[1].Distance.Should().Be(4);
    }

    [Fact]
    public async Task TerminalJournal_RequiresConsent_RedactsAndSurvivesRetryAndRestart()
    {
        var options = new TerminalMemoryOptions { Enabled = true, RootPath = _dir.Path, MaxEvents = 2 };
        var store = new TerminalEventStore(options);
        var observation = new TerminalEvent
        {
            Id = Guid.NewGuid(),
            Scope = "repository:example/one",
            SessionId = "session",
            Tool = "powershell",
            Command = "password=sample-private-value",
            Output = "Authorization: Bearer sample-token"
        };
        await store.Invoking(s => s.AppendAsync(observation)).Should().ThrowAsync<UnauthorizedAccessException>();
        observation = observation with { Consent = true };
        var saved = await store.AppendAsync(observation);
        saved.Command.Should().NotContain("sample-private-value");
        saved.Output.Should().NotContain("sample-token");
        saved.SessionId.Should().NotBe("session");
        MemoryRedactor.Redact("password=\"" + new string('x', MemoryRedactor.MaxTextLength) + "\"").Should().Be("[REDACTED]");
        (await store.AppendAsync(observation)).Should().BeEquivalentTo(saved);
        var reopened = new TerminalEventStore(options);
        (await reopened.GetAsync(observation.Id, observation.Scope)).Should().BeEquivalentTo(saved);
        (await reopened.ListAsync(observation.Scope)).Should().ContainSingle();
        (await reopened.ListAsync("repository:example/two")).Should().BeEmpty();
        (await reopened.GetAsync(observation.Id, "repository:example/two")).Should().BeNull();
        await reopened.Invoking(s => s.AppendAsync(observation with { Output = "different" })).Should().ThrowAsync<InvalidOperationException>();
        await reopened.Invoking(s => s.AppendAsync(observation with { Command = null! })).Should().ThrowAsync<ArgumentException>();
        await reopened.AppendAsync(observation with { Id = Guid.NewGuid() });
        await reopened.AppendAsync(observation with { Id = Guid.NewGuid() });
        (await reopened.GetAsync(observation.Id, observation.Scope)).Should().BeNull("the count cap evicts oldest observations");
    }

    [Fact]
    public async Task Promotion_RequiresConfirmationAndSameScope_AndPersistsEvidence()
    {
        var store = new TerminalEventStore(new() { Enabled = true, RootPath = Path.Combine(_dir.Path, "events") });
        var observation = new TerminalEvent
        {
            Id = Guid.NewGuid(),
            Scope = "repository:example/one",
            SessionId = "s",
            Tool = "bash",
            Output = "dotnet test passed",
            Consent = true
        };
        await store.AppendAsync(observation);
        var graphs = new JsonFileKnowledgeGraphStore(_dir.Path);
        var memory = new GroundedMemoryService(_service, graphs, store);
        await memory.Invoking(m => m.PromoteAsync(observation.Id, observation.Scope, "Use dotnet test", false))
            .Should().ThrowAsync<UnauthorizedAccessException>();
        await memory.Invoking(m => m.PromoteAsync(observation.Id, "repository:example/two", "Use dotnet test", true))
            .Should().ThrowAsync<KeyNotFoundException>();
        var node = await memory.PromoteAsync(observation.Id, observation.Scope, "Use dotnet test", true, "g");
        var persisted = (await new JsonFileKnowledgeGraphStore(_dir.Path).GetAsync("g"))!;
        persisted.Nodes.Should().HaveCount(2);
        persisted.Edges.Should().ContainSingle(e => e.SourceId == node.Id && e.Type == "supported_by");
        node.Source.Should().Be("terminal-event:" + observation.Id.ToString("N"));
        var reader = new GraphMemoryService(new GraphSchemaRegistry(GraphServiceCollectionExtensions.CreateAdapters()), graphs, _config);
        memory = new GroundedMemoryService(reader, graphs, store);
        (await memory.RecallAsync(observation.Scope, "dotnet", "g")).Should().ContainSingle(n => n.Id == node.Id);
        (await memory.RecallAsync("repository:example/two", "dotnet", "g")).Should().BeEmpty();
    }

    [Fact]
    public void ShellHook_NormalizesSupportedDialectsWithoutCapturingOtherTools()
    {
        using var copilot = JsonDocument.Parse("""{"sessionId":"session","toolName":"powershell","toolArgs":"{\"command\":\"token=private-value\"}","toolResult":{"resultType":"success","textResultForLlm":"Bearer private-output"}}""");
        var captured = MemoryHook.Normalize(copilot.RootElement, "repository:example/one")!;
        captured.ToolSucceeded.Should().BeTrue();
        captured.Command.Should().NotContain("private-value");
        captured.Output.Should().NotContain("private-output").And.Contain("[REDACTED]");
        using var claude = JsonDocument.Parse("""{"session_id":"session","tool_name":"Bash","tool_input":{"command":"dotnet test"},"tool_response":{"stdout":"pass","stderr":"warning","exit_code":0}}""");
        captured = MemoryHook.Normalize(claude.RootElement, "repository:example/one")!;
        captured.Output.Should().Be("pass\nwarning");
        captured.ExitCode.Should().Be(0);
        using var other = JsonDocument.Parse("""{"session_id":"s","tool_name":"Read","tool_input":{"file_path":"secret.txt"}}""");
        MemoryHook.Normalize(other.RootElement, "repository:example/one").Should().BeNull();
    }
}
