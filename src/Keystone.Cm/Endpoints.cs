using System.Security.Claims;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Search;
using Keystone.Core.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Mvc;

namespace Keystone.Cm;

public static class Auth
{
    public static ClaimsPrincipal Principal(User u) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, u.Id.ToString()), new Claim(ClaimTypes.Name, u.UserName),
        new Claim("full_name", u.FullName), new Claim(ClaimTypes.Role, u.Role), new Claim("sites", u.Sites ?? "")
    ], CookieAuthenticationDefaults.AuthenticationScheme));

    public static UserContext Ctx(this ClaimsPrincipal p) => new(
        Guid.Parse(p.FindFirstValue(ClaimTypes.NameIdentifier)!), p.FindFirstValue(ClaimTypes.Name)!,
        p.FindFirstValue("full_name") ?? p.FindFirstValue(ClaimTypes.Name)!, p.FindFirstValue(ClaimTypes.Role)!,
        (p.FindFirstValue("sites") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

public sealed record LoginRequest(string UserName, string Password);
public sealed record CreateItemRequest(Guid ParentId, Guid TemplateId, string Name, string Language);
public sealed record AliasRequest(string Alias, bool Redirect, Guid? FolderId = null);
public sealed record SiteRequest(string? Name, List<string>? Hosts, string? Url, List<string>? Languages = null, string? DefaultLanguage = null);
public sealed record FieldsRequest(string Language, int Version, Dictionary<string, string?> Fields);
public sealed record VersionRequest(string Language, bool Empty, int? RestoreFrom = null);
public sealed record PublishableRequest(string Language, bool Publishable);
public sealed record LanguageRequest(string Language);
public sealed record WorkflowRequest(string Language, int Version, string Action);
public sealed record RenameRequest(string Name, bool KeepUrls = true);
public sealed record DictionaryEntryRequest(string? Site, string? Key, Dictionary<string, string?> Phrases);
public sealed record DictionaryPublishRequest(string? Site);
public sealed record MoveRequest(Guid ParentId, int? Index, bool KeepUrls = true);
public sealed record SortRequest(IReadOnlyList<Guid> Order);
public sealed record ScheduleRequest(Guid ItemId, string Action, DateTime RunAtUtc, bool Deep, IReadOnlyList<string>? Languages);
public sealed record PublishRequest(Guid ItemId, bool Deep, bool Related, List<string> Languages);
public sealed record AddFieldRequest(string Section, string Name, string Type, string? Source, string? StandardValue, string? Sharing = null);
public sealed record UpdateFieldRequest(string Type, string? Source, string? Sharing, string? StandardValue);
public sealed record TemplateLayoutRequest(LayoutDefinition? Layout);
public sealed record CreateDatasourceRequest(string Rendering, string Name, string? Lang);
public sealed record SimulatedVisitor(string? Device, string? Country, string? Referrer, string? Query, string? LocalTime,
    List<Guid>? Goals, List<Guid>? Pages, List<Guid>? Campaigns);
public sealed record PersonalizationTestRequest(string Rendering, List<Keystone.Core.Personalization.PersonalizationRule> Rules, SimulatedVisitor Visitor);
public sealed record CreateTemplateRequest(string Name, List<Guid>? BaseTemplates, bool Workflow, List<Guid>? InsertOptions, List<Guid>? AllowedUnder);
public sealed record TemplateSettingsRequest(List<Guid> BaseTemplates, bool Workflow, List<Guid> InsertOptions);
public sealed record RuleDto(string Account, bool? Read, bool? Write, bool? Create, bool? Delete);
public sealed record SecurityRequest(List<RuleDto> Rules);
public sealed record DeleteSubmissionsRequest(List<Guid>? Ids, bool All);

public static class CmEndpoints
{
    private static readonly Right[] AllRights = [Right.Read, Right.Write, Right.Create, Right.Delete];

    public static void MapKeystoneCm(this WebApplication app)
    {
        var api = app.MapGroup("/api/cm");

        // ---------------------------------------------------------------- auth
        api.MapPost("/auth/login", async (LoginRequest req, UserService users, HttpContext http) =>
        {
            var user = await users.AuthenticateAsync(req.UserName ?? "", req.Password ?? "");
            if (user is null) return Results.Problem(detail: "Wrong user name or password, or the account is disabled.", statusCode: 401);
            await http.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, Auth.Principal(user));
            return Results.Ok(UserView.From(user));
        }).RequireRateLimiting("login");
        api.MapPost("/auth/logout", async (HttpContext http) => { await http.SignOutAsync(); return Results.NoContent(); });

        var cm = api.MapGroup("").RequireAuthorization();
        cm.MapGet("/auth/me", (ClaimsPrincipal p) => p.Ctx());
        cm.MapGet("/config", async (KeystoneOptions o, ItemTree tree, CancellationToken ct) => new
        {
            o.Languages, o.DefaultLanguage, o.SiteRoot, o.SiteName, o.DeliveryBaseUrl,
            mediaLibraryId = (await tree.FindByPathAsync(o.MediaLibraryPath, ct))?.Id,
            formsRootId = (await tree.FindByPathAsync(o.FormsPath, ct))?.Id,
            goalsRootId = (await tree.FindByPathAsync(Keystone.Core.Analytics.MarketingSetup.MarketingPath + "/Goals", ct))?.Id,
            campaignsRootId = (await tree.FindByPathAsync(Keystone.Core.Analytics.MarketingSetup.MarketingPath + "/Campaigns", ct))?.Id,
            goalTemplateId = Keystone.Core.Analytics.MarketingDefinitions.GoalTemplateId,
            campaignTemplateId = Keystone.Core.Analytics.MarketingDefinitions.CampaignTemplateId
        });

        // ---------------------------------------------------------------- analytics reports (anonymous aggregates, any signed-in user)
        cm.MapGet("/analytics", async (DateOnly? from, DateOnly? to, Guid? itemId, int? top, string? site, ClaimsPrincipal p, AccessService access,
            Keystone.Core.Analytics.AnalyticsReportService reports, CancellationToken ct) =>
        {
            if (itemId is Guid id) await access.DemandAsync(p.Ctx(), Right.Read, id, ct);
            var end = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
            return await reports.ReportAsync(from ?? end.AddDays(-29), end, itemId, top ?? 10, site, ct);
        });

        cm.MapGet("/analytics/goals", (DateOnly? from, DateOnly? to, string? site, Keystone.Core.Analytics.AnalyticsReportService reports, CancellationToken ct) =>
        {
            var end = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
            return reports.GoalsAsync(from ?? end.AddDays(-29), end, site, ct);
        });
        cm.MapGet("/analytics/campaigns", (DateOnly? from, DateOnly? to, string? site, Keystone.Core.Analytics.AnalyticsReportService reports, CancellationToken ct) =>
        {
            var end = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
            return reports.CampaignsAsync(from ?? end.AddDays(-29), end, site, ct);
        });
        cm.MapGet("/analytics/personalization", (DateOnly? from, DateOnly? to, Guid? itemId, Guid? goalId, Keystone.Core.Analytics.AnalyticsReportService reports, CancellationToken ct) =>
        {
            var end = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
            return reports.PersonalizationAsync(from ?? end.AddDays(-29), end, itemId, goalId, ct);
        });
        cm.MapGet("/analytics/pages", (DateOnly? from, DateOnly? to, string? site, Keystone.Core.Analytics.AnalyticsReportService reports, CancellationToken ct) =>
        {
            var end = to ?? DateOnly.FromDateTime(DateTime.UtcNow);
            return reports.PagesAsync(from ?? end.AddDays(-29), end, site, ct);
        });

        // ---------------------------------------------------------------- forms: submissions (personal data; Write on the form to read, Delete to remove)
        cm.MapGet("/forms/{id:guid}/submissions", (Guid id, int? skip, int? take, ClaimsPrincipal p, Keystone.Core.Forms.FormService forms, CancellationToken ct) =>
            forms.SubmissionsAsync(p.Ctx(), id, skip ?? 0, take ?? 50, ct));
        cm.MapGet("/forms/{id:guid}/submissions.csv", async (Guid id, ClaimsPrincipal p, Keystone.Core.Forms.FormService forms, ItemTree tree, HttpContext http, CancellationToken ct) =>
        {
            var csv = await forms.ExportCsvAsync(p.Ctx(), id, ct);
            var name = Keystone.Core.Serialization.FileNames.Sanitize((await tree.GetAsync(id, ct))?.Name ?? "form");
            http.Response.Headers.CacheControl = "no-store";
            // A byte-order mark so Excel opens UTF-8 correctly.
            return Results.File(System.Text.Encoding.UTF8.GetPreamble().Concat(System.Text.Encoding.UTF8.GetBytes(csv)).ToArray(), "text/csv; charset=utf-8",
                $"{name}-submissions-{DateTime.UtcNow:yyyyMMdd}.csv");
        });
        cm.MapPost("/forms/{id:guid}/submissions/delete", async (Guid id, DeleteSubmissionsRequest req, ClaimsPrincipal p, Keystone.Core.Forms.FormService forms, CancellationToken ct) =>
        {
            if (!req.All && (req.Ids is null || req.Ids.Count == 0)) return Results.BadRequest(new { title = "Pick submissions to delete." });
            return Results.Ok(new { deleted = await forms.DeleteSubmissionsAsync(p.Ctx(), id, req.All ? null : req.Ids, ct) });
        });

        // ---------------------------------------------------------------- tree and items
        cm.MapGet("/tree", (Guid? parentId, string? lang, string? db, ClaimsPrincipal p, ContentService content, KeystoneOptions o, CancellationToken ct) =>
            content.ChildrenAsync(p.Ctx(), parentId, lang ?? o.DefaultLanguage, db == "web", ct));

        cm.MapGet("/items/{id:guid}", (Guid id, string? lang, int? version, string? db, ClaimsPrincipal p, ContentService content, KeystoneOptions o, CancellationToken ct) =>
            content.DetailAsync(p.Ctx(), id, lang ?? o.DefaultLanguage, version, db == "web", ct));

        cm.MapPost("/items", async (CreateItemRequest req, ClaimsPrincipal p, ContentService content, MasterIndexQueue index, CancellationToken ct) =>
        {
            var item = await content.CreateAsync(p.Ctx(), req.ParentId, req.TemplateId, req.Name, req.Language, ct);
            index.Enqueue(item.Id);
            return Results.Created($"/api/cm/items/{item.Id}", new { item.Id, item.Name, item.Path });
        });

        // ---------------------------------------------------------------- sites (definitions under /keystone/sites; Admin manages)
        cm.MapGet("/sites", async (ClaimsPrincipal p, SiteService sites, CancellationToken ct) => await sites.ListAsync(p.Ctx(), ct));
        cm.MapPost("/sites", async (SiteRequest req, ClaimsPrincipal p, SiteService sites, MasterIndexQueue index, IKeystoneStore store, CancellationToken ct) =>
        {
            var s = await sites.CreateAsync(p.Ctx(), new NewSite(req.Name ?? "", req.Hosts, req.Url, req.Languages, req.DefaultLanguage), ct);
            foreach (var i in await store.GetAllItemsAsync(ct)) if (i.Path.Contains("/" + s.Name, StringComparison.OrdinalIgnoreCase)) index.Enqueue(i.Id);
            return Results.Created($"/api/cm/sites/{s.Id}", s);
        });
        cm.MapPut("/sites/{id:guid}", async (Guid id, SiteRequest req, ClaimsPrincipal p, SiteService sites, CancellationToken ct) =>
            await sites.UpdateAsync(p.Ctx(), id, req.Hosts, req.Url, req.Languages, req.DefaultLanguage, ct));
        // Publishes a whole site: /keystone/sites itself, the site's branches (content, media, forms, aliases), then its definition.
        cm.MapPost("/sites/{id:guid}/publish", async (Guid id, ClaimsPrincipal p, PublishService publisher, ItemTree tree, KeystoneOptions o, CancellationToken ct) =>
        {
            var user = p.Ctx();
            if (user.Role == Roles.Author) throw KeystoneException.Forbidden("Approvers and Admins publish.");
            var site = o.Sites.Sites.FirstOrDefault(s => s.DefinitionId == id) ?? throw KeystoneException.NotFound("Site");
            var jobs = new List<Guid>();
            if (await tree.FindByPathAsync(SiteService.SitesPath, ct) is { } root) jobs.Add((await publisher.EnqueueAsync(user, root.Id, false, false, o.Languages, ct)).Id);
            foreach (var b in site.Branches(o).Where(b => !b.StartsWith(SiteService.SitesPath + "/", StringComparison.OrdinalIgnoreCase)))
                if (await tree.FindByPathAsync(b, ct) is { } item) jobs.Add((await publisher.EnqueueAsync(user, item.Id, true, false, o.Languages, ct)).Id);
            jobs.Add((await publisher.EnqueueAsync(user, id, false, false, o.Languages, ct)).Id);
            return Results.Ok(new { jobs });
        });

        // ---------------------------------------------------------------- dictionary (items under /keystone/dictionary)
        // Rename (= change the key), move and delete use the item endpoints; the key rules are checked there too.
        cm.MapGet("/dictionary", async (string? site, ClaimsPrincipal p, DictionaryService dictionary, KeystoneOptions o, CancellationToken ct) =>
        {
            var view = await dictionary.ListAsync(p.Ctx(), site, ct);
            return new { view.Site, view.RootId, view.Languages, view.Entries, sites = o.Sites.Sites.Select(s => new { s.Id, s.Name, s.IsDefault }) };
        });
        cm.MapPost("/dictionary", async (DictionaryEntryRequest req, ClaimsPrincipal p, DictionaryService dictionary, MasterIndexQueue index, CancellationToken ct) =>
        {
            var e = await dictionary.CreateAsync(p.Ctx(), req.Site, req.Key ?? "", req.Phrases ?? [], ct);
            index.Enqueue(e.Id);
            return Results.Created($"/api/cm/items/{e.Id}", e);
        });
        cm.MapPut("/dictionary/{id:guid}", async (Guid id, DictionaryEntryRequest req, ClaimsPrincipal p, DictionaryService dictionary, MasterIndexQueue index, CancellationToken ct) =>
        {
            var e = await dictionary.UpdateAsync(p.Ctx(), id, req.Phrases ?? [], ct);
            index.Enqueue(e.Id);
            return e;
        });
        // Publishes one dictionary: a site's folder, or the global entries (every top-level child that isn't a site's folder).
        cm.MapPost("/dictionary/publish", async (DictionaryPublishRequest req, ClaimsPrincipal p, PublishService publisher, ItemTree tree, KeystoneOptions o, CancellationToken ct) =>
        {
            var user = p.Ctx();
            if (user.Role == Roles.Author) throw KeystoneException.Forbidden("Approvers and Admins publish.");
            var jobs = new List<Guid>();
            if (req.Site is { Length: > 0 } siteId)
            {
                var site = o.Sites.ById(siteId) ?? throw KeystoneException.NotFound($"Site {siteId}");
                var folder = await tree.FindByPathAsync($"{DictionaryService.DictionaryPath}/{site.Name}", ct) ?? throw KeystoneException.NotFound("That site has no dictionary yet.");
                jobs.Add((await publisher.EnqueueAsync(user, folder.Id, true, false, o.Languages, ct)).Id);
                return Results.Ok(new { jobs });
            }
            jobs.Add((await publisher.EnqueueAsync(user, DictionaryService.RootId, false, false, o.Languages, ct)).Id);
            foreach (var c in await tree.ChildrenAsync(DictionaryService.RootId, ct))
                if (DictionaryService.ScopeOf(c.Path, o, isEntry: c.TemplateId == DictionaryService.EntryTemplateId) == "")
                    jobs.Add((await publisher.EnqueueAsync(user, c.Id, true, false, o.Languages, ct)).Id);
            return Results.Ok(new { jobs });
        });

        // ---------------------------------------------------------------- aliases (items under /keystone/aliases)
        cm.MapGet("/items/{id:guid}/aliases", async (Guid id, ClaimsPrincipal p, AliasService aliases, CancellationToken ct) =>
            new { rootId = AliasService.RootId, aliases = await aliases.ForPageAsync(p.Ctx(), id, ct), folders = await aliases.FoldersAsync(p.Ctx(), ct) });
        cm.MapPost("/items/{id:guid}/aliases", async (Guid id, AliasRequest req, ClaimsPrincipal p, AliasService aliases, MasterIndexQueue index, CancellationToken ct) =>
        {
            var a = await aliases.CreateAsync(p.Ctx(), id, req.Alias, req.Redirect, req.FolderId, ct);
            index.Enqueue(a.Id);
            return Results.Created($"/api/cm/items/{a.Id}", a);
        });
        cm.MapDelete("/aliases/{id:guid}", async (Guid id, ClaimsPrincipal p, AliasService aliases, CancellationToken ct) =>
        {
            await aliases.RemoveAsync(p.Ctx(), id, ct);
            return Results.NoContent();
        });

        cm.MapDelete("/items/{id:guid}/versions/{n:int}", async (Guid id, int n, string lang, ClaimsPrincipal p, ContentService content, MasterIndexQueue index, CancellationToken ct) =>
        {
            var left = await content.DeleteVersionAsync(p.Ctx(), id, lang, n, ct);
            index.Enqueue(id);
            return Results.Ok(new { left });
        });
        // ---------------------------------------------------------------- structure: rename, move, sort (live once published)
        cm.MapPut("/items/{id:guid}/name", async (Guid id, RenameRequest req, ClaimsPrincipal p, StructureService structure, MasterIndexQueue index, ItemTree tree, CancellationToken ct) =>
        {
            var r = await structure.RenameAsync(p.Ctx(), id, req.Name, req.KeepUrls, ct);
            foreach (var i in await tree.SelfAndDescendantsAsync(id, ct)) index.Enqueue(i.Id);
            return r;
        });
        cm.MapPost("/items/{id:guid}/move", async (Guid id, MoveRequest req, ClaimsPrincipal p, StructureService structure, MasterIndexQueue index, ItemTree tree, CancellationToken ct) =>
        {
            var r = await structure.MoveAsync(p.Ctx(), id, req.ParentId, req.Index, req.KeepUrls, ct);
            foreach (var i in await tree.SelfAndDescendantsAsync(id, ct)) index.Enqueue(i.Id);
            return r;
        });
        cm.MapPut("/items/{id:guid}/children/order", async (Guid id, SortRequest req, ClaimsPrincipal p, ContentService content, CancellationToken ct) =>
        {
            await content.SortAsync(p.Ctx(), id, req.Order ?? [], ct);
            return Results.NoContent();
        });

        // ---------------------------------------------------------------- unpublish and scheduled publishing (Approver/Admin)
        cm.MapPost("/items/{id:guid}/unpublish", async (Guid id, ClaimsPrincipal p, PublishService publisher, CancellationToken ct) =>
            Results.Ok(new { removed = await publisher.UnpublishAsync(p.Ctx(), id, ct) }));
        cm.MapGet("/schedules", (Guid? itemId, ClaimsPrincipal p, ScheduleService schedules, CancellationToken ct) => schedules.ListAsync(p.Ctx(), itemId, ct));
        cm.MapGet("/schedules/history", (ClaimsPrincipal p, ScheduleService schedules, CancellationToken ct) => schedules.HistoryAsync(p.Ctx(), ct));
        cm.MapPost("/schedules", async (ScheduleRequest req, ClaimsPrincipal p, ScheduleService schedules, CancellationToken ct) =>
            Results.Ok(await schedules.CreateAsync(p.Ctx(), new NewSchedule(req.ItemId, req.Action, req.RunAtUtc, req.Deep, req.Languages), ct)));
        cm.MapDelete("/schedules/{id:guid}", async (Guid id, ClaimsPrincipal p, ScheduleService schedules, CancellationToken ct) =>
        {
            await schedules.CancelAsync(p.Ctx(), id, ct);
            return Results.NoContent();
        });

        cm.MapDelete("/items/{id:guid}", async (Guid id, ClaimsPrincipal p, ContentService content, MasterIndexQueue index, ItemTree tree, CancellationToken ct) =>
        {
            var ids = (await tree.SelfAndDescendantsAsync(id, ct)).Select(i => i.Id).ToList();
            var count = await content.DeleteAsync(p.Ctx(), id, ct);
            foreach (var d in ids) index.Enqueue(d, deleted: true);
            return Results.Ok(new { deleted = count });
        });

        cm.MapPut("/items/{id:guid}/fields", async (Guid id, FieldsRequest req, ClaimsPrincipal p, ContentService content, MasterIndexQueue index, CancellationToken ct) =>
        {
            var v = await content.UpdateFieldsAsync(p.Ctx(), id, req.Language, req.Version, req.Fields ?? [], ct);
            index.Enqueue(id);
            return Results.Ok(new { version = v });
        });

        cm.MapPost("/items/{id:guid}/versions", async (Guid id, VersionRequest req, ClaimsPrincipal p, ContentService content, MasterIndexQueue index, CancellationToken ct) =>
        {
            var v = req.RestoreFrom is int from
                ? await content.RestoreAsync(p.Ctx(), id, req.Language, from, ct)
                : await content.AddVersionAsync(p.Ctx(), id, req.Language, req.Empty, ct);
            index.Enqueue(id);
            return Results.Ok(new { version = v });
        });

        // Publishable checkbox on a version (Approver/Admin).
        cm.MapPut("/items/{id:guid}/versions/{n:int}/publishable", async (Guid id, int n, PublishableRequest req, ClaimsPrincipal p, ContentService content, CancellationToken ct) =>
        {
            await content.SetPublishableAsync(p.Ctx(), id, req.Language, n, req.Publishable, ct);
            return Results.NoContent();
        });
        // "Publish this version": untick newer versions, then publish just this item in that language. Creates no version.
        cm.MapPost("/items/{id:guid}/versions/{n:int}/publish", async (Guid id, int n, LanguageRequest req, ClaimsPrincipal p, ContentService content,
            PublishService publisher, PublishWorker worker, CancellationToken ct) =>
        {
            await content.RollBackToAsync(p.Ctx(), id, req.Language, n, ct);
            var job = await publisher.EnqueueAsync(p.Ctx(), id, false, false, [req.Language], ct);
            worker.Wake();
            return Results.Accepted($"/api/cm/publish/{job.Id}", job);
        });

        cm.MapPost("/items/{id:guid}/workflow", async (Guid id, WorkflowRequest req, ClaimsPrincipal p, ContentService content, CancellationToken ct) =>
            Results.Ok(new { state = await content.WorkflowAsync(p.Ctx(), id, req.Language, req.Version, req.Action, ct) }));

        // "Try it" in the Personalize dialog: runs the (unsaved) rules against a made-up visitor.
        cm.MapPost("/personalization/test", async (PersonalizationTestRequest req, IKeystoneStore store, TemplateService templates, LayoutRegistry layouts,
            Keystone.Core.Personalization.PersonalizationCompiler compiler, Keystone.Core.Personalization.PersonalizationEngine engine,
            Keystone.Core.Personalization.PersonalizationOptions popts, Keystone.Core.Analytics.MarketingDefinitions marketing, CancellationToken ct) =>
        {
            var def = (await layouts.RenderingsAsync(ct)).FirstOrDefault(d => string.Equals(d.Name, req.Rendering, StringComparison.OrdinalIgnoreCase))
                ?? throw KeystoneException.Invalid($"Unknown rendering '{req.Rendering}'.");
            var rules = req.Rules ?? [];
            await Keystone.Core.Personalization.PersonalizationValidator.ValidateAsync(rules, def.Name, def.DatasourceTemplate,
                async id => await store.GetItemAsync(id, ct) is { } it ? (await templates.GetAsync(it.TemplateId, ct))?.Name : null, ct);
            var variants = new System.Text.Json.Nodes.JsonArray();
            foreach (var r in rules)
                variants.Add(new System.Text.Json.Nodes.JsonObject { ["match"] = r.Match, ["conditions"] = await compiler.ConditionsAsync(r.Conditions, ct) });

            var v = req.Visitor;
            var goals = await marketing.GoalsAsync(ct);
            var campaigns = await marketing.CampaignsAsync(ct);
            var chosen = goals.Where(g => v.Goals?.Contains(g.Id) == true).ToList();
            var history = new Keystone.Core.Personalization.VisitorHistory(
                chosen.SelectMany(g => g.EventNames).ToHashSet(),
                (v.Pages ?? []).Concat(chosen.SelectMany(g => g.PageIds)).ToHashSet(),
                campaigns.Where(c => v.Campaigns?.Contains(c.Id) == true).Select(c => c.Tag).ToHashSet());
            TimeZoneInfo zone;
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(popts.TimeZone); } catch (Exception) { zone = TimeZoneInfo.Utc; }
            var utc = DateTime.TryParse(v.LocalTime, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var local)
                ? TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone) : DateTime.UtcNow;
            string? refHost = v.Referrer?.Trim().ToLowerInvariant() is { Length: > 0 } rh
                ? (Uri.TryCreate(rh.Contains("://") ? rh : "https://" + rh, UriKind.Absolute, out var ru) ? ru.Host : rh) : null;
            if (refHost?.StartsWith("www.") == true) refHost = refHost[4..];
            var ctx = new Keystone.Core.Personalization.VisitorContext(v.Device ?? "Desktop", v.Country?.Trim().ToUpperInvariant() is { Length: 2 } cc ? cc : null,
                refHost, Keystone.Core.Personalization.PersonalizationEngine.ParseQuery(v.Query), utc, _ => Task.FromResult(history));
            var (winner, results) = await engine.ExplainAsync(variants, ctx, ct);
            return Results.Ok(new { winner, timeZone = zone.Id, rules = results.Select(r => new { matched = r.Matched, conditions = r.Conditions }) });
        });
        cm.MapGet("/personalization/options", (Keystone.Core.Personalization.PersonalizationOptions popts) =>
            Results.Ok(new { popts.TimeZone, enabled = popts.Enabled }));

        // shared=true (default): the layout every language and version shares. shared=false: one version's final layout
        // (lang, version = latest if left out); an approved version gets a new Draft first, and its number comes back.
        cm.MapPut("/items/{id:guid}/layout", async (Guid id, string? lang, int? version, bool? shared, LayoutDefinition layout, ClaimsPrincipal p, ContentService content, CancellationToken ct) =>
        {
            var saved = await content.UpdateLayoutAsync(p.Ctx(), id, layout, lang, version, shared ?? true, ct);
            return Results.Ok(new { version = saved });
        });

        // Datasources a rendering can use on this page (its location first), and creating one in that location.
        cm.MapGet("/items/{id:guid}/datasources", async (Guid id, string rendering, ClaimsPrincipal p, ContentService content, CancellationToken ct) =>
            await content.DatasourceOptionsAsync(p.Ctx(), id, rendering, ct));
        cm.MapPost("/items/{id:guid}/datasources", async (Guid id, CreateDatasourceRequest req, ClaimsPrincipal p, ContentService content, KeystoneOptions o, CancellationToken ct) =>
        {
            var item = await content.CreateDatasourceAsync(p.Ctx(), id, req.Rendering, req.Name, req.Lang ?? o.DefaultLanguage, ct);
            return Results.Ok(new { item.Id, item.Name, item.Path });
        });

        // Layout Service JSON for previews and the Experience Editor.
        cm.MapGet("/items/{id:guid}/render", async (Guid id, string? lang, string? db, int? version, ClaimsPrincipal p, AccessService access,
            IKeystoneStore store, ItemTree tree, TemplateService templates, LayoutServiceBuilder builder, KeystoneOptions o, CancellationToken ct) =>
        {
            var user = p.Ctx();
            await access.DemandAsync(user, Right.Read, id, ct);
            IContentSource source = db == "web"
                ? new WebContentSource(store, templates)
                : new MasterContentSource(store, tree, templates, version is int v ? new Dictionary<Guid, int> { [id] = v } : null);
            var json = await builder.BuildAsync(source, id, lang ?? o.DefaultLanguage, editing: db != "web", ct);
            return json is null ? Results.Problem(detail: $"Nothing to render in the {(db == "web" ? "web" : "master")} database for this language.", statusCode: 404) : Results.Text(json.ToJsonString(), "application/json");
        });

        // Pages (items with a layout) for the rich text link picker.
        cm.MapGet("/items/pages", async (ClaimsPrincipal p, IKeystoneStore store, AccessService access, KeystoneOptions o, CancellationToken ct) =>
        {
            var user = p.Ctx();
            var result = new List<object>();
            foreach (var i in (await store.GetAllItemsAsync(ct)).Where(i => i.Layout != null).OrderBy(i => i.Path, StringComparer.OrdinalIgnoreCase))
                if (await access.IsVisibleAsync(user, i.Id, ct))
                {
                    // route = the key (globex:/about); site and path are for showing it ("Globex · /about").
                    var r = o.Sites.Resolve(i.Path);
                    result.Add(new { i.Id, i.Name, i.Path, route = r?.Site.Key(r.Value.Route), site = r?.Site.Name, siteId = r?.Site.Id, sitePath = r?.Route, isDefaultSite = r?.Site.IsDefault });
                }
            return result;
        });

        cm.MapGet("/items/by-template", async (string template, string? lang, ClaimsPrincipal p, IKeystoneStore store, AccessService access, TemplateService templates, CancellationToken ct) =>
        {
            var t = await templates.FindByNameAsync(template, ct) ?? throw KeystoneException.NotFound("Template");
            var user = p.Ctx();
            var result = new List<object>();
            foreach (var i in (await store.GetAllItemsAsync(ct)).Where(i => i.TemplateId == t.Id).OrderBy(i => i.Path))
                if (await access.IsVisibleAsync(user, i.Id, ct)) result.Add(new { i.Id, i.Name, i.Path });
            return result;
        });

        cm.MapGet("/search", async (string? q, string? lang, string? template, ClaimsPrincipal p, ISearchIndex search, AccessService access, KeystoneOptions o, CancellationToken ct) =>
        {
            var user = p.Ctx();
            var res = await search.SearchAsync(new SearchQuery { Database = "master", Text = q, Language = lang ?? o.DefaultLanguage, Template = template, PageSize = 50 }, ct);
            var hits = new List<SearchHit>();
            foreach (var h in res.Hits) if (await access.IsVisibleAsync(user, h.ItemId, ct)) hits.Add(h);
            return new { total = hits.Count, hits };
        });

        // ---------------------------------------------------------------- layout metadata
        cm.MapGet("/layout/meta", async (LayoutRegistry layouts, TemplateService templates, CancellationToken ct) =>
        {
            var renderings = await layouts.RenderingsAsync(ct);
            // Typed parameters: the fields of each rendering's parameters template, with their standard values.
            var parameters = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
            foreach (var r in renderings.Where(r => r.ParametersTemplate is { Length: > 0 }))
                if (await templates.FindByNameAsync(r.ParametersTemplate!, ct) is { } pt)
                {
                    var list = new List<object>();
                    foreach (var f in await templates.FieldsAsync(pt.Id, ct))
                        list.Add(new { f.Name, f.Type, f.Source, standardValue = await templates.StandardValueAsync(pt.Id, f.Name, ct) });
                    parameters[r.Name] = list;
                }
            return Results.Ok(new { renderings, placeholders = await layouts.PlaceholderRulesAsync(ct), layouts = new[] { "Main Layout", "Landing Layout" }, parameters });
        });

        // ---------------------------------------------------------------- templates (Admin)
        cm.MapGet("/templates", async (ClaimsPrincipal p, TemplateService templates, IKeystoneStore store, CancellationToken ct) =>
        {
            DemandAdmin(p);
            var items = await store.GetAllItemsAsync(ct);
            var list = new List<object>();
            foreach (var t in await templates.AllAsync(ct))
                list.Add(new
                {
                    t.Id, t.Name, baseTemplates = t.Definition.BaseTemplates, t.Definition.Workflow, t.Definition.InsertOptions,
                    standardValues = t.Definition.StandardValues, fields = await templates.FieldsAsync(t.Id, ct), layout = t.Definition.DefaultLayout,
                    usedBy = items.Count(i => i.TemplateId == t.Id)
                });
            return list;
        });
        cm.MapPost("/templates", async (CreateTemplateRequest req, ClaimsPrincipal p, TemplateAdminService admin, CancellationToken ct) =>
        {
            var t = await admin.CreateAsync(p.Ctx(), req.Name, req.BaseTemplates, req.Workflow, req.InsertOptions, req.AllowedUnder, ct);
            return Results.Ok(new { t.Id, t.Name });
        });
        cm.MapPut("/templates/{id:guid}/settings", async (Guid id, TemplateSettingsRequest req, ClaimsPrincipal p, TemplateAdminService admin, CancellationToken ct) =>
        {
            var t = await admin.UpdateSettingsAsync(p.Ctx(), id, req.BaseTemplates ?? [], req.Workflow, req.InsertOptions ?? [], ct);
            return Results.Ok(new { t.Id, t.Name });
        });
        cm.MapPost("/templates/{id:guid}/fields", async (Guid id, AddFieldRequest req, ClaimsPrincipal p, TemplateAdminService admin, CancellationToken ct) =>
        {
            var t = await admin.AddFieldAsync(p.Ctx(), id, req.Section, req.Name, req.Type, req.Source, req.StandardValue, req.Sharing, ct);
            return Results.Ok(new { t.Id, t.Name });
        });
        cm.MapPut("/templates/{id:guid}/fields/{name}", async (Guid id, string name, UpdateFieldRequest req, ClaimsPrincipal p, TemplateAdminService admin, CancellationToken ct) =>
        {
            var t = await admin.UpdateFieldAsync(p.Ctx(), id, name, req.Type, req.Source, req.Sharing, req.StandardValue, ct);
            return Results.Ok(new { t.Id, t.Name });
        });
        // The template's layout: pages of it inherit this and keep only their own changes. Body null = no template layout.
        cm.MapPut("/templates/{id:guid}/layout", async (Guid id, TemplateLayoutRequest req, ClaimsPrincipal p, TemplateAdminService admin, CancellationToken ct) =>
        {
            var t = await admin.SetLayoutAsync(p.Ctx(), id, req.Layout, ct);
            return Results.Ok(new { t.Id, t.Name, layout = t.Definition.DefaultLayout });
        });
        // Template changes (standard values, layout, shared fields) reach the live site when its pages are rebuilt.
        cm.MapPost("/templates/{id:guid}/publish", async (Guid id, ClaimsPrincipal p, PublishService publisher, CancellationToken ct) =>
            Results.Ok(new { rebuilt = await publisher.PublishTemplateAsync(p.Ctx(), id, ct) }));

        // ---------------------------------------------------------------- security (Admin)
        cm.MapGet("/security/{itemId:guid}", async (Guid itemId, ClaimsPrincipal p, AccessService access, IKeystoneStore store, ItemTree tree, CancellationToken ct) =>
        {
            DemandAdmin(p);
            _ = await tree.GetAsync(itemId, ct) ?? throw KeystoneException.NotFound("Item");
            var rules = await access.RulesForItemAsync(itemId, ct);
            var users = await store.GetUsersAsync(ct);
            var accounts = new List<(string Account, string Label, Guid UserId, string Role)>
            {
                ("role:Author", "Author", Guid.Empty, Roles.Author), ("role:Approver", "Approver", Guid.Empty, Roles.Approver)
            };
            foreach (var r in rules.Where(r => r.Account.StartsWith("user:")))
                if (users.FirstOrDefault(u => "user:" + u.Id == r.Account) is { } u) accounts.Add((r.Account, u.FullName, u.Id, u.Role));
            var rows = new List<object>();
            foreach (var a in accounts)
            {
                var rule = rules.FirstOrDefault(r => r.Account == a.Account);
                var effective = new Dictionary<string, object>();
                foreach (var right in AllRights)
                {
                    var d = await access.DecideAsync(a.UserId, a.Role, right, itemId, ct);
                    effective[right.ToString().ToLowerInvariant()] = new { allowed = d.Allowed, from = d.SetOnItemId is Guid s ? (await tree.GetAsync(s, ct))?.Name : null, via = d.Via };
                }
                rows.Add(new { account = a.Account, label = a.Label, role = a.Role, rule = rule is null ? null : new RuleDto(rule.Account, rule.Read, rule.Write, rule.Create, rule.Delete), effective });
            }
            return new { rows, users = users.Where(u => u.Role != Roles.Admin).Select(u => new { u.Id, u.FullName, u.Role }) };
        });
        cm.MapPut("/security/{itemId:guid}", async (Guid itemId, SecurityRequest req, ClaimsPrincipal p, AccessService access, ItemTree tree, CancellationToken ct) =>
        {
            _ = await tree.GetAsync(itemId, ct) ?? throw KeystoneException.NotFound("Item");
            await access.ReplaceRulesAsync(p.Ctx(), itemId,
                req.Rules.Select(r => new AccessRule { ItemId = itemId, Account = r.Account, Read = r.Read, Write = r.Write, Create = r.Create, Delete = r.Delete }).ToList(), ct);
            return Results.NoContent();
        });

        // ---------------------------------------------------------------- users (Admin)
        cm.MapGet("/users", (ClaimsPrincipal p, UserService users, CancellationToken ct) => users.ListAsync(p.Ctx(), ct));
        cm.MapPost("/users", async (UserInput input, ClaimsPrincipal p, UserService users, CancellationToken ct) => Results.Ok(await users.CreateAsync(p.Ctx(), input, ct)));
        cm.MapPut("/users/{id:guid}", async (Guid id, UserInput input, ClaimsPrincipal p, UserService users, CancellationToken ct) => Results.Ok(await users.UpdateAsync(p.Ctx(), id, input, ct)));
        cm.MapDelete("/users/{id:guid}", async (Guid id, ClaimsPrincipal p, UserService users, AccessService access, CancellationToken ct) =>
        {
            await users.DeleteAsync(p.Ctx(), id, ct);
            access.Invalidate();
            return Results.NoContent();
        });

        // ---------------------------------------------------------------- publishing
        cm.MapPost("/publish", async (PublishRequest req, ClaimsPrincipal p, PublishService publisher, PublishWorker worker, CancellationToken ct) =>
        {
            var job = await publisher.EnqueueAsync(p.Ctx(), req.ItemId, req.Deep, req.Related, req.Languages ?? [], ct);
            worker.Wake();
            return Results.Accepted($"/api/cm/publish/{job.Id}", job);
        });
        cm.MapGet("/publish/{id:guid}", async (Guid id, IKeystoneStore store, CancellationToken ct) =>
            await store.GetJobAsync(id, ct) is { } job ? Results.Ok(job) : Results.NotFound());
        cm.MapPost("/publish/rebuild", async (ClaimsPrincipal p, PublishService publisher, CancellationToken ct) =>
            Results.Ok(new { routes = await publisher.RebuildAllAsync(p.Ctx(), ct) }));

        // ---------------------------------------------------------------- media
        cm.MapPost("/media", async ([FromForm] IFormFile file, [FromForm] Guid parentId, [FromForm] string? alt, ClaimsPrincipal p,
            IKeystoneStore store, ItemTree tree, TemplateService templates, AccessService access, KeystoneOptions o, MasterIndexQueue index, CancellationToken ct) =>
        {
            var user = p.Ctx();
            await access.DemandAsync(user, Right.Read, parentId, ct);
            await access.DemandAsync(user, Right.Create, parentId, ct);
            var parent = await store.GetItemAsync(parentId, ct) ?? throw KeystoneException.NotFound("Folder");
            if ((await templates.GetAsync(parent.TemplateId, ct))?.Name != "Media Folder") throw KeystoneException.Invalid("Upload into a media library folder.");
            if (file.Length is 0 or > 10 * 1024 * 1024) throw KeystoneException.Invalid("Images must be between 1 byte and 10 MB.");
            var allowed = new Dictionary<string, string> { [".png"] = "image/png", [".jpg"] = "image/jpeg", [".jpeg"] = "image/jpeg", [".gif"] = "image/gif", [".webp"] = "image/webp", [".svg"] = "image/svg+xml" };
            var ext = Path.GetExtension(file.FileName).ToLowerInvariant();
            if (!allowed.TryGetValue(ext, out var mime)) throw KeystoneException.Invalid("Upload PNG, JPEG, GIF, WebP or SVG images.");
            var imageTemplate = await templates.FindByNameAsync("Image", ct) ?? throw KeystoneException.NotFound("Image template");
            var baseName = new string(Path.GetFileNameWithoutExtension(file.FileName).Select(c => char.IsLetterOrDigit(c) || c is '-' or '_' ? c : '-').ToArray()).Trim('-');
            if (baseName.Length == 0) baseName = "image";
            var siblings = await tree.ChildrenAsync(parentId, ct);
            var name = baseName; for (var n = 2; siblings.Any(s => string.Equals(s.Name, name, StringComparison.OrdinalIgnoreCase)); n++) name = $"{baseName}-{n}";
            var item = new Item { Name = name, ParentId = parentId, TemplateId = imageTemplate.Id, Path = parent.Path + "/" + name, CreatedBy = user.Name };
            await store.SaveItemAsync(item, ct);
            await store.SaveVersionAsync(new ItemVersion { ItemId = item.Id, Language = o.DefaultLanguage, Number = 1, UpdatedBy = user.Name,
                Fields = new(StringComparer.OrdinalIgnoreCase) { ["Alt"] = alt ?? name, ["MimeType"] = mime } }, ct);
            using var ms = new MemoryStream();
            await file.CopyToAsync(ms, ct);
            await store.SaveMediaAsync(new MediaBlob { ItemId = item.Id, FileName = name + ext, ContentType = mime, Data = ms.ToArray() }, ct);
            tree.Invalidate();
            index.Enqueue(item.Id);
            return Results.Ok(new { item.Id, item.Name, item.Path });
        }).DisableAntiforgery();

        cm.MapGet("/media/{id:guid}", async (Guid id, ClaimsPrincipal p, AccessService access, IKeystoneStore store, HttpContext http, CancellationToken ct) =>
        {
            await access.DemandAsync(p.Ctx(), Right.Read, id, ct);
            var blob = await store.GetMediaAsync(id, ct);
            if (blob is null) return Results.NotFound();
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
            http.Response.Headers.CacheControl = "private, max-age=300";
            return Results.File(blob.Data, blob.ContentType);
        });
    }

    private static void DemandAdmin(ClaimsPrincipal p)
    {
        if (!p.IsInRole(Roles.Admin)) throw KeystoneException.Forbidden("Only Admins can do this.");
    }
}
