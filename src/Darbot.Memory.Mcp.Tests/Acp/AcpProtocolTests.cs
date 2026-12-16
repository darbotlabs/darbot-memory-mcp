using System.IO.Pipelines;
using System.Text;
using System.Text.Json;
using Darbot.Memory.Mcp.Api.Acp;
using Darbot.Memory.Mcp.Core.Acp;
using Darbot.Memory.Mcp.Core.Graph;
using Darbot.Memory.Mcp.Core.Interfaces;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Darbot.Memory.Mcp.Tests.Acp;

/// <summary>Talks raw JSON to the agent to check protocol-level error handling.</summary>
public class AcpJsonRpcTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _cts = new();
    private readonly InMemoryAcpConnection _raw;
    private readonly Task _server;

    public AcpJsonRpcTests()
    {
        var (serverSide, clientSide) = InMemoryAcpConnection.CreatePair();
        _raw = clientSide;
        var services = new ServiceCollection()
            .AddSingleton(Mock.Of<IGraphMemoryService>())
            .AddSingleton(Mock.Of<IConversationService>())
            .BuildServiceProvider();
        _server = AcpAgentHost.RunAsync(serverSide, services, new AcpSessionStore(), new AcpOptions { MaxMessageBytes = 4096 }, NullLogger.Instance, false, _cts.Token);
    }

    public Task InitializeAsync() => Task.CompletedTask;

    public async Task DisposeAsync()
    {
        await _cts.CancelAsync();
        await _raw.DisposeAsync();
        try
        {
            await _server.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception)
        {
            // shutdown race
        }
    }

    private async Task<JsonElement> SendAsync(string raw)
    {
        await _raw.SendAsync(raw);
        var reply = await _raw.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10));
        reply.Should().NotBeNull();
        return JsonDocument.Parse(reply!).RootElement.Clone();
    }

    private static int Code(JsonElement response) => response.GetProperty("error").GetProperty("code").GetInt32();

    [Fact]
    public async Task MalformedJson_ReturnsParseErrorWithNullId()
    {
        var response = await SendAsync("{not json");
        Code(response).Should().Be(-32700);
        response.GetProperty("id").ValueKind.Should().Be(JsonValueKind.Null);
        response.GetProperty("jsonrpc").GetString().Should().Be("2.0");
    }

    [Fact]
    public async Task OversizedMessage_IsRejected()
    {
        var huge = "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":1,\"pad\":\"" + new string('x', 5000) + "\"}}";
        Code(await SendAsync(huge)).Should().Be(-32600);
    }

    [Fact]
    public async Task CancelRequest_AbortsInFlightRequestWithMinus32800()
    {
        var (a, b) = InMemoryAcpConnection.CreatePair();
        var started = new TaskCompletionSource();
        var handler = new DelegateHandler(async (ctx, ct) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
            return null;
        });
        await using var server = new JsonRpcPeer(a, handler);
        var serverLoop = server.RunAsync();
        await b.SendAsync("{\"jsonrpc\":\"2.0\",\"id\":5,\"method\":\"slow\"}");
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await b.SendAsync("{\"jsonrpc\":\"2.0\",\"method\":\"$/cancel_request\",\"params\":{\"requestId\":5}}");

        var reply = JsonDocument.Parse((await b.ReceiveAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5)))!).RootElement;
        Code(reply).Should().Be(-32800);
        await b.DisposeAsync();
        await serverLoop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class DelegateHandler(Func<JsonRpcRequestContext, CancellationToken, Task<object?>> onRequest) : IJsonRpcHandler
    {
        public Task<object?> HandleRequestAsync(JsonRpcRequestContext context, CancellationToken cancellationToken) => onRequest(context, cancellationToken);

        public Task HandleNotificationAsync(string method, JsonElement parameters, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

public class AcpPeerTests
{
    [Fact]
    public async Task OutgoingRequests_TimeOutAndFailWhenConnectionCloses()
    {
        var (a, b) = InMemoryAcpConnection.CreatePair();
        await using var peer = new JsonRpcPeer(a, new SilentHandler());
        var loop = peer.RunAsync();

        var timeout = () => peer.SendRequestAsync("never/answered", null, TimeSpan.FromMilliseconds(100));
        await timeout.Should().ThrowAsync<TimeoutException>();

        var pending = peer.SendRequestAsync("also/pending", null, null);
        await b.DisposeAsync();
        var act = () => pending;
        await act.Should().ThrowAsync<JsonRpcConnectionClosedException>();
        await loop.WaitAsync(TimeSpan.FromSeconds(5));
    }

    private sealed class SilentHandler : IJsonRpcHandler
    {
        public Task<object?> HandleRequestAsync(JsonRpcRequestContext context, CancellationToken cancellationToken) =>
            throw new JsonRpcException(JsonRpcErrorCodes.MethodNotFound, "none");

        public Task HandleNotificationAsync(string method, JsonElement parameters, CancellationToken cancellationToken) => Task.CompletedTask;
    }
}

public class AcpTransportTests
{

    [Fact]
    public async Task StdioHost_RunsTheAgentOverStreams()
    {
        var services = new ServiceCollection()
            .AddSingleton(Mock.Of<IGraphMemoryService>())
            .AddSingleton(Mock.Of<IConversationService>())
            .AddSingleton<IOptions<AcpOptions>>(Options.Create(new AcpOptions()))
            .AddLogging()
            .BuildServiceProvider();

        var stdin = new Pipe();
        var stdout = new Pipe();
        var run = AcpStdioHost.RunAsync(services, stdin.Reader.AsStream(), stdout.Writer.AsStream());

        await stdin.Writer.WriteAsync(Encoding.UTF8.GetBytes("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"initialize\",\"params\":{\"protocolVersion\":1}}\n"));
        using var reader = new StreamReader(stdout.Reader.AsStream(), new UTF8Encoding(false));
        var line = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));
        var response = JsonDocument.Parse(line!).RootElement;
        response.GetProperty("id").GetInt32().Should().Be(1);
        response.GetProperty("result").GetProperty("agentInfo").GetProperty("name").GetString().Should().Be("darbot-memory");

        await stdin.Writer.CompleteAsync();
        await run.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
