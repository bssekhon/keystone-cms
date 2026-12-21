using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Services;

namespace Keystone.Core.Integrations;

/// <summary>What a key may do. Read: GET calls only. Draft: also create items, edit fields, add versions and submit for approval.</summary>
public static class ApiKeyScopes
{
    public const string Read = "read";
    public const string Draft = "draft";
    public static readonly string[] All = [Read, Draft];
}

/// <summary>
/// An API key for a program or AI agent. It acts as one Author account, so item security and workflow apply as they
/// would to that person; the scope narrows it further. Only a SHA-256 hash of the secret is stored.
/// </summary>
public sealed class ApiKey
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "";
    public Guid UserId { get; set; }
    public string Scope { get; set; } = ApiKeyScopes.Read;
    /// <summary>The start of the secret, shown in lists so people can tell keys apart.</summary>
    public string Prefix { get; set; } = "";
    public string Hash { get; set; } = "";
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public string CreatedBy { get; set; } = "";
    public DateTime? ExpiresUtc { get; set; }
}

public sealed record ApiKeyView(Guid Id, string Name, Guid UserId, string UserName, string Scope, string Prefix,
    DateTime CreatedUtc, string CreatedBy, DateTime? ExpiresUtc, DateTime? LastUsedUtc, bool Expired);

public sealed record ApiKeyIdentity(ApiKey Key, User User);

/// <summary>
/// Keys live in the "apikeys" setting (a short JSON list), last-used times in "apikey:used:{id}". Lookups are cached
/// for 10 seconds per node, so a revoked key stops working on every node within that time.
/// </summary>
public sealed class ApiKeyService(IKeystoneStore store, TimeProvider clock)
{
    public const string SettingKey = "apikeys";
    public const string TokenPrefix = "ksk_";
    private static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private (DateTime At, List<ApiKey> Keys)? _cache;
    private readonly Dictionary<Guid, DateTime> _lastWritten = new();
    private readonly Lock _lock = new();

    private async Task<List<ApiKey>> LoadAsync(bool fresh, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        if (!fresh && _cache is { } c && now - c.At < CacheFor) return c.Keys;
        var raw = await store.GetSettingAsync(SettingKey, ct);
        var keys = string.IsNullOrWhiteSpace(raw) ? [] : JsonSerializer.Deserialize<List<ApiKey>>(raw, Json) ?? [];
        _cache = (now, keys);
        return keys;
    }

    private async Task SaveAsync(List<ApiKey> keys, CancellationToken ct)
    {
        await store.SetSettingAsync(SettingKey, JsonSerializer.Serialize(keys, Json), ct);
        _cache = null;
    }

    public async Task<IReadOnlyList<ApiKeyView>> ListAsync(UserContext admin, CancellationToken ct = default)
    {
        DemandAdmin(admin);
        var users = await store.GetUsersAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var list = new List<ApiKeyView>();
        foreach (var k in (await LoadAsync(true, ct)).OrderBy(k => k.Name, StringComparer.OrdinalIgnoreCase))
        {
            var used = DateTime.TryParse(await store.GetSettingAsync(UsedKey(k.Id), ct), null, System.Globalization.DateTimeStyles.RoundtripKind, out var u) ? u : (DateTime?)null;
            list.Add(new ApiKeyView(k.Id, k.Name, k.UserId, users.FirstOrDefault(x => x.Id == k.UserId)?.UserName ?? "(deleted user)", k.Scope, k.Prefix,
                k.CreatedUtc, k.CreatedBy, k.ExpiresUtc, used, k.ExpiresUtc is DateTime e && e <= now));
        }
        return list;
    }

    /// <summary>Creates a key and returns its secret. The secret is shown once and can't be read back.</summary>
    public async Task<(ApiKeyView Key, string Secret)> CreateAsync(UserContext admin, string name, Guid userId, string scope, int? expiresInDays, CancellationToken ct = default)
    {
        DemandAdmin(admin);
        name = (name ?? "").Trim();
        if (name.Length is 0 or > 80) throw KeystoneException.Invalid("Give the key a name of up to 80 characters, such as \"Claude authoring agent\".");
        if (!ApiKeyScopes.All.Contains(scope)) throw KeystoneException.Invalid("Scope must be read or draft.");
        if (expiresInDays is < 1 or > 730) throw KeystoneException.Invalid("Keys can last between 1 and 730 days, or never expire.");
        var user = await store.GetUserAsync(userId, ct) ?? throw KeystoneException.NotFound("User");
        if (user.Role != Roles.Author)
            throw KeystoneException.Invalid("Keys can only act as an Author account, so a program can never approve or publish. Create a separate Author account for it.");
        if (!user.Enabled) throw KeystoneException.Invalid("That account is disabled.");

        var keys = await LoadAsync(true, ct);
        if (keys.Any(k => string.Equals(k.Name, name, StringComparison.OrdinalIgnoreCase))) throw KeystoneException.Conflict("A key with that name already exists.");
        var key = new ApiKey { Name = name, UserId = userId, Scope = scope, CreatedBy = admin.UserName };
        var secret = $"{TokenPrefix}{key.Id:N}_{Base64Url(RandomNumberGenerator.GetBytes(32))}";
        key.Prefix = secret[..12];
        key.Hash = HashOf(secret);
        key.CreatedUtc = clock.GetUtcNow().UtcDateTime;
        key.ExpiresUtc = expiresInDays is int d ? key.CreatedUtc.AddDays(d) : null;
        keys.Add(key);
        await SaveAsync(keys, ct);
        return (new ApiKeyView(key.Id, key.Name, key.UserId, user.UserName, key.Scope, key.Prefix, key.CreatedUtc, key.CreatedBy, key.ExpiresUtc, null, false), secret);
    }

