using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json.Nodes;
using Keystone.Core.Integrations;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;

namespace Keystone.Cm;

/// <summary>Signs in requests that carry "Authorization: Bearer ksk_..." as the key's Author account.</summary>
public sealed class ApiKeyAuthenticationHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder, ApiKeyService keys)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "ApiKey";
    public const string KeyIdClaim = "api_key", ScopeClaim = "api_scope", KeyNameClaim = "api_key_name";

    public static bool HasBearer(HttpRequest r) => r.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!HasBearer(Request)) return AuthenticateResult.NoResult();
        var token = Request.Headers.Authorization.ToString()["Bearer ".Length..].Trim();
        var id = await keys.ValidateAsync(token, Context.RequestAborted);
        if (id is null) return AuthenticateResult.Fail("Unknown, expired or revoked API key.");
        var principal = Auth.Principal(id.User);
        var identity = new ClaimsIdentity(principal.Claims, SchemeName);
        identity.AddClaim(new Claim(KeyIdClaim, id.Key.Id.ToString()));
        identity.AddClaim(new Claim(ScopeClaim, id.Key.Scope));
        identity.AddClaim(new Claim(KeyNameClaim, id.Key.Name));
        return AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = 401;
        Response.Headers.WWWAuthenticate = "Bearer realm=\"keystone\"";
        return Task.CompletedTask;
    }
}

public sealed record CreateApiKeyRequest(string Name, Guid UserId, string Scope, int? ExpiresInDays);
public sealed record WebhookRequest(string Name, string Url, List<string>? Events, bool? Enabled);

public static class IntegrationEndpoints
{
    /// <summary>Keys may only make the calls <see cref="ApiKeyService.Allows"/> lists; MCP has its own tool checks.</summary>
    public static IApplicationBuilder UseApiKeyLimits(this IApplicationBuilder app) => app.Use(async (ctx, next) =>
    {
        var scope = ctx.User.FindFirstValue(ApiKeyAuthenticationHandler.ScopeClaim);
        if (scope is not null && ctx.Request.Path.StartsWithSegments("/api") && !ApiKeyService.Allows(scope, ctx.Request.Method, ctx.Request.Path))
        {
            ctx.Response.StatusCode = 403;
            await ctx.Response.WriteAsJsonAsync(new
            {
                title = "API keys can't make this call.",
                detail = scope == ApiKeyScopes.Read ? "This key is read-only." : "Keys can read content, write drafts and submit them; approving, publishing, deleting and admin calls need a person."
            });
            return;
        }
        await next();
    });

