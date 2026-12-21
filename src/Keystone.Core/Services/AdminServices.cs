using System.Net.Mail;
using System.Text.RegularExpressions;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Microsoft.AspNetCore.Identity;

namespace Keystone.Core.Services;

/// <param name="Sites">Site IDs the user may work on; empty = every site.</param>
public sealed record UserView(Guid Id, string UserName, string FullName, string Email, string Role, bool Enabled, DateTime CreatedUtc, IReadOnlyList<string> Sites)
{
    public static UserView From(User u) => new(u.Id, u.UserName, u.FullName, u.Email, u.Role, u.Enabled, u.CreatedUtc, u.SiteList());
}

/// <param name="Sites">Multi-site: the sites (IDs) the user may work on; empty = every site; null leaves it as it is.</param>
public sealed record UserInput(string? UserName, string? FullName, string? Email, string? Role, bool? Enabled, string? Password, IReadOnlyList<string>? Sites = null);

/// <summary>Accounts, passwords and roles. Passwords use ASP.NET Core Identity's PBKDF2 hasher.</summary>
public sealed partial class UserService(IKeystoneStore store, KeystoneOptions options)
{
    private readonly PasswordHasher<User> _hasher = new();
    public const int MinPasswordLength = 10;

    [GeneratedRegex(@"^[a-z0-9][a-z0-9._\-]{1,39}$")]
    private static partial Regex UserNameRule();

    public async Task<User?> AuthenticateAsync(string userName, string password, CancellationToken ct = default)
    {
        var user = await store.FindUserByNameAsync(Qualify(userName), ct);
        if (user is null || !user.Enabled || string.IsNullOrEmpty(user.PasswordHash))
        {
            _hasher.HashPassword(new User(), password ?? ""); // keep timing similar for unknown users
            return null;
        }
        var result = _hasher.VerifyHashedPassword(user, user.PasswordHash, password ?? "");
        if (result == PasswordVerificationResult.Failed) return null;
        if (result == PasswordVerificationResult.SuccessRehashNeeded)
        {
            user.PasswordHash = _hasher.HashPassword(user, password!);
            await store.SaveUserAsync(user, ct);
        }
        return user;
    }

    /// <summary>User names live in the "keystone\" domain.</summary>
    public static string Qualify(string userName)
    {
        var n = (userName ?? "").Trim().ToLowerInvariant();
        return n.Contains('\\') ? n : "keystone\\" + n;
    }

    public async Task<IReadOnlyList<UserView>> ListAsync(UserContext admin, CancellationToken ct = default)
    {
        Demand(admin);
        return (await store.GetUsersAsync(ct)).Select(UserView.From).ToList();
    }

    private string ValidateSites(IReadOnlyList<string>? sites)
    {
        var ids = new List<string>();
        foreach (var s in sites ?? [])
        {
            var site = options.Sites.ById(s) ?? throw KeystoneException.Invalid($"There is no site called {s}.");
            if (!ids.Contains(site.Id)) ids.Add(site.Id);
        }
        return string.Join(',', ids);
    }

