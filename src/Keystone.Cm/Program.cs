using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using Keystone.Cm;
using Keystone.Core;
using Keystone.Core.Data;
using Keystone.Core.Publishing;
using Keystone.Core.Search;
using Keystone.Core.Seeding;
using Keystone.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.RateLimiting;

var builder = WebApplication.CreateBuilder(args);
var config = builder.Configuration;

// ---- storage
var provider = config["Keystone:Store:Provider"] ?? "File";
if (provider.Equals("SqlServer", StringComparison.OrdinalIgnoreCase))
{
#if KEYSTONE_OFFLINE
    throw new InvalidOperationException("This build leaves out the SQL Server store. Build without KeystoneOffline=true.");
#else
    Keystone.Data.SqlServer.SqlServerStoreExtensions.AddKeystoneSqlServer(builder.Services,
        config.GetConnectionString("Keystone") ?? throw new InvalidOperationException("Set ConnectionStrings:Keystone."));
#endif
}
else builder.Services.AddKeystoneFileStore(Path.GetFullPath(config["Keystone:Store:Folder"] ?? Path.Combine(builder.Environment.ContentRootPath, "..", "..", "data")));

builder.Services.AddKeystoneCore(config);
// Behind a load balancer: believe X-Forwarded-* only from Keystone:Proxies (login rate limit by visitor IP, https for cookies).
Keystone.Core.Hosting.ProxyHeaders.AddKeystoneProxies(builder.Services, config);
// Sign-in cookies are encrypted with Data Protection keys. Persist them so restarts (and several CM nodes) keep users signed in.
builder.Services.AddDataProtection().SetApplicationName("keystone")
    .PersistKeysToFileSystem(new DirectoryInfo(config["Keystone:DataProtection:KeysFolder"] ?? Path.Combine(builder.Environment.ContentRootPath, "..", "..", "data", "keys")));
builder.Services.AddSingleton<PublishWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<PublishWorker>());
builder.Services.AddSingleton<MasterIndexQueue>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<MasterIndexQueue>());
builder.Services.AddHostedService<Keystone.Core.Serialization.MasterChangeWatcher>();
// Scheduled publish/unpublish. With several CM nodes, turn it off on all but one (Keystone:Schedules:Enabled=false).
if (config.GetValue("Keystone:Schedules:Enabled", true)) builder.Services.AddHostedService<Keystone.Core.Publishing.ScheduledPublisher>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Keystone.Core.Integrations.WebhookDispatcher>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<Keystone.Core.Integrations.SemanticIndexer>());

builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    o.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.Never;
});
builder.Services.AddProblemDetails();

