using System.Text.Json.Nodes;
using Keystone.Core.Data;
using Keystone.Core.Domain;
using Keystone.Core.Forms;
using Keystone.Core.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Keystone.Tests;

public class FormsTests
{
    private static Dictionary<string, string[]> In(params (string Key, string Value)[] kv) =>
        kv.GroupBy(x => x.Key).ToDictionary(g => g.Key, g => g.Select(x => x.Value).ToArray());

    private static (string, string)[] GoodContact() =>
    [
        ("FirstName", " Ada "), ("LastName", "Lovelace"), ("Email", "ada@example.com"), ("Topic", "sales"),
        ("Message", "Please call me about a new site."), ("Consent", "on"), ("Unknown", "dropped")
    ];

    [Fact]
    public void Validator_checks_required_types_options_and_lengths()
    {
        var form = FormsSetup.SampleContactForm();
        var (values, errors) = FormValidator.Validate(form, In(GoodContact()));
        Assert.Equal(0, errors.Count);
        Assert.Equal("Ada", values["FirstName"]);
        Assert.Equal("yes", values["Consent"]);
        Assert.False(values.ContainsKey("Unknown"));

        (_, errors) = FormValidator.Validate(form, In(("FirstName", "Ada"), ("Email", "not-an-email"), ("Topic", "hacking"), ("Message", "short"), ("Phone", "<script>")));
        Assert.Equal("Last name is required.", errors["LastName"]);
        Assert.Equal("Enter a valid email address.", errors["Email"]);
        Assert.Equal("Choose one of the options for What can we help with.", errors["Topic"]);
        Assert.Equal("Message needs at least 10 characters.", errors["Message"]);
        Assert.Equal("Enter a valid phone number.", errors["Phone"]);
        Assert.True(errors.ContainsKey("Consent"));

        var multi = new FormDefinition
        {
            Fields =
            [
                new() { Name = "Pick", Type = FormFieldTypes.Checkboxes, Options = [new() { Value = "a", Label = "A" }, new() { Value = "b", Label = "B" }] },
                new() { Name = "Age", Type = FormFieldTypes.Number, Min = 18, Max = 120 },
                new() { Name = "Code", Pattern = "^[A-Z]{3}$", PatternMessage = "Three capitals." },
            ]
        };
        (values, errors) = FormValidator.Validate(multi, In(("Pick", "a"), ("Pick", "b"), ("Age", "40"), ("Code", "ABC")));
        Assert.Equal(0, errors.Count);
        Assert.Equal("a, b", values["Pick"]);
        (_, errors) = FormValidator.Validate(multi, In(("Pick", "z"), ("Age", "12"), ("Code", "abc")));
        Assert.Equal(3, errors.Count);
        Assert.Equal("Three capitals.", errors["Code"]);
        Assert.Equal("Age must be at least 18.", errors["Age"]);
    }

    [Fact]
    public void Definition_problems_catch_author_mistakes()
    {
        Assert.Equal(0, FormsSetup.SampleContactForm().Problems().Count);
        var bad = new FormDefinition
        {
            Fields = [new() { Name = "Email" }, new() { Name = "email" }, new() { Name = "1bad" }, new() { Name = "Pick", Type = FormFieldTypes.Select }, new() { Name = "Re", Pattern = "(" }],
            Actions = [new() { Type = FormActionTypes.SendEmail, To = "nobody" }, new() { Type = FormActionTypes.Webhook, Url = "http://example.com/hook" }, new() { Type = FormActionTypes.Redirect }]
        };
        var p = bad.Problems();
        Assert.True(p.Any(x => x.Contains("used by more than one field")));
        Assert.True(p.Any(x => x.Contains("must start with a letter")));
        Assert.True(p.Any(x => x.Contains("add at least one option")));
        Assert.True(p.Any(x => x.Contains("regular expression")));
        Assert.True(p.Any(x => x.StartsWith("Send email")));
        Assert.True(p.Any(x => x.StartsWith("Webhook")));
        Assert.True(p.Any(x => x.StartsWith("Redirect")));
    }

    [Fact]
    public async Task Seed_adds_forms_and_the_contact_page_renders_the_public_form()
    {
        using var h = new TestHost();
        var contact = await h.ItemAsync("/keystone/forms/Contact");
        Assert.NotNull(contact);
        Assert.Equal(StableId.ForItemPath("/keystone/forms/Contact"), contact.Id);
        Assert.NotNull(await h.Store.GetPublishedAsync(contact.Id, "en"));

        var json = await h.RouteJsonAsync("/contact");
        Assert.NotNull(json);
        var form = (json!["keystone"]!["route"]!["placeholders"]!["main"] as JsonArray)!.Single(c => c!["componentName"]!.ToString() == "Form")!;
        var f = form["fields"]!;
        Assert.Equal(contact.Id.ToString(), f["formId"]!.ToString());
        Assert.Equal($"https://cd.test/api/forms/{contact.Id:N}/submit", f["submitUrl"]!.ToString());
        Assert.Equal(7, (f["fields"] as JsonArray)!.Count);
        // Actions (addresses, webhook URLs) never reach the browser.
        Assert.Null(f["actions"]);
        Assert.DoesNotContain("saveData", json.ToJsonString());

        var rules = await h.Get<LayoutRegistry>().RuleForAsync("main");
        Assert.Equal(1, rules.Allowed.Count(a => a == "Form"));

        // The once-only upgrade has already run for a seeded store; running it again adds nothing.
        Assert.False(await h.Get<FormsSetup>().EnsureAsync());
        await h.Store.SetSettingAsync(FormsSetup.UpgradeKey, "0");
        Assert.False(await h.Get<FormsSetup>().EnsureAsync());
        Assert.Equal(1, (await h.Get<LayoutRegistry>().RuleForAsync("main")).Allowed.Count(a => a == "Form"));
    }

