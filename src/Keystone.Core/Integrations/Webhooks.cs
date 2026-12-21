using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Keystone.Core.Data;
using Keystone.Core.Services;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Integrations;

public sealed record PublishedRouteRef(string Route, string Language);
public sealed record PublishedItemRef(Guid Id, string Name, string Path, string Language, int? Version, string Outcome);

/// <summary>What a finished publish changed. Raised on the CM node after the publish generation is bumped.</summary>
public sealed record PublishEvent(Guid JobId, string RequestedBy, bool Rebuild, IReadOnlyList<string> Languages, IReadOnlyList<PublishedItemRef> Items,
    IReadOnlyList<PublishedRouteRef> Routes, IReadOnlyList<Guid> Removed, long Generation, DateTime Utc);

/// <summary>Told about every publish that changed something. Must return quickly: queue slow work.</summary>
public interface IPublishListener
{
    void OnPublished(PublishEvent e);
}

public static class WebhookEvents
{
    public const string PublishCompleted = "publish.completed";
    public const string Ping = "ping";
    public static readonly string[] All = [PublishCompleted];
}

public sealed class Webhook
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Secret { get; set; } = "";
    public List<string> Events { get; set; } = [WebhookEvents.PublishCompleted];
    public bool Enabled { get; set; } = true;
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
}

public sealed record WebhookView(Guid Id, string Name, string Url, IReadOnlyList<string> Events, bool Enabled, DateTime CreatedUtc);
public sealed record WebhookDelivery(Guid Id, Guid WebhookId, string Event, DateTime Utc, int Attempt, int? Status, string? Error, bool Ok);

/// <summary>
/// Outgoing webhooks (Admin). Each POST carries X-Keystone-Event, X-Keystone-Delivery, X-Keystone-Timestamp and
/// X-Keystone-Signature: sha256=HMAC-SHA256(secret, "{timestamp}.{body}") in hex, so receivers can check it came from us.
/// </summary>
public sealed class WebhookService(IKeystoneStore store)
{
    public const string SettingKey = "webhooks";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<List<Webhook>> AllAsync(CancellationToken ct = default) =>
        await store.GetSettingAsync(SettingKey, ct) is { Length: > 0 } raw ? JsonSerializer.Deserialize<List<Webhook>>(raw, Json) ?? [] : [];

    private Task SaveAsync(List<Webhook> hooks, CancellationToken ct) => store.SetSettingAsync(SettingKey, JsonSerializer.Serialize(hooks, Json), ct);

    public static WebhookView View(Webhook w) => new(w.Id, w.Name, w.Url, w.Events, w.Enabled, w.CreatedUtc);

    public async Task<IReadOnlyList<WebhookView>> ListAsync(UserContext admin, CancellationToken ct = default)
    {
        DemandAdmin(admin);
        return (await AllAsync(ct)).OrderBy(w => w.Name, StringComparer.OrdinalIgnoreCase).Select(View).ToList();
    }

    /// <summary>Creates a webhook and returns its signing secret, which is shown once.</summary>
    public async Task<(WebhookView Hook, string Secret)> CreateAsync(UserContext admin, string name, string url, IReadOnlyList<string>? events, CancellationToken ct = default)
    {
        DemandAdmin(admin);
        var hooks = await AllAsync(ct);
        var w = new Webhook { Name = Name(name), Url = Url(url), Events = Events(events), Secret = "whsec_" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant() };
        if (hooks.Count >= 20) throw KeystoneException.Invalid("Up to 20 webhooks.");
        hooks.Add(w);
        await SaveAsync(hooks, ct);
        return (View(w), w.Secret);
    }

    public async Task<WebhookView> UpdateAsync(UserContext admin, Guid id, string name, string url, IReadOnlyList<string>? events, bool enabled, CancellationToken ct = default)
    {
        DemandAdmin(admin);
        var hooks = await AllAsync(ct);
        var w = hooks.FirstOrDefault(h => h.Id == id) ?? throw KeystoneException.NotFound("Webhook");
        (w.Name, w.Url, w.Events, w.Enabled) = (Name(name), Url(url), Events(events), enabled);
        await SaveAsync(hooks, ct);
        return View(w);
    }

    public async Task DeleteAsync(UserContext admin, Guid id, CancellationToken ct = default)
    {
        DemandAdmin(admin);
        var hooks = await AllAsync(ct);
        if (hooks.RemoveAll(h => h.Id == id) == 0) throw KeystoneException.NotFound("Webhook");
        await SaveAsync(hooks, ct);
    }