// ---- authentication: same-origin cookie for the admin SPA; "Authorization: Bearer ksk_..." API keys for programs and agents
builder.Services.AddAuthentication("keystone")
    .AddPolicyScheme("keystone", "Cookie or API key", o => o.ForwardDefaultSelector = ctx =>
        ApiKeyAuthenticationHandler.HasBearer(ctx.Request) ? ApiKeyAuthenticationHandler.SchemeName : CookieAuthenticationDefaults.AuthenticationScheme)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(ApiKeyAuthenticationHandler.SchemeName, null)
    .AddCookie(o =>
{
    o.Cookie.Name = "keystone.auth";
    o.Cookie.HttpOnly = true;
    o.Cookie.SameSite = SameSiteMode.Strict;
    o.Cookie.SecurePolicy = builder.Environment.IsDevelopment() ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
    o.ExpireTimeSpan = TimeSpan.FromHours(8);
    o.SlidingExpiration = true;
    o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = 401; return Task.CompletedTask; };
    o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = 403; return Task.CompletedTask; };
    // Re-check the account on every request so disabling a user or changing a role applies immediately.
    o.Events.OnValidatePrincipal = async ctx =>
    {
        var store = ctx.HttpContext.RequestServices.GetRequiredService<IKeystoneStore>();
        var id = Guid.TryParse(ctx.Principal?.FindFirstValue(ClaimTypes.NameIdentifier), out var g) ? g : Guid.Empty;
        var user = await store.GetUserAsync(id);
        if (user is null || !user.Enabled) { ctx.RejectPrincipal(); await ctx.HttpContext.SignOutAsync(); return; }
        if (ctx.Principal!.FindFirstValue(ClaimTypes.Role) != user.Role || ctx.Principal!.FindFirstValue("full_name") != user.FullName
            || (ctx.Principal!.FindFirstValue("sites") ?? "") != (user.Sites ?? ""))
        {
            ctx.ReplacePrincipal(Auth.Principal(user));
            ctx.ShouldRenew = true;
        }
    };
});
builder.Services.AddAuthorization();
builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = 429;
    o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(1) }));
    // Each API key gets its own budget (Keystone:Integrations:RequestsPerMinute, default 300); people in the admin aren't limited.
    var perMinute = config.GetValue("Keystone:Integrations:RequestsPerMinute", 300);
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        ctx.User.FindFirstValue(ApiKeyAuthenticationHandler.KeyIdClaim) is { } key
            ? RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1) })
            : RateLimitPartition.GetNoLimiter(""));
});
#if !KEYSTONE_OFFLINE
var aiOptions = config.GetSection("Keystone:Ai").Get<AiOptions>() ?? new AiOptions();
builder.Services.AddSingleton(aiOptions);
builder.Services.AddSingleton<AiAssistService>();
builder.Services.Configure<RateLimiterOptions>(o => o.AddPolicy("ai", ctx => RateLimitPartition.GetFixedWindowLimiter(
    ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
    _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, aiOptions.RequestsPerMinute), Window = TimeSpan.FromMinutes(1) })));
builder.Services.AddOpenApi(o => o.AddDocumentTransformer((doc, _, _) =>
{
    doc.Info = new() { Title = "Keystone CM API", Version = "1",
        Description = "Authoring API. Sign in with the admin cookie (non-GET calls need the X-Keystone-Request: 1 header) or send Authorization: Bearer <API key>." };
    return Task.CompletedTask;
}));
#endif

var app = builder.Build();
Keystone.Core.Hosting.ProxyHeaders.UseKeystoneProxies(app);

// ---- errors: KeystoneException becomes a problem response with its status
app.UseExceptionHandler(a => a.Run(async ctx =>
{
    var ex = ctx.Features.Get<IExceptionHandlerFeature>()?.Error;
    var (status, detail) = ex is KeystoneException k ? (k.Status, k.Message) : (500, "Something went wrong. Check the CM log.");
    if (status == 500) app.Logger.LogError(ex, "Unhandled error");
    await Results.Problem(detail: detail, statusCode: status).ExecuteAsync(ctx);
}));

app.Use(async (ctx, next) =>
{
    var h = ctx.Response.Headers;
    h.XContentTypeOptions = "nosniff";
    h.XFrameOptions = "DENY";
    h["Referrer-Policy"] = "same-origin";
    if (!ctx.Request.Path.StartsWithSegments("/api"))
        h.ContentSecurityPolicy = "default-src 'self'; img-src 'self' data: blob:; style-src 'self' 'unsafe-inline' https://fonts.googleapis.com; font-src 'self' https://fonts.gstatic.com; connect-src 'self'; frame-ancestors 'none'";
    // CSRF defence: state-changing API calls must carry a custom header, which other sites can't send without CORS.
    // Bearer-key calls are exempt: they ignore cookies, and browsers never add that header on their own.
    if (ctx.Request.Path.StartsWithSegments("/api") && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
        && ctx.Request.Headers["X-Keystone-Request"] != "1" && !ApiKeyAuthenticationHandler.HasBearer(ctx.Request))
    {
        ctx.Response.StatusCode = 400;
        await ctx.Response.WriteAsJsonAsync(new { title = "Missing X-Keystone-Request header." });
        return;
    }
    await next();
});