    public async Task<UserView> CreateAsync(UserContext admin, UserInput input, CancellationToken ct = default)
    {
        Demand(admin);
        var local = (input.UserName ?? "").Trim().ToLowerInvariant();
        if (!UserNameRule().IsMatch(local)) throw KeystoneException.Invalid("User names are 2–40 lowercase letters, digits, dots, dashes or underscores.");
        var users = await store.GetUsersAsync(ct);
        var name = Qualify(local);
        if (users.Any(u => u.UserName == name)) throw KeystoneException.Conflict("That user name is already taken.");
        var email = ValidateEmail(input.Email);
        if (users.Any(u => string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase))) throw KeystoneException.Conflict("That email is already used by another user.");
        var user = new User
        {
            UserName = name, Email = email, FullName = RequireText(input.FullName, "Full name"),
            Role = ValidateRole(input.Role ?? Roles.Author), Enabled = true, Sites = ValidateSites(input.Sites)
        };
        user.PasswordHash = _hasher.HashPassword(user, ValidatePassword(input.Password));
        await store.SaveUserAsync(user, ct);
        return UserView.From(user);
    }

    public async Task<UserView> UpdateAsync(UserContext admin, Guid id, UserInput input, CancellationToken ct = default)
    {
        Demand(admin);
        var users = await store.GetUsersAsync(ct);
        var user = users.FirstOrDefault(u => u.Id == id) ?? throw KeystoneException.NotFound("User");
        var newRole = input.Role is null ? user.Role : ValidateRole(input.Role);
        var newEnabled = input.Enabled ?? user.Enabled;
        if (id == admin.Id && !newEnabled) throw KeystoneException.Invalid("You can't disable yourself.");
        var adminsAfter = users.Count(u => u.Enabled && u.Role == Roles.Admin && u.Id != id) + (newEnabled && newRole == Roles.Admin ? 1 : 0);
        if (adminsAfter == 0) throw KeystoneException.Invalid("Keep at least one enabled Admin.");
        if (input.Email is not null)
        {
            var email = ValidateEmail(input.Email);
            if (users.Any(u => u.Id != id && string.Equals(u.Email, email, StringComparison.OrdinalIgnoreCase))) throw KeystoneException.Conflict("That email is already used by another user.");
            user.Email = email;
        }
        if (input.FullName is not null) user.FullName = RequireText(input.FullName, "Full name");
        if (!string.IsNullOrEmpty(input.Password)) user.PasswordHash = _hasher.HashPassword(user, ValidatePassword(input.Password));
        user.Role = newRole;
        user.Enabled = newEnabled;
        if (input.Sites is not null) user.Sites = ValidateSites(input.Sites);
        await store.SaveUserAsync(user, ct);
        return UserView.From(user);
    }

    public async Task DeleteAsync(UserContext admin, Guid id, CancellationToken ct = default)
    {
        Demand(admin);
        if (id == admin.Id) throw KeystoneException.Invalid("You can't delete yourself.");
        var users = await store.GetUsersAsync(ct);
        var user = users.FirstOrDefault(u => u.Id == id) ?? throw KeystoneException.NotFound("User");
        if (user.Enabled && user.Role == Roles.Admin && users.Count(u => u.Enabled && u.Role == Roles.Admin) == 1)
            throw KeystoneException.Invalid("Keep at least one enabled Admin.");
        await store.DeleteUserAsync(id, ct);
    }

    /// <summary>Creates a user without an admin context (seeding only).</summary>
    public async Task<User> SeedAsync(string userName, string fullName, string email, string role, string password, CancellationToken ct = default)
    {
        var user = new User { UserName = Qualify(userName), FullName = fullName, Email = email, Role = role };
        user.PasswordHash = _hasher.HashPassword(user, password);
        await store.SaveUserAsync(user, ct);
        return user;
    }

    private static void Demand(UserContext u) { if (!u.IsAdmin) throw KeystoneException.Forbidden("Only Admins can manage users."); }
    private static string ValidateRole(string role) => Roles.IsValid(role) ? role : throw KeystoneException.Invalid($"Unknown role '{role}'.");
    private static string RequireText(string? s, string what) =>
        string.IsNullOrWhiteSpace(s) ? throw KeystoneException.Invalid($"{what} is required.") : s.Trim()[..Math.Min(s.Trim().Length, 100)];
    private static string ValidatePassword(string? p) =>
        p is { Length: >= MinPasswordLength } ? p : throw KeystoneException.Invalid($"Passwords need at least {MinPasswordLength} characters.");
    private static string ValidateEmail(string? e)
    {
        var v = (e ?? "").Trim().ToLowerInvariant();
        try { if (new MailAddress(v).Address == v && v.Contains('.')) return v; } catch (FormatException) { }
        throw KeystoneException.Invalid("Enter a valid email address.");
    }
}

