using System.Text.RegularExpressions;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Services;

/// <summary>
/// A published (or master) alias: <c>/promo</c> → the page at <c>/services</c>. TargetRoute is the route on the target's site
/// (Site = its ID); an alias only works on its target's site, so two sites can each have /promo.
/// </summary>
public sealed record AliasEntry(string Alias, Guid ItemId, Guid TargetId, string TargetRoute, bool Redirect, string Site = "");

/// <summary>An alias as the admin shows it on a page. Folder = the alias folder it's in ("" for the top level).</summary>
public sealed record AliasView(Guid Id, string Alias, bool Redirect, bool Live, string Folder = "");

/// <summary>A folder under /keystone/aliases; Path is relative to it ("campaigns/2026").</summary>
public sealed record AliasFolder(Guid Id, string Path);

/// <summary>
/// Aliases are items under /keystone/aliases (template Alias: LinkedItem = the page, Redirect = send a 301 instead of showing
/// the page at the alias URL). The item's name is one URL segment; aliases nested in aliases make longer ones (summer/sale).
/// An alias also covers the pages below its target: with /promo → /services, /promo/consulting shows /services/consulting.
/// Real pages always win over aliases. Aliases are published like any other item, so they go live with a publish.
/// Folders (template Folder) organize aliases and are skipped in URLs: aliases/campaigns/promo is /promo.
/// </summary>
public sealed partial class AliasService(IKeystoneStore store, ItemTree tree, TemplateService templates, ContentService content, AccessService access, KeystoneOptions options)
{
    public const string AliasesPath = "/keystone/aliases";
    public const string AliasTemplate = "Alias", FolderTemplate = "Aliases Folder";
    public const string LinkedItemField = "LinkedItem", RedirectField = "Redirect";
    public static readonly Guid RootId = StableId.ForItemPath(AliasesPath);
    public static readonly Guid AliasTemplateId = StableId.ForTemplate(AliasTemplate);

