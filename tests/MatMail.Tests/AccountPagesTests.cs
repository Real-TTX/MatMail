using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.MailServer.Outbound;
using MatMail.Services;
using MatMail.Tests.Support;
using MatMail.Versioning;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace MatMail.Tests;

/// <summary>
/// The pages of the own account in the whole app: what they say to whom, the link that confirms an address, that they save while another company is open, and
/// that only a platform administrator teaches an address.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed partial class AccountPagesTests(MailingSiteFactory site) : IClassFixture<MailingSiteFactory>
{
    private const string Programs = "/Account/MailPrograms";

    /// <summary>Every page of the own account that is there for everybody.</summary>
    private static readonly string[] Pages = ["/Account", "/Account/Email", Programs, "/Account/Password", "/Account/Security", "/Account/Sessions", "/Account/Appearance", "/Account/App", "/Account/Rules"];

    // ---- who am I --------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_profile_answers_who_one_is_and_speaks_of_a_username_only_to_those_who_have_one()
    {
        Tenant company = await site.CompanyAsync("Profile");
        User plain = await site.PersonAsync(company, "plain"), named = await site.PersonAsync(company, "named", withUsername: true);

        HttpClient browser = await site.SignedInAsync(plain);
        string page = await browser.ReadAsync("/Account");
        Assert.Equal((plain.Email, company.Name, "With your password"), (Fact(page, "E-mail"), Fact(page, "Company"), Fact(page, "Sign-in")));
        Assert.Contains("href=\"/Account/Email\"", page);
        Assert.DoesNotContain("Not confirmed", page);
        Assert.DoesNotContain("MatIdentity", page);        // none here
        Assert.DoesNotContain("Contact address", page);   // from the time before; only while it has a value
        foreach (string address in Pages)
        {
            page = await browser.ReadAsync(address);
            Assert.Contains("My account", page);
            Assert.False(page.Contains("username", StringComparison.OrdinalIgnoreCase) && address != Programs, address + " speaks of a username");
            Assert.False(page.Contains("tenant", StringComparison.Ordinal) || page.Contains("delegated", StringComparison.Ordinal), address + " uses an old word");
        }

        // The company of the account stays what it is; where one is a guest stands below it.
        Assert.DoesNotContain("You also belong to", await browser.ReadAsync("/Account"));
        Tenant elsewhere = await site.CompanyAsync("Elsewhere");
        await site.JoinAsync(plain, elsewhere);
        page = await browser.ReadAsync("/Account");
        Assert.Equal(company.Name, Fact(page, "Company"));
        Assert.Contains($"You also belong to {elsewhere.Name}.", page);

        await site.ChangeAsync(named, u => u.ContactEmail = "old@contact.example");
        page = await (await site.SignedInAsync(named)).ReadAsync("/Account");
        Assert.Equal((named.Email, named.Username), (Fact(page, "E-mail"), Fact(page, "Username")));
        Assert.Contains("You can sign in with it, too.", page);
        Assert.Contains("old@contact.example", page);
    }

    [DbFact]
    public async Task Somebody_without_an_address_enters_one_and_the_own_mailbox_counts_at_once()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Address"), "address", withUsername: true, withMailbox: true);
        string own = person.Email!;
        await site.ChangeAsync(person, u => u.SetEmail(null, null));
        HttpClient browser = await site.SignedInAsync(await site.ReloadAsync(person));

        string page = await browser.ReadAsync("/Account");
        Assert.Contains("You have no e-mail for signing in yet.", page);
        Assert.Contains("Enter e-mail", page);

        page = await browser.ReadAsync("/Account/Email");
        Assert.Contains($"value=\"{own}\"", page);   // the suggestion
        Assert.Contains("Your MatMail password", page);   // which of the many
        Assert.Contains("Continue", page);   // another address gets a link first: nothing is saved then
        Assert.DoesNotContain("Mail programs that use the old address", page);

        HttpResponseMessage wrong = await SignIn.PostAsync(browser, "/Account/Email", "/Account/Email", Address(own, "Wrong-Passw0rd!"));
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Null((await site.ReloadAsync(person)).Email);

        HttpResponseMessage saved = await SignIn.PostAsync(browser, "/Account/Email", "/Account/Email", Address(own));
        Assert.Contains($"You sign in with {own} now.", await browser.FollowAsync(saved));
        Assert.NotNull((await site.ReloadAsync(person)).EmailConfirmedDate);
    }

    [DbFact]
    public async Task The_link_asks_first_and_a_second_click_on_it_is_no_mistake()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Link"), "link", withMailbox: true);
        await site.ChangeAsync(person, u => u.SetEmail($"private-{u.Id}@outside.test", DateTime.UtcNow));   // mail programs sign in with this one now
        person = await site.ReloadAsync(person);
        HttpClient browser = await site.SignedInAsync(person);
        string next = $"new-{person.Id}@outside.test";
        Assert.Contains("Mail programs that use the old address need the new one.", await browser.ReadAsync("/Account/Email"));

        HttpResponseMessage asked = await SignIn.PostAsync(browser, "/Account/Email", "/Account/Email", Address(next));
        Assert.Contains($"Open the link we sent to {next}.", await browser.FollowAsync(asked));
        Assert.Contains($"Open the link we sent to {next}.", await browser.ReadAsync("/Account"));
        string link = site.LinkTo(next);

        // Opened where nobody is signed in: the sign-in comes first and keeps the link.
        HttpClient phone = site.Browser();
        string login = (await phone.GetAsync(link)).Headers.Location!.OriginalString;
        HttpResponseMessage signedIn = await SitePeople.SignInAsync(phone, person, login);
        Assert.Equal(link, signedIn.Headers.Location!.OriginalString);

        // Opening it does nothing (a mail scanner opens it, too), the button does.
        string question = await phone.ReadAsync(link);
        Assert.Contains($"Sign in with {next} from now on?", question);
        Assert.Contains("Mail programs that use the old address need the new one.", question);
        Assert.Equal(person.Email, (await site.ReloadAsync(person)).Email);
        HttpResponseMessage confirmed = await SignIn.PostAsync(phone, link, link);
        Assert.Contains($"You sign in with {next} now.", await phone.FollowAsync(confirmed));
        Assert.Equal(next, (await site.ReloadAsync(person)).Email);

        // Once more, by a click on the link or on the button of a page that was still open: it is done, and not an error.
        Assert.Contains($"You sign in with {next} now.", await browser.ReadAsync(link));
        HttpResponseMessage twice = await SignIn.PostAsync(browser, "/Account", link);
        Assert.Contains($"You sign in with {next} now.", await browser.FollowAsync(twice));

        // For anybody else, and when it is no link at all, it is not good.
        User other = await site.PersonAsync(await site.CompanyAsync("Other"), "other");
        HttpClient stranger = await site.SignedInAsync(other);
        Assert.Contains(AccountService.LinkInvalid, await stranger.ReadAsync(link));
        Assert.DoesNotContain("Mail programs that use", await stranger.ReadAsync("/Account/Email"));   // no mailbox, no mail program
        Assert.Contains(AccountService.LinkInvalid, await browser.ReadAsync("/Account/ConfirmEmail?token=nonsense"));
    }

    [DbFact]
    public async Task An_unconfirmed_address_gets_its_link_from_the_profile()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Confirm"), "confirm");
        await site.ChangeAsync(person, u => u.SetEmail(person.Email, null));
        HttpClient browser = await site.SignedInAsync(person);
        string page = await browser.ReadAsync("/Account");
        Assert.Contains("Not confirmed", page);
        Assert.Contains("Send link", page);

        page = await browser.FollowAsync(await SignIn.PostAsync(browser, "/Account", "/Account?handler=SendLink"));
        Assert.Contains($"Open the link we sent to {person.Email}.", page);
        Assert.Contains("Send again", page);
        Assert.DoesNotContain("Open the link we sent", await browser.ReadAsync("/Account/Email"));   // no other address is on its way

        string link = site.LinkTo(person.Email!);
        await SignIn.PostAsync(browser, link, link);
        Assert.NotNull((await site.ReloadAsync(person)).EmailConfirmedDate);
        Assert.DoesNotContain("Not confirmed", await browser.ReadAsync("/Account"));
    }

    [DbFact]
    public async Task Somebody_of_a_directory_keeps_the_address_and_the_password_it_has()
    {
        Tenant company = await site.CompanyAsync("Directory");
        User person = await site.PersonAsync(company, "directory");
        HttpClient browser = await site.SignedInAsync(person);
        long directory = await site.WorkAsync(async (_, db) =>
        {
            var office = new DirectoryConnection
            {
                TenantId = company.Id, Name = "Office", Host = "ldap.example.test", Port = 389, BaseDn = "dc=example,dc=test",
                UserFilter = "(objectClass=inetOrgPerson)", LoginAttribute = "uid", DisplayNameAttribute = "cn",
            };
            db.DirectoryConnections.Add(office);
            await db.SaveChangesAsync();
            return office.Id;
        });
        await site.ChangeAsync(person, u => u.DirectoryId = directory);

        string page = await browser.ReadAsync("/Account");
        Assert.Equal("Through the directory Office", Fact(page, "Sign-in"));
        Assert.DoesNotContain("href=\"/Account/Email\"", page);
        Assert.Contains(AccountService.EmailFromDirectory, await browser.ReadAsync("/Account/Email"));
        page = await browser.ReadAsync("/Account/Password");
        Assert.Contains("Change your password in the directory Office.", page);
        Assert.DoesNotContain("type=\"password\"", page);
        page = await browser.ReadAsync("/Account/Security");
        Assert.Contains("Your password from the directory Office", page);   // the one that is asked for
        Assert.DoesNotContain("Your MatMail password", page);
    }

    /// <summary>A page from before the update knows the field by another name; it stays open for days in some browsers.</summary>
    [DbFact]
    public async Task A_form_without_the_contact_address_leaves_it_alone()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Contact"), "contact");
        await site.ChangeAsync(person, u => u.ContactEmail = "kept@contact.example");
        HttpClient browser = await site.SignedInAsync(person);

        await SignIn.PostAsync(browser, "/Account", "/Account", new() { ["Input.DisplayName"] = "Contact", ["Input.Email"] = "kept@contact.example", ["Input.Phone"] = "0123" });
        User saved = await site.ReloadAsync(person);
        Assert.Equal(("0123", "kept@contact.example"), (saved.Phone, saved.ContactEmail));

        await SignIn.PostAsync(browser, "/Account", "/Account", new() { ["Input.DisplayName"] = "Contact", ["Input.ContactEmail"] = "" });   // emptied by hand
        Assert.Null((await site.ReloadAsync(person)).ContactEmail);
    }

    /// <summary>The database refuses a value that is too long, and everything typed would be gone: the fields end where the columns end.</summary>
    [DbFact]
    public async Task No_field_of_a_person_takes_more_than_fits()
    {
        string page = await (await site.SignedInAsync(await site.PersonAsync(await site.CompanyAsync("Long"), "long"))).ReadAsync("/Account");
        Dictionary<string, int> columns = await site.WorkAsync((_, db) => Task.FromResult(db.Model.FindEntityType(typeof(User))!.GetProperties()
            .Where(p => p.GetMaxLength() is not null).ToDictionary(p => p.Name, p => p.GetMaxLength()!.Value)));
        string[] shown = [.. Regex.Matches(page, "<input[^>]*name=\"Input\\.(\\w+)\"[^>]*>").Where(m => columns.ContainsKey(m.Groups[1].Value)).Select(m => m.Value).Distinct()];
        Assert.True(shown.Length >= 8, "Only " + shown.Length + " fields found");
        foreach (string field in shown)
        {
            string name = Regex.Match(field, "name=\"Input\\.(\\w+)\"").Groups[1].Value;
            Assert.Contains($"maxlength=\"{columns[name]}\"", field);
        }
    }

    /// <summary>A browser that does not keep to the length, or a script: what was typed stays, and a sentence says what is wrong.</summary>
    [DbFact]
    public async Task A_text_that_is_too_long_is_refused_and_not_an_error_page()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Longer"), "longer");
        HttpClient browser = await site.SignedInAsync(person);
        async Task<string> SaveAsync(string field, string text)
        {
            HttpResponseMessage answer = await SignIn.PostAsync(browser, "/Account", "/Account", new() { ["Input.DisplayName"] = "Longer", ["Input.JobTitle"] = "Joiner", ["Input." + field] = text });
            Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
            return WebUtility.HtmlDecode(await answer.Content.ReadAsStringAsync());
        }

        const string mobile = "0170 1234567 (after six) or 0170 7654321 (weekends only)";
        string page = await SaveAsync("Mobile", mobile);
        Assert.Contains(AccountNames.TextTooLong, page);
        Assert.Contains(mobile, page);
        Assert.Contains("value=\"Joiner\"", page);
        Assert.Contains(UserService.NameTooLong, await SaveAsync("DisplayName", new string('a', 201)));
        Assert.Equal((person.DisplayName, null), ((await site.ReloadAsync(person)).DisplayName, (await site.ReloadAsync(person)).Mobile));
    }

    // ---- what somebody is held at ----------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_new_password_says_how_many_app_passwords_go_on_working_and_leads_to_them()
    {
        const string page = "/Account/Password";
        Regex way = new("<a class=\"mat-btn[^>]*href=\"/Account/Security\"");
        User person = await site.PersonAsync(await site.CompanyAsync("Apps"), "apps");
        HttpClient browser = await site.SignedInAsync(person);
        Dictionary<string, string> Passwords(string old, string wanted) => new() { ["Input.Current"] = old, ["Input.New"] = wanted, ["Input.Repeat"] = wanted };
        Assert.DoesNotMatch(way, await browser.ReadAsync(page));
        string text = await browser.FollowAsync(await SignIn.PostAsync(browser, page, page, Passwords(SitePeople.Password, "Another-Passw0rd!")));
        Assert.Contains("Your password was changed.", text);
        Assert.DoesNotContain("app password", text);

        await site.WorkAsync(async (services, _) =>
        {
            Assert.Null((await services.GetRequiredService<AppPasswordService>().CreateAsync(person, "Phone")).Error);
            return 0;
        });
        text = await browser.FollowAsync(await SignIn.PostAsync(browser, page, page, Passwords("Another-Passw0rd!", "A-Third-Passw0rd!")));
        Assert.Contains("Your password was changed. One app password still works.", text);
        Assert.Matches(way, text);
    }

    [DbFact]
    public async Task A_password_that_has_to_be_changed_is_another_one_and_then_the_way_is_free()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Forced"), "forced");
        await site.ChangeAsync(person, u => u.MustChangePassword = true);
        HttpClient browser = await site.SignedInAsync(person);
        Assert.Contains("You have to choose a new password before you continue.", await browser.ReadAsync("/"));

        Dictionary<string, string> Passwords(string wanted) => new() { ["Input.Current"] = SitePeople.Password, ["Input.New"] = wanted, ["Input.Repeat"] = wanted };
        HttpResponseMessage same = await SignIn.PostAsync(browser, "/Account/Password", "/Account/Password", Passwords(SitePeople.Password));
        Assert.Contains("Choose a password that is not the current one.", WebUtility.HtmlDecode(await same.Content.ReadAsStringAsync()));
        Assert.True((await site.ReloadAsync(person)).MustChangePassword);

        HttpResponseMessage changed = await SignIn.PostAsync(browser, "/Account/Password", "/Account/Password", Passwords("Another-Passw0rd!"));
        Assert.Equal("/", changed.Headers.Location!.OriginalString);   // on to the mail, which is where they were going
        Assert.False((await site.ReloadAsync(person)).MustChangePassword);
    }

    /// <summary>The company that is open demands the second factor, the one the account belongs to does not: the page they are sent to has to say so.</summary>
    [DbFact]
    public async Task A_guest_reads_why_everything_leads_to_the_security_page()
    {
        const string newProgram = "handler=CreateAppPassword";
        Tenant relaxed = await site.CompanyAsync("Relaxed"), strict = await site.CompanyAsync("Strict");
        User guest = await site.PersonAsync(relaxed, "guest"), own = await site.PersonAsync(strict, "own");
        await site.WorkAsync((_, db) => db.Tenants.Where(t => t.Id == strict.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.TwoFactorMode, TwoFactorMode.Everyone)));
        await site.JoinAsync(guest, strict);
        string notice = $"{strict.Name} asks for a code from your phone. Set it up now.", home = $"Back to {relaxed.Name}";

        HttpClient browser = await site.SignedInAsync(guest);
        string page = await browser.ReadAsync("/Account/Security");
        Assert.DoesNotContain("asks for a code from your phone", page);
        Assert.Contains(newProgram, page);

        await SignIn.PostAsync(browser, "/Account", "/Account/SwitchTenant", new() { ["tenantId"] = strict.Id.ToString(CultureInfo.InvariantCulture), ["returnUrl"] = "/Account" });
        page = await browser.ReadAsync("/Account");
        Assert.Contains(notice, page);
        Assert.DoesNotContain(newProgram, page);   // it would be a way around the code

        // the way out stands beside it: at home they need none
        Assert.Contains(home, page);
        HttpResponseMessage left = await PageDriver.SubmitAsync(browser, "/Account/Security", home);
        Assert.Contains($"You are in {relaxed.Name} now.", await browser.FollowAsync(left));
        Assert.DoesNotContain("asks for a code from your phone", await browser.ReadAsync("/Account/Security"));

        // whose own company demands it has nowhere else to go
        browser = site.Browser();
        page = await browser.FollowAsync(await SitePeople.SignInAsync(browser, own));
        Assert.Contains(notice, page);
        Assert.DoesNotContain("Back to ", page);
    }

    /// <summary>Whoever only wanted their mail and had to set up the code first is not left standing on the page with it.</summary>
    [DbFact]
    public async Task After_the_code_everybody_was_held_for_the_page_leads_on()
    {
        const string page = "/Account/Security", on = ">Continue</";
        Tenant strict = await site.CompanyAsync("Strict"), relaxed = await site.CompanyAsync("Relaxed");
        await site.WorkAsync((_, db) => db.Tenants.Where(t => t.Id == strict.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.TwoFactorMode, TwoFactorMode.Everyone)));
        foreach (Tenant company in new[] { strict, relaxed })
        {
            HttpClient browser = site.Browser();
            await SitePeople.SignInAsync(browser, await site.PersonAsync(company, "new"));
            await SignIn.PostAsync(browser, page, page + "?handler=Start", new() { ["Start.Password"] = SitePeople.Password });
            string html = await browser.GetStringAsync(page);
            Assert.DoesNotContain(on, html);
            Assert.True(Base32.TryDecode(Regex.Match(html, "mm-secret\">([^<]+)<").Groups[1].Value.Replace(" ", string.Empty), out byte[] key));

            html = await (await SignIn.PostAsync(browser, page, page + "?handler=Confirm", new() { ["Enrol.Code"] = SitePeople.CodeOf(key) })).Content.ReadAsStringAsync();
            Assert.Contains("Your recovery codes", html);
            Assert.Equal((company.Name, company == strict), (company.Name, html.Contains(on, StringComparison.Ordinal)));   // who did it of their own accord has not come from anywhere
        }
    }

    [DbFact]
    public async Task Signing_in_again_without_MatIdentity_asks_for_the_password_and_the_code()
    {
        const string again = "/Account/Login?again=1&returnUrl=%2FAccount%2FEmail";
        User person = await site.PersonAsync(await site.CompanyAsync("Again"), "again");
        HttpClient browser = await site.SignedInAsync(person);
        Assert.Equal("/Account/Email", (await browser.GetAsync(again)).Headers.Location!.OriginalString);   // nobody there who could ask: where they wanted to go

        byte[] key = await site.EnrolAsync(person);
        browser = site.Browser();
        HttpResponseMessage answer = await SitePeople.SignInAsync(browser, person, again);
        Assert.Equal("/Account/TwoFactor", answer.Headers.Location!.OriginalString);
        answer = await SignIn.PostAsync(browser, "/Account/TwoFactor", "/Account/TwoFactor", new() { ["Input.Code"] = SitePeople.CodeOf(key, 1) });
        Assert.Equal("/Account/Email", answer.Headers.Location!.OriginalString);
    }

    /// <summary>The sign-in page of a company they do not belong to sends them on, with a sentence of its own.</summary>
    [DbFact]
    public async Task A_recovery_code_that_is_gone_is_spoken_of_also_after_the_page_of_another_company()
    {
        User person = await site.PersonAsync(await site.CompanyAsync("Own"), "recovers");
        Tenant foreign = await site.CompanyAsync("Not theirs");
        (_, IReadOnlyList<string> codes) = await site.EnrolWithRecoveryAsync(person);
        HttpClient browser = site.Browser();
        HttpResponseMessage answer = await SitePeople.SignInAsync(browser, person, $"/Account/Login?t={foreign.Slug}&returnUrl=%2FAccount");
        string code = answer.Headers.Location!.OriginalString;

        string page = await browser.FollowAsync(await SignIn.PostAsync(browser, code, code, new() { ["Input.Code"] = codes[0] }));
        Assert.Contains("You signed in with a recovery code. Recovery codes left: 9.", page);
        Assert.Contains($"You do not belong to {foreign.Name}.", page);
    }

    /// <summary>A page of the one company opened while the other is open: "no access" alone leaves somebody who works in both without a clue.</summary>
    [DbFact]
    public async Task No_access_names_the_open_company_to_those_who_have_several()
    {
        Tenant home = await site.CompanyAsync("Office");
        User person = await site.PersonAsync(home, "several");
        HttpClient browser = await site.SignedInAsync(person);
        string page = await browser.ReadAsync("/Admin/Users");
        Assert.Contains("You are not allowed to open this page.", page);
        Assert.DoesNotContain("You have no access in", page);
        Assert.DoesNotContain("href=\"/Account/Companies\"", page);

        await site.JoinAsync(person, await site.CompanyAsync("Second office"));
        page = await browser.ReadAsync("/Admin/Users");
        Assert.Contains($"You have no access in {home.Name}.", page);
        Assert.Contains("href=\"/Account/Companies\"", page);

        // the page alone, without a session: there is nobody to say it to
        Assert.Equal("/Account/Login", (await site.Browser().GetAsync("/Account/AccessDenied")).Headers.Location?.OriginalString);
    }

    // ---- mail programs ---------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_mail_programs_page_says_what_is_true_for_this_person()
    {
        Tenant company = await site.CompanyAsync("Programs");
        User person = await site.PersonAsync(company, "programs", withMailbox: true), without = await site.PersonAsync(company, "without");
        HttpClient browser = await site.SignedInAsync(person);
        Assert.Contains("Mail programs are switched off on this server.", await browser.ReadAsync(Programs));

        var config = site.Services.GetRequiredService<AppConfig>();
        (config.Imap.Enabled, config.Smtp.Enabled) = (true, true);
        try
        {
            // the address of the own mailbox is the one of the account: said once
            string page = await browser.ReadAsync(Programs);
            Assert.Equal(person.Email, Fact(page, "E-mail address and username"));
            Assert.Equal("Your MatMail password", Fact(page, "Password"));
            Assert.DoesNotContain("Create a separate password for each mail program.", await browser.ReadAsync("/Account/Security"));   // the one they have will do
            Assert.Contains($"data-copy=\"{person.Email}\"", page);
            Assert.Contains("Your mail program asks once whether to trust this server.", page);
            Assert.DoesNotContain("Shared mailboxes are in the folder", page);
            Assert.DoesNotContain("Mail programs open your mailboxes in", page);

            // signs in with another address than the one of the mailbox
            await site.ChangeAsync(person, u => u.SetEmail("private@programs.example", DateTime.UtcNow));
            page = await browser.ReadAsync(Programs);
            Assert.Equal((person.Email, "private@programs.example"), (Fact(page, "E-mail address"), Fact(page, "Username")));

            // works in a second company, and has a second factor
            await site.JoinAsync(person, await site.CompanyAsync("Branch"));
            await site.EnrolAsync(person);
            page = await browser.ReadAsync(Programs);
            Assert.Contains($"Mail programs open your mailboxes in {company.Name} only.", page);
            Assert.Equal("An app password", Fact(page, "Password"));
            Assert.Contains("Create app password", page);
            Assert.Contains("href=\"/Account/Security#new-app-password\"", page);
            page = await browser.ReadAsync("/Account/Security");
            Assert.Contains("id=\"new-app-password\"", page);
            Assert.Contains("Create a separate password for each mail program.", page);

            // no mailbox: nothing to type over
            page = await (await site.SignedInAsync(without)).ReadAsync(Programs);
            Assert.Contains($"You have no mailbox in {company.Name} yet.", page);
            Assert.DoesNotContain("Incoming (IMAP)", page);
        }
        finally
        {
            (config.Imap.Enabled, config.Smtp.Enabled) = (false, false);
        }
    }

    // ---- save, teach -----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_pages_save_the_account_while_another_company_is_open()
    {
        HttpClient admin = site.Browser();
        await SignIn.LocalAsync(admin, "/Account/Login");
        long second;
        using (IServiceScope scope = SystemScope())
        {
            second = (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Second", null)).Tenant!.Id;
        }

        await SignIn.PostAsync(admin, "/Account", "/Account/SwitchTenant", new() { ["tenantId"] = second.ToString(CultureInfo.InvariantCulture), ["returnUrl"] = "/Account" });
        Assert.Contains("as a platform administrator", await admin.GetStringAsync("/Admin"));

        async Task SavesAsync(string page, string target, HttpStatusCode expected, Dictionary<string, string> fields)
            => Assert.Equal((target, expected), (target, (await SignIn.PostAsync(admin, page, target, fields)).StatusCode));

        await SavesAsync("/Account", "/Account", HttpStatusCode.Redirect, new() { ["Input.DisplayName"] = "Ada Admin", ["Input.LastName"] = "Admin" });
        await SavesAsync("/Account", "/Account", HttpStatusCode.OK, new() { ["Input.DisplayName"] = "Nobody", ["Input.ContactEmail"] = "no address" });
        await SavesAsync("/Account/Appearance", "/Account/Appearance", HttpStatusCode.Redirect, new() { ["Input.Mode"] = "light", ["Input.Density"] = "compact" });
        await SavesAsync("/Account", "/Account/Appearance?handler=Mode", HttpStatusCode.OK, new() { ["theme"] = "dark" });
        await SavesAsync("/Account", "/Account/Appearance?handler=Mode", HttpStatusCode.BadRequest, new() { ["theme"] = "nonsense" });
        await SavesAsync("/Account", "/Account/Language", HttpStatusCode.Redirect, new() { ["culture"] = "en-US" });
        User user = await AdminAsync();
        Assert.Equal(("Ada Admin", "Admin", "dark", "compact", "en-US"), (user.DisplayName, user.LastName, user.ThemeMode, user.Density, user.Culture));

        // the password, back and forth: the other tests of this factory sign in with the first one
        const string next = "Another-Passw0rd!";
        Dictionary<string, string> Passwords(string current, string wanted, string? repeat = null)
            => new() { ["Input.Current"] = current, ["Input.New"] = wanted, ["Input.Repeat"] = repeat ?? wanted };
        await SavesAsync("/Account/Password", "/Account/Password", HttpStatusCode.OK, Passwords("wrong-password", next));
        await SavesAsync("/Account/Password", "/Account/Password", HttpStatusCode.OK, Passwords(PlatformFactory.AdminPassword, next, "Something-else1"));
        await SavesAsync("/Account/Password", "/Account/Password", HttpStatusCode.Redirect, Passwords(PlatformFactory.AdminPassword, next));
        await SavesAsync("/Account/Password", "/Account/Password", HttpStatusCode.Redirect, Passwords(next, PlatformFactory.AdminPassword));

        // the sessions: another browser of the same person ends, this one stays
        HttpClient other = site.Browser();
        await SignIn.LocalAsync(other, "/Account/Login");
        Assert.Equal(HttpStatusCode.OK, (await other.GetAsync("/Account/Sessions")).StatusCode);
        await SavesAsync("/Account/Sessions", "/Account/Sessions?handler=RevokeOthers", HttpStatusCode.Redirect, []);
        Assert.Equal(HttpStatusCode.Redirect, (await other.GetAsync("/Account/Sessions")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Account/Sessions")).StatusCode);

        // the second factor starts from here, too
        await SavesAsync("/Account/Security", "/Account/Security?handler=Start", HttpStatusCode.OK, new() { ["Start.Password"] = "wrong-password" });
        await SavesAsync("/Account/Security", "/Account/Security?handler=Start", HttpStatusCode.Redirect, new() { ["Start.Password"] = PlatformFactory.AdminPassword });
        const string focused = "<input[^>]*autofocus[^>]*name=\"Enrol\\.Code\"|<input[^>]*name=\"Enrol\\.Code\"[^>]*autofocus";
        Assert.DoesNotMatch(focused, await admin.ReadAsync("/Account/Security"));   // a phone would open below the first step
        HttpResponseMessage wrong = await SignIn.PostAsync(admin, "/Account/Security", "/Account/Security?handler=Confirm", new() { ["Enrol.Code"] = "000000" });
        Assert.Matches(focused, await wrong.Content.ReadAsStringAsync());
        await SavesAsync("/Account/Security", "/Account/Security?handler=Cancel", HttpStatusCode.Redirect, []);
    }

    [DbFact]
    public async Task Only_the_pages_a_platform_administrator_opens_teach_the_address_of_links()
    {
        var addresses = site.Services.GetRequiredService<WebAddress>();
        using (IServiceScope scope = SystemScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserService>();
            long home = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Tenants.OrderBy(t => t.Id).Select(t => t.Id).FirstAsync();
            Assert.Null((await users.CreateAsync(new UserInput { Username = "plain", DisplayName = "Plain", Password = PlatformFactory.AdminPassword, CreateMailbox = false }, home)).Error);
        }

        async Task<HttpClient> SignedInAsync(string name)
        {
            HttpClient browser = site.Browser();
            await SignIn.PostAsync(browser, "/Account/Login", "/Account/Login", new() { ["Input.LoginName"] = name, ["Input.Password"] = PlatformFactory.AdminPassword });
            return browser;
        }

        HttpClient plain = await SignedInAsync("plain");
        plain.DefaultRequestHeaders.Host = "evil.example.org";
        Assert.Equal(HttpStatusCode.OK, (await plain.GetAsync("/Account")).StatusCode);
        HttpClient stranger = site.Browser();
        stranger.DefaultRequestHeaders.Host = "evil.example.org";
        await stranger.GetAsync("/Account/Login");
        Assert.DoesNotContain("evil", await addresses.ForLinksAsync());

        HttpClient admin = await SignedInAsync(PlatformFactory.AdminUser);
        admin.DefaultRequestHeaders.Host = "file.example.org";
        await admin.GetAsync("/healthz");                             // no page
        using (IServiceScope scope = SystemScope())
        {
            Assert.DoesNotContain("file", await SystemSettings.GetAsync(scope.ServiceProvider.GetRequiredService<MatMailDbContext>(), SystemSettings.WebAddresses) ?? string.Empty);
        }

        admin.DefaultRequestHeaders.Host = "mail.example.org";
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync("/Account")).StatusCode);
        Assert.Equal("http://mail.example.org", await addresses.ForLinksAsync());
    }

    private IServiceScope SystemScope()
    {
        IServiceScope scope = site.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return scope;
    }

    private async Task<User> AdminAsync()
    {
        using IServiceScope scope = SystemScope();
        return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.AsNoTracking().SingleAsync(u => u.Username == PlatformFactory.AdminUser);
    }

    private static Dictionary<string, string> Address(string address, string password = SitePeople.Password) => new() { ["Input.Email"] = address, ["Proof.Password"] = password };

    /// <summary>The value that stands next to a word in a list of facts.</summary>
    private static string Fact(string page, string word)
    {
        Match row = Regex.Match(page, $"<dt>{Regex.Escape(word)}</dt>\\s*<dd>\\s*<span class=\"mm-account__value\">(.*?)</span>", RegexOptions.Singleline);
        Assert.True(row.Success, $"No \"{word}\" on the page");
        return Regex.Replace(row.Groups[1].Value, "<[^>]+>", string.Empty).Trim();
    }
}

