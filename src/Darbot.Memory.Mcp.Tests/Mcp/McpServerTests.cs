using System.Net;
using System.Text;
using System.Text.Json;
using Darbot.Memory.Mcp.Api.Authentication;
using Darbot.Memory.Mcp.Api.Mcp;
using Darbot.Memory.Mcp.Api.Memory;
using Darbot.Memory.Mcp.Core.Memory;
using Darbot.Memory.Mcp.Core.Configuration;
using Darbot.Memory.Mcp.Core.Graph;
using Darbot.Memory.Mcp.Core.Interfaces;
using Darbot.Memory.Mcp.Core.Models;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;
using Xunit;

namespace Darbot.Memory.Mcp.Tests.Mcp;

/// <summary>In-process host that wires the MCP extension methods with mocked memory services.</summary>
public sealed class McpTestHost : IAsyncLifetime
{
    private WebApplication _app = null!;

    public Mock<IConversationService> Conversations { get; } = new();
    public Mock<IWorkspaceService> Workspaces { get; } = new();
    public Mock<IGraphMemoryService> Graph { get; } = new();
    public HttpClient Http { get; private set; } = null!;
    public string AuthMode { get; init; } = "None";
    public string? ApiKey { get; init; }
    public Dictionary<string, string?> Settings { get; } = new();

    public async Task InitializeAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(Settings);

        builder.Services.Configure<DarbotConfiguration>(c =>
        {
            c.Auth.Mode = AuthMode;
            c.Auth.ApiKey = ApiKey ?? string.Empty;
        });
        builder.Services.AddAuthentication(ApiKeyAuthenticationOptions.DefaultScheme).AddApiKey();
        builder.Services.AddAuthorization(o => o.AddPolicy("DarbotMemoryWriter", p => p.RequireClaim("scope", "darbot.memory.writer")));
        builder.Services.AddScoped(_ => Conversations.Object);
        builder.Services.AddScoped(_ => Workspaces.Object);
        builder.Services.AddScoped(_ => Graph.Object);
        builder.Services.AddSingleton(Mock.Of<IKnowledgeGraphStore>());
        builder.Services.AddSingleton<SpatialMemoryService>();
        builder.Services.AddTerminalMemory(builder.Configuration, builder.Environment.ContentRootPath);
        builder.Services.AddDarbotMcpServer(builder.Configuration);

        _app = builder.Build();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.MapDarbotMcpServer();
        await _app.StartAsync();
        Http = _app.GetTestClient();
    }

    public async Task DisposeAsync()
    {
        Http.Dispose();
        await _app.DisposeAsync();
    }

    public async Task<(HttpResponseMessage Response, JsonElement Body)> RpcAsync(string method, object? parameters = null, int id = 1, string path = "/mcp", Action<HttpRequestMessage>? configure = null)
    {
        var payload = JsonSerializer.Serialize(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        configure?.Invoke(request);

        var response = await Http.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        return (response, ParseBody(response, text));
    }

    private static JsonElement ParseBody(HttpResponseMessage response, string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return default;
        }

        if (response.Content.Headers.ContentType?.MediaType == "text/event-stream")
        {
            var data = text.Split('\n').Where(l => l.StartsWith("data:")).Select(l => l[5..].Trim()).LastOrDefault(l => l.Length > 0);
            return data is null ? default : JsonDocument.Parse(data).RootElement.Clone();
        }

        return text.TrimStart().StartsWith('{') ? JsonDocument.Parse(text).RootElement.Clone() : default;
    }

    public async Task<JsonElement> CallToolAsync(string name, object arguments, int id = 1)
    {
        var (_, body) = await RpcAsync("tools/call", new { name, arguments }, id);
        return body.GetProperty("result");
    }

    public static string ToolText(JsonElement result) => result.GetProperty("content")[0].GetProperty("text").GetString()!;
}

public class McpStatelessTests : IClassFixture<McpTestHost>, IAsyncLifetime
{
    private readonly McpTestHost _host;

    public McpStatelessTests(McpTestHost host) => _host = host;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ToolsList_WorksWithoutASession_AndReturnsNoSessionId()
    {
        var (response, body) = await _host.RpcAsync("tools/list");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        response.Content.Headers.ContentType!.MediaType.Should().Be("text/event-stream");
        response.Headers.Contains("Mcp-Session-Id").Should().BeFalse();
        var names = body.GetProperty("result").GetProperty("tools").EnumerateArray().Select(t => t.GetProperty("name").GetString()).ToList();
        names.Should().Contain(new[]
        {
            "memory_write_turn", "memory_search_conversations", "memory_list_conversations", "memory_get_conversation", "memory_get_turn",
            "workspace_capture", "workspace_list", "workspace_get", "workspace_restore", "workspace_delete",
            "graph_list", "graph_schemas", "graph_remember", "graph_relate", "graph_search", "graph_neighborhood", "graph_forget", "graph_import", "graph_export",
            "memory_recall", "memory_promote_terminal"
        });
    }