    [GeneratedRegex(@"^[a-z0-9][a-z0-9\-]{0,63}$")]
    private static partial Regex SegmentRule();
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "api", "-", "healthz", "llms.txt", "media", "robots.txt", "sitemap.xml" };

    /// <summary>The URL segment an item name stands for (same rule as page routes: lower case, spaces as dashes).</summary>
    public static string Segment(string name) => name.Trim().ToLowerInvariant().Replace(' ', '-');

    /// <summary>Every alias under the aliases root in <paramref name="source"/> whose target is a page there.</summary>
    public static async Task<IReadOnlyList<AliasEntry>> LoadAsync(IContentSource source, KeystoneOptions options, CancellationToken ct = default)
    {
        var list = new List<AliasEntry>();
        async Task Walk(Guid parentId, string prefix, int depth)
        {
            if (depth > 8) return;
            foreach (var n in await source.ChildrenAsync(parentId, options.DefaultLanguage, ct))
            {
                if (n.TemplateId == FolderSetup.FolderTemplateId) { await Walk(n.Id, prefix, depth + 1); continue; }   // folders only organize
                var alias = prefix + "/" + Segment(n.Name);
                if (n.TemplateName == AliasTemplate && Guid.TryParse(n.Fields.GetValueOrDefault(LinkedItemField), out var target)
                    && await source.GetAsync(target, options.DefaultLanguage, ct) is { Layout: not null } page && options.Sites.Resolve(page.Path) is { } r)
                    list.Add(new AliasEntry(alias, n.Id, target, r.Route, n.Fields.GetValueOrDefault(RedirectField) == "1", r.Site.Id));
                await Walk(n.Id, alias, depth + 1);
            }
        }
        await Walk(RootId, "", 0);
        return list;
    }

    /// <summary>
    /// The route an aliased URL stands for: the longest alias that is the route or a parent of it, with the rest of the path
    /// added to its target. Null when no alias matches.
    /// </summary>
    public static (string Route, AliasEntry Alias)? Resolve(IReadOnlyList<AliasEntry> aliases, string route, string? site = null)
    {
        AliasEntry? best = null;
        foreach (var a in aliases)
            if ((site is null || a.Site == site) && (route == a.Alias || route.StartsWith(a.Alias + "/", StringComparison.Ordinal)) && (best is null || a.Alias.Length > best.Alias.Length))
                best = a;
        if (best is null) return null;
        var rest = route[best.Alias.Length..];
        var target = best.TargetRoute == "/" ? (rest.Length == 0 ? "/" : rest) : best.TargetRoute + rest;
        return (target, best);
    }

    // ---------------------------------------------------------------- managing aliases (master)
    private MasterContentSource Master() => new(store, tree, templates);

    /// <summary>The aliases in master that point at a page, with whether each one is live (published as it is in master).</summary>
    public async Task<IReadOnlyList<AliasView>> ForPageAsync(UserContext user, Guid pageId, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, pageId, ct);
        var web = await LoadAsync(new WebContentSource(store, templates), options, ct);
        var result = new List<AliasView>();
        foreach (var a in (await LoadAsync(Master(), options, ct)).Where(a => a.TargetId == pageId))
        {
            if (!await access.IsVisibleAsync(user, a.ItemId, ct)) continue;
            var live = web.Any(w => w.ItemId == a.ItemId && w.Alias == a.Alias && w.TargetId == a.TargetId && w.Redirect == a.Redirect);
            result.Add(new AliasView(a.ItemId, a.Alias, a.Redirect, live, await FolderOfAsync(a.ItemId, ct)));
        }
        return result.OrderBy(a => a.Alias, StringComparer.Ordinal).ToList();
    }

    /// <summary>The folder path an alias sits in, relative to the aliases root ("" at the top level).</summary>
    private async Task<string> FolderOfAsync(Guid aliasId, CancellationToken ct)
    {
        var path = (await tree.SelfAndAncestorsAsync(aliasId, ct)).Reverse()
            .SkipWhile(i => i.Id != RootId).Skip(1).Where(i => i.TemplateId == FolderSetup.FolderTemplateId).Select(i => i.Name);
        return string.Join('/', path);
    }

    /// <summary>Folders under the aliases root that the user can see, for the "Add to folder" choice.</summary>
    public async Task<IReadOnlyList<AliasFolder>> FoldersAsync(UserContext user, CancellationToken ct = default)
    {
        var list = new List<AliasFolder>();
        async Task Walk(Guid parentId, string prefix, int depth)
        {
            if (depth > 8) return;
            foreach (var c in await tree.ChildrenAsync(parentId, ct))
                if (c.TemplateId == FolderSetup.FolderTemplateId && await access.IsVisibleAsync(user, c.Id, ct))
                {
                    var path = prefix.Length == 0 ? c.Name : prefix + "/" + c.Name;
                    list.Add(new AliasFolder(c.Id, path));
                    await Walk(c.Id, path, depth + 1);
                }
        }
        await Walk(RootId, "", 0);
        return list.OrderBy(f => f.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// <summary>Normalizes and checks an alias URL: "/Summer Sale/" → "/summer-sale". Throws with a message the editor can act on.</summary>
    public async Task<string> ValidateAsync(string alias, CancellationToken ct = default) => await ValidateAsync(alias, null, ct);

    /// <summary>As above, checking for clashes with the pages of <paramref name="site"/> (the default site when null).</summary>
    public async Task<string> ValidateAsync(string alias, SiteInfo? site, CancellationToken ct = default)
    {
        var segments = (alias ?? "").Trim().Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Segment).ToList();
        if (segments.Count == 0) throw KeystoneException.Invalid("Enter the alias, for example promo or summer/sale.");
        if (segments.Count > 5) throw KeystoneException.Invalid("Use at most 5 parts in an alias.");
        foreach (var s in segments)
            if (!SegmentRule().IsMatch(s)) throw KeystoneException.Invalid($"\"{s}\": use lower-case letters, digits and dashes, starting with a letter or digit.");
        if (Reserved.Contains(segments[0]) || segments[^1].EndsWith(".md"))
            throw KeystoneException.Invalid($"/{segments[0]} is used by the delivery site itself. Pick another alias.");
        if (options.Languages.Any(l => string.Equals(l, segments[0], StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Invalid($"/{segments[0]} is a language prefix. Pick another alias.");
        var route = "/" + string.Join('/', segments);
        site ??= options.Sites.Default;
        foreach (var i in (await store.GetAllItemsAsync(ct)).Where(i => i.Layout != null))
            if (options.Sites.Resolve(i.Path) is { } r && r.Site.Id == site.Id && r.Route == route)
                throw KeystoneException.Conflict($"The page {i.Name} already uses {route}, and pages win over aliases.");
        return route;
    }

    public async Task<AliasView> CreateAsync(UserContext user, Guid pageId, string alias, bool redirect, CancellationToken ct = default) =>
        await CreateAsync(user, pageId, alias, redirect, null, ct);

    /// <summary>Creates an alias for a page, at the top level of /keystone/aliases or in one of its folders.</summary>
    public async Task<AliasView> CreateAsync(UserContext user, Guid pageId, string alias, bool redirect, Guid? folderId, CancellationToken ct = default)
    {
        await access.DemandAsync(user, Right.Read, pageId, ct);
        var page = await store.GetItemAsync(pageId, ct) ?? throw KeystoneException.NotFound("Page");
        if (page.Layout is null || options.RouteFor(page.Path) is null) throw KeystoneException.Invalid("Only pages of the site can have aliases.");
        var site = options.Sites.Resolve(page.Path)!.Value.Site;
        var route = await ValidateAsync(alias, site, ct);
        if ((await LoadAsync(Master(), options, ct)).FirstOrDefault(a => a.Alias == route && a.Site == site.Id) is { } taken)
            throw KeystoneException.Conflict(taken.TargetId == pageId ? $"{route} is already an alias of this page." : $"{route} is already an alias of another page.");

        // Each segment is an item; missing ones are created (an alias item with no LinkedItem is just part of the path).
        var parent = await tree.FindByPathAsync(AliasesPath, ct) ?? throw KeystoneException.NotFound("The aliases folder");
        // Another site's aliases go in its own folder (aliases/<site>) when there is one, so the same alias can exist per site.
        if (folderId is null && !site.IsDefault && await tree.FindByPathAsync($"{AliasesPath}/{site.Name}", ct) is { TemplateId: var ft } siteFolder
            && ft == FolderSetup.FolderTemplateId) parent = siteFolder;
        if (folderId is Guid f)
        {
            var folder = await store.GetItemAsync(f, ct) ?? throw KeystoneException.NotFound("Folder");
            if (folder.TemplateId != FolderSetup.FolderTemplateId || !folder.Path.StartsWith(AliasesPath + "/", StringComparison.OrdinalIgnoreCase))
                throw KeystoneException.Invalid("Pick a folder under " + AliasesPath + ".");
            parent = folder;
        }
        Item? item = null;
        foreach (var segment in route.Trim('/').Split('/'))
        {
            var children = await tree.ChildrenAsync(parent.Id, ct);
            var existing = children.FirstOrDefault(c => Segment(c.Name) == segment);
            item = existing is not null ? await store.GetItemAsync(existing.Id, ct) : await content.CreateAsync(user, parent.Id, AliasTemplateId, segment, options.DefaultLanguage, ct);
            parent = item!;
        }
        if (item!.TemplateId != AliasTemplateId) throw KeystoneException.Conflict($"{route} is used by an item that isn't an alias.");
        var versions = await store.GetVersionsAsync(item.Id, options.DefaultLanguage, ct);
        if (versions.LastOrDefault()?.Fields.GetValueOrDefault(LinkedItemField) is { Length: > 0 } linked && !string.Equals(linked, pageId.ToString("D"), StringComparison.OrdinalIgnoreCase))
            throw KeystoneException.Conflict($"{route} is already an alias on another site. Add a folder named after this site under aliases and pick it.");
        var version = versions.Count == 0 ? await content.AddVersionAsync(user, item.Id, options.DefaultLanguage, true, ct) : versions.Max(v => v.Number);
        await content.UpdateFieldsAsync(user, item.Id, options.DefaultLanguage, version, new Dictionary<string, string?>
            { [LinkedItemField] = pageId.ToString("D"), [RedirectField] = redirect ? "1" : "" }, ct);
        return new AliasView(item.Id, route, redirect, false, await FolderOfAsync(item.Id, ct));
    }

    /// <summary>Removes an alias: deletes its item, or only unlinks it when longer aliases sit below it.</summary>
    public async Task RemoveAsync(UserContext user, Guid aliasId, CancellationToken ct = default)
    {
        var item = await store.GetItemAsync(aliasId, ct) ?? throw KeystoneException.NotFound("Alias");
        if (item.TemplateId != AliasTemplateId) throw KeystoneException.Invalid("That item isn't an alias.");
        if ((await tree.ChildrenAsync(aliasId, ct)).Count == 0) { await content.DeleteAsync(user, aliasId, ct); return; }
        var v = (await store.GetVersionsAsync(aliasId, options.DefaultLanguage, ct)).Max(x => x.Number);
        await content.UpdateFieldsAsync(user, aliasId, options.DefaultLanguage, v, new Dictionary<string, string?> { [LinkedItemField] = "", [RedirectField] = "" }, ct);
    }
}

/// <summary>Adds the Alias templates and /keystone/aliases to stores created before aliases existed (once, setting upgrade:aliases).</summary>
public sealed class AliasSetup(IKeystoneStore store, TemplateService templates, ItemTree tree, KeystoneOptions options, ILogger<AliasSetup> log)
{
    public const string UpgradeKey = "upgrade:aliases";

    public async Task<bool> EnsureAsync(CancellationToken ct = default)
    {
        if (await store.GetSettingAsync(UpgradeKey, ct) == "1") return false;
        var added = await AddAsync(ct);
        await store.SetSettingAsync(UpgradeKey, "1", ct);
        if (added.Count > 0) log.LogInformation("Aliases added: {Items}.", string.Join(", ", added));
        return added.Count > 0;
    }

    internal async Task<List<string>> AddAsync(CancellationToken ct)
    {
        var added = new List<string>();
        var all = await store.GetTemplatesAsync(ct);
        async Task<Template> T(string name, Action<TemplateDefinition> build)
        {
            if (all.FirstOrDefault(t => t.Id == StableId.ForTemplate(name)) is { } existing) return existing;
            var t = new Template { Id = StableId.ForTemplate(name), Name = name };
            build(t.Definition);
            await store.SaveTemplateAsync(t, ct);
            added.Add("template " + name);
            return t;
        }
        var alias = await T(AliasService.AliasTemplate, d =>
        {
            d.Sections.Add(new TemplateSection
            {
                Name = "Alias",
                Fields = [new FieldDefinition { Name = AliasService.LinkedItemField, Type = FieldTypes.Droplink, Source = "pages" },
                          new FieldDefinition { Name = AliasService.RedirectField, Type = FieldTypes.Checkbox }]
            });
            d.InsertOptions = [StableId.ForTemplate(AliasService.AliasTemplate)];   // longer aliases nest: summer → sale
        });
        var folder = await T(AliasService.FolderTemplate, d => d.InsertOptions = [alias.Id]);
        templates.Invalidate();

        var root = await tree.FindByPathAsync("/keystone", ct);
        if (root is null || await tree.FindByPathAsync(AliasService.AliasesPath, ct) is not null) return added;
        var item = new Item { Id = AliasService.RootId, Name = "aliases", ParentId = root.Id, TemplateId = folder.Id, Path = AliasService.AliasesPath, SortOrder = 1200, CreatedBy = "Seeder" };
        await store.SaveItemAsync(item, ct);
        await store.SaveVersionAsync(new ItemVersion { ItemId = item.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = "Seeder" }, ct);
        tree.Invalidate();
        added.Add(AliasService.AliasesPath);
        return added;
    }
}
