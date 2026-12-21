using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Net.Mail;
using System.Text;
using System.Text.Json.Nodes;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Publishing;
using Keystone.Core.Services;
using Microsoft.Extensions.Logging;

namespace Keystone.Core.Forms;

/// <summary>Settings under Keystone:Forms.</summary>
public sealed class FormsOptions
{
    /// <summary>Submissions accepted per client IP per minute (CD).</summary>
    public int SubmissionsPerMinute { get; set; } = 10;
    /// <summary>Origins allowed to post JSON submissions from the browser (a headless front end on another host). Empty: same origin only.</summary>
    public string[] AllowedOrigins { get; set; } = [];
    public SmtpOptions Smtp { get; set; } = new();
}

public sealed class SmtpOptions
{
    public string? Host { get; set; }
    public int Port { get; set; } = 587;
    public bool EnableSsl { get; set; } = true;
    public string? UserName { get; set; }
    public string? Password { get; set; }
    public string From { get; set; } = "no-reply@localhost";
    /// <summary>Development: write .eml files here instead of sending.</summary>
    public string? PickupDirectory { get; set; }
}

/// <param name="Dropped">Spam caught by the honeypot: the visitor sees success, but nothing was kept or counted.</param>
public sealed record FormSubmitResult(bool Ok, string? Message, IReadOnlyDictionary<string, string> Errors, IReadOnlyDictionary<string, string> Values, string? RedirectRoute, string? FormName = null, bool Dropped = false)
{
    public static FormSubmitResult Invalid(string message) => new(false, message, new Dictionary<string, string>(), new Dictionary<string, string>(), null);
}

public sealed record FormColumn(string Name, string Label);
public sealed record SubmissionPage(int Total, IReadOnlyList<FormColumn> Columns, IReadOnlyList<FormSubmission> Items);

/// <summary>Sends the "send email" action's message.</summary>
public interface IFormMailer
{
    Task SendAsync(MailMessage message, CancellationToken ct);
}

public sealed class SmtpFormMailer(FormsOptions options, ILogger<SmtpFormMailer> log) : IFormMailer
{
    public async Task SendAsync(MailMessage message, CancellationToken ct)
    {
        var smtp = options.Smtp;
        using var client = new SmtpClient();
        if (!string.IsNullOrWhiteSpace(smtp.PickupDirectory))
        {
            Directory.CreateDirectory(smtp.PickupDirectory);
            client.DeliveryMethod = SmtpDeliveryMethod.SpecifiedPickupDirectory;
            client.PickupDirectoryLocation = Path.GetFullPath(smtp.PickupDirectory);
        }
        else if (!string.IsNullOrWhiteSpace(smtp.Host))
        {
            client.Host = smtp.Host;
            client.Port = smtp.Port;
            client.EnableSsl = smtp.EnableSsl;
            if (!string.IsNullOrEmpty(smtp.UserName)) client.Credentials = new NetworkCredential(smtp.UserName, smtp.Password);
        }
        else
        {
            log.LogWarning("A form's Send email action ran, but Keystone:Forms:Smtp has no Host or PickupDirectory, so nothing was sent.");
            return;
        }
        await client.SendMailAsync(message, ct);
    }
}

