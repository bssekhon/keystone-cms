using Keystone.Core.Data;
using Keystone.Core.Domain;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Services;

/// <summary>
/// Layout features added after the first release, set up once per store (setting upgrade:layouts):
/// <list type="bullet">
/// <item>View Rendering fields Placeholders (a container's own placeholders), ParametersTemplate (typed parameters) and
/// DatasourceLocation (where its content lives, "./Data" = under the page).</item>
/// <item>Container renderings Columns and Section, the Text Block rendering and template, their parameters templates and
/// placeholder settings.</item>
/// <item>Layouts saved whole before inheritance become changes over their template's layout, so template changes reach them.</item>
/// </list>
/// Everything seeded here has StableIds, so environments match.
/// </summary>
public sealed class LayoutSetup(IKeystoneStore store, TemplateService templates, ItemTree tree, KeystoneOptions options, ILogger<LayoutSetup> log)
{
    public const string UpgradeKey = "upgrade:layouts";
    public const string TextBlockTemplate = "Text Block", ColumnsParameters = "Columns Parameters", SectionParameters = "Section Parameters";
    private const string Actor = "Seeder";

    private static readonly (string Name, string Component, string Datasource, string Location, string Placeholders, string Parameters)[] NewRenderings =
    [
        ("Columns", "Columns", "", "", "column-left, column-right", ColumnsParameters),
        ("Section", "Section", "", "", "section-content", SectionParameters),
        ("Text Block", "TextBlock", TextBlockTemplate, "./Data", "", ""),
    ];
    private const string InColumns = "Hero|Rich Text|Text Block|Card List|Article Meta|Form";
    private static readonly (string Key, string Allowed)[] NewPlaceholders =
    [
        ("column-left", InColumns), ("column-right", InColumns), ("section-content", InColumns + "|Columns"),
    ];

    public async Task<bool> EnsureAsync(CancellationToken ct = default)
    {
        if (await store.GetSettingAsync(UpgradeKey, ct) == "1") return false;
        var changes = await AddAsync(ct);
        await store.SetSettingAsync(UpgradeKey, "1", ct);
        if (changes.Count > 0) log.LogInformation("Layout upgrade: {Changes}", string.Join("; ", changes));
        return changes.Count > 0;
    }

