using System.Text.Json;
using System.Text.RegularExpressions;

namespace Keystone.Core.Domain;

/// <summary>
/// Layout changes over the layout below: the template's layout (for an item's shared layout) or the item's shared layout
/// (for a version's final layout). Renderings whose Uid matches one below replace it; others are added. Removed lists the Uids
/// taken away. Order, when set, is the Uid order the editor last saved; renderings added below since then keep their place
/// next to the one before them. Layout null = the layout name below.
/// </summary>
public sealed class LayoutDelta
{
    /// <summary>1 = changes (this format). 0 = a whole layout saved before layouts were inherited: <see cref="LayoutMerge"/> reads it as is.</summary>
    public int Format { get; set; }
    public string? Layout { get; set; }
    public List<RenderingReference> Renderings { get; set; } = [];
    public List<Guid> Removed { get; set; } = [];
    public List<Guid>? Order { get; set; }

    public static LayoutDelta Empty() => new() { Format = 1 };
    public bool IsEmpty => Format == 1 && Layout is null && Renderings.Count == 0 && Removed.Count == 0 && Order is null;

    public LayoutDelta Clone() => new()
    {
        Format = Format, Layout = Layout, Renderings = Renderings.Select(r => r.Clone()).ToList(),
        Removed = Removed.ToList(), Order = Order?.ToList()
    };

    /// <summary>A whole layout as a legacy (format 0) delta.</summary>
    public static LayoutDelta Whole(LayoutDefinition layout) => new() { Format = 0, Layout = layout.Layout, Renderings = layout.Clone().Renderings };
}

/// <summary>Nested (dynamic) placeholders: a component's own placeholder is "name-{uid}" in the layout, keyed by its rendering Uid.</summary>
public static partial class PlaceholderKeys
{
    [GeneratedRegex(@"^(?<name>.+)-\{(?<uid>[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\}$")]
    private static partial Regex NestedRule();

    public static string Nested(string name, Guid owner) => $"{name}-{{{owner:D}}}";

    /// <summary>The placeholder's name ("column-left" for "column-left-{uid}") and the Uid of the component that owns it (null at the top).</summary>
    public static (string Name, Guid? Owner) Parse(string key)
    {
        var m = NestedRule().Match(key ?? "");
        return m.Success ? (m.Groups["name"].Value, Guid.Parse(m.Groups["uid"].Value)) : (key ?? "", null);
    }

    /// <summary>Drops renderings in a nested placeholder whose owner isn't in the layout any more (and theirs, and so on).</summary>
    public static List<RenderingReference> DropOrphans(List<RenderingReference> list)
    {
        while (true)
        {
            var uids = list.Select(r => r.Uid).ToHashSet();
            var kept = list.Where(r => Parse(r.Placeholder).Owner is not Guid o || uids.Contains(o)).ToList();
            if (kept.Count == list.Count) return kept;
            list = kept;
        }
    }
}

