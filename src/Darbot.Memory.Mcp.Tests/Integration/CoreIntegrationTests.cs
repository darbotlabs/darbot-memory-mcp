using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using Darbot.Memory.Mcp.Core.Models;
using FluentAssertions;
using Darbot.Memory.Mcp.Api.Activity;
using Darbot.Memory.Mcp.Api.Authentication;
using Darbot.Memory.Mcp.Api.Memory;
using Darbot.Memory.Mcp.Core.Graph;
using Darbot.Memory.Mcp.Core.Memory;
using Darbot.Memory.Mcp.Tests.Graph;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Moq;
using System.Net;
using System.Net.Http.Json;

namespace Darbot.Memory.Mcp.Tests.Integration;

/// <summary>
/// Simplified integration tests for core MCP functionality
/// </summary>
public class CoreIntegrationTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly HttpClient _client;
    private readonly JsonSerializerOptions _jsonOptions;

    public CoreIntegrationTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.Configure<Core.Configuration.DarbotConfiguration>(config =>
                {
                    config.Storage.Provider = "FileSystem";
                    var storagePath = Path.Combine(Path.GetTempPath(), "mcp-core-tests", Guid.NewGuid().ToString());
                    config.Storage.BasePath = storagePath;
                    config.Storage.FileSystem.RootPath = storagePath;
                    config.Auth.Mode = "None";
                });
            });
        });

        _client = _factory.CreateClient();
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true
        };
    }

    [Fact]
    public async Task TerminalEndpoint_RejectsUnconsentedNullAndOversizedBodies()
    {
        using var dir = new TempDir();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Darbot:TerminalMemory:Enabled"] = "true",
            ["Darbot:TerminalMemory:RootPath"] = dir.Path
        });
        builder.Services.AddAuthentication(ApiKeyAuthenticationOptions.DefaultScheme).AddApiKey();
        builder.Services.AddAuthorization(o => o.AddPolicy("DarbotMemoryWriter", p => p.RequireClaim("scope", "darbot.memory.writer")));
        builder.Services.Configure<Core.Configuration.DarbotConfiguration>(c => c.Auth.Mode = "None");
        builder.Services.AddTerminalMemory(builder.Configuration, dir.Path);
        builder.Services.AddSingleton(Mock.Of<IGraphMemoryService>());
        builder.Services.AddSingleton(Mock.Of<IKnowledgeGraphStore>());
        await using var app = builder.Build();
        app.Use((context, next) => { context.Connection.RemoteIpAddress = IPAddress.Loopback; return next(context); });
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapTerminalMemory();
        await app.StartAsync();
        using var client = app.GetTestClient();
        var observation = new TerminalEvent { Id = Guid.NewGuid(), Scope = "repository:example/one", SessionId = "s", Tool = "bash" };
        (await client.PostAsJsonAsync("/v1/terminal-memory/events", observation)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await client.PostAsJsonAsync("/v1/terminal-memory/events", observation with { Consent = true })).EnsureSuccessStatusCode();
        (await client.PostAsJsonAsync("/v1/terminal-memory/events", observation with { Command = null!, Consent = true })).StatusCode.Should().Be(HttpStatusCode.BadRequest);
        using var oversized = new ChunkedJsonContent(new string(' ', 512 * 1024 + 1));
        oversized.Headers.ContentType = new("application/json");
        (await client.PostAsync("/v1/terminal-memory/events", oversized)).StatusCode.Should().Be(HttpStatusCode.RequestEntityTooLarge);
        client.DefaultRequestHeaders.Add("Origin", "https://example.org");
        (await client.PostAsJsonAsync("/v1/terminal-memory/events", observation)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        app.Services.GetRequiredService<TerminalMemoryOptions>().Enabled = false;
        (await client.PostAsJsonAsync("/v1/terminal-memory/events", observation)).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Complete_Workflow_Should_Work_EndToEnd()
    {
        var testId = Guid.NewGuid().ToString("N")[..8];

        // Step 1: Write initial conversation
        var turn1 = new ConversationTurn
        {
            ConversationId = $"workflow-test-{testId}",
            TurnNumber = 1,
            UtcTimestamp = DateTime.UtcNow,
            Prompt = "How do I implement a microservices architecture?",
            Model = "gpt-4",
            Response = "To implement microservices architecture, you should consider service boundaries, communication patterns, and data consistency...",
            ToolsUsed = new List<string> { "architecture-advisor" }.AsReadOnly()
        };

        await WriteConversationTurn(turn1);

        // Step 2: Write follow-up conversation
        var turn2 = new ConversationTurn
        {
            ConversationId = $"workflow-test-{testId}",
            TurnNumber = 2,
            UtcTimestamp = DateTime.UtcNow.AddMinutes(5),
            Prompt = "What about containerization with Docker?",
            Model = "gpt-4",
            Response = "For containerization, create Dockerfiles for each microservice, use docker-compose for local development...",
            ToolsUsed = new List<string> { "docker-advisor", "container-helper" }.AsReadOnly()
        };

        await WriteConversationTurn(turn2);

        // Step 3: Retrieve full conversation to verify persistence
        var conversationResponse = await _client.GetAsync($"/v1/conversations/workflow-test-{testId}");
        conversationResponse.IsSuccessStatusCode.Should().BeTrue();

        var conversationContent = await conversationResponse.Content.ReadAsStringAsync();
        conversationContent.Should().Contain("microservices");
        conversationContent.Should().Contain("Docker");

        // Step 4: Retrieve specific turn
        var turnResponse = await _client.GetAsync($"/v1/conversations/workflow-test-{testId}/turns/1");
        turnResponse.IsSuccessStatusCode.Should().BeTrue();

        var turnContent = await turnResponse.Content.ReadAsStringAsync();
        var retrievedTurn = JsonSerializer.Deserialize<ConversationTurn>(turnContent, _jsonOptions);

        retrievedTurn.Should().NotBeNull();
        retrievedTurn!.ConversationId.Should().Be($"workflow-test-{testId}");
        retrievedTurn.TurnNumber.Should().Be(1);
        retrievedTurn.Prompt.Should().Be("How do I implement a microservices architecture?");

        // Workflow completed successfully
        turn1.ConversationId.Should().Be(retrievedTurn.ConversationId);
    }

    [Fact]
    public async Task System_Should_Handle_Multiple_Concurrent_Operations()
    {
        // Test concurrent writes
        var tasks = new List<Task>();
        var conversationCount = 5;
        var turnsPerConversation = 3;

        for (int conv = 0; conv < conversationCount; conv++)
        {
            for (int turn = 1; turn <= turnsPerConversation; turn++)
            {
                var conversationTurn = new ConversationTurn
                {
                    ConversationId = $"concurrent-test-{conv}",
                    TurnNumber = turn,
                    UtcTimestamp = DateTime.UtcNow,
                    Prompt = $"Concurrent test prompt {conv}-{turn}",
                    Model = "gpt-4",
                    Response = $"Concurrent test response {conv}-{turn}",
                    ToolsUsed = new List<string> { $"tool-{conv}" }.AsReadOnly()
                };

                tasks.Add(WriteConversationTurn(conversationTurn));
            }
        }

        // Execute all writes concurrently
        await Task.WhenAll(tasks);

        // Verify all conversations were written successfully
        for (int conv = 0; conv < conversationCount; conv++)
        {
            var response = await _client.GetAsync($"/v1/conversations/concurrent-test-{conv}");
            response.IsSuccessStatusCode.Should().BeTrue();

            var content = await response.Content.ReadAsStringAsync();
            content.Should().Contain($"concurrent-test-{conv}");
        }
    }

    [Fact]
    public async Task ActivityEndpoint_RequiresChannelJwtEvenInDevelopmentWithLocalAuthDisabled()
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Development" });
        builder.WebHost.UseTestServer();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Darbot:Activity:Enabled"] = "true",
            ["Darbot:Activity:ClientId"] = Guid.NewGuid().ToString()
        });
        builder.Services.AddAuthentication(ApiKeyAuthenticationOptions.DefaultScheme).AddApiKey();
        builder.Services.Configure<Core.Configuration.DarbotConfiguration>(c => c.Auth.Mode = "None");
        builder.Services.AddSingleton(Mock.Of<IGraphMemoryService>());
        builder.AddMemoryActivity();
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapMemoryActivity();
        await app.StartAsync();
        using var client = app.GetTestClient();
        (await client.PostAsJsonAsync("/api/messages", new { type = "message", text = "/recall private" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        client.DefaultRequestHeaders.Add("X-API-Key", "local-key-is-not-channel-auth");
        (await client.PostAsJsonAsync("/api/messages", new { type = "message" })).StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        var validator = app.Services.GetRequiredService<IOutboundHostValidator>();
        validator.IsAllowed("http://127.0.0.1/private").Should().BeFalse();
        validator.IsAllowed("https://example.org/").Should().BeFalse();
        validator.IsAllowed("https://smba.trafficmanager.net/amer/").Should().BeTrue();
    }

    [Fact]
    public async Task ActivityMessages_RedactAndPartitionNotesBySenderAndConversation()
    {
        using var dir = new TempDir();
        var memory = new GraphMemoryService(new GraphSchemaRegistry(GraphServiceCollectionExtensions.CreateAdapters()),
            new JsonFileKnowledgeGraphStore(dir.Path), new GraphMemoryConfiguration { RootPath = dir.Path });
        var agent = new MemoryActivityAgent(memory, new ActivityOptions { ClientId = Guid.NewGuid().ToString() });
        var activity = new Microsoft.Agents.Core.Models.Activity
        {
            Type = ActivityTypes.Message,
            ChannelId = "msteams",
            From = new ChannelAccount { Id = "one" },
            Conversation = new ConversationAccount { Id = "room" },
            Text = "/remember build password=sample-private-value"
        };
        var context = new Mock<ITurnContext>();
        context.SetupGet(c => c.Activity).Returns(activity);
        string reply = "";
        context.Setup(c => c.SendActivityAsync(It.IsAny<IActivity>(), It.IsAny<CancellationToken>()))
            .Callback<IActivity, CancellationToken>((a, _) => reply = a.Text)
            .ReturnsAsync(new ResourceResponse { Id = "reply" });
        await agent.OnTurnAsync(context.Object);
        reply.Should().StartWith("Remembered");
        activity.Text = "/recall build";
        await agent.OnTurnAsync(context.Object);
        reply.Should().Contain("[REDACTED]").And.NotContain("sample-private-value");
        activity.From.Id = "two";
        await agent.OnTurnAsync(context.Object);
        reply.Should().Be("No matching notes in this conversation.");
        activity.From.Id = "one";
        activity.Conversation.Id = "different";
        await agent.OnTurnAsync(context.Object);
        reply.Should().Be("No matching notes in this conversation.");
    }

    private sealed class ChunkedJsonContent(string text) : HttpContent
    {
        private readonly byte[] _bytes = Encoding.UTF8.GetBytes(text);
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => stream.WriteAsync(_bytes).AsTask();
    }

    private async Task WriteConversationTurn(ConversationTurn turn)
    {
        var json = JsonSerializer.Serialize(turn, _jsonOptions);
        var content = new StringContent(json, Encoding.UTF8, "application/json");
        var response = await _client.PostAsync("/v1/messages:write", content);
        response.EnsureSuccessStatusCode();
    }
}