/// <summary>Accepts submissions (CD) and lets authors manage them (CM).</summary>
public sealed class FormService(IKeystoneStore store, TemplateService templates, AccessService access, ItemTree tree, KeystoneOptions options,
    FormsOptions formsOptions, IFormMailer mailer, IHttpClientFactory http, ILogger<FormService> log)
{
    public const string HoneypotField = "_kfhp";
    public static readonly Guid FormTemplateId = StableId.ForTemplate(FormsSetup.FormTemplate);

    public string SubmitUrl(Guid formId) => $"{options.DeliveryBaseUrl.TrimEnd('/')}/api/forms/{formId:N}/submit";

    private async Task<FormDefinition> DefinitionAsync(Guid templateId, IReadOnlyDictionary<string, string> fields, CancellationToken ct)
    {
        var json = fields.GetValueOrDefault(FormsSetup.DefinitionField);
        if (string.IsNullOrWhiteSpace(json)) json = await templates.StandardValueAsync(templateId, FormsSetup.DefinitionField, ct);
        try { return FormDefinition.Parse(json); }
        catch (System.Text.Json.JsonException) { return new FormDefinition { Fields = [] }; }
    }

    // ------------------------------------------------------------------ delivery
    /// <summary>The public part of a form for Layout Service output: no actions, no addresses.</summary>
    public async Task<JsonObject> PublicJsonAsync(ContentNode form, string language, CancellationToken ct)
    {
        var def = await DefinitionAsync(form.TemplateId, form.Fields, ct);
        var fields = new JsonArray();
        foreach (var f in def.Fields)
        {
            var o = new JsonObject { ["name"] = f.Name, ["type"] = f.Type, ["label"] = f.Label, ["required"] = f.Required, ["width"] = f.Width };
            if (f.Placeholder is { Length: > 0 }) o["placeholder"] = f.Placeholder;
            if (f.Help is { Length: > 0 }) o["help"] = f.Help;
            if (f.DefaultValue is { Length: > 0 }) o["defaultValue"] = f.DefaultValue;
            if (FormFieldTypes.HasOptions(f.Type)) o["options"] = new JsonArray(f.Options.Select(x => (JsonNode)new JsonObject { ["value"] = x.Value, ["label"] = x.Label }).ToArray());
            if (f.MinLength is int a) o["minLength"] = a;
            if (f.Type != FormFieldTypes.Paragraph) o["maxLength"] = f.MaxLength ?? FormValidator.DefaultMaxLength;
            if (f.Min is decimal lo) o["min"] = lo;
            if (f.Max is decimal hi) o["max"] = hi;
            if (f.Pattern is { Length: > 0 }) { o["pattern"] = f.Pattern; o["patternMessage"] = f.PatternMessage; }
            fields.Add(o);
        }
        return new JsonObject
        {
            ["formId"] = form.Id.ToString(),
            ["name"] = form.Name,
            ["language"] = language,
            ["submitUrl"] = SubmitUrl(form.Id),
            ["submitText"] = def.SubmitText,
            ["successMessage"] = def.SuccessMessage,
            ["honeypot"] = HoneypotField,
            ["fields"] = fields,
        };
    }

    /// <summary>Validates against the published form and runs its actions.</summary>
    public async Task<FormSubmitResult> SubmitAsync(Guid formId, string? language, IReadOnlyDictionary<string, string[]> input, string? pageRoute, CancellationToken ct = default)
    {
        var lang = options.Languages.FirstOrDefault(l => string.Equals(l, language, StringComparison.OrdinalIgnoreCase)) ?? options.DefaultLanguage;
        var row = await store.GetPublishedAsync(formId, lang, ct);
        if (row is null || row.TemplateId != FormTemplateId) throw KeystoneException.NotFound("Form");
        var def = await DefinitionAsync(row.TemplateId, row.Fields, ct);

        // Bots fill every input they find, including the hidden one. Pretend it worked and keep nothing.
        if (input.TryGetValue(HoneypotField, out var hp) && hp.Any(x => !string.IsNullOrWhiteSpace(x)))
        {
            log.LogInformation("Form {Form}: honeypot filled, submission dropped.", formId);
            return new FormSubmitResult(true, def.SuccessMessage, new Dictionary<string, string>(), new Dictionary<string, string>(), null, row.Name, Dropped: true);
        }

        var (values, errors) = FormValidator.Validate(def, input);
        if (errors.Count > 0) return new FormSubmitResult(false, "Please correct the highlighted fields.", errors, values, null);

        var route = pageRoute is { Length: > 0 and <= 400 } ? KeystoneOptions.NormalizeRoute(pageRoute) : null;
        var submission = new FormSubmission { FormId = formId, Language = lang, FormVersion = row.Version, PageRoute = route, Data = values };
        string? redirect = null;
        foreach (var action in def.Actions)
        {
            switch (action.Type)
            {
                case FormActionTypes.SaveData:
                    await store.SaveFormSubmissionAsync(submission, ct);
                    break;
                case FormActionTypes.SendEmail:
                    await TryAsync("send email", formId, () => SendEmailAsync(def, action, row.Name, submission, ct));
                    break;
                case FormActionTypes.Webhook:
                    await TryAsync("webhook", formId, () => PostWebhookAsync(action, row.Name, submission, ct));
                    break;
                case FormActionTypes.Redirect when action.ItemId is Guid target:
                    var page = await store.GetPublishedAsync(target, lang, ct);
                    redirect = page != null ? options.RouteFor(page.Path) : null;
                    if (redirect is null) log.LogWarning("Form {Form}: redirect page {Page} isn't published in {Lang}.", formId, target, lang);
                    break;
            }
        }
        return new FormSubmitResult(true, def.SuccessMessage, new Dictionary<string, string>(), values, redirect, row.Name);
    }

    private async Task TryAsync(string what, Guid formId, Func<Task> run)
    {
        // The visitor's submission is accepted (and saved, if the form saves data) even when a notification fails.
        try { await run(); }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogError(ex, "Form {Form}: the {Action} action failed.", formId, what); }
    }

    private static string Body(FormDefinition def, string formName, FormSubmission s)
    {
        var sb = new StringBuilder().Append("New submission of the form \"").Append(formName).Append("\"\n\n");
        foreach (var f in def.Inputs)
            sb.Append(string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label).Append(": ").Append(s.Data.GetValueOrDefault(f.Name) ?? "").Append('\n');
        return sb.Append("\nPage: ").Append(s.PageRoute ?? "-").Append("\nLanguage: ").Append(s.Language)
                 .Append("\nSubmitted: ").Append(s.SubmittedUtc.ToString("u", CultureInfo.InvariantCulture)).Append('\n').ToString();
    }

    private async Task SendEmailAsync(FormDefinition def, FormAction action, string formName, FormSubmission s, CancellationToken ct)
    {
        using var msg = new MailMessage { From = new MailAddress(formsOptions.Smtp.From), Subject = Clean(action.Subject ?? $"New {formName} submission"), Body = Body(def, formName, s), IsBodyHtml = false };
        foreach (var to in FormValidator.SplitAddresses(action.To ?? "")) msg.To.Add(to);
        if (action.ReplyToField is { Length: > 0 } rf && s.Data.GetValueOrDefault(rf) is { Length: > 0 } reply && FormValidator.IsEmail(reply))
            msg.ReplyToList.Add(reply);
        await mailer.SendAsync(msg, ct);
    }

    private static string Clean(string s) => s.Replace("\r", " ").Replace("\n", " ");

    private async Task PostWebhookAsync(FormAction action, string formName, FormSubmission s, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        var client = http.CreateClient(nameof(FormService));
        using var res = await client.PostAsJsonAsync(action.Url, new
        {
            formId = s.FormId, form = formName, submissionId = s.Id, submittedUtc = s.SubmittedUtc, language = s.Language, page = s.PageRoute, data = s.Data
        }, cts.Token);
        res.EnsureSuccessStatusCode();
    }

    // ------------------------------------------------------------------ authoring
    /// <summary>Submissions hold visitors' personal data: reading them needs Write on the form.</summary>
    public async Task<SubmissionPage> SubmissionsAsync(UserContext user, Guid formId, int skip, int take, CancellationToken ct = default)
    {
        var form = await RequireFormAsync(user, formId, Right.Write, ct);
        var (items, total) = await store.GetFormSubmissionsAsync(formId, Math.Max(0, skip), Math.Clamp(take, 1, 500), ct);
        return new SubmissionPage(total, await ColumnsAsync(form, items, ct), items);
    }

    public async Task<string> ExportCsvAsync(UserContext user, Guid formId, CancellationToken ct = default)
    {
        var form = await RequireFormAsync(user, formId, Right.Write, ct);
        var all = new List<FormSubmission>();
        for (var skip = 0; ; skip += 500)
        {
            var (page, total) = await store.GetFormSubmissionsAsync(formId, skip, 500, ct);
            all.AddRange(page);
            if (page.Count == 0 || all.Count >= total) break;
        }
        var cols = await ColumnsAsync(form, all, ct);
        var sb = new StringBuilder();
        sb.AppendJoin(',', new[] { "Submitted (UTC)", "Language", "Page" }.Concat(cols.Select(c => c.Label)).Select(Csv)).Append("\r\n");
        foreach (var s in all)
            sb.AppendJoin(',', new[] { s.SubmittedUtc.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture), s.Language, s.PageRoute ?? "" }
                .Concat(cols.Select(c => s.Data.GetValueOrDefault(c.Name) ?? "")).Select(Csv)).Append("\r\n");
        return sb.ToString();
    }

    public async Task<int> DeleteSubmissionsAsync(UserContext user, Guid formId, IReadOnlyCollection<Guid>? ids, CancellationToken ct = default)
    {
        await RequireFormAsync(user, formId, Right.Delete, ct);
        return await store.DeleteFormSubmissionsAsync(formId, ids, ct);
    }

    /// <summary>Quotes a CSV cell, and defuses values a spreadsheet would run as a formula.</summary>
    public static string Csv(string value)
    {
        if (value.Length > 0 && "=+-@\t\r".Contains(value[0])) value = "'" + value;
        return value.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + value.Replace("\"", "\"\"") + "\"" : value;
    }

    private async Task<Item> RequireFormAsync(UserContext user, Guid formId, Right right, CancellationToken ct)
    {
        await access.DemandAsync(user, Right.Read, formId, ct);
        var item = await tree.GetAsync(formId, ct) ?? throw KeystoneException.NotFound("Form");
        if (item.TemplateId != FormTemplateId) throw KeystoneException.Invalid("This item isn't a form.");
        if (!await access.CanAsync(user, right, formId, ct))
            throw KeystoneException.Forbidden(right == Right.Delete ? "You need Delete rights on this form to delete its submissions." : "You need Write rights on this form to see its submissions.");
        return item;
    }

    /// <summary>The form's current fields, then any older field names still found in the data.</summary>
    private async Task<IReadOnlyList<FormColumn>> ColumnsAsync(Item form, IReadOnlyList<FormSubmission> items, CancellationToken ct)
    {
        var latest = (await store.GetVersionsAsync(form.Id, options.DefaultLanguage, ct)).LastOrDefault();
        var def = await DefinitionAsync(form.TemplateId, latest?.Fields ?? new Dictionary<string, string>(), ct);
        var cols = def.Inputs.Select(f => new FormColumn(f.Name, string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label)).ToList();
        var known = cols.Select(c => c.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var key in items.SelectMany(i => i.Data.Keys).Distinct())
            if (known.Add(key)) cols.Add(new FormColumn(key, key + " (removed field)"));
        return cols;
    }
}

/// <summary>Layout Service output for the Form rendering: the published form's public definition.</summary>
public sealed class FormResolver(FormService forms) : IComponentResolver
{
    public string ComponentName => "Form";
    public async Task<JsonNode?> ResolveAsync(ResolverContext ctx, CancellationToken ct) =>
        ctx.DataSource is { } ds && ds.TemplateId == FormService.FormTemplateId ? await forms.PublicJsonAsync(ds, ctx.Language, ct) : null;
}