/// <summary>Layout inheritance: template layout + item's shared changes + the version's final changes = the page's layout.</summary>
public static class LayoutMerge
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);
    private static string Key(RenderingReference r) => JsonSerializer.Serialize(r, Json);

    /// <summary>The layout a delta makes over <paramref name="below"/> (an empty layout when null).</summary>
    public static LayoutDefinition Apply(LayoutDefinition? below, LayoutDelta? delta)
    {
        below ??= new LayoutDefinition();
        if (delta is null) return below.Clone();
        if (delta.Format == 0) return new LayoutDefinition { Layout = delta.Layout ?? below.Layout, Renderings = delta.Renderings.Select(r => r.Clone()).ToList() };

        var changed = delta.Renderings.GroupBy(r => r.Uid).ToDictionary(g => g.Key, g => g.Last());
        var removed = delta.Removed.ToHashSet();
        var baseUids = below.Renderings.Select(r => r.Uid).ToHashSet();
        var list = below.Renderings.Where(r => !removed.Contains(r.Uid))
            .Select(r => (changed.TryGetValue(r.Uid, out var c) ? c : r).Clone()).ToList();
        list.AddRange(delta.Renderings.Where(r => !baseUids.Contains(r.Uid) && !removed.Contains(r.Uid)).DistinctBy(r => r.Uid).Select(r => r.Clone()));

        if (delta.Order is { Count: > 0 } order)
        {
            var rank = order.Select((u, i) => (u, i)).GroupBy(x => x.u).ToDictionary(g => g.Key, g => g.First().i);
            var result = list.Where(r => rank.ContainsKey(r.Uid)).OrderBy(r => rank[r.Uid]).ToList();
            // Renderings added below after the order was saved go right after the rendering before them (or first).
            for (var i = 0; i < list.Count; i++)
            {
                if (rank.ContainsKey(list[i].Uid)) continue;
                var prev = i == 0 ? null : list[..i].LastOrDefault(r => result.Contains(r));
                result.Insert(prev is null ? 0 : result.IndexOf(prev) + 1, list[i]);
            }
            list = result;
        }
        return new LayoutDefinition { Layout = delta.Layout ?? below.Layout, Renderings = PlaceholderKeys.DropOrphans(list) };
    }

    /// <summary>The changes that turn <paramref name="below"/> into <paramref name="full"/>.</summary>
    public static LayoutDelta Diff(LayoutDefinition? below, LayoutDefinition full)
    {
        below ??= new LayoutDefinition();
        var baseMap = below.Renderings.GroupBy(r => r.Uid).ToDictionary(g => g.Key, g => g.First());
        var fullUids = full.Renderings.Select(r => r.Uid).ToHashSet();
        var d = new LayoutDelta
        {
            Format = 1,
            Layout = full.Layout == below.Layout ? null : full.Layout,
            Removed = below.Renderings.Where(r => !fullUids.Contains(r.Uid)).Select(r => r.Uid).ToList(),
            Renderings = full.Renderings.Where(r => !baseMap.TryGetValue(r.Uid, out var b) || Key(b) != Key(r)).Select(r => r.Clone()).ToList(),
        };
        var natural = Apply(below, d).Renderings.Select(r => r.Uid);
        if (!natural.SequenceEqual(full.Renderings.Select(r => r.Uid))) d.Order = full.Renderings.Select(r => r.Uid).ToList();
        return d;
    }

    /// <summary>A page's layout: template layout, then the item's shared changes, then the version's final changes (null = not a page).</summary>
    /// <summary>
    /// True when two layouts show the same thing: layout, and renderings in order with their placeholder (a container's
    /// placeholder by the container's position), rendering, datasource, parameters and personalization. Rendering ids don't count.
    /// </summary>
    public static bool SameContent(LayoutDefinition a, LayoutDefinition b)
    {
        static string Shape(LayoutDefinition l)
        {
            var index = new Dictionary<Guid, int>();
            for (var i = 0; i < l.Renderings.Count; i++) index.TryAdd(l.Renderings[i].Uid, i);
            return JsonSerializer.Serialize(new
            {
                l.Layout,
                r = l.Renderings.Select(r =>
                {
                    var (name, owner) = PlaceholderKeys.Parse(r.Placeholder);
                    return new
                    {
                        p = name.ToLowerInvariant(), o = owner is Guid g && index.TryGetValue(g, out var oi) ? oi : -1, n = r.Rendering.ToLowerInvariant(), r.DataSource,
                        a = r.Parameters.OrderBy(kv => kv.Key, StringComparer.OrdinalIgnoreCase).ToList(), r.Personalization
                    };
                })
            });
        }
        return Shape(a) == Shape(b);
    }

    public static LayoutDefinition? Effective(LayoutDefinition? template, LayoutDelta? shared, LayoutDelta? final) =>
        shared is null ? null : final is null ? Apply(template, shared) : Apply(Apply(template, shared), final);

    /// <summary>
    /// Turns a whole layout saved before inheritance (format 0) into changes over the template's layout. Renderings that are
    /// the template's (same rendering in the same placeholder, in order, not personalized) take the template's Uid, so later
    /// changes to the template reach this page.
    /// </summary>
    public static LayoutDelta FromLegacy(LayoutDefinition? template, LayoutDelta legacy)
    {
        if (legacy.Format != 0) return legacy;
        var full = new LayoutDefinition { Layout = legacy.Layout ?? "Main Layout", Renderings = legacy.Renderings.Select(r => r.Clone()).ToList() };
        if (template is not null)
        {
            var used = new HashSet<int>();
            foreach (var t in template.Renderings)
            {
                var same = full.Renderings.FindIndex(r => r.Uid == t.Uid);
                if (same >= 0) { used.Add(same); continue; }   // already the template's
                var i = -1;
                for (var k = 0; k < full.Renderings.Count && i < 0; k++)
                {
                    var r = full.Renderings[k];
                    if (!used.Contains(k) && string.Equals(r.Rendering, t.Rendering, StringComparison.OrdinalIgnoreCase)
                        && string.Equals(r.Placeholder, t.Placeholder, StringComparison.OrdinalIgnoreCase)
                        && (r.Personalization?.Count ?? 0) == 0 && !template.Renderings.Any(x => x.Uid == r.Uid)) i = k;
                }
                if (i < 0) continue;
                used.Add(i);
                var old = full.Renderings[i].Uid;
                full.Renderings[i].Uid = t.Uid;
                // Components inside it follow the new Uid.
                foreach (var child in full.Renderings)
                    if (PlaceholderKeys.Parse(child.Placeholder) is { Owner: Guid o } p && o == old) child.Placeholder = PlaceholderKeys.Nested(p.Name, t.Uid);
            }
        }
        return Diff(template, full);
    }
}
