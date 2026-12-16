using System.Text.Json;
using System.Text.Json.Nodes;
using Darbot.Memory.Mcp.Core.Graph;
using FluentAssertions;
using Xunit;

namespace Darbot.Memory.Mcp.Tests.Graph;

public class AdapterRoundTripTests
{
    private static readonly GraphSchemaRegistry Registry = new(GraphServiceCollectionExtensions.CreateAdapters());

    private const string ThreeDkg = """
    {"id":"g1","name":"Demo","version":"1.2.0",
     "entities":[
       {"id":"e1","type":"person","name":"Ada Lovelace","description":"Mathematician","aliases":["Countess of Lovelace"],
        "properties":{"born":1815,"field":"math"},"position":{"x":1,"y":2,"z":3},"cluster":"c1","source":{"documentId":"d1"},"createdAt":"2024-01-01T00:00:00Z"},
       {"id":"e2","type":"concept","name":"Analytical Engine","cluster":"c1"}],
     "relationships":[{"id":"r1","type":"worked_on","sourceId":"e1","targetId":"e2","weight":0.9,"label":"worked on","bidirectional":false}],
     "clusters":[{"id":"c1","name":"Computing","color":"#ffffff"}],
     "flashcards":[{"id":"f1","title":"Note","content":"Body","agentId":"a1","tags":["x"],"zone":"workspace"}],
     "semanticPaths":[{"id":"sp1"}],"viewState":{"zoom":2}}
    """;

    private const string ThreeDkgTriples = """
    [{"subject":"Ada","predicate":"worked_with","object":"Babbage","subjectType":"person","confidence":0.8,"source":"wiki"},
     {"subject":"Babbage","predicate":"designed","object":"Difference Engine"}]
    """;

    private const string KgForge = """
    {"@context":{"@vocab":"https://schema.org/"},"@graph":[
      {"@id":"https://x.org/p/alice","@type":"Person","name":"Alice","knows":{"@id":"https://x.org/p/bob"},"worksFor":{"@id":"https://x.org/o/acme"}},
      {"@id":"https://x.org/p/bob","@type":"Person","name":"Bob","email":"bob@x.org"},
      {"@id":"https://x.org/o/acme","@type":"Organization","name":"Acme","description":"Company"}]}
    """;

    private const string Supermemory = """
    {"documents":[{"id":"doc1","customId":"c1","title":"Spec","content":"Long text","summary":"S","type":"text","status":"done","containerTags":["proj"],"metadata":{"k":"v"},"createdAt":"2024-05-01T10:00:00Z"}],
     "memories":[
       {"id":"m1","memory":"User likes tea","spaceId":"proj","version":1,"isLatest":false,"memoryRelations":{}},
       {"id":"m2","memory":"User likes green tea","spaceId":"proj","version":2,"isLatest":true,"parentMemoryId":"m1","rootMemoryId":"m1","isInference":false,"memoryRelations":{"m1":"updates"}}]}
    """;

    private const string McpMemory = """
    {"type":"entity","name":"John_Smith","entityType":"person","observations":["Speaks fluent Spanish","Graduated in 2019"]}
    {"type":"entity","name":"Anthropic","entityType":"organization","observations":[]}
    {"type":"relation","from":"John_Smith","to":"Anthropic","relationType":"works_at"}
    """;

    private const string Mem0 = """
    {"results":[
       {"id":"mem-1","memory":"Likes pizza","hash":"h1","metadata":{"a":1},"user_id":"alice","categories":["food"],"created_at":"2024-01-01T00:00:00-07:00","updated_at":null,"score":0.9},
       {"id":"mem-2","memory":"Works at Acme","user_id":"alice","agent_id":"bot"}],
     "relations":[
       {"source":"alice","relationship":"works_at","destination":"acme"},
       {"source":"alice","source_type":"person","relationship":"likes","destination":"pizza","destination_type":"food"}]}
    """;

    private const string Graphiti = """
    {"nodes":[
       {"uuid":"n1","name":"Kamala Harris","labels":["Entity","Person"],"summary":"Politician","group_id":"g","created_at":"2024-01-01T00:00:00Z","attributes":{"party":"D"}},
       {"uuid":"n2","name":"California","labels":["Entity"],"summary":"State","group_id":"g"}],
     "edges":[{"uuid":"e1","source_node_uuid":"n1","target_node_uuid":"n2","name":"WAS_ATTORNEY_GENERAL_OF","fact":"Kamala Harris was AG of California",
        "valid_at":"2011-01-03T00:00:00Z","invalid_at":"2017-01-03T00:00:00Z","expired_at":null,"created_at":"2024-01-01T00:00:00Z","episodes":["ep1"]}],
     "episodes":[{"uuid":"ep1","name":"Episode 1","content":"Kamala was AG","source":"text","source_description":"news","valid_at":"2024-01-01T00:00:00Z"}]}
    """;

    private const string Letta = """
    {"blocks":[{"id":"block-1","label":"human","value":"Name: Sam","limit":2000,"description":"about user","read_only":false},
               {"label":"persona","value":"I am helpful"}],
     "passages":[{"id":"passage-1","text":"Sam likes hiking","embedding":[0.5,0.25],"metadata":{"src":"chat"},"created_at":"2024-02-01T00:00:00Z"}]}
    """;

