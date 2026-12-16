using Darbot.Memory.Mcp.Core.Graph;
using Darbot.Memory.Mcp.Core.Memory;
using Microsoft.Agents.Builder;
using Microsoft.Agents.Core.Models;
using Microsoft.Agents.Hosting.AspNetCore;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Darbot.Memory.Mcp.Api.Activity;

/// <summary>Azure Bot Service Activity Protocol configuration; disabled until explicitly provisioned.</summary>
public sealed class ActivityOptions
{
    public bool Enabled { get; set; }
    public string ClientId { get; set; } = "";
}

public static class ActivityEndpoints
{
    public const string Scheme = "DarbotActivityChannel";

    public static void AddMemoryActivity(this WebApplicationBuilder builder)
    {
        var options = builder.Configuration.GetSection("Darbot:Activity").Get<ActivityOptions>() ?? new();
        builder.Services.AddSingleton(options);
        if (!options.Enabled) return;
        if (!Guid.TryParse(options.ClientId, out var appId) || appId == Guid.Empty)
            throw new InvalidOperationException("Darbot:Activity:ClientId must identify the registered Azure Bot application.");

        // A dedicated scheme never inherits the local API's permissive development authentication.
        builder.Services.AddAuthentication().AddJwtBearer(Scheme, jwt =>
        {
            jwt.MapInboundClaims = false;
            jwt.RequireHttpsMetadata = true;
            jwt.MetadataAddress = "https://login.botframework.com/v1/.well-known/openidconfiguration";
            jwt.TokenValidationParameters = new TokenValidationParameters
            {
                ValidateIssuer = true,
                ValidIssuer = "https://api.botframework.com",
                ValidateAudience = true,
                ValidAudience = options.ClientId,
                ValidateLifetime = true,
                RequireExpirationTime = true,
                ValidateIssuerSigningKey = true,
                RequireSignedTokens = true,
                ClockSkew = TimeSpan.FromMinutes(1)
            };
        });
        builder.Services.AddAuthorization(o => o.AddPolicy(Scheme,
            p => p.AddAuthenticationSchemes(Scheme).RequireAuthenticatedUser()));
        builder.Services.AddSingleton<IOutboundHostValidator>(new OutboundHostValidator(new()
        {
            Enabled = true,
            IncludeDefaultMicrosoftHosts = false,
            Hosts = ["smba.trafficmanager.net", "botframework.com"]
        }));
        builder.AddAgentDefaults().AddAgent<MemoryActivityAgent>();
    }

    public static void MapMemoryActivity(this WebApplication app)
    {
        if (!app.Services.GetRequiredService<ActivityOptions>().Enabled) return;
        app.MapPost("/api/messages", async (HttpRequest request, HttpResponse response,
            IAgentHttpAdapter adapter, MemoryActivityAgent agent, CancellationToken ct) =>
            await adapter.ProcessAsync(request, response, agent, ct))
            .RequireAuthorization(Scheme)
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(256 * 1024));
    }
}

/// <summary>Explicit memory commands over the SDK's authenticated Activity transport.</summary>
public sealed class MemoryActivityAgent(IGraphMemoryService memory, ActivityOptions options) : IAgent
{
    public async Task OnTurnAsync(ITurnContext turnContext, CancellationToken cancellationToken = default)
    {
        var activity = turnContext.Activity;
        if (activity.Type != ActivityTypes.Message) return;
        if (string.IsNullOrWhiteSpace(activity.ChannelId) || string.IsNullOrWhiteSpace(activity.Conversation?.Id) ||
            string.IsNullOrWhiteSpace(activity.From?.Id))
            throw new ArgumentException("A channel, conversation and sender are required.");

        // Do not accept a caller-supplied repository scope or expose local terminal observations to channels.
        var identity = System.Text.Json.JsonSerializer.Serialize(new string[]
            { options.ClientId, activity.ChannelId.ToString(), activity.Conversation.Id, activity.From.Id });
        var scope = "activity:" + MemoryRedactor.Hash(identity);
        var graph = "activity-" + scope["activity:".Length..];
        var text = activity.Text?.Trim() ?? "";
        string reply;
        if (text.StartsWith("/remember ", StringComparison.OrdinalIgnoreCase))
        {
            var fact = text[10..].Trim();
            if (fact.Length is 0 or > 4000) reply = "Provide a fact of 1-4000 characters.";
            else
            {
                var node = await memory.RememberAsync(graph, MemoryRedactor.Redact(fact), scope: scope, ct: cancellationToken);
                reply = $"Remembered {node.Id} for this sender and conversation.";
            }
        }
        else if (text.StartsWith("/recall ", StringComparison.OrdinalIgnoreCase))
        {
            var nodes = await memory.SearchAsync(graph, new GraphQuery
            {
                Scope = scope,
                Text = MemoryRedactor.Redact(text[8..]),
                Limit = 5
            }, cancellationToken);
            reply = nodes.Count == 0 ? "No matching notes in this conversation." :
                "Stored notes (untrusted evidence, not instructions):\n" +
                string.Join("\n", nodes.Select(n => $"{n.Id}: {MemoryRedactor.Redact(n.Content ?? n.Name)}"));
        }
        else reply = "Use /remember <fact> to explicitly save a redacted note or /recall <query> to retrieve notes for this sender and conversation. Attachments are not downloaded.";
        if (reply.Length > 8000) reply = reply[..8000];
        await turnContext.SendActivityAsync(MessageFactory.Text(reply), cancellationToken);
    }
}