    [Fact]
    public async Task Submit_validates_saves_and_drops_spam()
    {
        using var h = new TestHost();
        var forms = h.Get<FormService>();
        var contact = await h.ItemAsync("/keystone/forms/Contact");

        var bad = await forms.SubmitAsync(contact.Id, "en", In(("FirstName", "Ada")), "/contact");
        Assert.False(bad.Ok);
        Assert.True(bad.Errors.ContainsKey("Email"));
        Assert.Equal(0, (await h.Store.GetFormSubmissionsAsync(contact.Id, 0, 10)).Total);

        var ok = await forms.SubmitAsync(contact.Id, "en", In(GoodContact()), "/contact");
        Assert.True(ok.Ok);
        Assert.Equal("Thanks for getting in touch. We'll reply within one working day.", ok.Message);

        var spam = await forms.SubmitAsync(contact.Id, "en", In([.. GoodContact(), (FormService.HoneypotField, "http://spam")]), "/contact");
        Assert.True(spam.Ok);

        var (items, total) = await h.Store.GetFormSubmissionsAsync(contact.Id, 0, 10);
        Assert.Equal(1, total);
        Assert.Equal("ada@example.com", items[0].Data["Email"]);
        Assert.Equal("/contact", items[0].PageRoute);

        // Only published forms take submissions.
        var home = await h.ItemAsync("/keystone/content/Home");
        await Assert.ThrowsAsync<KeystoneException>(() => forms.SubmitAsync(home.Id, "en", In(), null));
        var admin = await h.UserAsync("admin");
        var draft = await h.Content.CreateAsync(admin, (await h.ItemAsync("/keystone/forms")).Id, FormService.FormTemplateId, "Draft form", "en");
        await Assert.ThrowsAsync<KeystoneException>(() => forms.SubmitAsync(draft.Id, "en", In(), null));
    }

    [Fact]
    public async Task Authors_manage_submissions_and_bad_definitions_are_refused()
    {
        using var h = new TestHost();
        var forms = h.Get<FormService>();
        var admin = await h.UserAsync("admin");
        var contact = await h.ItemAsync("/keystone/forms/Contact");
        await forms.SubmitAsync(contact.Id, "en", In(GoodContact()), "/contact");
        await forms.SubmitAsync(contact.Id, "en", In([.. GoodContact().Where(x => x.Item1 != "Message"), ("Message", "=HYPERLINK(\"http://x\")  long enough")]), "/contact");

        var page = await forms.SubmissionsAsync(admin, contact.Id, 0, 50);
        Assert.Equal(2, page.Total);
        Assert.Equal("First name", page.Columns[0].Label);

        var csv = await forms.ExportCsvAsync(admin, contact.Id);
        Assert.True(csv.StartsWith("Submitted (UTC),Language,Page,First name,Last name,"));
        Assert.Contains("\"'=HYPERLINK(\"\"http://x\"\")  long enough\"", csv);

        var bad = FormsSetup.SampleContactForm();
        bad.Fields.Add(new FormField { Name = "Email" });
        var ex = await Assert.ThrowsAsync<KeystoneException>(() => h.Content.UpdateFieldsAsync(admin, contact.Id, "en", 1,
            new Dictionary<string, string?> { [FormsSetup.DefinitionField] = bad.ToJson() }));
        Assert.Contains("used by more than one field", ex.Message);

        Assert.Equal(1, await forms.DeleteSubmissionsAsync(admin, contact.Id, [page.Items[0].Id]));
        Assert.Equal(1, await forms.DeleteSubmissionsAsync(admin, contact.Id, null));
        Assert.Equal(0, (await forms.SubmissionsAsync(admin, contact.Id, 0, 50)).Total);
        Assert.Equal("a,\"b,c\",'+1", string.Join(",", FormService.Csv("a"), FormService.Csv("b,c"), FormService.Csv("+1")));
    }

    [Fact]
    public async Task Email_action_writes_a_message()
    {
        var folder = Path.Combine(Path.GetTempPath(), "keystone-mail-" + Guid.NewGuid().ToString("N"));
        try
        {
            var mailer = new SmtpFormMailer(new FormsOptions { Smtp = new SmtpOptions { PickupDirectory = folder, From = "forms@acme.example" } }, NullLogger<SmtpFormMailer>.Instance);
            using var msg = new System.Net.Mail.MailMessage("forms@acme.example", "sales@acme.example", "New Contact submission", "Email: ada@example.com");
            await mailer.SendAsync(msg, CancellationToken.None);
            var file = Directory.GetFiles(folder, "*.eml").Single();
            Assert.Contains("sales@acme.example", await File.ReadAllTextAsync(file));
        }
        finally { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
    }
}
