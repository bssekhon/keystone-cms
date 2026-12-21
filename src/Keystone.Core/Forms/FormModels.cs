using System.Globalization;
using System.Net.Mail;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Keystone.Core.Forms;

/// <summary>Field types a form can contain. "paragraph" is text shown on the form, not an input.</summary>
public static class FormFieldTypes
{
    public const string Text = "text", Email = "email", Tel = "tel", Number = "number", Date = "date", TextArea = "textarea",
        Select = "select", Radio = "radio", Checkbox = "checkbox", Checkboxes = "checkboxes", Paragraph = "paragraph";
    public static readonly string[] All = [Text, Email, Tel, Number, Date, TextArea, Select, Radio, Checkbox, Checkboxes, Paragraph];
    public static bool HasOptions(string type) => type is Select or Radio or Checkboxes;
}

public static class FormActionTypes
{
    public const string SaveData = "saveData", SendEmail = "sendEmail", Webhook = "webhook", Redirect = "redirect";
    public static readonly string[] All = [SaveData, SendEmail, Webhook, Redirect];
}

/// <summary>A form, stored as JSON in the Form item's Definition field (one copy per language version).</summary>
public sealed class FormDefinition
{
    public List<FormField> Fields { get; set; } = [];
    public string SubmitText { get; set; } = "Submit";
    public string SuccessMessage { get; set; } = "Thank you. We've received your submission.";
    /// <summary>Run in order after validation. Never sent to browsers (they hold addresses and URLs).</summary>
    public List<FormAction> Actions { get; set; } = [new() { Type = FormActionTypes.SaveData }];

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static FormDefinition Parse(string? json) =>
        string.IsNullOrWhiteSpace(json) ? new FormDefinition() : JsonSerializer.Deserialize<FormDefinition>(json, Json) ?? new FormDefinition();

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    public IEnumerable<FormField> Inputs => Fields.Where(f => f.Type != FormFieldTypes.Paragraph);

    private static readonly Regex NamePattern = new("^[A-Za-z][A-Za-z0-9_]{0,49}$", RegexOptions.Compiled);

    /// <summary>Problems an author must fix before saving. Empty when the definition is usable.</summary>
    public List<string> Problems()
    {
        var list = new List<string>();
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in Fields)
        {
            var label = string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label;
            if (!FormFieldTypes.All.Contains(f.Type)) list.Add($"{label}: unknown field type '{f.Type}'.");
            if (f.Type == FormFieldTypes.Paragraph) continue;
            if (!NamePattern.IsMatch(f.Name ?? "")) list.Add($"{label}: the name must start with a letter and use only letters, digits and _ (50 characters at most).");
            else if (!names.Add(f.Name!)) list.Add($"The name '{f.Name}' is used by more than one field.");
            if (FormFieldTypes.HasOptions(f.Type) && f.Options.Count == 0) list.Add($"{label}: add at least one option.");
            if (f.Options.GroupBy(o => o.Value).Any(g => g.Count() > 1)) list.Add($"{label}: option values must be unique.");
            if (f.MinLength is < 0 || f.MaxLength is < 1 || f.MinLength > f.MaxLength) list.Add($"{label}: check the minimum and maximum length.");
            if (!string.IsNullOrEmpty(f.Pattern))
            {
                try { _ = new Regex(f.Pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100)); }
                catch (ArgumentException) { list.Add($"{label}: the pattern isn't a valid regular expression."); }
            }
        }
        foreach (var a in Actions)
        {
            switch (a.Type)
            {
                case FormActionTypes.SaveData: break;
                case FormActionTypes.SendEmail:
                    if (string.IsNullOrWhiteSpace(a.To) || FormValidator.SplitAddresses(a.To).Any(x => !FormValidator.IsEmail(x)))
                        list.Add("Send email: enter one or more valid addresses, separated by commas.");
                    if (!string.IsNullOrEmpty(a.ReplyToField) && Inputs.All(f => f.Name != a.ReplyToField || f.Type != FormFieldTypes.Email))
                        list.Add("Send email: 'reply to' must name an email field on this form.");
                    break;
                case FormActionTypes.Webhook:
                    if (!Uri.TryCreate(a.Url, UriKind.Absolute, out var u) || !(u.Scheme == "https" || u.Scheme == "http" && u.IsLoopback))
                        list.Add("Webhook: enter an https:// address.");
                    break;
                case FormActionTypes.Redirect:
                    if (a.ItemId is null) list.Add("Redirect: pick the page to go to.");
                    break;
                default: list.Add($"Unknown action '{a.Type}'."); break;
            }
        }
        if (Actions.Count(a => a.Type == FormActionTypes.Redirect) > 1) list.Add("Only one redirect action can run.");
        return list;
    }
}

public sealed class FormField
{
    public string Name { get; set; } = "";
    public string Type { get; set; } = FormFieldTypes.Text;
    public string Label { get; set; } = "";
    public string? Placeholder { get; set; }
    public string? Help { get; set; }
    public bool Required { get; set; }
    public string? DefaultValue { get; set; }
    public List<FormOption> Options { get; set; } = [];
    public int? MinLength { get; set; }
    public int? MaxLength { get; set; }
    /// <summary>For number fields.</summary>
    public decimal? Min { get; set; }
    public decimal? Max { get; set; }
    public string? Pattern { get; set; }
    public string? PatternMessage { get; set; }
    /// <summary>"full" or "half": a layout hint for front ends.</summary>
    public string Width { get; set; } = "full";
}

