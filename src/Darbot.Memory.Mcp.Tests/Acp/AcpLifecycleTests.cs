using System.Text.Json;
using Darbot.Memory.Mcp.Core.Acp;
using Darbot.Memory.Mcp.Core.Graph;
using Darbot.Memory.Mcp.Core.Models;
using FluentAssertions;
using Moq;
using Xunit;

namespace Darbot.Memory.Mcp.Tests.Acp;

public class AcpLifecycleTests
{
    [Fact]
    public async Task Initialize_NegotiatesVersionAndAdvertisesCapabilities()
    {
        await using var h = new AcpHarness();
        var result = await h.InitializeAsync();

        result.GetProperty("protocolVersion").GetInt32().Should().Be(1);
        var caps = result.GetProperty("agentCapabilities");
        caps.GetProperty("loadSession").GetBoolean().Should().BeTrue();
        caps.GetProperty("promptCapabilities").GetProperty("image").GetBoolean().Should().BeFalse();
        caps.GetProperty("promptCapabilities").GetProperty("audio").GetBoolean().Should().BeFalse();
        caps.GetProperty("promptCapabilities").GetProperty("embeddedContext").GetBoolean().Should().BeTrue();
        caps.GetProperty("mcpCapabilities").GetProperty("http").GetBoolean().Should().BeFalse();
        caps.GetProperty("mcpCapabilities").GetProperty("sse").GetBoolean().Should().BeFalse();
        caps.GetProperty("sessionCapabilities").TryGetProperty("list", out _).Should().BeTrue();
        result.GetProperty("agentInfo").GetProperty("name").GetString().Should().Be("darbot-memory");
        result.GetProperty("authMethods").GetArrayLength().Should().Be(0);
    }

    [Fact]
    public async Task SessionMethods_BeforeInitialize_AreRejected()
    {
        await using var h = new AcpHarness();
        var act = () => h.Client.CallAsync("session/new", new { cwd = "/x", mcpServers = Array.Empty<object>() });
        (await act.Should().ThrowAsync<JsonRpcRemoteException>()).Which.Code.Should().Be(JsonRpcErrorCodes.InvalidRequest);
    }

    [Fact]
    public async Task AgentAuth_RequiresAuthenticateBeforeSessions()
    {
        await using var h = new AcpHarness(o => { o.RequireAgentAuth = true; o.ApiKey = "s3cret"; });
        var init = await h.InitializeAsync();
        init.GetProperty("authMethods").EnumerateArray().Single().GetProperty("id").GetString().Should().Be(AcpAgent.ApiKeyAuthMethodId);

        var early = () => h.Client.CallAsync("session/new", new { cwd = "/w", mcpServers = Array.Empty<object>() });
        (await early.Should().ThrowAsync<JsonRpcRemoteException>()).Which.Code.Should().Be(JsonRpcErrorCodes.AuthRequired);

        var wrong = () => h.Client.CallAsync("authenticate", new { methodId = AcpAgent.ApiKeyAuthMethodId, _meta = new { apiKey = "nope" } });
        (await wrong.Should().ThrowAsync<JsonRpcRemoteException>()).Which.Code.Should().Be(JsonRpcErrorCodes.AuthRequired);

        await h.Client.CallAsync("authenticate", new { methodId = AcpAgent.ApiKeyAuthMethodId, _meta = new { apiKey = "s3cret" } });
        var ok = await h.Client.CallAsync("session/new", new { cwd = "/w", mcpServers = Array.Empty<object>() });
        ok.GetProperty("sessionId").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task SessionLoad_HydratesFromPersistedConversation()
    {
        await using var h = new AcpHarness();
        h.Conversations.Setup(c => c.GetConversationAsync("acp-persisted", It.IsAny<CancellationToken>())).ReturnsAsync(new[]
        {
            new ConversationTurn { ConversationId = "acp-persisted", TurnNumber = 1, UtcTimestamp = DateTime.UtcNow, Prompt = "hello", Model = "darbot-acp", Response = "hi there" },
            new ConversationTurn { ConversationId = "acp-persisted", TurnNumber = 2, UtcTimestamp = DateTime.UtcNow, Prompt = "again", Model = "darbot-acp", Response = "welcome back" }
        });
        await h.InitializeAsync();

        await h.Client.CallAsync("session/load", new { sessionId = "acp-persisted", cwd = "/w", mcpServers = Array.Empty<object>() });

        h.Client.UpdateKinds.Take(4).Should().Equal("user_message_chunk", "agent_message_chunk", "user_message_chunk", "agent_message_chunk");
        h.Client.Updates[3].GetProperty("content").GetProperty("text").GetString().Should().Be("welcome back");
        h.Sessions.TryGet("acp-persisted", out var session).Should().BeTrue();
        session.TurnCount.Should().Be(2);
    }
}
