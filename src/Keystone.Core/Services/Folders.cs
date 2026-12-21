using Keystone.Core.Data;
using Keystone.Core.Domain;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Services;

/// <summary>
/// The Folder template: no fields, allowed under every item (see <see cref="ContentService.InsertOptionsAsync"/>). A folder
/// holds whatever its nearest non-folder ancestor allows. Under /keystone/aliases folders only organize: they aren't part of
/// alias URLs. Elsewhere a folder is part of the path like any item (a folder under News puts "/news/folder/..." in page URLs).
/// Added once to stores created before folders existed (setting upgrade:folders).
/// </summary>
public sealed class FolderSetup(IKeystoneStore store, TemplateService templates, ILogger<FolderSetup> log)
{
    public const string UpgradeKey = "upgrade:folders";
    public const string FolderTemplate = "Folder";
    public static readonly Guid FolderTemplateId = StableId.ForTemplate(FolderTemplate);

    public async Task<bool> EnsureAsync(CancellationToken ct = default)
    {
        if (await store.GetSettingAsync(UpgradeKey, ct) == "1") return false;
        var added = await AddAsync(ct);
        await store.SetSettingAsync(UpgradeKey, "1", ct);
        if (added) log.LogInformation("Folder template added.");
        return added;
    }

    internal async Task<bool> AddAsync(CancellationToken ct)
    {
        if ((await store.GetTemplatesAsync(ct)).Any(t => t.Id == FolderTemplateId)) return false;
        await store.SaveTemplateAsync(new Template { Id = FolderTemplateId, Name = FolderTemplate }, ct);
        templates.Invalidate();
        return true;
    }
}