    public async Task RevokeAsync(UserContext admin, Guid id, CancellationToken ct = default)
    {
        DemandAdmin(admin);
        var keys = await LoadAsync(true, ct);
        if (keys.RemoveAll(k => k.Id == id) == 0) throw KeystoneException.NotFound("API key");
        await SaveAsync(keys, ct);
        await store.DeleteSettingAsync(UsedKey(id), ct);
    }

    /// <summary>Checks a bearer token. Null when it's unknown, expired, revoked, or its account is disabled or no longer an Author.</summary>
    public async Task<ApiKeyIdentity?> ValidateAsync(string? token, CancellationToken ct = default)
    {
        if (token is null || !token.StartsWith(TokenPrefix, StringComparison.Ordinal) || token.Length is < 40 or > 200) return null;
        var parts = token[TokenPrefix.Length..].Split('_', 2);
        if (parts.Length != 2 || !Guid.TryParseExact(parts[0], "N", out var id)) return null;
        var key = (await LoadAsync(false, ct)).FirstOrDefault(k => k.Id == id);
        if (key is null) return null;
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(HashOf(token)), Encoding.ASCII.GetBytes(key.Hash))) return null;
        var now = clock.GetUtcNow().UtcDateTime;
        if (key.ExpiresUtc is DateTime e && e <= now) return null;
        var user = await store.GetUserAsync(key.UserId, ct);
        if (user is null || !user.Enabled || user.Role != Roles.Author) return null;
        await TouchAsync(key.Id, now, ct);
        return new ApiKeyIdentity(key, user);
    }

    // Last-used is informational, so it's written at most once a minute per key and node.
    private async Task TouchAsync(Guid id, DateTime now, CancellationToken ct)
    {
        lock (_lock)
        {
            if (_lastWritten.TryGetValue(id, out var at) && now - at < TimeSpan.FromMinutes(1)) return;
            _lastWritten[id] = now;
        }
        await store.SetSettingAsync(UsedKey(id), now.ToString("O"), ct);
    }

    private static string UsedKey(Guid id) => $"apikey:used:{id:N}";
    private static string HashOf(string token) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
    private static string Base64Url(byte[] b) => Convert.ToBase64String(b).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static void DemandAdmin(UserContext user)
    {
        if (!user.IsAdmin) throw KeystoneException.Forbidden("Only Admins can manage API keys.");
    }

    /// <summary>
    /// The CM API calls a key may make. Everything else (publishing, approving, deleting, layout, users, security,
    /// templates, form submissions, keys and webhooks) is refused, whatever the account's rights.
    /// </summary>
    public static bool Allows(string scope, string method, string path)
    {
        var p = path.TrimEnd('/');
        const string g = "[0-9a-fA-F-]{36}";
        static bool M(string path, string pattern) => System.Text.RegularExpressions.Regex.IsMatch(path, "^/api/cm" + pattern + "$");
        if (HttpMethodIs(method, "GET"))
            return M(p, "/auth/me") || M(p, "/config") || M(p, "/tree") || M(p, $"/items/{g}") || M(p, $"/items/{g}/render")
                || M(p, "/items/by-template") || M(p, "/search") || M(p, "/layout/meta") || M(p, "/schema/templates") || M(p, $"/schema/templates/{g}")
                || M(p, "/openapi.json") || M(p, "/analytics(/(goals|campaigns|pages|personalization))?");
        if (scope != ApiKeyScopes.Draft) return false;
        if (HttpMethodIs(method, "POST")) return M(p, "/items") || M(p, $"/items/{g}/versions") || M(p, $"/items/{g}/workflow");
        if (HttpMethodIs(method, "PUT")) return M(p, $"/items/{g}/fields");
        return false;
    }

    private static bool HttpMethodIs(string method, string want) => string.Equals(method, want, StringComparison.OrdinalIgnoreCase)
        || want == "GET" && string.Equals(method, "HEAD", StringComparison.OrdinalIgnoreCase);
}
