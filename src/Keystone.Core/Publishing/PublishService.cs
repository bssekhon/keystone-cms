using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Search;
using Keystone.Core.Services;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Publishing;

/// <summary>Tells the CDN which cached responses to drop after a publish.</summary>
public interface ICdnPurger
{
    Task PurgeAsync(IReadOnlyCollection<string> surrogateKeys, CancellationToken ct = default);
}

public sealed class NoCdnPurger : ICdnPurger
{
    public Task PurgeAsync(IReadOnlyCollection<string> surrogateKeys, CancellationToken ct = default) => Task.CompletedTask;
}

/// <summary>POSTs {"keys":[...]} to a URL (a Cloudflare Worker, Fastly or Azure Front Door purge function).</summary>
public sealed class WebhookCdnPurger(HttpClient http, string url, ILogger<WebhookCdnPurger> log) : ICdnPurger
{
    public async Task PurgeAsync(IReadOnlyCollection<string> surrogateKeys, CancellationToken ct = default)
    {
        if (surrogateKeys.Count == 0) return;
        try
        {
            using var res = await http.PostAsJsonAsync(url, new { keys = surrogateKeys }, ct);
            if (!res.IsSuccessStatusCode) log.LogWarning("CDN purge returned {Status}", (int)res.StatusCode);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            log.LogWarning(ex, "CDN purge failed; cached pages expire on their own max-age.");
        }
    }
}

public static class SurrogateKeys
{
    public static string Route(string language, string route) => $"route:{language}:{route}";
    public static string Item(Guid id) => $"item:{id:N}";
    /// <summary>Every /api/dictionary response; purged when a publish touches the dictionary.</summary>
    public const string Dictionary = "keystone-dictionary";
}