    internal async Task<List<string>> AddAsync(CancellationToken ct)
    {
        var done = new List<string>();
        var all = (await store.GetTemplatesAsync(ct)).ToDictionary(t => t.Name, StringComparer.OrdinalIgnoreCase);

        // ---- templates: View Rendering fields, parameters templates, Text Block
        if (all.TryGetValue("View Rendering", out var rendering))
        {
            var section = rendering.Definition.Sections.FirstOrDefault() ?? new TemplateSection { Name = "Data" };
            if (!rendering.Definition.Sections.Contains(section)) rendering.Definition.Sections.Add(section);
            var added = false;
            foreach (var f in new[] { "Placeholders", "ParametersTemplate", "DatasourceLocation" })
                if (!section.Fields.Any(x => string.Equals(x.Name, f, StringComparison.OrdinalIgnoreCase)))
                {
                    section.Fields.Add(new FieldDefinition { Name = f, Type = FieldTypes.Text });
                    added = true;
                }
            if (added) { await store.SaveTemplateAsync(rendering, ct); done.Add("View Rendering fields"); }
        }
        async Task Template(string name, Action<TemplateDefinition> build)
        {
            if (all.ContainsKey(name)) return;
            var t = new Template { Id = StableId.ForTemplate(name), Name = name };
            build(t.Definition);
            await store.SaveTemplateAsync(t, ct);
            all[name] = t;
            done.Add(name + " template");
        }
        await Template(ColumnsParameters, d =>
        {
            d.Sections.Add(new TemplateSection { Name = "Parameters", Fields = [new() { Name = "Split", Type = FieldTypes.Droplist, Source = "50-50|33-67|67-33" }, new() { Name = "Stack", Type = FieldTypes.Checkbox }] });
            d.StandardValues["Split"] = "50-50";
            d.StandardValues["Stack"] = "1";
        });
        await Template(SectionParameters, d =>
        {
            d.Sections.Add(new TemplateSection { Name = "Parameters", Fields = [new() { Name = "Heading", Type = FieldTypes.Text }, new() { Name = "Theme", Type = FieldTypes.Droplist, Source = "light|dark|accent" }] });
            d.StandardValues["Theme"] = "light";
        });
        await Template(TextBlockTemplate, d =>
        {
            d.Sections.Add(new TemplateSection { Name = "Text", Fields = [new() { Name = "Heading", Type = FieldTypes.Text }, new() { Name = "Text", Type = FieldTypes.Rich }] });
            d.Workflow = true;
        });
        // Text Blocks go where Heroes go (content folders such as a page's Data folder).
        foreach (var t in all.Values.Where(t => t.Definition.InsertOptions.Contains(StableId.ForTemplate("Hero")) && !t.Definition.InsertOptions.Contains(all[TextBlockTemplate].Id)))
        {
            t.Definition.InsertOptions.Add(all[TextBlockTemplate].Id);
            await store.SaveTemplateAsync(t, ct);
        }
        templates.Invalidate();

        // ---- renderings and placeholder settings (items under /keystone/layout, read from master)
        if (await tree.FindByPathAsync(options.RenderingsPath, ct) is { } renderingsFolder && all.TryGetValue("View Rendering", out var vr))
        {
            foreach (var (name, component, ds, location, phs, parameters) in NewRenderings)
                if (await AddItemAsync(renderingsFolder, name, vr.Id, new()
                    { ["ComponentName"] = component, ["DatasourceTemplate"] = ds, ["DatasourceLocation"] = location, ["Placeholders"] = phs, ["ParametersTemplate"] = parameters }, ct))
                    done.Add(name + " rendering");
            // The seeded Hero and Form renderings say where their content lives.
            foreach (var (name, location) in new[] { ("Hero", "./Data"), ("Form", options.FormsPath) })
                if (await tree.FindByPathAsync(renderingsFolder.Path + "/" + name, ct) is { } r)
                    await SetFieldIfEmptyAsync(r, "DatasourceLocation", location, ct);
        }
        if (await tree.FindByPathAsync(options.PlaceholderSettingsPath, ct) is { } phsFolder && all.TryGetValue("Placeholder Settings", out var phsTemplate))
        {
            foreach (var (key, allowed) in NewPlaceholders)
                if (await AddItemAsync(phsFolder, key, phsTemplate.Id, new() { ["AllowedRenderings"] = allowed, ["MaxComponents"] = "0" }, ct))
                    done.Add(key + " placeholder settings");
            if (await tree.FindByPathAsync(phsFolder.Path + "/main", ct) is { } main)
                await AllowAsync(main, ["Columns", "Section", "Text Block"], ct);
        }

        // ---- whole layouts saved before inheritance → changes over the template's layout
        var migrated = 0;
        foreach (var item in await store.GetAllItemsAsync(ct))
        {
            if (item.Layout is not { Format: 0 } legacy) continue;
            item.Layout = LayoutMerge.FromLegacy(await templates.TemplateLayoutAsync(item.TemplateId, ct), legacy);
            await store.SaveItemAsync(item, ct);
            migrated++;
        }
        if (migrated > 0) done.Add($"{migrated} page layout(s) now inherit from their template");
        tree.Invalidate();
        return done;
    }

    private async Task<bool> AddItemAsync(Item parent, string name, Guid templateId, Dictionary<string, string> fields, CancellationToken ct)
    {
        var path = parent.Path + "/" + name;
        if (await tree.FindByPathAsync(path, ct) is not null) return false;
        var siblings = await tree.ChildrenAsync(parent.Id, ct);
        var item = new Item
        {
            Id = StableId.ForItemPath(path), Name = name, ParentId = parent.Id, TemplateId = templateId, Path = path,
            SortOrder = siblings.Count == 0 ? 0 : siblings.Max(s => s.SortOrder) + 10, CreatedBy = Actor
        };
        await store.SaveItemAsync(item, ct);
        await store.SaveVersionAsync(new ItemVersion
        {
            ItemId = item.Id, Language = options.DefaultLanguage, Number = 1, State = WorkflowState.None, UpdatedBy = Actor,
            Fields = new Dictionary<string, string>(fields.Where(kv => kv.Value.Length > 0).ToDictionary(), StringComparer.OrdinalIgnoreCase)
        }, ct);
        tree.Invalidate();
        return true;
    }

    private async Task SetFieldIfEmptyAsync(Item item, string field, string value, CancellationToken ct)
    {
        if ((await store.GetVersionsAsync(item.Id, options.DefaultLanguage, ct)).LastOrDefault() is not { } v || !string.IsNullOrEmpty(v.Fields.GetValueOrDefault(field))) return;
        v.Fields[field] = value;
        await store.SaveVersionAsync(v, ct);
    }

    private async Task AllowAsync(Item settings, string[] renderings, CancellationToken ct)
    {
        if ((await store.GetVersionsAsync(settings.Id, options.DefaultLanguage, ct)).LastOrDefault() is not { } v) return;
        var allowed = (v.Fields.GetValueOrDefault("AllowedRenderings") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries).ToList();
        var missing = renderings.Where(r => !allowed.Contains(r, StringComparer.OrdinalIgnoreCase)).ToList();
        if (missing.Count == 0) return;
        v.Fields["AllowedRenderings"] = string.Join("|", allowed.Concat(missing));
        await store.SaveVersionAsync(v, ct);
    }
}