    public static void MapIntegrations(this WebApplication app)
    {
        var cm = app.MapGroup("/api/cm").RequireAuthorization();

        // ---- schema for agents and programs (any signed-in account)
        cm.MapGet("/schema/templates", async (TemplateService templates, CancellationToken ct) =>
            (await templates.AllAsync(ct)).OrderBy(t => t.Name).Select(t => new { t.Id, t.Name, t.Definition.Workflow }));
        cm.MapGet("/schema/templates/{id:guid}", async (Guid id, TemplateService templates, CancellationToken ct) =>
            await templates.GetAsync(id, ct) is { } t ? Results.Ok(await McpServer.DescribeTemplateAsync(t, templates, ct)) : Results.NotFound());

        // ---- API keys (Admin)
        cm.MapGet("/apikeys", (ClaimsPrincipal p, ApiKeyService keys, CancellationToken ct) => keys.ListAsync(p.Ctx(), ct));
        cm.MapPost("/apikeys", async (CreateApiKeyRequest req, ClaimsPrincipal p, ApiKeyService keys, CancellationToken ct) =>
        {
            var (key, secret) = await keys.CreateAsync(p.Ctx(), req.Name, req.UserId, req.Scope ?? ApiKeyScopes.Read, req.ExpiresInDays, ct);
            return Results.Ok(new { key, secret });
        });
        cm.MapDelete("/apikeys/{id:guid}", async (Guid id, ClaimsPrincipal p, ApiKeyService keys, CancellationToken ct) =>
        {
            await keys.RevokeAsync(p.Ctx(), id, ct);
            return Results.NoContent();
        });

        // ---- webhooks (Admin)
        cm.MapGet("/webhooks", async (ClaimsPrincipal p, WebhookService hooks, WebhookDispatcher dispatcher, CancellationToken ct) =>
            new { hooks = await hooks.ListAsync(p.Ctx(), ct), deliveries = dispatcher.Recent().Take(30), events = WebhookEvents.All });
        cm.MapPost("/webhooks", async (WebhookRequest req, ClaimsPrincipal p, WebhookService hooks, CancellationToken ct) =>
        {
            var (hook, secret) = await hooks.CreateAsync(p.Ctx(), req.Name, req.Url, req.Events, ct);
            return Results.Ok(new { hook, secret });
        });
        cm.MapPut("/webhooks/{id:guid}", async (Guid id, WebhookRequest req, ClaimsPrincipal p, WebhookService hooks, CancellationToken ct) =>
            Results.Ok(await hooks.UpdateAsync(p.Ctx(), id, req.Name, req.Url, req.Events, req.Enabled ?? true, ct)));
        cm.MapDelete("/webhooks/{id:guid}", async (Guid id, ClaimsPrincipal p, WebhookService hooks, CancellationToken ct) =>
        {
            await hooks.DeleteAsync(p.Ctx(), id, ct);
            return Results.NoContent();
        });
        cm.MapPost("/webhooks/{id:guid}/ping", async (Guid id, ClaimsPrincipal p, WebhookService hooks, WebhookDispatcher dispatcher, CancellationToken ct) =>
        {
            if (!p.Ctx().IsAdmin) throw KeystoneException.Forbidden("Only Admins can manage webhooks.");
            if ((await hooks.AllAsync(ct)).All(h => h.Id != id)) throw KeystoneException.NotFound("Webhook");
            dispatcher.Ping(id);
            return Results.Accepted();
        });

        // ---- semantic search index (Admin)
        cm.MapGet("/semantic/status", (ClaimsPrincipal p, SemanticOptions o, SemanticIndexer indexer) =>
        {
            if (!p.Ctx().IsAdmin) throw KeystoneException.Forbidden("Only Admins can see this.");
            return new { enabled = o.Enabled, o.Model, endpoint = o.Endpoint, lastRunUtc = indexer.LastRunUtc, lastError = indexer.LastError };
        });
        cm.MapPost("/semantic/rebuild", async (ClaimsPrincipal p, SemanticOptions o, SemanticIndexer indexer, CancellationToken ct) =>
        {
            if (!p.Ctx().IsAdmin) throw KeystoneException.Forbidden("Only Admins can rebuild the semantic index.");
            if (!o.Enabled) throw KeystoneException.Invalid("Semantic search isn't set up: add an embeddings API key (Keystone:Semantic:ApiKey).");
            try { return Results.Ok(new { passages = await indexer.IndexAllAsync(ct) }); }
            catch (HttpRequestException ex) { throw new KeystoneException(502, ex.Message); }
        });

        // ---- MCP (Streamable HTTP). API keys only: a browser cookie can't drive it, so other sites can't either.
        var mcp = app.MapGroup("/mcp").RequireAuthorization(new AuthorizeAttribute { AuthenticationSchemes = ApiKeyAuthenticationHandler.SchemeName });
        mcp.MapPost("", async (HttpContext http, McpServer server, MasterIndexQueue index, CancellationToken ct) =>
        {
            // DNS-rebinding defence from the MCP spec: browsers send Origin; only accept our own.
            if (http.Request.Headers.Origin.ToString() is { Length: > 0 } origin
                && !(Uri.TryCreate(origin, UriKind.Absolute, out var o) && string.Equals(o.Authority, http.Request.Host.Value, StringComparison.OrdinalIgnoreCase)))
                return Results.Problem(detail: "Cross-origin MCP requests aren't allowed.", statusCode: 403);
            JsonNode? body;
            try { body = await JsonNode.ParseAsync(http.Request.Body, cancellationToken: ct); }
            catch (System.Text.Json.JsonException) { return Results.Json(McpServer.Error(null, -32700, "Parse error"), statusCode: 400); }
            if (body is JsonArray) return Results.Json(McpServer.Error(null, -32600, "Batches aren't supported; send one message per request."), statusCode: 400);
            var u = http.User;
            var caller = new McpServer.Caller(u.Ctx(), u.FindFirstValue(ApiKeyAuthenticationHandler.ScopeClaim) ?? ApiKeyScopes.Read,
                u.FindFirstValue(ApiKeyAuthenticationHandler.KeyNameClaim) ?? "", id => index.Enqueue(id));
            var reply = await server.HandleAsync(body, caller, ct);
            if (reply is null) return Results.Accepted();
            http.Response.Headers["MCP-Protocol-Version"] = McpServer.ProtocolVersions[0];
            return Results.Text(reply.ToJsonString(), "application/json");
        });
        // No server-to-client stream and no sessions: GET and DELETE are refused, as the spec allows.
        mcp.MapMethods("", ["GET", "DELETE"], () => Results.StatusCode(405));
    }
}