/// <summary>An installation nobody has set up: the first page there is.</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class SetupPageTests(EmptySiteFactory site) : IClassFixture<EmptySiteFactory>
{
    [DbFact]
    public async Task Whoever_sets_it_up_ends_in_the_administration_with_or_without_a_mailbox()
    {
        HttpClient browser = site.Browser();
        string page = await browser.ReadAsync("/");
        Assert.Contains("Create your account.", page);
        Assert.DoesNotContain("tenant", Regex.Replace(page, "<[^>]+>", string.Empty), StringComparison.OrdinalIgnoreCase);
        string company = Regex.Match(page, "<input[^>]*name=\"Input\\.TenantName\"[^>]*>").Value;
        Assert.NotEmpty(company);
        Assert.DoesNotMatch("value=\"[^\"]", company);   // no company is put into their mouth

        var fields = new Dictionary<string, string>
        {
            ["Input.DisplayName"] = "Ada Admin", ["Input.Email"] = "ada@first.example", ["Input.Password"] = SitePeople.Password, ["Input.PasswordRepeat"] = SitePeople.Password,
            ["Input.TenantName"] = "", ["Input.CreateMailbox"] = "false",
        };
        HttpResponseMessage refused = await SignIn.PostAsync(browser, "/Account/Setup", "/Account/Setup", fields);
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);

        fields["Input.TenantName"] = "Family";
        HttpResponseMessage created = await SignIn.PostAsync(browser, "/Account/Setup", "/Account/Setup", fields);
        Assert.Equal("/Admin", created.Headers.Location?.OriginalString);
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/Admin")).StatusCode);
        Assert.Contains("ada@first.example", await browser.ReadAsync("/Account"));
        Assert.Equal(0, await site.WorkAsync((_, db) => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.Type != MailboxType.Unassigned)));
    }
}