/// <summary>
/// Copies approved content from master to web, rebuilds only the routes whose prebuilt JSON depends on what
/// changed, bumps the publish generation (delivery nodes watch it), updates the web search index and purges the CDN.
/// </summary>
public sealed class PublishService(
    IKeystoneStore store, ItemTree tree, TemplateService templates, AccessService access, LayoutServiceBuilder builder,
    ISearchIndex search, SearchDocumentFactory docs, ICdnPurger cdn, KeystoneOptions options, ILogger<PublishService> log,
    IEnumerable<Keystone.Core.Integrations.IPublishListener> listeners)
{
    public const string GenerationKey = "publish-generation";

    public async Task<PublishJob> EnqueueAsync(UserContext user, Guid rootId, bool deep, bool related, IReadOnlyCollection<string> languages, CancellationToken ct = default)
    {
        if (user.Role is not (Roles.Approver or Roles.Admin)) throw KeystoneException.Forbidden("Authors can't publish. Ask an Approver or Admin.");
        await access.DemandAsync(user, Right.Read, rootId, ct);
        if (languages.Count == 0 || languages.Any(l => !options.Languages.Contains(l))) throw KeystoneException.Invalid("Pick at least one configured language.");
        var job = new PublishJob { RootItemId = rootId, Deep = deep, Related = related, Languages = languages.Distinct().ToList(), RequestedBy = user.Name };
        await store.SaveJobAsync(job, ct);
        return job;
    }

    public async Task RunAsync(PublishJob job, CancellationToken ct = default)
    {
        try
        {
            var changed = new HashSet<Guid>();
            var removed = new HashSet<Guid>();
            var publishedNow = new List<PublishedItem>();
            var restructured = new List<PublishedItem>();   // web rows whose path or order followed a published move/rename/sort
            var items = await CollectAsync(job, ct);

            foreach (var item in items)
            {
                var full = await store.GetItemAsync(item.Id, ct);
                if (full is null) continue;
                var workflow = await templates.UsesWorkflowAsync(full.TemplateId, ct);
                var repathed = false;
                var publishedLangs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var lang in job.Languages)
                {
                    var row = new PublishResultRow { ItemId = full.Id, Name = full.Name, Language = lang };
                    job.Results.Add(row);
                    var versions = await store.GetVersionsAsync(full.Id, lang, ct);
                    if (versions.Count == 0) { (row.Outcome, row.Message) = ("skipped", "No version in this language"); continue; }
                    if (full.ParentId is Guid parent && (await store.GetPublishedAllLanguagesAsync(parent, ct)).Count == 0)
                    { (row.Outcome, row.Message) = ("skipped", "Parent item is not published"); continue; }
                    var pick = ContentService.PickPublishable(versions, workflow);
                    if (pick is null)
                    {
                        (row.Outcome, row.Message) = ("skipped", versions.All(v => !v.Publishable) ? "No version is marked publishable"
                            : workflow ? $"No approved, publishable version (latest is {versions[^1].State})" : "No publishable version");
                        continue;
                    }

                    var existing = await store.GetPublishedAsync(full.Id, lang, ct);
                    var p = new PublishedItem
                    {
                        ItemId = full.Id, Language = lang, Version = pick.Number, ParentId = full.ParentId, TemplateId = full.TemplateId,
                        Name = full.Name, Path = full.Path, SortOrder = full.SortOrder,
                        // Versioned values come from the picked version; unversioned and shared ones from the item as it is now.
                        Fields = await templates.ValuesAsync(full, lang, pick, ct),
                        Layout = full.Layout?.Clone(), FinalLayout = pick.FinalLayout?.Clone()
                    };
                    publishedLangs.Add(lang);
                    var same = existing != null && existing.Version == p.Version && existing.Path == p.Path &&
                               existing.ParentId == p.ParentId && existing.SortOrder == p.SortOrder &&
                               JsonSerializer.Serialize(existing.Fields) == JsonSerializer.Serialize(p.Fields) &&
                               JsonSerializer.Serialize(existing.Layout) == JsonSerializer.Serialize(p.Layout) &&
                               JsonSerializer.Serialize(existing.FinalLayout) == JsonSerializer.Serialize(p.FinalLayout);
                    if (same) { (row.Outcome, row.Message) = ("unchanged", $"Up to date (v{p.Version})"); continue; }
                    await store.SavePublishedAsync(p, ct);
                    publishedNow.Add(p);
                    changed.Add(full.Id);
                    if (full.ParentId is Guid pp) changed.Add(pp);
                    // Renamed or moved: the item's other languages and its published subitems take the new place too.
                    if (existing != null && (existing.Path != p.Path || existing.ParentId != p.ParentId) && !repathed)
                    {
                        repathed = true;
                        if (existing.ParentId is Guid oldParent) changed.Add(oldParent);
                        await RepathWebAsync(full, existing.Path, changed, restructured, ct);
                    }
                    (row.Outcome, row.Message) = ("published", existing is null ? $"Published v{p.Version}" : $"v{existing.Version} → v{p.Version}");
                }
                // Shared values and the shared layout are one per item: the item's other live languages take them too.
                if (publishedLangs.Count > 0) await SyncSharedAsync(full, publishedLangs, changed, restructured, ct);
                // Children deleted from master since the last publish are removed from web when their parent is published;
                // the others take master's sort order (publishing the parent publishes a sort).
                foreach (var webChild in await store.GetPublishedChildIdsAsync(full.Id, ct))
                {
                    var master = await store.GetItemAsync(webChild, ct);
                    if (master is null) { await RemoveBranchFromWebAsync(webChild, removed, ct); continue; }
                    if (master.ParentId != full.Id) continue;   // moved away; it follows when it is published
                    foreach (var row in await store.GetPublishedAllLanguagesAsync(webChild, ct))
                        if (row.SortOrder != master.SortOrder)
                        {
                            row.SortOrder = master.SortOrder;
                            await store.SavePublishedAsync(row, ct);
                            restructured.Add(row);
                            changed.Add(webChild);
                            changed.Add(full.Id);
                        }
                }
            }
            if (removed.Count > 0)
            {
                foreach (var r in removed) changed.Add(r);
                job.Results.Add(new PublishResultRow { Name = $"{removed.Count} deleted item(s)", Outcome = "removed", Message = "Removed from web" });
            }

            // Route keys come from the sites in master; a published site definition (new site, other home) rebuilds every route.
            options.Sites = await SiteService.LoadAsync(new MasterContentSource(store, tree, templates), options, ct);
            if (publishedNow.Any(p => p.TemplateId == SiteService.SiteTemplateId))
                foreach (var p in await store.GetAllPublishedAsync(null, ct)) changed.Add(p.ItemId);
            var routes = await RebuildAsync(changed, ct);
            if (changed.Count > 0)
            {
                await BumpGenerationAsync(ct);
                await IndexAsync(publishedNow.Concat(restructured.Where(r => !publishedNow.Any(p => p.ItemId == r.ItemId && p.Language == r.Language))), removed, ct);
                var touchesDictionary = removed.Count > 0 || publishedNow.Concat(restructured).Any(p => p.Path.StartsWith(DictionaryService.DictionaryPath + "/", StringComparison.OrdinalIgnoreCase));
                await cdn.PurgeAsync(routes.Select(r => SurrogateKeys.Route(r.Language, r.Route)).Concat(changed.Select(SurrogateKeys.Item))
                    .Concat(touchesDictionary ? [SurrogateKeys.Dictionary] : []).ToList(), ct);
                await NotifyAsync(job.Id, job.RequestedBy, false, job.Languages,
                    publishedNow.Select(p => new Keystone.Core.Integrations.PublishedItemRef(p.ItemId, p.Name, p.Path, p.Language, p.Version, "published")).ToList(),
                    routes, removed.ToList(), ct);
            }
            job.Status = "Completed";
        }
        catch (Exception ex)
        {
            log.LogError(ex, "Publish job {Job} failed", job.Id);
            job.Status = "Failed";
            job.Error = ex.Message;
        }
        job.CompletedUtc = DateTime.UtcNow;
        await store.SaveJobAsync(job, ct);
    }

    private async Task SyncSharedAsync(Item item, HashSet<string> done, HashSet<Guid> changed, List<PublishedItem> restructured, CancellationToken ct)
    {
        var shared = (await templates.FieldsAsync(item.TemplateId, ct)).Where(f => f.Sharing == FieldSharing.Shared).Select(f => f.Name).ToList();
        foreach (var row in await store.GetPublishedAllLanguagesAsync(item.Id, ct))
        {
            if (done.Contains(row.Language)) continue;
            var dirty = JsonSerializer.Serialize(row.Layout) != JsonSerializer.Serialize(item.Layout);
            row.Layout = item.Layout?.Clone();
            foreach (var f in shared)
            {
                var now = item.SharedFields.GetValueOrDefault(f);
                if (now == row.Fields.GetValueOrDefault(f)) continue;
                dirty = true;
                if (now is null) row.Fields.Remove(f); else row.Fields[f] = now;
            }
            if (!dirty) continue;
            await store.SavePublishedAsync(row, ct);
            restructured.Add(row);
            changed.Add(item.Id);
        }
    }

    /// <summary>
    /// After a template's standard values or layout change: rebuilds every live page made from it (or from a template that
    /// inherits from it), and every page that reads one of those items, so the live site shows the change. Admin only.
    /// </summary>
    public async Task<int> PublishTemplateAsync(UserContext user, Guid templateId, CancellationToken ct = default)
    {
        if (!user.IsAdmin) throw KeystoneException.Forbidden("Only Admins can publish template changes.");
        await templates.RequireAsync(templateId, ct);
        var family = await templates.SelfAndDerivedAsync(templateId, ct);
        var rows = (await store.GetAllPublishedAsync(null, ct)).Where(p => family.Contains(p.TemplateId)).ToList();
        if (rows.Count == 0) return 0;
        var routes = await RebuildAsync(rows.Select(r => r.ItemId).Distinct().ToList(), ct);
        await BumpGenerationAsync(ct);
        await IndexAsync(rows, [], ct);
        await cdn.PurgeAsync(routes.Select(r => SurrogateKeys.Route(r.Language, r.Route)).Concat(rows.Select(r => SurrogateKeys.Item(r.ItemId)).Distinct()).ToList(), ct);
        await NotifyAsync(Guid.NewGuid(), user.Name, false, options.Languages, [], routes, [], ct);
        return routes.Count;
    }

    /// <summary>Items that can't be taken off the site: the tree root and the default site's home page.</summary>
    public static void DemandUnpublishable(Item item, KeystoneOptions options)
    {
        if (item.ParentId is null || string.Equals(item.Path, options.SiteRoot, StringComparison.OrdinalIgnoreCase) || item.Path.Count(c => c == '/') < 3)
            throw KeystoneException.Forbidden("This item can't be unpublished: the site needs it. Unpublish the items below it instead.");
    }

    /// <summary>
    /// Takes an item and its subitems off the site (all languages) now. Every version of the item is unticked as publishable,
    /// so publishing its parent later doesn't bring it back; tick a version (or "Publish this version") to publish it again.
    /// Returns how many items were removed from web.
    /// </summary>
    public async Task<int> UnpublishAsync(UserContext user, Guid id, CancellationToken ct = default)
    {
        if (user.Role is not (Roles.Approver or Roles.Admin)) throw KeystoneException.Forbidden("Authors can't unpublish. Ask an Approver or Admin.");
        await access.DemandAsync(user, Right.Read, id, ct);
        var item = await store.GetItemAsync(id, ct) ?? throw KeystoneException.NotFound("Item");
        DemandUnpublishable(item, options);
        foreach (var lang in await store.GetLanguagesWithVersionsAsync(id, ct))
        {
            var versions = await store.GetVersionsAsync(id, lang, ct);
            foreach (var v in versions.Where(v => v.Publishable))
            {
                v.Publishable = false;
                await store.SaveVersionAsync(v, ct);
            }
            if (versions.Count > 0)
                await store.AddWorkflowEventAsync(new WorkflowEvent { ItemId = id, Language = lang, Version = versions[^1].Number, Action = "Unpublished", User = user.Name }, ct);
        }
        var removed = new HashSet<Guid>();
        var web = await store.GetPublishedAllLanguagesAsync(id, ct);
        if (web.Count == 0) return 0;
        await RemoveBranchFromWebAsync(id, removed, ct);
        var changed = new HashSet<Guid>(removed);
        if (web[0].ParentId is Guid parent) changed.Add(parent);
        if (item.TemplateId == SiteService.SiteTemplateId)
        {
            options.Sites = await SiteService.LoadAsync(new MasterContentSource(store, tree, templates), options, ct);
            foreach (var p in await store.GetAllPublishedAsync(null, ct)) changed.Add(p.ItemId);
        }
        var routes = await RebuildAsync(changed, ct);
        await BumpGenerationAsync(ct);
        await IndexAsync([], removed, ct);
        await cdn.PurgeAsync(routes.Select(r => SurrogateKeys.Route(r.Language, r.Route)).Concat(changed.Select(SurrogateKeys.Item)).Append(SurrogateKeys.Dictionary).ToList(), ct);
        await NotifyAsync(Guid.NewGuid(), user.Name, false, options.Languages, [], routes, removed.ToList(), ct);
        log.LogInformation("{User} unpublished {Path} ({Count} items)", user.UserName, item.Path, removed.Count);
        return removed.Count;
    }

    /// <summary>
    /// After a renamed or moved item is published: its rows in other languages take the new name, parent and order, and every
    /// published descendant's path is rewritten from <paramref name="oldPath"/> to the item's new path (content unchanged).
    /// </summary>
    private async Task RepathWebAsync(Item item, string oldPath, HashSet<Guid> changed, List<PublishedItem> restructured, CancellationToken ct)
    {
        foreach (var row in await store.GetPublishedAllLanguagesAsync(item.Id, ct))
            if (row.Path != item.Path || row.ParentId != item.ParentId || row.Name != item.Name)
            {
                (row.Path, row.ParentId, row.Name, row.SortOrder) = (item.Path, item.ParentId, item.Name, item.SortOrder);
                await store.SavePublishedAsync(row, ct);
                restructured.Add(row);
            }
        async Task Walk(Guid parent, int depth)
        {
            if (depth > 64) return;
            foreach (var child in await store.GetPublishedChildIdsAsync(parent, ct))
            {
                foreach (var row in await store.GetPublishedAllLanguagesAsync(child, ct))
                    if (row.Path.StartsWith(oldPath + "/", StringComparison.OrdinalIgnoreCase))
                    {
                        row.Path = item.Path + row.Path[oldPath.Length..];
                        await store.SavePublishedAsync(row, ct);
                        restructured.Add(row);
                    }
                changed.Add(child);
                await Walk(child, depth + 1);
            }
        }
        await Walk(item.Id, 0);
    }

    private async Task RemoveBranchFromWebAsync(Guid id, HashSet<Guid> removed, CancellationToken ct)
    {
        foreach (var child in await store.GetPublishedChildIdsAsync(id, ct)) await RemoveBranchFromWebAsync(child, removed, ct);
        foreach (var route in await store.GetRoutesForItemAsync(id, ct)) await store.DeleteRouteAsync(route.Route, route.Language, ct);
        await store.DeletePublishedAsync(id, ct);
        removed.Add(id);
    }

    private async Task<List<Item>> CollectAsync(PublishJob job, CancellationToken ct)
    {
        var roots = job.Deep ? await tree.SelfAndDescendantsAsync(job.RootItemId, ct) : (await tree.GetAsync(job.RootItemId, ct)) is { } r ? [r] : [];
        var list = roots.ToList();
        if (job.Related)
        {
            var extra = new List<Item>();
            foreach (var item in roots)
            {
                var full = await store.GetItemAsync(item.Id, ct);
                var datasources = new HashSet<Guid>();
                if (full?.Layout is not null)
                    foreach (var lang in job.Languages)
                    {
                        var pick = ContentService.PickPublishable(await store.GetVersionsAsync(full.Id, lang, ct), await templates.UsesWorkflowAsync(full.TemplateId, ct));
                        var layout = await templates.EffectiveLayoutAsync(full.TemplateId, full.Layout, pick?.FinalLayout, ct);
                        foreach (var ren in layout?.Renderings ?? [])
                        {
                            if (ren.DataSource is Guid d) datasources.Add(d);
                            foreach (var rule in ren.Personalization ?? []) if (rule.DataSource is Guid pd) datasources.Add(pd);
                        }
                    }
                foreach (var ds in datasources)
                {
                    // Include unpublished ancestors first so the datasource isn't skipped for a missing parent.
                    var chain = (await tree.SelfAndAncestorsAsync(ds, ct)).Reverse();
                    foreach (var a in chain)
                        if (a.Id == ds || (await store.GetPublishedAllLanguagesAsync(a.Id, ct)).Count == 0) extra.Add(a);
                }
                foreach (var media in await ReferencedMediaAsync(full, job.Languages, ct)) extra.Add(media);
            }
            list.AddRange(extra);
        }
        return list.DistinctBy(i => i.Id).OrderBy(i => i.Path.Count(c => c == '/')).ToList();
    }

    private async Task<IEnumerable<Item>> ReferencedMediaAsync(Item? item, IReadOnlyCollection<string> languages, CancellationToken ct)
    {
        if (item is null) return [];
        var fields = await templates.FieldsAsync(item.TemplateId, ct);
        var imageFields = fields.Where(f => f.Type == FieldTypes.Image).Select(f => f.Name).ToList();
        if (imageFields.Count == 0) return [];
        var result = new List<Item>();
        foreach (var lang in languages)
            foreach (var v in await store.GetVersionsAsync(item.Id, lang, ct))
            {
                var values = await templates.ValuesAsync(item, lang, v, ct);
                foreach (var f in imageFields)
                    if (values.TryGetValue(f, out var raw) && Guid.TryParse(raw, out var mid))
                        foreach (var a in (await tree.SelfAndAncestorsAsync(mid, ct)).Reverse())
                            if (a.Id == mid || (await store.GetPublishedAllLanguagesAsync(a.Id, ct)).Count == 0) result.Add(a);
            }
        return result;
    }

    /// <summary>Rebuilds routes for changed pages and every route that read a changed item.</summary>
    public async Task<IReadOnlyList<(string Route, string Language)>> RebuildAsync(IReadOnlyCollection<Guid> changed, CancellationToken ct = default)
    {
        var targets = new HashSet<(Guid ItemId, string Language)>();
        foreach (var id in changed)
            foreach (var p in await store.GetPublishedAllLanguagesAsync(id, ct))
                if (p.Layout != null) targets.Add((p.ItemId, p.Language));
        foreach (var (route, lang) in await store.GetRoutesDependingOnAsync(changed.ToList(), ct))
            if (await store.GetRouteAsync(route, lang, ct) is { } existing) targets.Add((existing.ItemId, lang));

        var generation = await CurrentGenerationAsync(ct) + 1;
        var done = new List<(string, string)>();
        foreach (var (itemId, lang) in targets)
        {
            var published = await store.GetPublishedAsync(itemId, lang, ct);
            var route = published is null ? null : options.RouteFor(published.Path);
            if (published is null || route is null)
            {
                foreach (var r in (await store.GetRoutesForItemAsync(itemId, ct)).Where(r => r.Language == lang)) await store.DeleteRouteAsync(r.Route, r.Language, ct);
                continue;
            }
            var tracking = new TrackingContentSource(new WebContentSource(store, templates));
            var json = await builder.BuildAsync(tracking, itemId, lang, false, ct);
            if (json is null) continue;
            var text = json.ToJsonString();
            // A renamed page leaves its old route behind; drop it.
            foreach (var old in (await store.GetRoutesForItemAsync(itemId, ct)).Where(r => r.Language == lang && r.Route != route))
                await store.DeleteRouteAsync(old.Route, old.Language, ct);
            await store.SaveRouteAsync(new PublishedRoute
            {
                Route = route, Language = lang, ItemId = itemId, Json = text, Generation = generation,
                ETag = "\"" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..20] + "\""
            }, tracking.Dependencies, ct);
            done.Add((route, lang));
        }
        return done;
    }

    /// <summary>Rebuilds every route and the web index from the web database (after a deploy or template change).</summary>
    public async Task<int> RebuildAllAsync(UserContext user, CancellationToken ct = default)
    {
        if (!user.IsAdmin) throw KeystoneException.Forbidden("Only Admins can rebuild the web database.");
        var all = await store.GetAllPublishedAsync(null, ct);
        options.Sites = await SiteService.LoadAsync(new MasterContentSource(store, tree, templates), options, ct);
        var routes = await RebuildAsync(all.Select(p => p.ItemId).Distinct().ToList(), ct);
        await search.ClearAsync("web", ct);
        await IndexAsync(all, [], ct);
        await BumpGenerationAsync(ct);
        await cdn.PurgeAsync(routes.Select(r => SurrogateKeys.Route(r.Language, r.Route)).ToList(), ct);
        await NotifyAsync(Guid.Empty, user.Name, true, options.Languages, [], routes, [], ct);
        return routes.Count;
    }

    private async Task IndexAsync(IEnumerable<PublishedItem> published, IReadOnlyCollection<Guid> removed, CancellationToken ct)
    {
        try
        {
            var list = new List<SearchDocument>();
            foreach (var p in published)
                list.Add(await docs.CreateAsync(p.ItemId, p.Name, p.TemplateId, p.Path, p.ParentId, p.Layout != null, p.Language, p.Fields, p.PublishedUtc, ct));
            await search.IndexAsync("web", list, ct);
            await search.DeleteAsync("web", removed, ct);
        }
        catch (Exception ex)
        {
            // Publishing must not fail because search is down; a rebuild reindexes everything.
            log.LogError(ex, "Updating the web search index failed");
        }
    }

    private async Task NotifyAsync(Guid jobId, string by, bool rebuild, IReadOnlyList<string> languages, IReadOnlyList<Keystone.Core.Integrations.PublishedItemRef> items,
        IReadOnlyList<(string Route, string Language)> routes, IReadOnlyList<Guid> removed, CancellationToken ct)
    {
        var e = new Keystone.Core.Integrations.PublishEvent(jobId, by, rebuild, languages, items,
            routes.Select(r => new Keystone.Core.Integrations.PublishedRouteRef(r.Route, r.Language)).ToList(), removed, await CurrentGenerationAsync(ct), DateTime.UtcNow);
        foreach (var l in listeners)
        {
            try { l.OnPublished(e); }
            catch (Exception ex) { log.LogError(ex, "A publish listener failed"); }
        }
    }

    public async Task<long> CurrentGenerationAsync(CancellationToken ct = default) =>
        long.TryParse(await store.GetSettingAsync(GenerationKey, ct), out var g) ? g : 0;

    private async Task BumpGenerationAsync(CancellationToken ct) =>
        await store.SetSettingAsync(GenerationKey, (await CurrentGenerationAsync(ct) + 1).ToString(), ct);
}

