using Keystone.Core.Data;
using Keystone.Core.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Serialization;

/// <summary>
/// Runs in CM. A serialization push from the CLI writes to the master database behind CM's back, then bumps
/// <see cref="SerializationService.MasterGenerationKey"/>. This notices, drops CM's caches and reindexes master.
/// </summary>
public sealed class MasterChangeWatcher(IKeystoneStore store, ItemTree tree, TemplateService templates, AccessService access, KeystoneOptions options,
    SearchBootstrapper search, ILogger<MasterChangeWatcher> log) : BackgroundService
{
    public static TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        string? seen = null;
        using var timer = new PeriodicTimer(Interval);
        do
        {
            try
            {
                var now = await store.GetSettingAsync(SerializationService.MasterGenerationKey, stoppingToken) ?? "0";
                if (seen != null && now != seen)
                {
                    tree.Invalidate(); templates.Invalidate(); access.Invalidate();
                    options.Sites = await SiteService.LoadAsync(new Keystone.Core.Publishing.MasterContentSource(store, tree, templates), options, stoppingToken);
                    await search.RebuildAsync(master: true, web: false, stoppingToken);
                    log.LogInformation("Master database changed by a serialization push; caches cleared and master index rebuilt.");
                }
                seen = now;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning(e, "Couldn't check for serialization pushes."); }
        } while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
    }
}