/// <summary>The whole application without anybody in it.</summary>
public sealed class EmptySiteFactory : PlatformFactory
{
    public EmptySiteFactory() => Environment.SetEnvironmentVariable("MATMAIL_ADMIN_USER", null);
}

/// <summary>The whole application; what it sends to other servers arrives at one of the test.</summary>
public sealed partial class MailingSiteFactory : PlatformFactory
{
    private readonly SmtpSink _outside = SmtpSink.Start();

    /// <summary>The page the last link to this address leads to.</summary>
    public string LinkTo(string address)
    {
        MimeMessage mail = _outside.Messages.Select(m => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(m.Data)))).Last(m => m.To.Mailboxes.Single().Address == address);
        return LinkRegex().Match(mail.TextBody!).Groups[1].Value;
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureTestServices(services => services.AddScoped(sp => new SystemMail(
            sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<AppConfig>(), new Here(), sp.GetRequiredService<ILogger<SystemMail>>(),
            new OutboundWorkerOptions { DirectPort = _outside.Port, DirectTimeout = TimeSpan.FromSeconds(10) })));
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        _outside.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    [GeneratedRegex(@"https?://[^/\s]+(/Account/ConfirmEmail\?token=\S+)")]
    private static partial Regex LinkRegex();

    private sealed class Here : IMxResolver
    {
        public Task<MxLookup> ResolveAsync(string domain, CancellationToken cancel) => Task.FromResult(new MxLookup(["127.0.0.1"]));
    }
}
