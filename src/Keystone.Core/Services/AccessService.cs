using Keystone.Core.Data;
using Keystone.Core.Domain;

namespace Keystone.Core.Services;

public sealed record AccessDecision(bool Allowed, Guid? SetOnItemId, string? Via);

/// <summary>
/// Item-level security. Rules are inherited down the tree; the nearest item with a rule for the right wins.
/// At the same item, a user rule beats the user's role rule. No rule anywhere means allowed. Admins always pass.
/// </summary>
public sealed class AccessService(IKeystoneStore store, ItemTree tree, KeystoneOptions options)
{
    private Dictionary<Guid, List<AccessRule>>? _rules;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public void Invalidate() => _rules = null;

    private async Task<Dictionary<Guid, List<AccessRule>>> RulesAsync(CancellationToken ct)
    {
        if (_rules != null) return _rules;
        await _gate.WaitAsync(ct);
        try
        {
            return _rules ??= (await store.GetAccessRulesAsync(ct)).GroupBy(r => r.ItemId).ToDictionary(g => g.Key, g => g.ToList());
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Multi-site: a user limited to some sites can't see or change items in another site's branches (its content, media,
    /// forms and aliases folders, its definition). Shared parts of the tree follow item security as usual.
    /// </summary>
    public async Task<bool> OutsideSitesAsync(UserContext user, Guid itemId, CancellationToken ct = default)
    {
        if (user.IsAdmin || user.Sites is not { Count: > 0 }) return false;
        return await tree.GetAsync(itemId, ct) is { } item && options.Sites.Owning(item.Path, options) is { } site && !user.CanUseSite(site.Id);
    }

    public async Task<AccessDecision> DecideAsync(UserContext user, Right right, Guid itemId, CancellationToken ct = default)
    {
        if (await OutsideSitesAsync(user, itemId, ct)) return new(false, null, "site");
        return await DecideAsync(user.Id, user.Role, right, itemId, ct);
    }

    public async Task<AccessDecision> DecideAsync(Guid userId, string role, Right right, Guid itemId, CancellationToken ct = default)
    {
        if (role == Roles.Admin) return new(true, null, null);
        var rules = await RulesAsync(ct);
        foreach (var item in await tree.SelfAndAncestorsAsync(itemId, ct))
        {
            if (!rules.TryGetValue(item.Id, out var list)) continue;
            var userRule = list.FirstOrDefault(r => r.Account == "user:" + userId)?.Get(right);
            if (userRule is bool u) return new(u, item.Id, "user");
            var roleRule = list.FirstOrDefault(r => r.Account == "role:" + role)?.Get(right);
            if (roleRule is bool r) return new(r, item.Id, "role");
        }
        return new(true, null, null);
    }

    public async Task<bool> CanAsync(UserContext user, Right right, Guid itemId, CancellationToken ct = default) =>
        (await DecideAsync(user, right, itemId, ct)).Allowed;

    /// <summary>Readable means the item and every ancestor grant Read (a hidden parent hides its branch).</summary>
    public async Task<bool> IsVisibleAsync(UserContext user, Guid itemId, CancellationToken ct = default)
    {
        if (user.IsAdmin) return true;
        foreach (var i in await tree.SelfAndAncestorsAsync(itemId, ct))
            if (!await CanAsync(user, Right.Read, i.Id, ct)) return false;
        return true;
    }

    public async Task DemandAsync(UserContext user, Right right, Guid itemId, CancellationToken ct = default)
    {
        if (right == Right.Read ? !await IsVisibleAsync(user, itemId, ct) : !await CanAsync(user, right, itemId, ct))
        {
            var what = right switch { Right.Read => "view", Right.Write => "edit", Right.Create => "create items under", _ => "delete" };
            throw KeystoneException.Forbidden($"You don't have rights to {what} this item.");
        }
    }

    public async Task<IReadOnlyList<AccessRule>> RulesForItemAsync(Guid itemId, CancellationToken ct = default) =>
        (await RulesAsync(ct)).TryGetValue(itemId, out var l) ? l : [];

    public async Task<bool> HasRulesAsync(Guid itemId, CancellationToken ct = default) => (await RulesAsync(ct)).ContainsKey(itemId);

    public async Task ReplaceRulesAsync(UserContext admin, Guid itemId, IReadOnlyCollection<AccessRule> rules, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) throw KeystoneException.Forbidden("Only Admins can change security.");
        foreach (var r in rules)
            if (!(r.Account.StartsWith("role:") && Roles.IsValid(r.Account[5..]) && r.Account != "role:Admin") && !r.Account.StartsWith("user:"))
                throw KeystoneException.Invalid($"Unknown account '{r.Account}'.");
        await store.ReplaceAccessRulesAsync(itemId, rules, ct);
        Invalidate();
    }
}
