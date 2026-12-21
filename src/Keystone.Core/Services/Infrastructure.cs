using Keystone.Core.Data;
using Keystone.Core.Domain;

namespace Keystone.Core.Services;

/// <summary>Thrown for expected, user-facing failures. Status maps to an HTTP status code.</summary>
public sealed class KeystoneException(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
    public static KeystoneException NotFound(string what) => new(404, $"{what} was not found.");
    public static KeystoneException Forbidden(string message) => new(403, message);
    public static KeystoneException Conflict(string message) => new(409, message);
    public static KeystoneException Invalid(string message) => new(400, message);
}

/// <summary>The signed-in account performing an operation.</summary>
/// <param name="Sites">Site IDs the user may work on; empty = every site. Admins always see every site.</param>
public sealed record UserContext(Guid Id, string UserName, string Name, string Role, IReadOnlyList<string>? Sites = null)
{
    public bool IsAdmin => Role == Roles.Admin;
    public bool CanUseSite(string siteId) => IsAdmin || Sites is not { Count: > 0 } || Sites.Contains(siteId, StringComparer.OrdinalIgnoreCase);
    public static readonly UserContext System = new(Guid.Empty, "system", "System", Roles.Admin);
}

/// <summary>
/// Version clean-up. With MaxPerLanguage above 0, saving a new version deletes the oldest ones past the limit for that
/// item and language, but never the latest, the live (published) or pinned version, the next version to publish, or one
/// awaiting approval. Workflow history is kept.
/// </summary>
public sealed class VersionOptions
{
    public int MaxPerLanguage { get; set; }
}

public sealed class KeystoneOptions
{
    /// <summary>Item path of the site's home page. Routes are relative to it.</summary>
    public string SiteRoot { get; set; } = "/keystone/content/Home";
    public string SiteName { get; set; } = "acme";
    public List<string> Languages { get; set; } = ["en", "fr-CA"];
    public string DefaultLanguage { get; set; } = "en";
    public string RenderingsPath { get; set; } = "/keystone/layout/Renderings";
    public string PlaceholderSettingsPath { get; set; } = "/keystone/layout/Placeholder Settings";
    public string FormsPath { get; set; } = "/keystone/forms";
    public string MediaLibraryPath { get; set; } = "/keystone/media library";
    /// <summary>Base URL of the delivery site, used to build absolute media and page links.</summary>
    public string DeliveryBaseUrl { get; set; } = "";
    /// <summary>Keystone:Versions. Version clean-up.</summary>
    public VersionOptions Versions { get; set; } = new();

    private SiteMap? _sites, _single;

    /// <summary>
    /// The sites (see <see cref="SiteService"/>): set from site definitions by CM (master) and CD (web). Until then, or in a store
    /// without definitions, only the configured site (SiteRoot, SiteName, DeliveryBaseUrl).
    /// </summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public SiteMap Sites
    {
        get
        {
            if (_sites != null) return _sites;
            var s = _single;
            if (s is null || s.Default.HomePath != SiteRoot || s.Default.Name != SiteName || s.Default.Url != DeliveryBaseUrl) _single = s = SiteMap.Single(this);
            return s;
        }
        set => _sites = value;
    }

    /// <summary>
    /// The route key of a page: its URL path on its site, prefixed with the site ID unless it's the default site
    /// ("/about", "globex:/about"). Null for items in no site.
    /// </summary>
    public string? RouteFor(string itemPath) => Sites.RouteKey(itemPath);

    public static string NormalizeRoute(string? route)
    {
        var r = "/" + (route ?? "").Trim().Trim('/').ToLowerInvariant();
        return r == "/" ? "/" : r.TrimEnd('/');
    }
}

/// <summary>
/// In-memory copy of the item tree (ids, names, parents, paths). Security checks and path lookups walk it
/// instead of querying the database for every ancestor. Invalidate after structural changes.
/// </summary>
public sealed class ItemTree(IKeystoneStore store)
{
    private Dictionary<Guid, Item>? _byId;
    private Dictionary<Guid, List<Guid>>? _children;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Invalidate() { _byId = null; _children = null; }

    private async Task EnsureAsync(CancellationToken ct)
    {
        if (_byId != null) return;
        await _gate.WaitAsync(ct);
        try
        {
            if (_byId != null) return;
            var all = await store.GetAllItemsAsync(ct);
            var byId = all.ToDictionary(i => i.Id);
            var children = new Dictionary<Guid, List<Guid>>();
            foreach (var i in all.OrderBy(i => i.SortOrder).ThenBy(i => i.Name, StringComparer.OrdinalIgnoreCase))
                if (i.ParentId is Guid p) (children.TryGetValue(p, out var l) ? l : children[p] = []).Add(i.Id);
            _children = children;
            _byId = byId;
        }
        finally { _gate.Release(); }
    }

    public async Task<Item?> GetAsync(Guid id, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        return _byId!.GetValueOrDefault(id);
    }

    public async Task<Item?> FindByPathAsync(string path, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        return _byId!.Values.FirstOrDefault(i => string.Equals(i.Path, path, StringComparison.OrdinalIgnoreCase));
    }

    public async Task<IReadOnlyList<Item>> ChildrenAsync(Guid id, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        return _children!.TryGetValue(id, out var l) ? l.Select(c => _byId![c]).ToList() : [];
    }

    public async Task<IReadOnlyList<Item>> RootsAsync(CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        return _byId!.Values.Where(i => i.ParentId is null).ToList();
    }

    /// <summary>The item followed by its ancestors, nearest first.</summary>
    public async Task<IReadOnlyList<Item>> SelfAndAncestorsAsync(Guid id, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        var list = new List<Item>();
        for (var cur = _byId!.GetValueOrDefault(id); cur != null && list.Count < 256; cur = cur.ParentId is Guid p ? _byId!.GetValueOrDefault(p) : null)
            list.Add(cur);
        return list;
    }

    /// <summary>The item and all descendants, parents before children.</summary>
    public async Task<IReadOnlyList<Item>> SelfAndDescendantsAsync(Guid id, CancellationToken ct = default)
    {
        await EnsureAsync(ct);
        var result = new List<Item>();
        if (!_byId!.TryGetValue(id, out var root)) return result;
        var queue = new Queue<Item>([root]);
        while (queue.Count > 0)
        {
            var cur = queue.Dequeue();
            result.Add(cur);
            if (_children!.TryGetValue(cur.Id, out var kids)) foreach (var k in kids) queue.Enqueue(_byId[k]);
        }
        return result;
    }
}
