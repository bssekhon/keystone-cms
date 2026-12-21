using Keystone.Core.Data;
using Keystone.Core.Domain;

namespace Keystone.Core.Services;

public sealed record RenderingDefinition(Guid ItemId, string Name, string ComponentName, string? DatasourceTemplate);
public sealed record PlaceholderRule(Guid? ItemId, string Key, IReadOnlyList<string> Allowed, int Max, bool Editable);

/// <summary>
/// Renderings and placeholder settings are ordinary items, so they get versioning and
/// security for free. This reads them from the master database.
/// </summary>
public sealed class LayoutRegistry(IKeystoneStore store, ItemTree tree, TemplateService templates, KeystoneOptions options)
{
    private async Task<Dictionary<string, string>> FieldsAsync(Item item, CancellationToken ct)
    {
        var versions = await store.GetVersionsAsync(item.Id, options.DefaultLanguage, ct);
        return await templates.ResolveAsync(item.TemplateId, item.Name, versions.LastOrDefault()?.Fields, ct);
    }

    public async Task<IReadOnlyList<RenderingDefinition>> RenderingsAsync(CancellationToken ct = default)
    {
        var folder = await tree.FindByPathAsync(options.RenderingsPath, ct);
        if (folder is null) return [];
        var list = new List<RenderingDefinition>();
        foreach (var item in await tree.ChildrenAsync(folder.Id, ct))
        {
            var f = await FieldsAsync(item, ct);
            var component = f.GetValueOrDefault("ComponentName");
            list.Add(new RenderingDefinition(item.Id, item.Name, string.IsNullOrWhiteSpace(component) ? item.Name.Replace(" ", "") : component,
                string.IsNullOrWhiteSpace(f.GetValueOrDefault("DatasourceTemplate")) ? null : f["DatasourceTemplate"]));
        }
        return list;
    }

    public async Task<RenderingDefinition?> RenderingAsync(string name, CancellationToken ct = default) =>
        (await RenderingsAsync(ct)).FirstOrDefault(r => string.Equals(r.Name, name, StringComparison.OrdinalIgnoreCase));

    public async Task<IReadOnlyList<PlaceholderRule>> PlaceholderRulesAsync(CancellationToken ct = default)
    {
        var folder = await tree.FindByPathAsync(options.PlaceholderSettingsPath, ct);
        if (folder is null) return [];
        var list = new List<PlaceholderRule>();
        foreach (var item in await tree.ChildrenAsync(folder.Id, ct))
        {
            var f = await FieldsAsync(item, ct);
            var key = string.IsNullOrWhiteSpace(f.GetValueOrDefault("PlaceholderKey")) ? item.Name : f["PlaceholderKey"];
            list.Add(new PlaceholderRule(item.Id, key,
                (f.GetValueOrDefault("AllowedRenderings") ?? "").Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
                int.TryParse(f.GetValueOrDefault("MaxComponents"), out var m) && m > 0 ? m : 0,
                f.GetValueOrDefault("Editable") != "0"));
        }
        return list;
    }

    /// <summary>Placeholders with no settings item accept any rendering.</summary>
    public async Task<PlaceholderRule> RuleForAsync(string placeholder, CancellationToken ct = default)
    {
        var rule = (await PlaceholderRulesAsync(ct)).FirstOrDefault(r => string.Equals(r.Key, placeholder, StringComparison.OrdinalIgnoreCase));
        return rule ?? new PlaceholderRule(null, placeholder, (await RenderingsAsync(ct)).Select(r => r.Name).ToList(), 0, true);
    }
}