    [Fact]
    public async Task ToolsCall_ConversationTools_WriteAndRead()
    {
        _host.Conversations.Setup(c => c.GetConversationAsync("c1", It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ConversationTurn { ConversationId = "c1", TurnNumber = 4, UtcTimestamp = DateTime.UtcNow, Prompt = "p", Model = "m", Response = "r" }
        });
        _host.Conversations.Setup(c => c.PersistTurnAsync(It.IsAny<ConversationTurn>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var write = await _host.CallToolAsync("memory_write_turn", new { conversationId = "c1", prompt = "hi", response = "hello", toolsUsed = new[] { "t" } });
        JsonDocument.Parse(McpTestHost.ToolText(write)).RootElement.GetProperty("turnNumber").GetInt32().Should().Be(5);
        _host.Conversations.Verify(c => c.PersistTurnAsync(It.Is<ConversationTurn>(t => t.TurnNumber == 5 && t.Prompt == "hi" && t.ToolsUsed.Contains("t")), It.IsAny<CancellationToken>()), Times.Once);

        var get = await _host.CallToolAsync("memory_get_conversation", new { conversationId = "c1" });
        JsonDocument.Parse(McpTestHost.ToolText(get)).RootElement.GetProperty("turns").GetArrayLength().Should().Be(1);
    }

    [Fact]
    public async Task Resources_ListTemplatesAndRead()
    {
        var adapter = new Mock<IGraphSchemaAdapter>();
        adapter.SetupGet(a => a.Name).Returns("kgforge");
        _host.Graph.SetupGet(g => g.Schemas).Returns(new[] { adapter.Object });
        _host.Graph.Setup(g => g.GetGraphAsync("team", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KnowledgeGraph { Name = "team", Nodes = { new GraphNode { Id = "a", Name = "A" } } });
        _host.Conversations.Setup(c => c.GetConversationAsync("c9", It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ConversationTurn { ConversationId = "c9", TurnNumber = 1, UtcTimestamp = DateTime.UtcNow, Prompt = "p", Model = "m", Response = "r" }
        });

        var (_, list) = await _host.RpcAsync("resources/list");
        list.GetProperty("result").GetProperty("resources").EnumerateArray().Select(r => r.GetProperty("uri").GetString()).Should().Contain("darbot://graph-schemas");

        var (_, templates) = await _host.RpcAsync("resources/templates/list");
        templates.GetProperty("result").GetProperty("resourceTemplates").EnumerateArray().Select(r => r.GetProperty("uriTemplate").GetString())
            .Should().Contain(new[] { "darbot://graphs/{name}", "darbot://conversations/{id}" });

        var (_, schemas) = await _host.RpcAsync("resources/read", new { uri = "darbot://graph-schemas" });
        schemas.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().Should().Contain("kgforge");

        var (_, graph) = await _host.RpcAsync("resources/read", new { uri = "darbot://graphs/team" });
        graph.GetProperty("result").GetProperty("contents")[0].GetProperty("mimeType").GetString().Should().Be("application/json");
        graph.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().Should().Contain("\"name\":\"team\"");

        var (_, conversation) = await _host.RpcAsync("resources/read", new { uri = "darbot://conversations/c9" });
        conversation.GetProperty("result").GetProperty("contents")[0].GetProperty("text").GetString().Should().Contain("c9");
    }

    [Fact]
    public async Task Prompts_ListAndGet()
    {
        _host.Graph.Setup(g => g.SearchAsync("default", It.IsAny<GraphQuery>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { new GraphNode { Id = "n1", Name = "Bob", Type = "person", Observations = { "plays chess" } } });
        _host.Conversations.Setup(c => c.SearchConversationsAsync(It.IsAny<ConversationSearchRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ConversationSearchResponse { Results = Array.Empty<ConversationTurn>(), TotalCount = 0, HasMore = false, Skip = 0, Take = 5 });
        var adapter = new Mock<IGraphSchemaAdapter>();
        adapter.SetupGet(a => a.Name).Returns("mem0");
        adapter.SetupGet(a => a.DisplayName).Returns("mem0");
        adapter.SetupGet(a => a.Description).Returns("mem0 memories");
        adapter.SetupGet(a => a.CanImport).Returns(true);
        _host.Graph.SetupGet(g => g.Schemas).Returns(new[] { adapter.Object });

        var (_, list) = await _host.RpcAsync("prompts/list");
        list.GetProperty("result").GetProperty("prompts").EnumerateArray().Select(p => p.GetProperty("name").GetString())
            .Should().BeEquivalentTo("recall_context", "summarize_conversation", "import_from_schema");

        var (_, recall) = await _host.RpcAsync("prompts/get", new { name = "recall_context", arguments = new { topic = "chess" } });
        recall.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()
            .Should().Contain("Bob").And.Contain("plays chess");

        var (_, import) = await _host.RpcAsync("prompts/get", new { name = "import_from_schema", arguments = new { schema = "mem0", source = "pasted export" } });
        import.GetProperty("result").GetProperty("messages")[0].GetProperty("content").GetProperty("text").GetString()
            .Should().Contain("graph_import").And.Contain("pasted export");
    }
}

public class McpAuthorizationTests
{
    [Fact]
    public async Task ApiKeyMode_RejectsMissingKeyAndAcceptsValidKey()
    {
        var host = new McpTestHost { AuthMode = "APIKey", ApiKey = "s3cret" };
        await host.InitializeAsync();
        try
        {
            (await host.RpcAsync("tools/list")).Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
            (await host.RpcAsync("tools/list", configure: r => r.Headers.Add("X-API-Key", "wrong"))).Response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);

            var ok = await host.RpcAsync("tools/list", configure: r => r.Headers.Add("X-API-Key", "s3cret"));
            ok.Response.StatusCode.Should().Be(HttpStatusCode.OK);
            ok.Body.GetProperty("result").GetProperty("tools").GetArrayLength().Should().BeGreaterThan(10);
        }
        finally
        {
            await host.DisposeAsync();
        }
    }
}