    public static string Sign(string secret, string timestamp, string body) =>
        "sha256=" + Convert.ToHexString(HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(timestamp + "." + body))).ToLowerInvariant();

    private static string Name(string name) =>
        (name ?? "").Trim() is { Length: > 0 and <= 80 } n ? n : throw KeystoneException.Invalid("Give the webhook a name of up to 80 characters.");

    private static string Url(string url)
    {
        if (!Uri.TryCreate((url ?? "").Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http") || u.UserInfo.Length > 0)
            throw KeystoneException.Invalid("Enter an http or https address, such as https://example.com/hooks/keystone.");
        return u.ToString();
    }

    private static List<string> Events(IReadOnlyList<string>? events)
    {
        var list = (events is { Count: > 0 } ? events : [WebhookEvents.PublishCompleted]).Distinct().ToList();
        if (list.Any(e => !WebhookEvents.All.Contains(e))) throw KeystoneException.Invalid($"Events can be: {string.Join(", ", WebhookEvents.All)}.");
        return list;
    }

    private static void DemandAdmin(UserContext user)
    {
        if (!user.IsAdmin) throw KeystoneException.Forbidden("Only Admins can manage webhooks.");
    }
}

/// <summary>
/// Sends webhooks in the background on the CM node: up to 3 attempts (now, after 10 s, after 60 s), 10 s timeout each.
/// The last 100 deliveries are kept in memory for the admin screen.
/// </summary>
public sealed class WebhookDispatcher(WebhookService hooks, IHttpClientFactory http, ILogger<WebhookDispatcher> log) : BackgroundService, IPublishListener
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan[] Backoff = [TimeSpan.Zero, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(60)];
    private readonly Channel<(string Event, object Payload, Guid? Only)> _queue =
        Channel.CreateBounded<(string, object, Guid?)>(new BoundedChannelOptions(1000) { FullMode = BoundedChannelFullMode.DropOldest });
    private readonly LinkedList<WebhookDelivery> _recent = new();

    public void OnPublished(PublishEvent e) => _queue.Writer.TryWrite((WebhookEvents.PublishCompleted, e, null));

    /// <summary>Sends a "ping" to one webhook so an Admin can check the receiver.</summary>
    public void Ping(Guid webhookId) => _queue.Writer.TryWrite((WebhookEvents.Ping, new { message = "Hello from Keystone." }, webhookId));

    public IReadOnlyList<WebhookDelivery> Recent(Guid? webhookId = null)
    {
        lock (_recent) return _recent.Where(d => webhookId is null || d.WebhookId == webhookId).ToList();
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await foreach (var (ev, payload, only) in _queue.Reader.ReadAllAsync(stoppingToken))
        {
            List<Webhook> targets;
            try { targets = (await hooks.AllAsync(stoppingToken)).Where(h => only is Guid id ? h.Id == id : h.Enabled && h.Events.Contains(ev)).ToList(); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning(ex, "Couldn't read webhooks"); continue; }
            foreach (var w in targets) _ = DeliverAsync(w, ev, payload, stoppingToken); // each webhook retries on its own
        }
    }

    public async Task DeliverAsync(Webhook w, string ev, object payload, CancellationToken ct)
    {
        var deliveryId = Guid.NewGuid();
        var body = JsonSerializer.Serialize(new { id = deliveryId, @event = ev, data = payload }, Json);
        for (var attempt = 1; attempt <= Backoff.Length; attempt++)
        {
            if (Backoff[attempt - 1] > TimeSpan.Zero) await Task.Delay(Backoff[attempt - 1], ct);
            int? status = null;
            string? error = null;
            try
            {
                var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString();
                using var req = new HttpRequestMessage(HttpMethod.Post, w.Url) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
                req.Headers.UserAgent.Add(new ProductInfoHeaderValue("Keystone-Webhooks", "1.0"));
                req.Headers.Add("X-Keystone-Event", ev);
                req.Headers.Add("X-Keystone-Delivery", deliveryId.ToString());
                req.Headers.Add("X-Keystone-Timestamp", ts);
                req.Headers.Add("X-Keystone-Signature", WebhookService.Sign(w.Secret, ts, body));
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(10));
                using var res = await http.CreateClient(nameof(WebhookDispatcher)).SendAsync(req, timeout.Token);
                status = (int)res.StatusCode;
                if (res.IsSuccessStatusCode) { Record(new(deliveryId, w.Id, ev, DateTime.UtcNow, attempt, status, null, true)); return; }
                error = $"HTTP {status}";
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
            {
                error = ex is TaskCanceledException ? "Timed out after 10 seconds" : ex.Message;
            }
            Record(new(deliveryId, w.Id, ev, DateTime.UtcNow, attempt, status, error, false));
            log.LogWarning("Webhook {Name} attempt {Attempt} failed: {Error}", w.Name, attempt, error);
            if (status is >= 400 and < 500 and not 408 and not 429) return; // the receiver refused it; retrying won't help
        }
    }

    private void Record(WebhookDelivery d)
    {
        lock (_recent)
        {
            _recent.AddFirst(d);
            while (_recent.Count > 100) _recent.RemoveLast();
        }
    }
}