/// <summary>Runs queued publish jobs one at a time on the CM node.</summary>
public sealed class PublishWorker(IServiceScopeFactory scopes, ILogger<PublishWorker> log) : BackgroundService
{
    private readonly Channel<bool> _signal = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
    public void Wake() => _signal.Writer.TryWrite(true);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                using var scope = scopes.CreateScope();
                var store = scope.ServiceProvider.GetRequiredService<IKeystoneStore>();
                var publisher = scope.ServiceProvider.GetRequiredService<PublishService>();
                while (await store.DequeueJobAsync(stoppingToken) is { } job) await publisher.RunAsync(job, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Publish worker error"); }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            try { await _signal.Reader.ReadAsync(timeout.Token); } catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested) { }
        }
    }
}

/// <summary>Keeps the master search index current as authors save, without slowing down the save.</summary>
public sealed class MasterIndexQueue(IServiceScopeFactory scopes, ILogger<MasterIndexQueue> log) : BackgroundService
{
    private readonly Channel<(Guid Id, bool Deleted)> _queue = Channel.CreateUnbounded<(Guid, bool)>();
    public void Enqueue(Guid itemId, bool deleted = false) => _queue.Writer.TryWrite((itemId, deleted));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var (id, deleted) in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            try
            {
                using var scope = scopes.CreateScope();
                var sp = scope.ServiceProvider;
                var search = sp.GetRequiredService<ISearchIndex>();
                if (deleted) { await search.DeleteAsync("master", [id], stoppingToken); continue; }
                var store = sp.GetRequiredService<IKeystoneStore>();
                var factory = sp.GetRequiredService<SearchDocumentFactory>();
                var templates = sp.GetRequiredService<TemplateService>();
                var item = await store.GetItemAsync(id, stoppingToken);
                if (item is null) { await search.DeleteAsync("master", [id], stoppingToken); continue; }
                var docs = new List<SearchDocument>();
                foreach (var g in (await store.GetVersionsAsync(id, null, stoppingToken)).GroupBy(v => v.Language))
                {
                    var v = g.MaxBy(x => x.Number)!;
                    docs.Add(await factory.CreateAsync(item.Id, item.Name, item.TemplateId, item.Path, item.ParentId, item.Layout != null, v.Language,
                        await templates.ValuesAsync(item, v.Language, v, stoppingToken), v.UpdatedUtc, stoppingToken));
                }
                await search.IndexAsync("master", docs, stoppingToken);
            }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Master indexing failed for {Item}", id); }
        }
    }
}
