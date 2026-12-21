using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;

namespace Keystone.Core.Publishing;

/// <summary>An item as the Layout Service sees it: one language, one version, standard values applied, layout merged (template + shared + final).</summary>
public sealed record ContentNode(Guid Id, string Name, Guid? ParentId, Guid TemplateId, string TemplateName, string Path, int SortOrder,
    int Version, IReadOnlyDictionary<string, string> Fields, LayoutDefinition? Layout);

public interface IContentSource
{
    string Database { get; }
    Task<ContentNode?> GetAsync(Guid id, string language, CancellationToken ct = default);
    Task<IReadOnlyList<ContentNode>> ChildrenAsync(Guid parentId, string language, CancellationToken ct = default);
}

/// <summary>Reads the web database (what publishing produced).</summary>
public sealed class WebContentSource(IKeystoneStore store, TemplateService templates) : IContentSource
{
    public string Database => "web";

    private async Task<ContentNode> MapAsync(PublishedItem p, CancellationToken ct) =>
        new(p.ItemId, p.Name, p.ParentId, p.TemplateId, (await templates.GetAsync(p.TemplateId, ct))?.Name ?? "", p.Path, p.SortOrder, p.Version,
            await templates.ResolveAsync(p.TemplateId, p.Name, p.Fields, ct), await templates.EffectiveLayoutAsync(p.TemplateId, p.Layout, p.FinalLayout, ct));

    public async Task<ContentNode?> GetAsync(Guid id, string language, CancellationToken ct = default) =>
        await store.GetPublishedAsync(id, language, ct) is { } p ? await MapAsync(p, ct) : null;

    public async Task<IReadOnlyList<ContentNode>> ChildrenAsync(Guid parentId, string language, CancellationToken ct = default)
    {
        var list = new List<ContentNode>();
        foreach (var p in await store.GetPublishedChildrenAsync(parentId, language, ct)) list.Add(await MapAsync(p, ct));
        return list;
    }
}

/// <summary>Reads the master database: the latest version of each item, or a pinned version for previews.</summary>
public sealed class MasterContentSource(IKeystoneStore store, ItemTree tree, TemplateService templates, IReadOnlyDictionary<Guid, int>? pinned = null) : IContentSource
{
    public string Database => "master";

    private async Task<ContentNode?> MapAsync(Item item, string language, CancellationToken ct)
    {
        var versions = await store.GetVersionsAsync(item.Id, language, ct);
        var v = pinned != null && pinned.TryGetValue(item.Id, out var n) ? versions.FirstOrDefault(x => x.Number == n) : versions.LastOrDefault();
        if (v is null) return null;
        return new ContentNode(item.Id, item.Name, item.ParentId, item.TemplateId, (await templates.GetAsync(item.TemplateId, ct))?.Name ?? "", item.Path, item.SortOrder,
            v.Number, await templates.ResolveAsync(item.TemplateId, item.Name, await templates.ValuesAsync(item, language, v, ct), ct),
            await templates.EffectiveLayoutAsync(item.TemplateId, item.Layout, v.FinalLayout, ct));
    }

    public async Task<ContentNode?> GetAsync(Guid id, string language, CancellationToken ct = default) =>
        await store.GetItemAsync(id, ct) is { } item ? await MapAsync(item, language, ct) : null;

    public async Task<IReadOnlyList<ContentNode>> ChildrenAsync(Guid parentId, string language, CancellationToken ct = default)
    {
        var list = new List<ContentNode>();
        foreach (var lite in await tree.ChildrenAsync(parentId, ct))
            if (await store.GetItemAsync(lite.Id, ct) is { } item && await MapAsync(item, language, ct) is { } node) list.Add(node);
        return list;
    }
}

/// <summary>Records every item a build reads. Asking for children records the parent, since adding or removing a child changes the list.</summary>
public sealed class TrackingContentSource(IContentSource inner) : IContentSource
{
    public HashSet<Guid> Dependencies { get; } = [];
    public string Database => inner.Database;

    public Task<ContentNode?> GetAsync(Guid id, string language, CancellationToken ct = default)
    {
        Dependencies.Add(id);
        return inner.GetAsync(id, language, ct);
    }

    public async Task<IReadOnlyList<ContentNode>> ChildrenAsync(Guid parentId, string language, CancellationToken ct = default)
    {
        Dependencies.Add(parentId);
        var kids = await inner.ChildrenAsync(parentId, language, ct);
        foreach (var k in kids) Dependencies.Add(k.Id);
        return kids;
    }
}