    private const string JsonLd = """
    {"@context":"https://schema.org","@graph":[
      {"@id":"urn:a","@type":"Person","name":"Ann","sameAs":"https://x.org/ann","knows":{"@id":"urn:b"}},
      {"@id":"urn:b","@type":"Person","name":"Ben","alternateName":["Benny"]}]}
    """;

    private const string GraphMl = """
    <?xml version="1.0" encoding="UTF-8"?>
    <graphml xmlns="http://graphml.graphdrawing.org/xmlns">
      <key id="d0" for="node" attr.name="name" attr.type="string"/>
      <key id="d1" for="node" attr.name="color" attr.type="string"/>
      <key id="d2" for="edge" attr.name="weight" attr.type="double"/>
      <graph id="G" edgedefault="directed">
        <node id="n0"><data key="d0">Alpha</data><data key="d1">red</data></node>
        <node id="n1"><data key="d0">Beta</data></node>
        <edge id="e0" source="n0" target="n1"><data key="d2">1.5</data></edge>
      </graph>
    </graphml>
    """;

    public static string ObsidianVault() => JsonSerializer.Serialize(new Dictionary<string, string>
    {
        ["People/Alice.md"] = "---\nid: alice\ntype: person\naliases: [Al]\ntags:\n  - team\ncreated: 2024-01-02\nrole: engineer\n---\nAlice works with [[Bob|my friend]] on #project.\n\n## Observations\n- Likes tea\n\n## Relations\n- manager_of:: [[Bob]]\n",
        ["Bob.md"] = "---\ntype: person\n---\nBob's note.\nreports_to:: [[Alice#Intro]]\n\n## Observations\n- Joined 2023\n",
        ["Board.canvas"] = """{"nodes":[{"id":"alice","type":"text","x":10,"y":20,"width":250,"height":60,"text":"Alice"},{"id":"cX","type":"text","x":300,"y":20,"width":250,"height":60,"text":"Loose idea"}],"edges":[{"id":"e1","fromNode":"alice","toNode":"cX","label":"inspires"}]}"""
    });

    public static IEnumerable<object[]> Fixtures()
    {
        yield return new object[] { "3dkg", ThreeDkg, 3, 1 };
        yield return new object[] { "3dkg", ThreeDkgTriples, 3, 2 };
        yield return new object[] { "kgforge", KgForge, 3, 2 };
        yield return new object[] { "supermemory", Supermemory, 3, 1 };
        yield return new object[] { "mcp-memory", McpMemory, 2, 1 };
        yield return new object[] { "mem0", Mem0, 5, 2 };
        yield return new object[] { "graphiti", Graphiti, 3, 1 };
        yield return new object[] { "letta", Letta, 3, 0 };
        yield return new object[] { "jsonld", JsonLd, 2, 1 };
        yield return new object[] { "graphml", GraphMl, 2, 1 };
        yield return new object[] { "obsidian", ObsidianVault(), 3, 4 };
    }

    private static string ExportPayload(Core.Graph.GraphExportResult export)
        => export.Files is null ? export.Content! : JsonSerializer.Serialize(export.Files);

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Import_Export_Import_PreservesCounts(string schema, string payload, int nodes, int edges)
    {
        var adapter = Registry.GetRequired(schema);
        var first = adapter.Import(payload, "t");
        first.Graph.Nodes.Should().HaveCount(nodes);
        first.Graph.Edges.Should().HaveCount(edges);
        first.Graph.Nodes.Select(n => n.Id).Should().OnlyHaveUniqueItems();

        var exported = adapter.Export(first.Graph);
        exported.Schema.Should().Be(adapter.Name);
        var second = adapter.Import(ExportPayload(exported), "t");
        second.Graph.Nodes.Should().HaveCount(nodes);
        second.Graph.Edges.Should().HaveCount(edges);
        second.Graph.Nodes.Select(n => n.Id).Should().BeEquivalentTo(first.Graph.Nodes.Select(n => n.Id));
        second.Graph.Nodes.Select(n => n.Name).Should().BeEquivalentTo(first.Graph.Nodes.Select(n => n.Name));
    }

    [Fact]
    public void DarbotKg_IsLossless()
    {
        var adapter = Registry.GetRequired("darbot-kg");
        var g = new KnowledgeGraph
        {
            Name = "n",
            Nodes = { new GraphNode { Id = "a", Name = "A", Embedding = new[] { 1f }, Position = new GraphPosition(1, 2, 3), Properties = { ["x"] = JsonNode.Parse("{\"y\":[1,2]}") }, ValidTo = DateTimeOffset.Parse("2030-01-01T00:00:00Z") } },
            Edges = { new GraphEdge { Id = "e", SourceId = "a", TargetId = "a", Fact = "self" } },
            Metadata = { ["m"] = JsonValue.Create("v") }
        };
        var back = adapter.Import(adapter.Export(g).Content!, "renamed").Graph;
        back.Name.Should().Be("renamed");
        back.Nodes.Single().Should().BeEquivalentTo(g.Nodes.Single(), o => o.Excluding(n => n.Properties));
        back.Nodes.Single().Properties["x"]!["y"]![1]!.GetValue<int>().Should().Be(2);
        back.Edges.Single().Fact.Should().Be("self");
        back.Metadata["m"]!.GetValue<string>().Should().Be("v");
    }
}
