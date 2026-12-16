using System.Text.Json;
using Darbot.Memory.Mcp.Core.Acp;
using Darbot.Memory.Mcp.Core.Graph;
using Darbot.Memory.Mcp.Core.Models;
using FluentAssertions;
using Moq;
using Xunit;

namespace Darbot.Memory.Mcp.Tests.Acp;

public class AcpPromptTests
{
    private static string Status(JsonElement update) =>
        update.TryGetProperty("status", out var s) ? s.GetString()! : string.Empty;

    [Fact]
    public async Task Remember_StreamsToolCallLifecycleThenMessage()
    {
        await using var h = new AcpHarness();
        var id = await h.NewSessionAsync();

        var response = await h.PromptAsync(id, "/remember Alice prefers green tea");

        response.GetProperty("stopReason").GetString().Should().Be("end_turn");
        h.Client.UpdateKinds.Where(k => k != "session_info_update").Should()
            .Equal("tool_call", "tool_call_update", "tool_call_update", "agent_message_chunk");

        var start = h.Client.UpdatesOf("tool_call")[0];
        start.GetProperty("kind").GetString().Should().Be("edit");
        Status(start).Should().Be("pending");
        var progress = h.Client.UpdatesOf("tool_call_update");
        Status(progress[0]).Should().Be("in_progress");
        Status(progress[1]).Should().Be("completed");
        progress[1].GetProperty("toolCallId").GetString().Should().Be(start.GetProperty("toolCallId").GetString());
        h.Client.AgentText().Should().Contain("node-1");
        h.Client.Events.Should().BeEmpty("foreground events require explicit subscription");

        h.Graph.Verify(g => g.RememberAsync("default", "Alice prefers green tea", null, null, null, null, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Prompt_PersistsTurnAsConversationAndSetsTitle()
    {
        await using var h = new AcpHarness();
        var id = await h.NewSessionAsync();

        await h.PromptAsync(id, "/remember something worth keeping");

        h.Conversations.Verify(c => c.PersistTurnAsync(
            It.Is<ConversationTurn>(t => t.ConversationId == id && t.TurnNumber == 1 && t.Prompt == "/remember something worth keeping"
                                         && t.Model == "darbot-acp" && t.Response.Contains("Remembered") && t.ToolsUsed.Contains("graph.remember")),
            It.IsAny<CancellationToken>()), Times.Once);
        h.Client.UpdatesOf("session_info_update").Should().ContainSingle()
            .Which.GetProperty("title").GetString().Should().Be("/remember something worth keeping");
    }

    [Fact]
    public async Task Cancel_StopsTurnWithCancelledAndFailsOpenToolCalls()
    {
        await using var h = new AcpHarness();
        var searching = new TaskCompletionSource();
        h.Graph.Setup(g => g.SearchAsync("default", It.IsAny<GraphQuery>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, GraphQuery _, CancellationToken ct) =>
            {
                searching.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return (IReadOnlyList<GraphNode>)Array.Empty<GraphNode>();
            });
        var id = await h.NewSessionAsync(capabilities: new
        {
            _meta = new Dictionary<string, object>
            {
                ["github.com/copilot"] = new { events = new[] { "assistant.turn_start", "assistant.idle", "session.idle" } }
            }
        });

        var prompt = h.PromptAsync(id, "slow query");
        await searching.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await h.Client.NotifyAsync("session/cancel", new { sessionId = id });
        var response = await prompt.WaitAsync(TimeSpan.FromSeconds(10));

        response.GetProperty("stopReason").GetString().Should().Be("cancelled");
        var last = h.Client.UpdatesOf("tool_call_update").Last();
        last.GetProperty("status").GetString().Should().Be("failed");
        h.Client.Events.Select(e => e.GetProperty("type").GetString()).Should()
            .Equal("assistant.turn_start", "assistant.idle", "session.idle");
        h.Client.Events[1].GetProperty("data").GetProperty("aborted").GetBoolean().Should().BeTrue();

        // the session accepts new work after a cancelled turn
        h.Graph.Setup(g => g.SearchAsync("default", It.IsAny<GraphQuery>(), It.IsAny<CancellationToken>())).ReturnsAsync(Array.Empty<GraphNode>());
        (await h.PromptAsync(id, "/help")).GetProperty("stopReason").GetString().Should().Be("end_turn");
        h.Client.Events[4].GetProperty("data").GetProperty("aborted").GetBoolean().Should().BeFalse();
    }

    [Fact]
    public async Task ConcurrentPrompt_IsRejected()
    {
        await using var h = new AcpHarness();
        var started = new TaskCompletionSource();
        h.Graph.Setup(g => g.SearchAsync("default", It.IsAny<GraphQuery>(), It.IsAny<CancellationToken>()))
            .Returns(async (string _, GraphQuery _, CancellationToken ct) =>
            {
                started.TrySetResult();
                await Task.Delay(Timeout.Infinite, ct);
                return (IReadOnlyList<GraphNode>)Array.Empty<GraphNode>();
            });
        var id = await h.NewSessionAsync();
        var first = h.PromptAsync(id, "blocked");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        var second = () => h.PromptAsync(id, "/help");
        (await second.Should().ThrowAsync<JsonRpcRemoteException>()).Which.Code.Should().Be(JsonRpcErrorCodes.InvalidRequest);

        await h.Client.NotifyAsync("session/cancel", new { sessionId = id });
        (await first.WaitAsync(TimeSpan.FromSeconds(10))).GetProperty("stopReason").GetString().Should().Be("cancelled");
    }
}

public class AcpPermissionTests
{
    [Fact]
    public async Task Forget_Allowed_DeletesAfterPermissionGrant()
    {
        await using var h = new AcpHarness();
        var id = await h.NewSessionAsync();

        var response = await h.PromptAsync(id, "/forget node-42");

        response.GetProperty("stopReason").GetString().Should().Be("end_turn");
        var request = h.Client.PermissionRequests.Should().ContainSingle().Subject;
        request.GetProperty("sessionId").GetString().Should().Be(id);
        request.GetProperty("toolCall").GetProperty("kind").GetString().Should().Be("delete");
        var toolCallId = h.Client.UpdatesOf("tool_call")[0].GetProperty("toolCallId").GetString();
        request.GetProperty("toolCall").GetProperty("toolCallId").GetString().Should().Be(toolCallId);
        request.GetProperty("options").EnumerateArray().Select(o => o.GetProperty("kind").GetString())
            .Should().Equal("allow_once", "allow_always", "reject_once", "reject_always");

        h.Graph.Verify(g => g.ForgetAsync("default", "node-42", It.IsAny<CancellationToken>()), Times.Once);
        h.Client.UpdatesOf("tool_call_update").Last().GetProperty("status").GetString().Should().Be("completed");
        h.Client.AgentText().Should().Contain("Forgot node `node-42`");
    }

    [Fact]
    public async Task Forget_Rejected_KeepsNode()
    {
        await using var h = new AcpHarness();
        h.Client.OnPermission = _ => Task.FromResult<object?>(AcpTestClient.Selected("reject"));
        var id = await h.NewSessionAsync();

        var response = await h.PromptAsync(id, "/forget node-42");

        response.GetProperty("stopReason").GetString().Should().Be("end_turn");
        h.Graph.Verify(g => g.ForgetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Client.UpdatesOf("tool_call_update").Last().GetProperty("status").GetString().Should().Be("failed");
        h.Client.AgentText().Should().Contain("kept node `node-42`");
    }

    [Fact]
    public async Task Forget_ClientWithoutPermissionSupport_IsSafelyRejected()
    {
        await using var h = new AcpHarness();
        h.Client.OnPermission = _ => throw new JsonRpcException(JsonRpcErrorCodes.MethodNotFound, "nope");
        var id = await h.NewSessionAsync();

        await h.PromptAsync(id, "/forget node-42");

        h.Graph.Verify(g => g.ForgetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}

public class AcpFileSystemTests
{
    private const string Payload = "{\"type\":\"entity\",\"name\":\"Alice\"}";

    [Fact]
    public async Task Import_ReadsPathThroughClientFileSystem()
    {
        await using var h = new AcpHarness();
        h.Client.Files["/work/project/memory.jsonl"] = Payload;
        h.Graph.Setup(g => g.ImportAsync("mcp-memory", Payload, "default", true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new KnowledgeGraph { Name = "default", Nodes = { new GraphNode { Id = "a", Name = "Alice" } } });
        var id = await h.NewSessionAsync("/work/project");

        await h.PromptAsync(id, "/import mcp-memory memory.jsonl");

        h.Graph.Verify(g => g.ImportAsync("mcp-memory", Payload, "default", true, It.IsAny<CancellationToken>()), Times.Once);
        h.Client.UpdatesOf("tool_call").Select(u => u.GetProperty("kind").GetString()).Should().Equal("read", "edit");
        h.Client.UpdatesOf("plan").Last().GetProperty("entries").EnumerateArray().Should().OnlyContain(e => e.GetProperty("status").GetString() == "completed");
        h.Client.AgentText().Should().Contain("1 nodes");
    }

    [Fact]
    public async Task Import_Replace_AsksForPermissionAndHonorsRejection()
    {
        await using var h = new AcpHarness();
        h.Client.OnPermission = _ => Task.FromResult<object?>(AcpTestClient.Selected("reject"));
        var id = await h.NewSessionAsync();

        await h.PromptAsync(id, $"/import mcp-memory {Payload} --replace");

        h.Client.PermissionRequests.Should().ContainSingle();
        h.Graph.Verify(g => g.ImportAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Export_ToPathRejected_WritesNothing()
    {
        await using var h = new AcpHarness();
        h.Client.OnPermission = _ => Task.FromResult<object?>(AcpTestClient.Selected("reject"));
        h.Graph.Setup(g => g.ExportAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new GraphExportResult { Schema = "mcp-memory", ContentType = "x", Content = "c" });
        var id = await h.NewSessionAsync();

        await h.PromptAsync(id, "/export mcp-memory --to /tmp/out.jsonl");

        h.Client.Writes.Should().BeEmpty();
    }
}

public class AcpWorkspaceTests
{

    [Fact]
    public async Task Delete_And_Restore_RequirePermission()
    {
        await using var h = new AcpHarness();
        h.Client.OnPermission = _ => Task.FromResult<object?>(AcpTestClient.Selected("reject"));
        var id = await h.NewSessionAsync();

        await h.PromptAsync(id, "/workspace delete ws-1");
        await h.PromptAsync(id, "/workspace restore ws-1");

        h.Client.PermissionRequests.Should().HaveCount(2);
        h.Workspaces.Verify(w => w.DeleteWorkspaceAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        h.Workspaces.Verify(w => w.RestoreWorkspaceAsync(It.IsAny<RestoreWorkspaceRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
