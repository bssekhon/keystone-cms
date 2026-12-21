using Keystone.Core.Data;
using Keystone.Core.Domain;

namespace Keystone.Core.Services;

public sealed record ResolvedField(string Section, string Name, string Type, string? Source, Guid DefinedOn, string DefinedOnName, string Sharing = FieldSharing.Versioned);

/// <summary>Template lookups with inheritance and standard values. Templates are cached in memory.</summary>
public sealed class TemplateService(IKeystoneStore store)
{
    private Dictionary<Guid, Template>? _cache;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Invalidate() => _cache = null;

    private async Task<Dictionary<Guid, Template>> CacheAsync(CancellationToken ct)
    {
        if (_cache != null) return _cache;
        await _gate.WaitAsync(ct);
        try { return _cache ??= (await store.GetTemplatesAsync(ct)).ToDictionary(t => t.Id); }
        finally { _gate.Release(); }
    }

    public async Task<IReadOnlyList<Template>> AllAsync(CancellationToken ct = default) =>
        (await CacheAsync(ct)).Values.OrderBy(t => t.Name).ToList();

    public async Task<Template?> GetAsync(Guid id, CancellationToken ct = default) => (await CacheAsync(ct)).GetValueOrDefault(id);

    public async Task<Template> RequireAsync(Guid id, CancellationToken ct = default) =>
        await GetAsync(id, ct) ?? throw KeystoneException.NotFound("Template");

    public async Task<Template?> FindByNameAsync(string name, CancellationToken ct = default) =>
        (await CacheAsync(ct)).Values.FirstOrDefault(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>All fields, base templates first (depth-first, each template once), then the template's own.</summary>
    public async Task<IReadOnlyList<ResolvedField>> FieldsAsync(Guid templateId, CancellationToken ct = default)
    {
        var cache = await CacheAsync(ct);
        var seen = new HashSet<Guid>();
        var result = new List<ResolvedField>();
        void Walk(Guid id)
        {
            if (!seen.Add(id) || !cache.TryGetValue(id, out var t)) return;
            foreach (var b in t.Definition.BaseTemplates) Walk(b);
            foreach (var s in t.Definition.Sections)
                foreach (var f in s.Fields)
                    if (!result.Any(r => string.Equals(r.Name, f.Name, StringComparison.OrdinalIgnoreCase)))
                        result.Add(new ResolvedField(s.Name, f.Name, f.Type, f.Source, t.Id, t.Name, FieldSharing.Normalize(f.Sharing)));
        }
        Walk(templateId);
        return result;
    }

    /// <summary>Standard value from the template itself, else from the nearest base template that defines one.</summary>
    public async Task<string?> StandardValueAsync(Guid templateId, string field, CancellationToken ct = default)
    {
        var cache = await CacheAsync(ct);
        var seen = new HashSet<Guid>();
        string? Find(Guid id)
        {
            if (!seen.Add(id) || !cache.TryGetValue(id, out var t)) return null;
            if (t.Definition.StandardValues.TryGetValue(field, out var v)) return v;
            foreach (var b in t.Definition.BaseTemplates) { var r = Find(b); if (r != null) return r; }
            return null;
        }
        return Find(templateId);
    }

    public async Task<bool> UsesWorkflowAsync(Guid templateId, CancellationToken ct = default)
    {
        var cache = await CacheAsync(ct);
        var seen = new HashSet<Guid>();
        bool Has(Guid id) => seen.Add(id) && cache.TryGetValue(id, out var t) && (t.Definition.Workflow || t.Definition.BaseTemplates.Any(Has));
        return Has(templateId);
    }

    public async Task<LayoutDefinition?> DefaultLayoutAsync(Guid templateId, CancellationToken ct = default)
    {
        var cache = await CacheAsync(ct);
        var seen = new HashSet<Guid>();
        LayoutDefinition? Find(Guid id)
        {
            if (!seen.Add(id) || !cache.TryGetValue(id, out var t)) return null;
            return t.Definition.DefaultLayout ?? t.Definition.BaseTemplates.Select(Find).FirstOrDefault(l => l != null);
        }
        return Find(templateId);
    }

    /// <summary>
    /// An item's own values in one language: versioned fields from the version, unversioned ones from the item for that
    /// language, shared ones from the item. Fields without a value are left out (standard values apply).
    /// </summary>
    public async Task<Dictionary<string, string>> ValuesAsync(Item item, string language, ItemVersion? version, CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var unversioned = item.UnversionedFields.GetValueOrDefault(language);
        foreach (var f in await FieldsAsync(item.TemplateId, ct))
        {
            var from = f.Sharing switch
            {
                FieldSharing.Shared => item.SharedFields,
                FieldSharing.Unversioned => unversioned,
                _ => version?.Fields
            };
            if (from != null && from.TryGetValue(f.Name, out var v)) result[f.Name] = v;
        }
        return result;
    }

    /// <summary>The template's layout (its own, else the nearest base template's).</summary>
    public Task<LayoutDefinition?> TemplateLayoutAsync(Guid templateId, CancellationToken ct = default) => DefaultLayoutAsync(templateId, ct);

    /// <summary>A page's layout: the template's layout with the item's shared changes and the version's final changes (null = not a page).</summary>
    public async Task<LayoutDefinition?> EffectiveLayoutAsync(Guid templateId, LayoutDelta? shared, LayoutDelta? final, CancellationToken ct = default) =>
        shared is null ? null : LayoutMerge.Effective(await DefaultLayoutAsync(templateId, ct), shared, final);

    /// <summary>Templates that are, or inherit from, any of these (for "which items does a template change affect").</summary>
    public async Task<HashSet<Guid>> SelfAndDerivedAsync(Guid templateId, CancellationToken ct = default)
    {
        var cache = await CacheAsync(ct);
        var result = new HashSet<Guid> { templateId };
        bool changed;
        do
        {
            changed = false;
            foreach (var t in cache.Values)
                if (!result.Contains(t.Id) && t.Definition.BaseTemplates.Any(result.Contains)) changed |= result.Add(t.Id);
        } while (changed);
        return result;
    }

    /// <summary>Every field with the version's value, falling back to standard values. "$name" becomes the item name.</summary>
    public async Task<Dictionary<string, string>> ResolveAsync(Guid templateId, string itemName, IReadOnlyDictionary<string, string>? raw, CancellationToken ct = default)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in await FieldsAsync(templateId, ct))
        {
            if (raw != null && raw.TryGetValue(f.Name, out var v)) { result[f.Name] = v; continue; }
            result[f.Name] = (await StandardValueAsync(templateId, f.Name, ct) ?? "").Replace("$name", itemName);
        }
        return result;
    }

    public async Task SaveAsync(Template t, CancellationToken ct = default)
    {
        await store.SaveTemplateAsync(t, ct);
        Invalidate();
    }
}