public sealed class FormOption
{
    public string Value { get; set; } = "";
    public string Label { get; set; } = "";
}

public sealed class FormAction
{
    public string Type { get; set; } = FormActionTypes.SaveData;
    // sendEmail
    public string? To { get; set; }
    public string? Subject { get; set; }
    public string? ReplyToField { get; set; }
    // webhook
    public string? Url { get; set; }
    // redirect
    public Guid? ItemId { get; set; }
}

/// <summary>Checks submitted values against a form definition. Runs on the server for every submission.</summary>
public static class FormValidator
{
    public const int DefaultMaxLength = 4000;
    private static readonly Regex Email = new(@"^[^@\s""<>]+@[^@\s""<>]+\.[^@\s""<>]+$", RegexOptions.Compiled);
    private static readonly Regex Tel = new(@"^[0-9+()\-.\s]{3,30}$", RegexOptions.Compiled);

    public static bool IsEmail(string value)
    {
        if (value.Length > 254 || !Email.IsMatch(value)) return false;
        try { return new MailAddress(value).Address == value; } catch (FormatException) { return false; }
    }

    public static IEnumerable<string> SplitAddresses(string list) => list.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Returns clean values (only the form's own fields, trimmed; several choices joined with ", ") and errors by field name.
    /// </summary>
    public static (Dictionary<string, string> Values, Dictionary<string, string> Errors) Validate(FormDefinition form, IReadOnlyDictionary<string, string[]> input)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var errors = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var f in form.Inputs)
        {
            var raw = input.TryGetValue(f.Name, out var v) ? v.Select(x => (x ?? "").Trim()).Where(x => x.Length > 0).ToArray() : [];
            // Labels can be questions or sentences ("What can we help with?"), so drop end punctuation before building messages.
            var label = (string.IsNullOrWhiteSpace(f.Label) ? f.Name : f.Label).TrimEnd('.', '?', '!', ':', ' ');
            string? error = null;
            string value;

            if (f.Type == FormFieldTypes.Checkboxes)
            {
                var allowed = f.Options.Select(o => o.Value).ToHashSet();
                if (raw.Any(x => !allowed.Contains(x))) error = $"Choose from the options for {label}.";
                value = string.Join(", ", raw.Distinct());
            }
            else if (f.Type == FormFieldTypes.Checkbox)
                value = raw.Length > 0 && raw[0] is "on" or "true" or "1" or "yes" ? "yes" : "";
            else
            {
                if (raw.Length > 1) error = $"{label} takes one value.";
                value = raw.FirstOrDefault() ?? "";
            }

            if (error == null && value.Length == 0)
            {
                if (f.Required) error = f.Type == FormFieldTypes.Checkbox ? "Please tick this box to continue." : $"{label} is required.";
            }
            else if (error == null)
            {
                var max = f.MaxLength ?? DefaultMaxLength;
                if (value.Length > max) error = $"{label} can be {max} characters at most.";
                else if (f.MinLength is int min && value.Length < min) error = $"{label} needs at least {min} characters.";
                else error = f.Type switch
                {
                    FormFieldTypes.Email when !IsEmail(value) => "Enter a valid email address.",
                    FormFieldTypes.Tel when !Tel.IsMatch(value) => "Enter a valid phone number.",
                    FormFieldTypes.Number when !decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var n) => $"{label} must be a number.",
                    FormFieldTypes.Number when f.Min is decimal lo && decimal.Parse(value, CultureInfo.InvariantCulture) < lo => $"{label} must be at least {lo}.",
                    FormFieldTypes.Number when f.Max is decimal hi && decimal.Parse(value, CultureInfo.InvariantCulture) > hi => $"{label} must be {hi} or less.",
                    FormFieldTypes.Date when !DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) => $"{label} must be a date (YYYY-MM-DD).",
                    FormFieldTypes.Select or FormFieldTypes.Radio when f.Options.All(o => o.Value != value) => $"Choose one of the options for {label}.",
                    _ => null
                };
                if (error == null && !string.IsNullOrEmpty(f.Pattern))
                {
                    try { if (!Regex.IsMatch(value, f.Pattern, RegexOptions.None, TimeSpan.FromMilliseconds(100))) error = f.PatternMessage ?? $"{label} isn't in the right format."; }
                    catch (RegexMatchTimeoutException) { error = $"{label} couldn't be checked."; }
                }
            }
            values[f.Name] = value;
            if (error != null) errors[f.Name] = error;
        }
        return (values, errors);
    }
}

/// <summary>One stored submission. Values are keyed by field name.</summary>
public sealed class FormSubmission
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid FormId { get; set; }
    public string Language { get; set; } = "en";
    public int FormVersion { get; set; }
    public DateTime SubmittedUtc { get; set; } = DateTime.UtcNow;
    public string? PageRoute { get; set; }
    public Dictionary<string, string> Data { get; set; } = new(StringComparer.Ordinal);
}
