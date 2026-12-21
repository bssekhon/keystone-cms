using Keystone.Core.Data;
using Keystone.Core.Domain;

namespace Keystone.Core.Services;

/// <summary>What a rename or move did: the item now, the redirects created for its old URLs, and anything worth knowing.</summary>
public sealed record StructureResult(Guid Id, string Name, string Path, IReadOnlyList<string> Redirects, IReadOnlyList<string> Notes);

/// <summary>
/// Rename and move with "keep old URLs working": before the change it notes the live URLs in the branch (the top-most published
/// pages; aliases cover the pages below them), and afterwards adds a redirect alias from each old URL to the page, in a
/// Redirects folder under aliases. The aliases and the moved pages go live when they are published.
/// </summary>
public sealed class StructureService(ContentService content, AliasService aliases, SiteService sites, IKeystoneStore store, ItemTree tree,
    KeystoneOptions options)
{
    public const string RedirectsFolder = "Redirects";
    private const int MaxRedirects = 25;

    public Task<StructureResult> RenameAsync(UserContext user, Guid id, string name, bool keepUrls, CancellationToken ct = default) =>
        RunAsync(user, id, keepUrls, () => content.RenameAsync(user, id, name, ct), ct);

    public Task<StructureResult> MoveAsync(UserContext user, Guid id, Guid parentId, int? index, bool keepUrls, CancellationToken ct = default) =>
        RunAsync(user, id, keepUrls, () => content.MoveAsync(user, id, parentId, index, ct), ct);

    private async Task<StructureResult> RunAsync(UserContext user, Guid id, bool keepUrls, Func<Task<Item>> change, CancellationToken ct)
    {
        var before = keepUrls ? await LiveUrlsAsync(id, ct) : [];
        var item = await change();
        await sites.RefreshMasterAsync(ct);   // a site's home may have moved
        var redirects = new List<string>();
        var notes = new List<string>();
        foreach (var (pageId, site, oldRoute) in before)
        {
            var page = await store.GetItemAsync(pageId, ct);
            if (page is null || options.Sites.Resolve(page.Path) is not { } now) { notes.Add($"{oldRoute}: the page isn't part of a site any more, so it has no redirect."); continue; }
            if (now.Site.Id != site.Id) { notes.Add($"{oldRoute}: the page moved to the site {now.Site.Name}; redirects only work within a site."); continue; }
            if (now.Route == oldRoute) continue;
            try
            {
                var folder = await RedirectsFolderAsync(user, site, ct);
                var alias = await aliases.CreateAsync(user, pageId, oldRoute, redirect: true, folder, ct);
                redirects.Add(alias.Alias + " → " + now.Route);
            }
            catch (KeystoneException ex) { notes.Add($"{oldRoute}: no redirect ({ex.Message})"); }
        }
        if (redirects.Count > 0) notes.Add("Publish the redirects (under aliases) along with the moved pages to make them live.");
        return new StructureResult(item.Id, item.Name, item.Path, redirects, notes);
    }

    /// <summary>The live URLs in a branch: each published page with a route, skipping pages under one already listed.</summary>
    private async Task<List<(Guid PageId, SiteInfo Site, string Route)>> LiveUrlsAsync(Guid id, CancellationToken ct)
    {
        var result = new List<(Guid, SiteInfo, string)>();
        var covered = new List<string>();
        foreach (var i in await tree.SelfAndDescendantsAsync(id, ct))
        {
            if (result.Count >= MaxRedirects) break;
            if (i.Layout is null || covered.Any(c => i.Path.StartsWith(c + "/", StringComparison.OrdinalIgnoreCase))) continue;
            var routes = await store.GetRoutesForItemAsync(i.Id, ct);
            var key = routes.FirstOrDefault(r => r.Language == options.DefaultLanguage)?.Route ?? routes.FirstOrDefault()?.Route;
            if (key is null || options.Sites.ParseKey(key) is not { } parsed) continue;
            result.Add((i.Id, parsed.Site, parsed.Route));
            covered.Add(i.Path);
        }
        return result;
    }

    /// <summary>aliases/Redirects (or aliases/&lt;site&gt;/Redirects for another site), created when missing.</summary>
    private async Task<Guid> RedirectsFolderAsync(UserContext user, SiteInfo site, CancellationToken ct)
    {
        var parentPath = !site.IsDefault && await tree.FindByPathAsync($"{AliasService.AliasesPath}/{site.Name}", ct) is { TemplateId: var t } && t == FolderSetup.FolderTemplateId
            ? $"{AliasService.AliasesPath}/{site.Name}" : AliasService.AliasesPath;
        if (await tree.FindByPathAsync($"{parentPath}/{RedirectsFolder}", ct) is { } existing) return existing.Id;
        var parent = await tree.FindByPathAsync(parentPath, ct) ?? throw KeystoneException.NotFound("The aliases folder");
        return (await content.CreateAsync(user, parent.Id, FolderSetup.FolderTemplateId, RedirectsFolder, options.DefaultLanguage, ct)).Id;
    }
}
