using System.Text.Json;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Publishing;

public static class ScheduleActions
{
    public const string Publish = "publish", Unpublish = "unpublish";
}

/// <summary>A publish or unpublish waiting for its time. Runs with the rights its creator has when it runs.</summary>
public sealed record PublishSchedule(Guid Id, Guid ItemId, string Action, DateTime RunAtUtc, bool Deep, IReadOnlyList<string> Languages,
    Guid CreatedById, string CreatedBy, DateTime CreatedUtc);

public sealed record ScheduleView(Guid Id, Guid ItemId, string ItemName, string? ItemPath, string Action, DateTime RunAtUtc, bool Deep,
    IReadOnlyList<string> Languages, string CreatedBy, DateTime CreatedUtc);

/// <summary>A finished schedule, kept for the admin to see what happened (the last 50).</summary>
public sealed record ScheduleRun(Guid Id, Guid ItemId, string ItemName, string Action, DateTime RunAtUtc, DateTime RanUtc, string Outcome);

public sealed record NewSchedule(Guid ItemId, string Action, DateTime RunAtUtc, bool Deep, IReadOnlyList<string>? Languages);

/// <summary>
/// Scheduled publishing (like publishing restrictions, but explicit): publish an item (or branch) at a time, or take it off the
/// site at a time. Schedules live in the setting "publish-schedules"; <see cref="ScheduledPublisher"/> on CM runs them.
/// Publishing at the time still follows workflow: a version that isn't approved by then is skipped, as with any publish.
/// </summary>
public sealed class ScheduleService(IKeystoneStore store, ItemTree tree, AccessService access, PublishService publisher, KeystoneOptions options,
    ILogger<ScheduleService> log)
{
    public const string Key = "publish-schedules", HistoryKey = "publish-schedules:history";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private async Task<List<T>> ReadAsync<T>(string key, CancellationToken ct) =>
        await store.GetSettingAsync(key, ct) is { Length: > 0 } s ? JsonSerializer.Deserialize<List<T>>(s, Json) ?? [] : [];

    private Task WriteAsync<T>(string key, List<T> list, CancellationToken ct) => store.SetSettingAsync(key, JsonSerializer.Serialize(list, Json), ct);

    private static void DemandPublisher(UserContext user)
    {
        if (user.Role is not (Roles.Approver or Roles.Admin)) throw KeystoneException.Forbidden("Only Approvers and Admins can schedule publishing.");
    }

    public async Task<IReadOnlyList<ScheduleView>> ListAsync(UserContext user, Guid? itemId = null, CancellationToken ct = default)
    {
        var result = new List<ScheduleView>();
        foreach (var s in (await ReadAsync<PublishSchedule>(Key, ct)).Where(s => itemId is null || s.ItemId == itemId).OrderBy(s => s.RunAtUtc))
        {
            if (!await access.IsVisibleAsync(user, s.ItemId, ct)) continue;
            var item = await tree.GetAsync(s.ItemId, ct);
            result.Add(new ScheduleView(s.Id, s.ItemId, item?.Name ?? "Deleted item", item?.Path, s.Action, s.RunAtUtc, s.Deep, s.Languages, s.CreatedBy, s.CreatedUtc));
        }
        return result;
    }

    public async Task<IReadOnlyList<ScheduleRun>> HistoryAsync(UserContext user, CancellationToken ct = default)
    {
        var list = new List<ScheduleRun>();
        foreach (var r in (await ReadAsync<ScheduleRun>(HistoryKey, ct)).OrderByDescending(r => r.RanUtc))
            if (await tree.GetAsync(r.ItemId, ct) is null || await access.IsVisibleAsync(user, r.ItemId, ct)) list.Add(r);
        return list;
    }

    public async Task<ScheduleView> CreateAsync(UserContext user, NewSchedule req, CancellationToken ct = default)
    {
        DemandPublisher(user);
        await access.DemandAsync(user, Right.Read, req.ItemId, ct);
        var item = await tree.GetAsync(req.ItemId, ct) ?? throw KeystoneException.NotFound("Item");
        var action = (req.Action ?? "").Trim().ToLowerInvariant();
        if (action is not (ScheduleActions.Publish or ScheduleActions.Unpublish)) throw KeystoneException.Invalid("Pick publish or unpublish.");
        var at = DateTime.SpecifyKind(req.RunAtUtc.Kind == DateTimeKind.Local ? req.RunAtUtc.ToUniversalTime() : req.RunAtUtc, DateTimeKind.Utc);
        if (at < DateTime.UtcNow.AddMinutes(-1)) throw KeystoneException.Invalid("Pick a time in the future.");
        if (at > DateTime.UtcNow.AddYears(2)) throw KeystoneException.Invalid("Pick a time within two years.");
        var langs = (req.Languages is { Count: > 0 } l ? l : options.Languages).Distinct().ToList();
        if (langs.Any(x => !options.Languages.Contains(x))) throw KeystoneException.Invalid("Pick configured languages.");
        if (action == ScheduleActions.Unpublish) PublishService.DemandUnpublishable(item, options);

        var s = new PublishSchedule(Guid.NewGuid(), item.Id, action, at, action == ScheduleActions.Publish && req.Deep, langs, user.Id, user.Name, DateTime.UtcNow);
        await _gate.WaitAsync(ct);
        try
        {
            var list = await ReadAsync<PublishSchedule>(Key, ct);
            if (list.Count >= 1000) throw KeystoneException.Invalid("There are 1000 schedules waiting already.");
            list.Add(s);
            await WriteAsync(Key, list, ct);
        }
        finally { _gate.Release(); }
        log.LogInformation("{User} scheduled {Action} of {Path} at {At:u}", user.UserName, action, item.Path, at);
        return new ScheduleView(s.Id, s.ItemId, item.Name, item.Path, s.Action, s.RunAtUtc, s.Deep, s.Languages, s.CreatedBy, s.CreatedUtc);
    }

    public async Task CancelAsync(UserContext user, Guid id, CancellationToken ct = default)
    {
        DemandPublisher(user);
        await _gate.WaitAsync(ct);
        try
        {
            var list = await ReadAsync<PublishSchedule>(Key, ct);
            var s = list.FirstOrDefault(x => x.Id == id) ?? throw KeystoneException.NotFound("Schedule");
            if (await tree.GetAsync(s.ItemId, ct) is not null) await access.DemandAsync(user, Right.Read, s.ItemId, ct);
            list.Remove(s);
            await WriteAsync(Key, list, ct);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Runs every schedule whose time has come, oldest first. Returns how many ran.</summary>
    public async Task<int> RunDueAsync(DateTime nowUtc, CancellationToken ct = default)
    {
        List<PublishSchedule> due;
        await _gate.WaitAsync(ct);
        try
        {
            // Claimed (removed) before running, so a slow publish isn't started twice.
            var list = await ReadAsync<PublishSchedule>(Key, ct);
            due = list.Where(s => s.RunAtUtc <= nowUtc).OrderBy(s => s.RunAtUtc).ToList();
            if (due.Count == 0) return 0;
            await WriteAsync(Key, list.Except(due).ToList(), ct);
        }
        finally { _gate.Release(); }

        var runs = new List<ScheduleRun>();
        foreach (var s in due)
        {
            var item = await tree.GetAsync(s.ItemId, ct);
            string outcome;
            try
            {
                var u = await store.GetUserAsync(s.CreatedById, ct);
                if (item is null) outcome = "Skipped: the item was deleted.";
                else if (u is not { Enabled: true }) outcome = $"Skipped: {s.CreatedBy}'s account is disabled or deleted.";
                else
                {
                    var user = new UserContext(u.Id, u.UserName, u.FullName, u.Role, u.SiteList());
                    if (s.Action == ScheduleActions.Publish)
                    {
                        var job = await publisher.EnqueueAsync(user, s.ItemId, s.Deep, false, s.Languages, ct);
                        outcome = $"Publish queued (job {job.Id:N})";
                    }
                    else outcome = $"Unpublished ({await publisher.UnpublishAsync(user, s.ItemId, ct)} item(s) taken off the site)";
                }
            }
            catch (KeystoneException ex) { outcome = "Failed: " + ex.Message; }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Scheduled {Action} of {Item} failed", s.Action, s.ItemId);
                outcome = "Failed: " + ex.Message;
            }
            log.LogInformation("Scheduled {Action} of {Item}: {Outcome}", s.Action, item?.Path ?? s.ItemId.ToString(), outcome);
            runs.Add(new ScheduleRun(s.Id, s.ItemId, item?.Name ?? "Deleted item", s.Action, s.RunAtUtc, DateTime.UtcNow, outcome));
        }
        await _gate.WaitAsync(ct);
        try
        {
            var history = await ReadAsync<ScheduleRun>(HistoryKey, ct);
            history.AddRange(runs);
            await WriteAsync(HistoryKey, history.OrderByDescending(r => r.RanUtc).Take(50).ToList(), ct);
        }
        finally { _gate.Release(); }
        return due.Count;
    }
}

/// <summary>CM: checks for due schedules every 30 seconds. Run it on one CM node only.</summary>
public sealed class ScheduledPublisher(ScheduleService schedules, ILogger<ScheduledPublisher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        do
        {
            try { await schedules.RunDueAsync(DateTime.UtcNow, stoppingToken); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Scheduled publishing check failed"); }
        } while (await timer.WaitForNextTickAsync(stoppingToken));
    }
}
