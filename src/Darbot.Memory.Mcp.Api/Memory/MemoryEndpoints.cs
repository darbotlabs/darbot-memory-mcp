using System.Net;
using System.Text.Json;
using Darbot.Memory.Mcp.Core.Memory;

namespace Darbot.Memory.Mcp.Api.Memory;

public static class MemoryEndpoints
{
    public static IServiceCollection AddTerminalMemory(this IServiceCollection services, IConfiguration configuration, string contentRoot)
    {
        var options = configuration.GetSection("Darbot:TerminalMemory").Get<TerminalMemoryOptions>() ?? new();
        options.RootPath = Path.GetFullPath(options.RootPath, contentRoot);
        services.AddSingleton(options);
        services.AddSingleton<TerminalEventStore>();
        services.AddScoped<GroundedMemoryService>();
        return services;
    }

    public static void MapTerminalMemory(this WebApplication app)
    {
        // Hook traffic stays local. Cloud MCP/Activity clients use authenticated protocol endpoints instead.
        var group = app.MapGroup("/v1/terminal-memory").RequireAuthorization("DarbotMemoryWriter");
        group.AddEndpointFilter(async (context, next) =>
        {
            var request = context.HttpContext;
            if (!request.RequestServices.GetRequiredService<TerminalMemoryOptions>().Enabled)
                return Results.NotFound();
            if (request.Request.Headers.ContainsKey("Origin") ||
                request.Connection.RemoteIpAddress is not { } address || !IPAddress.IsLoopback(address))
                return Results.StatusCode(403);
            try { return await next(context); }
            catch (JsonException) { return Results.BadRequest(new { error = "Invalid memory JSON." }); }
            catch (BadHttpRequestException ex) { return Results.StatusCode(ex.StatusCode); }
            catch (ArgumentException) { return Results.BadRequest(new { error = "Invalid memory request." }); }
            catch (UnauthorizedAccessException) { return Results.StatusCode(403); }
            catch (InvalidOperationException) { return Results.Conflict(new { error = "Memory request conflicts with existing state." }); }
        });
        group.MapPost("/events", async (HttpRequest request, TerminalEventStore store, CancellationToken ct) =>
        {
            var input = await ReadBoundedAsync<TerminalEvent>(request, ct);
            if (input.Command is null || input.Output is null) return Results.BadRequest();
            if (input.Command.Length + input.Output.Length > 2 * MemoryRedactor.MaxTextLength)
                return Results.StatusCode(413);
            var result = await store.AppendAsync(input, ct);
            return Results.Ok(new { result.Id, accepted = true, result.Truncated });
        });
        group.MapPost("/recall", async (HttpRequest request, GroundedMemoryService service, CancellationToken ct) =>
        {
            var input = await ReadBoundedAsync<RecallRequest>(request, ct);
            return Results.Ok(await service.RecallAsync(input.Scope, input.Query, ct: ct));
        });
    }

    private static async Task<T> ReadBoundedAsync<T>(HttpRequest request, CancellationToken ct)
    {
        const int limit = 512 * 1024;
        if (!request.HasJsonContentType()) throw new BadHttpRequestException("JSON required.", 415);
        if (request.ContentLength > limit) throw new BadHttpRequestException("Request too large.", 413);
        using var body = new MemoryStream();
        var buffer = new byte[8192];
        int count;
        while ((count = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (body.Length + count > limit) throw new BadHttpRequestException("Request too large.", 413);
            await body.WriteAsync(buffer.AsMemory(0, count), ct);
        }
        return JsonSerializer.Deserialize<T>(body.GetBuffer().AsSpan(0, (int)body.Length), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new JsonException("A request object is required.");
    }

    public sealed record RecallRequest(string Scope, string? Query);
}
