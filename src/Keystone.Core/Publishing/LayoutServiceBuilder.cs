using System.Globalization;
using System.Text.Json.Nodes;
using Keystone.Core.Domain;
using Keystone.Core.Services;

namespace Keystone.Core.Publishing;

public sealed record ResolverContext(IContentSource Source, ContentNode Page, RenderingReference Rendering, ContentNode? DataSource, string Language, LayoutServiceBuilder Builder);

/// <summary>Supplies a component's "fields" in Layout Service output.</summary>
public interface IComponentResolver
{
    string ComponentName { get; }
    Task<JsonNode?> ResolveAsync(ResolverContext ctx, CancellationToken ct);
}

/// <summary>Builds Layout Service JSON for a page from a content source.</summary>
public sealed class LayoutServiceBuilder(TemplateService templates, LayoutRegistry layouts, KeystoneOptions options, IEnumerable<IComponentResolver> resolvers,
    Keystone.Core.Personalization.PersonalizationCompiler personalization)
{
    private readonly Dictionary<string, IComponentResolver> _resolvers = resolvers.ToDictionary(r => r.ComponentName, StringComparer.OrdinalIgnoreCase);
    public KeystoneOptions Options => options;

    public string MediaUrl(Guid id) => $"{options.DeliveryBaseUrl.TrimEnd('/')}/-/media/{id:N}";
    /// <summary>A page's URL path on its own site ("/about"); null for items in no site.</summary>
    public string? RouteOf(ContentNode node) => options.Sites.Resolve(node.Path)?.Route;

    /// <summary>
    /// The link from one page to another: the path when both are on the same site, else the other site's absolute URL
    /// (null when that site has no URL, so the link is left out).
    /// </summary>
    public string? UrlOf(ContentNode target, ContentNode? from)
    {
        if (options.Sites.Resolve(target.Path) is not { } t) return null;
        var here = from is null ? null : options.Sites.Resolve(from.Path)?.Site;
        if (here is null || here.Id == t.Site.Id) return t.Route;
        return t.Site.Origin.Length > 0 ? t.Site.Origin + t.Route : null;
    }

    /// <summary>The site a page belongs to (the default site for items in none).</summary>
    public SiteInfo SiteOf(ContentNode node) => options.Sites.Resolve(node.Path)?.Site ?? options.Sites.Default;

    public async Task<JsonObject?> BuildAsync(IContentSource source, Guid itemId, string language, bool editing = false, CancellationToken ct = default)
    {
        var page = await source.GetAsync(itemId, language, ct);
        if (page?.Layout is null) return null;
        var renderings = await layouts.RenderingsAsync(ct);

        // Top-level placeholders, in the order they first appear. Components with placeholders of their own (containers)
        // carry them as "placeholders" inside the component, filled from the renderings keyed "name-{uid}".
        var all = page.Layout.Renderings;
        var placeholders = new JsonObject();
        foreach (var key in all.Select(r => r.Placeholder).Where(k => PlaceholderKeys.Parse(k).Owner is null).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var list = new JsonArray();
            foreach (var r in all.Where(r => string.Equals(r.Placeholder, key, StringComparison.OrdinalIgnoreCase)))
                list.Add(await ComponentAsync(source, page, r, renderings, language, editing, 0, ct));
            placeholders[key] = list;
        }

        return new JsonObject
        {
            ["keystone"] = new JsonObject
            {
                ["context"] = new JsonObject
                {
                    ["pageEditing"] = editing,
                    ["site"] = new JsonObject { ["name"] = SiteOf(page).Name },
                    ["language"] = language,
                    ["itemPath"] = RouteOf(page) ?? page.Path,
                },
                ["route"] = new JsonObject
                {
                    ["name"] = page.Name,
                    ["displayName"] = page.Name,
                    ["itemId"] = page.Id.ToString(),
                    ["itemLanguage"] = language,
                    ["itemVersion"] = page.Version,
                    ["templateId"] = page.TemplateId.ToString(),
                    ["templateName"] = page.TemplateName,
                    ["databaseName"] = source.Database,
                    ["layout"] = page.Layout.Layout,
                    ["fields"] = await FieldsAsync(source, page, language, ct),
                    ["placeholders"] = placeholders
                }
            }
        };
    }

    private async Task<JsonObject> ComponentAsync(IContentSource source, ContentNode page, RenderingReference r, IReadOnlyList<RenderingDefinition> renderings,
        string language, bool editing, int depth, CancellationToken ct)
    {
        var def = renderings.FirstOrDefault(d => string.Equals(d.Name, r.Rendering, StringComparison.OrdinalIgnoreCase));
        var componentName = def?.ComponentName ?? r.Rendering.Replace(" ", "");
        var ds = r.DataSource is Guid d ? await source.GetAsync(d, language, ct) : null;
        var fields = await ComponentFieldsAsync(source, page, r, ds, componentName, language, ct);
        var component = new JsonObject
        {
            ["uid"] = r.Uid.ToString(),
            ["componentName"] = componentName,
            ["dataSource"] = r.DataSource?.ToString("B").ToUpperInvariant() ?? "",
            ["params"] = await ParamsAsync(def, r.Parameters, ct),
        };
        if (fields != null) component["fields"] = fields;
        if (editing && r.DataSource is Guid && ds is null) component["dataSourceMissing"] = true;
        if (r.Personalization is { Count: > 0 } rules)
        {
            // Every variant is prebuilt here (its datasource reads are recorded as route dependencies, so publishing
            // that content rebuilds this route). CD picks one per request and strips this block.
            var variants = new JsonArray();
            foreach (var rule in rules)
            {
                var v = new JsonObject
                {
                    ["id"] = rule.Id.ToString(), ["name"] = rule.Name, ["match"] = rule.Match,
                    ["conditions"] = await personalization.ConditionsAsync(rule.Conditions, ct), ["action"] = rule.Action,
                };
                if (rule.Action == Keystone.Core.Personalization.RuleActions.DataSource && rule.DataSource is Guid vid)
                {
                    var vds = await source.GetAsync(vid, language, ct);
                    if (vds is null && !editing) continue; // that content isn't published (in this language): skip the rule
                    v["dataSource"] = vid.ToString("B").ToUpperInvariant();
                    var vr = new RenderingReference { Uid = r.Uid, Placeholder = r.Placeholder, Rendering = r.Rendering, DataSource = vid, Parameters = r.Parameters };
                    if (await ComponentFieldsAsync(source, page, vr, vds, componentName, language, ct) is JsonNode vf) v["fields"] = vf;
                }
                variants.Add(v);
            }
            if (variants.Count > 0) component[Keystone.Core.Personalization.PersonalizationEngine.Key] = new JsonObject { ["variants"] = variants };
        }
        if (def is { Placeholders.Count: > 0 } && depth < 8)
        {
            var inner = new JsonObject();
            foreach (var name in def.Placeholders)
            {
                var key = PlaceholderKeys.Nested(name, r.Uid);
                var list = new JsonArray();
                foreach (var child in page.Layout!.Renderings.Where(x => string.Equals(x.Placeholder, key, StringComparison.OrdinalIgnoreCase)))
                    list.Add(await ComponentAsync(source, page, child, renderings, language, editing, depth + 1, ct));
                inner[name] = list;
            }
            component["placeholders"] = inner;
        }
        return component;
    }

    /// <summary>
    /// Rendering parameters. With a parameters template, every parameter field is output with its type (checkbox = bool,
    /// number = number) and the template's standard value when the page doesn't set one; otherwise the text pairs as stored.
    /// </summary>
    private async Task<JsonObject> ParamsAsync(RenderingDefinition? def, Dictionary<string, string> raw, CancellationToken ct)
    {
        if (def?.ParametersTemplate is { } name && await templates.FindByNameAsync(name, ct) is { } pt)
        {
            var result = new JsonObject();
            foreach (var f in await templates.FieldsAsync(pt.Id, ct))
            {
                var v = raw.FirstOrDefault(kv => string.Equals(kv.Key, f.Name, StringComparison.OrdinalIgnoreCase)).Value
                    ?? await templates.StandardValueAsync(pt.Id, f.Name, ct) ?? "";
                result[f.Name] = f.Type switch
                {
                    FieldTypes.Checkbox => JsonValue.Create(v == "1"),
                    FieldTypes.Number => decimal.TryParse(v, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : null,
                    _ => JsonValue.Create(v)
                };
            }
            return result;
        }
        return new JsonObject(raw.Select(p => KeyValuePair.Create(p.Key, (JsonNode?)JsonValue.Create(p.Value))));
    }

    private async Task<JsonNode?> ComponentFieldsAsync(IContentSource source, ContentNode page, RenderingReference r, ContentNode? ds, string componentName, string language, CancellationToken ct)
    {
        if (_resolvers.TryGetValue(componentName, out var resolver))
            return await resolver.ResolveAsync(new ResolverContext(source, page, r, ds, language, this), ct);
        return ds is null ? null : await FieldsAsync(source, ds, language, ct, page);
    }

    /// <summary>Serializes an item's fields in Layout Service shape: { "Field": { "value": ... } }.</summary>
    /// <param name="page">The page being built (links are made relative to its site); the node itself when null.</param>
    public async Task<JsonObject> FieldsAsync(IContentSource source, ContentNode node, string language, CancellationToken ct, ContentNode? page = null)
    {
        var result = new JsonObject();
        foreach (var f in await templates.FieldsAsync(node.TemplateId, ct))
        {
            var raw = node.Fields.GetValueOrDefault(f.Name) ?? "";
            JsonNode? value = f.Type switch
            {
                FieldTypes.Checkbox => JsonValue.Create(raw == "1"),
                FieldTypes.Number => decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) ? JsonValue.Create(n) : null,
                FieldTypes.Image => await ImageAsync(source, raw, language, ct),
                FieldTypes.Multilist => new JsonArray(raw.Split('|', StringSplitOptions.RemoveEmptyEntries).Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
                // Rich text is always delivered as safe HTML (older plain-text values become paragraphs).
                // Links to pages (item:{id}) become the page's route; reading the target through the source records it as a
                // dependency, so this page is rebuilt when the target is published or unpublished.
                FieldTypes.Rich => JsonValue.Create(await RichText.ResolveLinksAsync(RichText.ToHtml(raw), async id =>
                    await source.GetAsync(id, language, ct) is { Layout: not null } target ? UrlOf(target, page ?? node) : null)),
                _ => JsonValue.Create(raw)
            };
            result[f.Name] = new JsonObject { ["value"] = value };
        }
        return result;
    }

    private async Task<JsonNode> ImageAsync(IContentSource source, string raw, string language, CancellationToken ct)
    {
        if (!Guid.TryParse(raw, out var id)) return new JsonObject();
        var media = await source.GetAsync(id, language, ct) ?? await source.GetAsync(id, options.DefaultLanguage, ct);
        if (media is null) return new JsonObject();
        return new JsonObject { ["src"] = MediaUrl(id), ["alt"] = media.Fields.GetValueOrDefault("Alt") ?? "" };
    }
}

/// <summary>Site navigation: the home page plus its child pages that have ShowInNav ticked.</summary>
public sealed class NavigationResolver : IComponentResolver
{
    public string ComponentName => "Navigation";
    public async Task<JsonNode?> ResolveAsync(ResolverContext ctx, CancellationToken ct)
    {
        var home = await FindHomeAsync(ctx, ct);
        var items = new JsonArray();
        if (home != null)
        {
            items.Add(new JsonObject { ["title"] = "Home", ["url"] = "/", ["isHome"] = true });
            foreach (var child in await ctx.Source.ChildrenAsync(home.Id, ctx.Language, ct))
                if (child.Layout != null && child.Fields.GetValueOrDefault("ShowInNav") == "1")
                    items.Add(new JsonObject
                    {
                        ["title"] = string.IsNullOrWhiteSpace(child.Fields.GetValueOrDefault("NavTitle")) ? child.Fields.GetValueOrDefault("Title") ?? child.Name : child.Fields["NavTitle"],
                        ["url"] = ctx.Builder.UrlOf(child, ctx.Page),
                        ["active"] = ctx.Page.Path.StartsWith(child.Path, StringComparison.OrdinalIgnoreCase)
                    });
        }
        return new JsonObject { ["siteName"] = ctx.Builder.SiteOf(ctx.Page).Name, ["items"] = items };
    }

    private static async Task<ContentNode?> FindHomeAsync(ResolverContext ctx, CancellationToken ct)
    {
        ContentNode? cur = ctx.Page;
        for (var i = 0; cur != null && i < 64; i++)
        {
            if (string.Equals(cur.Path, ctx.Builder.SiteOf(ctx.Page).HomePath, StringComparison.OrdinalIgnoreCase)) return cur;
            cur = cur.ParentId is Guid p ? await ctx.Source.GetAsync(p, ctx.Language, ct) : null;
        }
        return null;
    }
}

/// <summary>Cards for the context page's child pages.</summary>
public sealed class CardListResolver : IComponentResolver
{
    public string ComponentName => "CardList";
    public async Task<JsonNode?> ResolveAsync(ResolverContext ctx, CancellationToken ct)
    {
        var cards = new JsonArray();
        foreach (var child in await ctx.Source.ChildrenAsync(ctx.Page.Id, ctx.Language, ct))
            if (child.Layout != null)
                cards.Add(new JsonObject
                {
                    ["title"] = child.Fields.GetValueOrDefault("Title") ?? child.Name,
                    ["description"] = child.Fields.GetValueOrDefault("MetaDescription") ?? "",
                    ["url"] = ctx.Builder.UrlOf(child, ctx.Page),
                    ["itemId"] = child.Id.ToString()
                });
        return new JsonObject { ["cards"] = cards };
    }
}