/// <summary>Template changes (Admin only).</summary>
public sealed partial class TemplateAdminService(TemplateService templates, IKeystoneStore store, ContentService content, ItemTree tree, KeystoneOptions options)
{
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]{0,59}$")]
    private static partial Regex FieldNameRule();
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9 _-]{0,59}$")]
    private static partial Regex TemplateNameRule();

    /// <summary>
    /// Creates a template. Its ID comes from StableId (by name), so the same template made in two environments matches and
    /// serialization syncs it. allowedUnder: templates whose items may get this one as a child (their insert options).
    /// </summary>
    public async Task<Template> CreateAsync(UserContext admin, string name, IReadOnlyList<Guid>? baseTemplates, bool workflow,
        IReadOnlyList<Guid>? insertOptions, IReadOnlyList<Guid>? allowedUnder, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) throw KeystoneException.Forbidden("Only Admins can change templates.");
        name = Regex.Replace((name ?? "").Trim(), @"\s+", " ");
        if (!TemplateNameRule().IsMatch(name)) throw KeystoneException.Invalid("Template names start with a letter and use letters, digits, spaces, - or _ (60 at most).");
        var all = await templates.AllAsync(ct);
        var id = StableId.ForTemplate(name);
        if (all.Any(t => t.Id == id || string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Conflict($"There is already a template named {name}.");
        var t = new Template { Id = id, Name = name };
        t.Definition.Workflow = workflow;
        await ApplyAsync(t, baseTemplates ?? [], insertOptions ?? [], all.Append(t).ToList(), ct);
        await templates.SaveAsync(t, ct);
        foreach (var parentId in (allowedUnder ?? []).Distinct())
        {
            var parent = all.FirstOrDefault(x => x.Id == parentId) ?? throw KeystoneException.Invalid("Unknown template in 'allowed under'.");
            if (!parent.Definition.InsertOptions.Contains(id)) { parent.Definition.InsertOptions.Add(id); await templates.SaveAsync(parent, ct); }
        }
        return t;
    }

    /// <summary>Changes base templates, workflow and insert options. Refuses inheritance loops and field-name clashes.</summary>
    public async Task<Template> UpdateSettingsAsync(UserContext admin, Guid id, IReadOnlyList<Guid> baseTemplates, bool workflow, IReadOnlyList<Guid> insertOptions, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) throw KeystoneException.Forbidden("Only Admins can change templates.");
        var t = await templates.RequireAsync(id, ct);
        t.Definition.Workflow = workflow;
        await ApplyAsync(t, baseTemplates, insertOptions, (await templates.AllAsync(ct)).ToList(), ct);
        await templates.SaveAsync(t, ct);
        return t;
    }

    private Task ApplyAsync(Template t, IReadOnlyList<Guid> bases, IReadOnlyList<Guid> inserts, List<Template> all, CancellationToken ct)
    {
        var byId = all.ToDictionary(x => x.Id);
        bases = bases.Distinct().ToList();
        inserts = inserts.Distinct().ToList();
        if (bases.Concat(inserts).FirstOrDefault(b => !byId.ContainsKey(b)) is var bad && bad != Guid.Empty) throw KeystoneException.Invalid("Unknown template.");
        if (bases.Contains(t.Id)) throw KeystoneException.Invalid("A template can't inherit from itself.");
        // Loop check: no base may (directly or indirectly) inherit from t.
        bool Reaches(Guid from, HashSet<Guid> seen) => from == t.Id || (seen.Add(from) && byId.TryGetValue(from, out var x) && x.Definition.BaseTemplates.Any(b => Reaches(b, seen)));
        if (bases.Any(b => Reaches(b, []))) throw KeystoneException.Invalid("That would make templates inherit from each other in a loop.");
        // Field names must stay unique across the inherited set.
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        void Collect(Guid id, HashSet<Guid> seen)
        {
            if (!seen.Add(id) || !byId.TryGetValue(id, out var x)) return;
            var defs = id == t.Id ? t.Definition : x.Definition;
            foreach (var f in defs.Sections.SelectMany(s => s.Fields))
                if (names.TryGetValue(f.Name, out var owner) && owner != x.Name)
                    throw KeystoneException.Conflict($"Field {f.Name} is on both {owner} and {x.Name}; rename one first.");
                else names[f.Name] = x.Name;
            foreach (var b in id == t.Id ? bases : x.Definition.BaseTemplates) Collect(b, seen);
        }
        Collect(t.Id, []);
        t.Definition.BaseTemplates = bases.ToList();
        t.Definition.InsertOptions = inserts.ToList();
        return Task.CompletedTask;
    }

    public async Task<Template> AddFieldAsync(UserContext admin, Guid templateId, string section, string name, string type, string? source, string? standardValue, CancellationToken ct = default) =>
        await AddFieldAsync(admin, templateId, section, name, type, source, standardValue, null, ct);

    public async Task<Template> AddFieldAsync(UserContext admin, Guid templateId, string section, string name, string type, string? source, string? standardValue, string? sharing, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) throw KeystoneException.Forbidden("Only Admins can change templates.");
        name = (name ?? "").Trim();
        if (!FieldNameRule().IsMatch(name)) throw KeystoneException.Invalid("Field names start with a letter and use letters, digits or underscores.");
        if (!FieldTypes.All.Contains(type)) throw KeystoneException.Invalid($"Unknown field type '{type}'.");
        var template = await templates.RequireAsync(templateId, ct);
        if ((await templates.FieldsAsync(templateId, ct)).Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
            throw KeystoneException.Conflict("That field already exists on this template or its base templates.");
        foreach (var other in await templates.AllAsync(ct))
        {
            if (other.Id == templateId) continue;
            var fields = await templates.FieldsAsync(other.Id, ct);
            if (fields.Any(f => f.DefinedOn == templateId) || other.Definition.BaseTemplates.Contains(templateId))
                if (fields.Any(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase)))
                    throw KeystoneException.Conflict($"Template {other.Name} inherits from this one and already has a field named {name}.");
        }
        section = string.IsNullOrWhiteSpace(section) ? "Content" : section.Trim();
        var sec = template.Definition.Sections.FirstOrDefault(s => string.Equals(s.Name, section, StringComparison.OrdinalIgnoreCase));
        if (sec is null) template.Definition.Sections.Add(sec = new TemplateSection { Name = section });
        sec.Fields.Add(new FieldDefinition { Name = name, Type = type, Source = string.IsNullOrWhiteSpace(source) ? null : source, Sharing = FieldSharing.Normalize(sharing) is var sh && sh != FieldSharing.Versioned ? sh : null });
        if (!string.IsNullOrEmpty(standardValue)) template.Definition.StandardValues[name] = standardValue;
        await templates.SaveAsync(template, ct);
        return template;
    }

    /// <summary>
    /// Changes a field defined on this template: type, source, sharing and standard value (null = leave it, "" = clear it).
    /// Standard values are read live, so items without their own value change at once (publish the template to go live).
    /// Changing sharing moves the stored values of every item of this template and those inheriting from it:
    /// to shared = the latest version's value in the default language (else any language); to unversioned = each
    /// language's latest version; to versioned = copied into every version that lacks one. Version values stay as they
    /// were, so switching back loses nothing.
    /// </summary>
    public async Task<Template> UpdateFieldAsync(UserContext admin, Guid templateId, string name, string type, string? source, string? sharing,
        string? standardValue, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) throw KeystoneException.Forbidden("Only Admins can change templates.");
        if (!FieldTypes.All.Contains(type)) throw KeystoneException.Invalid($"Unknown field type '{type}'.");
        var template = await templates.RequireAsync(templateId, ct);
        var field = template.Definition.Sections.SelectMany(s => s.Fields).FirstOrDefault(f => string.Equals(f.Name, name, StringComparison.OrdinalIgnoreCase))
            ?? throw KeystoneException.NotFound($"Field {name} on {template.Name} (fields of base templates are changed there)");
        var before = FieldSharing.Normalize(field.Sharing);
        var after = sharing is null ? before : FieldSharing.Normalize(sharing);
        field.Type = type;
        field.Source = string.IsNullOrWhiteSpace(source) ? null : source.Trim();
        field.Sharing = after == FieldSharing.Versioned ? null : after;
        if (standardValue is "") template.Definition.StandardValues.Remove(field.Name);
        else if (standardValue is not null) template.Definition.StandardValues[field.Name] = standardValue;
        await templates.SaveAsync(template, ct);
        if (before != after) await MoveValuesAsync(templateId, field.Name, before, after, ct);
        return template;
    }

    private async Task MoveValuesAsync(Guid templateId, string field, string from, string to, CancellationToken ct)
    {
        var affected = await templates.SelfAndDerivedAsync(templateId, ct);
        foreach (var item in (await store.GetAllItemsAsync(ct)).Where(i => affected.Contains(i.TemplateId)))
        {
            var versions = await store.GetVersionsAsync(item.Id, null, ct);
            var latest = versions.GroupBy(v => v.Language).ToDictionary(g => g.Key, g => g.MaxBy(v => v.Number)!, StringComparer.OrdinalIgnoreCase);
            string? ValueIn(string lang) => from switch
            {
                FieldSharing.Shared => item.SharedFields.GetValueOrDefault(field),
                FieldSharing.Unversioned => item.UnversionedFields.GetValueOrDefault(lang)?.GetValueOrDefault(field),
                _ => latest.GetValueOrDefault(lang)?.Fields.GetValueOrDefault(field)
            };
            var langs = latest.Keys.OrderBy(l => string.Equals(l, options.DefaultLanguage, StringComparison.OrdinalIgnoreCase) ? 0 : 1).ToList();
            switch (to)
            {
                case FieldSharing.Shared:
                    if (langs.Select(ValueIn).FirstOrDefault(v => v != null) is { } shared) item.SharedFields[field] = shared;
                    foreach (var u in item.UnversionedFields.Values) u.Remove(field);
                    break;
                case FieldSharing.Unversioned:
                    foreach (var lang in langs)
                        if (ValueIn(lang) is { } v)
                        {
                            if (!item.UnversionedFields.TryGetValue(lang, out var u)) item.UnversionedFields[lang] = u = new(StringComparer.OrdinalIgnoreCase);
                            u[field] = v;
                        }
                    item.SharedFields.Remove(field);
                    break;
                default:
                    foreach (var v in versions)
                        if (!v.Fields.ContainsKey(field) && ValueIn(v.Language) is { } value)
                        {
                            v.Fields[field] = value;
                            await store.SaveVersionAsync(v, ct);
                        }
                    item.SharedFields.Remove(field);
                    foreach (var u in item.UnversionedFields.Values) u.Remove(field);
                    break;
            }
            await store.SaveItemAsync(item, ct);
        }
        tree.Invalidate();
    }

    /// <summary>
    /// Sets the template's layout (its "standard values" presentation). Pages of this template and those inheriting from it
    /// keep only their own changes, so they pick it up at once in master; "Publish template" takes it live.
    /// Null removes it (pages then keep only what they set themselves).
    /// </summary>
    public async Task<Template> SetLayoutAsync(UserContext admin, Guid templateId, LayoutDefinition? layout, CancellationToken ct = default)
    {
        if (!admin.IsAdmin) throw KeystoneException.Forbidden("Only Admins can change templates.");
        var template = await templates.RequireAsync(templateId, ct);
        if (layout != null)
        {
            if (layout.Renderings.Any(r => r.Personalization is { Count: > 0 }))
                throw KeystoneException.Invalid("Personalize renderings on the page, not on the template.");
            await content.ValidateTemplateLayoutAsync(layout, ct);
        }
        template.Definition.DefaultLayout = layout;
        await templates.SaveAsync(template, ct);
        tree.Invalidate();
        return template;
    }
}