app.UseDefaultFiles();
// index.html must be re-checked on every load so a rebuilt admin shows up; the hashed assets/* files can be cached.
var noCacheHtml = new StaticFileOptions
{
    OnPrepareResponse = c => { if (c.File.Name.EndsWith(".html", StringComparison.OrdinalIgnoreCase)) c.Context.Response.Headers.CacheControl = "no-cache"; }
};
app.UseStaticFiles(noCacheHtml);
app.UseAuthentication();
app.UseApiKeyLimits();
app.UseAuthorization();
app.UseRateLimiter();

app.MapKeystoneCm();
app.MapIntegrations();
#if !KEYSTONE_OFFLINE
app.MapOpenApi("/api/cm/openapi.json").RequireAuthorization();
var ai = app.MapGroup("/api/cm/ai").RequireAuthorization();
ai.MapGet("/status", (AiOptions o) => new { enabled = o.Enabled, model = o.Model, tasks = AiTasks.All });
ai.MapPost("/assist", async (AiAssistRequest req, ClaimsPrincipal p, AiAssistService assist, CancellationToken ct) =>
    Results.Ok(new { text = await assist.SuggestAsync(p.Ctx(), req, ct) })).RequireRateLimiting("ai");
ai.MapPost("/applied", async (AiAppliedRequest req, ClaimsPrincipal p, AiAssistService assist, CancellationToken ct) =>
{
    await assist.RecordAppliedAsync(p.Ctx(), req, ct);
    return Results.NoContent();
});
#else
app.MapGet("/api/cm/ai/status", () => new { enabled = false, model = "", tasks = Array.Empty<string>() }).RequireAuthorization();
#endif
app.MapGet("/healthz", () => Results.Ok(new { status = "ok" }));
app.MapFallbackToFile("index.html", noCacheHtml);

// ---- first run: seed, then fill the development search index
using (var scope = app.Services.CreateScope())
{
    await scope.ServiceProvider.GetRequiredService<IKeystoneStore>().InitializeAsync();
    var seeded = await scope.ServiceProvider.GetRequiredService<Seeder>().SeedIfEmptyAsync();
    // Stores seeded before forms existed get the Form templates, /keystone/forms and the Form rendering once.
    seeded |= await scope.ServiceProvider.GetRequiredService<Keystone.Core.Forms.FormsSetup>().EnsureAsync();
    // ...and goal/campaign definitions under /keystone/marketing.
    seeded |= await scope.ServiceProvider.GetRequiredService<Keystone.Core.Analytics.MarketingSetup>().EnsureAsync();
    // ...and the Alias templates with /keystone/aliases.
    seeded |= await scope.ServiceProvider.GetRequiredService<AliasSetup>().EnsureAsync();
    // ...and the Folder template, which can be created under any item.
    seeded |= await scope.ServiceProvider.GetRequiredService<FolderSetup>().EnsureAsync();
    // ...and the dictionary (translatable front-end phrases) under /keystone/dictionary.
    seeded |= await scope.ServiceProvider.GetRequiredService<DictionarySetup>().EnsureAsync();
    // ...and container renderings, typed parameters and datasource locations; whole layouts become changes over the template's.
    seeded |= await scope.ServiceProvider.GetRequiredService<LayoutSetup>().EnsureAsync();
    // ...and site definitions under /keystone/sites (multi-site), then load them.
    seeded |= await scope.ServiceProvider.GetRequiredService<SiteSetup>().EnsureAsync();
    await scope.ServiceProvider.GetRequiredService<SiteService>().RefreshMasterAsync();
    var boot = scope.ServiceProvider.GetRequiredService<SearchBootstrapper>();
    if (boot.NeedsBootstrap || seeded) await boot.RebuildAsync(master: true, web: true);
}

app.Run();

public partial class Program;
