using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// Where am I, where else may I go, and which mailboxes do I see: the company under the logo, its popup, the bar in a foreign company, and the page
/// "Companies and mailboxes" with its invitations. Every test has people and companies of its own.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed partial class CompanySwitchTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    private const string Page = "/Account/Companies";
    private const string Switch = "id=\"company-switch\"";
    private const string Line = "class=\"mat-switcher mm-company\"";
    private const string Popup = "id=\"company-menu\"";
    private const string Bar = "class=\"mm-company-bar\"";

    // ---- the company in the shell ----------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task One_company_is_a_line_several_are_a_switcher()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "ann");
        HttpClient browser = await SignedInAsync(person);

        string html = await browser.GetStringAsync("/Account");
        Assert.Contains(Line, html);
        Assert.DoesNotContain(Switch, html);
        Assert.DoesNotContain(Popup, html);
        Assert.DoesNotContain("mm-topbar-company", html);
        Assert.Contains(await NameAsync(north), html);

        // a second company: the same place is a button now, and its popup holds both, the open one marked
        await JoinAsync(person, south);
        html = await browser.GetStringAsync("/Account");
        Assert.Contains(Switch, html);
        Assert.DoesNotContain(Line, html);
        Assert.Equal([(north, true), (south, false)], Choices(html));
        Assert.Equal(1, Regex.Count(html, Popup));
        Assert.Contains("mm-topbar-company", html);
        Assert.DoesNotContain("All companies", html);   // the platform is for its administrators

        // changing it keeps the page of the own account and marks the other one
        HttpResponseMessage switched = await SwitchAsync(browser, "/Account", south, "/Account");
        Assert.Equal("/Account", switched.Headers.Location!.OriginalString);
        html = await browser.GetStringAsync("/Account");
        Assert.Contains($"You are in {await NameAsync(south)} now.", html);
        Assert.Equal([(north, false), (south, true)], Choices(html));
        Assert.EndsWith($" · {await NameAsync(south)}", WebUtility.HtmlDecode(Between(html, "<title>", "</title>")));
    }

    [DbFact]
    public async Task An_open_invitation_makes_the_line_a_switcher_with_a_number()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "bea");
        HttpClient browser = await SignedInAsync(person);
        Assert.Contains(Line, await browser.GetStringAsync("/Account"));

        await InviteAsync(south, person.Email!);
        string html = await browser.GetStringAsync("/Account");
        Assert.Contains(Switch, html);
        Assert.Contains("Open invitations: 1", html);
        Assert.Equal([(north, true)], Choices(html));   // invited is not in it yet
    }

    [DbFact]
    public async Task The_bar_is_on_every_page_of_a_foreign_company_also_in_the_mail()
    {
        long foreign = await CompanyAsync("Foreign");
        HttpClient admin = site.Browser();
        await SignIn.LocalAsync(admin, "/Account/Login");
        foreach (string page in new[] { "/Mail", "/Admin", "/Account", Page })
        {
            Assert.DoesNotContain(Bar, await admin.GetStringAsync(page));
        }

        await SwitchAsync(admin, "/Account", foreign, "/Admin");
        long home = await HomeAsync();
        foreach ((string page, string back) in new[] { ("/Mail", "/Mail"), ("/Admin", "/Platform/Tenants"), ("/Admin/Domains", "/Platform/Tenants"), ("/Account", "/Platform/Tenants"), (Page, "/Platform/Tenants") })
        {
            string html = await admin.GetStringAsync(page);
            string bar = Between(html, Bar, "</form>");
            Assert.Contains($"You are in <strong>{await NameAsync(foreign)}</strong> as a platform administrator.", bar);
            Assert.Equal((page, home.ToString(CultureInfo.InvariantCulture), back), (page, Field(bar, "tenantId"), Field(bar, "returnUrl")));
            Assert.Equal(foreign, Choices(html)[0].Id);   // the popup names it first, marked, although they do not belong to it
            Assert.True(Choices(html)[0].IsOpen);
        }

        // the platform is about all companies: no bar, and none of them is marked
        string platform = await admin.GetStringAsync("/Platform");
        Assert.DoesNotContain(Bar, platform);
        Assert.All(Choices(platform), c => Assert.False(c.IsOpen));
        Assert.Contains("aria-current=\"page\"", Between(platform, Popup, "</body>"));

        // the button of the bar leads home and to the list of all companies
        HttpResponseMessage back2 = await SwitchAsync(admin, "/Admin", home, "/Platform/Tenants");
        Assert.Equal("/Platform/Tenants", back2.Headers.Location!.OriginalString);
        Assert.DoesNotContain(Bar, await admin.GetStringAsync("/Admin"));
    }

    [DbFact]
    public async Task A_name_full_of_markup_is_text_in_line_switcher_popup_and_bar()
    {
        const string evil = "<b>Nord</b> & \"Süd\" <script>alert(1)</script>";
        long marked = await CompanyAsync(evil, exact: true);
        User person = await PersonAsync(marked, "cem");
        HttpClient browser = await SignedInAsync(person);

        async Task HoldsAsTextAsync(HttpClient who, string page, string start, string end)
        {
            string html = await who.GetStringAsync(page);
            Assert.DoesNotContain("<b>Nord", html);
            Assert.DoesNotContain("<script>alert(1)", html);
            Assert.Contains(evil, WebUtility.HtmlDecode(Between(html, start, end)));
        }

        await HoldsAsTextAsync(browser, "/Account", Line, "</a>");
        await HoldsAsTextAsync(browser, Page, "mm-company-card", "</section>");
        await JoinAsync(person, await CompanyAsync("Second"));
        await HoldsAsTextAsync(browser, "/Account", Switch, "</button>");
        await HoldsAsTextAsync(browser, "/Account", Popup, "</form>");
        await HoldsAsTextAsync(browser, "/Account", "mm-topbar-company", "</button>");

        HttpClient admin = site.Browser();
        await SignIn.LocalAsync(admin, "/Account/Login");
        await SwitchAsync(admin, "/Account", marked, "/Admin");
        await HoldsAsTextAsync(admin, "/Admin", Bar, "</form>");
        await HoldsAsTextAsync(admin, "/Mail", Bar, "</form>");
    }

    [DbFact]
    public async Task A_refused_switch_says_so_and_changes_nothing()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        HttpClient browser = await SignedInAsync(await PersonAsync(north, "dan"));

        HttpResponseMessage answer = await SwitchAsync(browser, "/Account", south, "/Account");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        string html = await browser.GetStringAsync("/Account");
        Assert.Contains("This company cannot be opened.", html);
        Assert.DoesNotContain(await NameAsync(south), html);
        Assert.Contains($"data-company=\"{north}\"", html);
    }

    [Theory]
    [InlineData("/Mail", "/Mail")]
    [InlineData("/Mail/Print/17", "/Mail")]
    [InlineData("/Account", "/Account")]
    [InlineData("/Account/Companies", "/Account/Companies")]
    [InlineData("/account/rules/edit", "/Account/Rules")]
    [InlineData("/Admin/Users/Edit", "/Admin")]
    [InlineData("/Platform/Tenants", "/Mail")]
    [InlineData("/Accounting", "/Mail")]
    [InlineData("/", "/Mail")]
    public void A_change_leads_to_a_page_that_exists_in_the_other_company_too(string page, string target)
        => Assert.Equal(target, ShellCompanies.ReturnUrlFrom(page));

    // ---- the page "Companies and mailboxes" ------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_page_says_which_mailboxes_somebody_sees_in_every_company_and_why()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User giver = await PersonAsync(north, "giver"), person = await PersonAsync(north, "eva");
        await JoinAsync(person, south);
        long own = await MailboxAsync(north, "Own box", MailboxType.Personal, person.Id);
        long given = await MailboxAsync(north, "Given box", MailboxType.Shared, null);
        long abroad = await MailboxAsync(south, "Box abroad", MailboxType.Shared, null);
        long hidden = await MailboxAsync(south, "Hidden box", MailboxType.Shared, null);
        await GiveAsync(north, given, person.Id, MailboxAccess.Send, giver.Id);
        await GiveAsync(south, abroad, person.Id, MailboxAccess.Read, null);

        HttpClient browser = await SignedInAsync(person);
        string html = await browser.GetStringAsync(Page);
        string here = Card(html, await NameAsync(north)), there = Card(html, await NameAsync(south));

        Assert.Contains($"<a href=\"/Mail#mailbox={own}\">Own box</a>", here);
        Assert.Contains("Your own mailbox", here);
        Assert.Contains($"<a href=\"/Mail#mailbox={given}\">Given box</a>", here);
        Assert.Contains($"By {giver.DisplayName}, since ", here);
        Assert.Contains("Current", here);
        Assert.Contains("Open mail", here);
        Assert.DoesNotContain("handler=Leave", here);          // nobody leaves their home

        Assert.Equal($"/Mail#mailbox={abroad}", Field(there, "returnUrl"));   // opens the company first
        Assert.Contains("Box abroad", there);
        Assert.Contains("Guest", there);
        Assert.Contains("handler=Leave", there);
        Assert.DoesNotContain("Hidden box", html);
        Assert.Contains($"Mail programs open your mailboxes in {await NameAsync(north)} only.", html);
        Assert.True(hidden > 0);

        // somebody without a mailbox reads that, and the note about mail programs is for people with several companies
        string empty = await (await SignedInAsync(await PersonAsync(north, "fred"))).GetStringAsync(Page);
        Assert.Contains("You have no mailbox here yet.", empty);
        Assert.DoesNotContain("Mail programs open", empty);
        Assert.DoesNotContain("Open mail", empty);
    }

    [DbFact]
    public async Task An_invitation_is_accepted_or_declined_there_and_only_by_whom_it_is_for()
    {
        (long north, long south, long west) = (await CompanyAsync("North"), await CompanyAsync("South"), await CompanyAsync("West"));
        User person = await PersonAsync(north, "gus"), other = await PersonAsync(north, "hal");
        long invitation = await InviteAsync(south, person.Email!), unwanted = await InviteAsync(west, person.Email!), foreign = await InviteAsync(south, other.Email!);
        HttpClient browser = await SignedInAsync(person);

        string html = await browser.GetStringAsync(Page);
        Assert.Contains($"{await NameAsync(south)} has invited you.", html);
        Assert.Equal(2, Regex.Count(html, "handler=Accept"));
        Assert.DoesNotContain($"value=\"{foreign}\"", html);

        // the invitation of somebody else and one that does not exist get the same answer, and nothing happens
        foreach (long id in new[] { foreign, 999_999 })
        {
            foreach (string handler in new[] { "Accept", "Decline" })
            {
                await PostAsync(browser, handler, "id", id);
                Assert.Contains("The invitation does not exist or is no longer valid.", await browser.GetStringAsync(Page));
            }
        }

        Assert.Equal(InvitationState.Open, await StateAsync(foreign));
        Assert.False(await BelongsAsync(person, south));

        await PostAsync(browser, "Decline", "id", unwanted);
        html = await browser.GetStringAsync(Page);
        Assert.Contains("The invitation was declined.", html);
        Assert.Equal((InvitationState.Declined, false), (await StateAsync(unwanted), await BelongsAsync(person, west)));

        await PostAsync(browser, "Accept", "id", invitation);
        html = await browser.GetStringAsync(Page);
        string news = Between(html, "mat-alert--success", "</form>");
        Assert.Contains($"You belong to {await NameAsync(south)} now.", news);
        Assert.Equal(south.ToString(CultureInfo.InvariantCulture), Field(news, "tenantId"));   // the way in stands beside the news
        Assert.Equal((InvitationState.Accepted, true), (await StateAsync(invitation), await BelongsAsync(person, south)));
        Assert.DoesNotContain("mat-alert--success", await browser.GetStringAsync(Page));   // news once
    }

    [DbFact]
    public async Task An_address_nobody_confirmed_shows_no_invitation_but_how_to_get_there()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "ida", confirmed: false);
        await InviteAsync(south, person.Email!);
        HttpClient browser = await SignedInAsync(person);

        string html = await browser.GetStringAsync(Page);
        Assert.Contains("Confirm your e-mail address to see invitations for it.", html);
        Assert.Contains("handler=SendLink", html);
        Assert.DoesNotContain(await NameAsync(south), html);

        string confirmed = await (await SignedInAsync(await PersonAsync(north, "jon"))).GetStringAsync(Page);
        Assert.DoesNotContain("handler=SendLink", confirmed);
    }

    [DbFact]
    public async Task Somebody_leaves_a_company_they_are_a_guest_of_but_not_their_home()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "kim");
        await JoinAsync(person, south);
        HttpClient browser = await SignedInAsync(person);

        await PostAsync(browser, "Leave", "tenantId", north);
        string html = await browser.GetStringAsync(Page);
        Assert.DoesNotContain("You left", html);
        Assert.Contains(await NameAsync(north), html);
        Assert.True(await BelongsAsync(person, south));

        await PostAsync(browser, "Leave", "tenantId", south);
        html = await browser.GetStringAsync(Page);
        Assert.Contains($"You left {await NameAsync(south)}.", html);
        Assert.DoesNotContain(">" + await NameAsync(south) + "<", html);
        Assert.Contains(Line, html);   // one company is left: a line again
        Assert.False(await BelongsAsync(person, south));
    }

    [DbFact]
    public async Task Only_a_platform_administrator_adds_themselves_and_only_to_the_company_they_have_open()
    {
        long foreign = await CompanyAsync("Foreign");
        HttpClient admin = site.Browser();
        await SignIn.LocalAsync(admin, "/Account/Login");
        Assert.DoesNotContain("handler=AddMe", await admin.GetStringAsync(Page));   // at home there is nothing to add

        await SwitchAsync(admin, "/Account", foreign, Page);
        string html = await admin.GetStringAsync(Page);
        string card = Card(html, await NameAsync(foreign));
        Assert.True(html.IndexOf(await NameAsync(foreign), html.IndexOf("mm-company-card", StringComparison.Ordinal), StringComparison.Ordinal) < html.LastIndexOf("mm-company-card", StringComparison.Ordinal));   // first
        Assert.Contains("As platform administrator", card);
        Assert.Contains("handler=AddMe", card);
        Assert.DoesNotContain("Guest", card);
        Assert.DoesNotContain("handler=Leave", card);

        await PostAsync(admin, "AddMe");
        html = await admin.GetStringAsync(Page);
        Assert.Contains($"You belong to {await NameAsync(foreign)} now.", html);
        Assert.DoesNotContain(Bar, html);
        Assert.Contains("Guest", Card(html, await NameAsync(foreign)));

        // somebody else posts the same: refused
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "lea");
        HttpClient browser = await SignedInAsync(person);
        await PostAsync(browser, "AddMe");
        Assert.Contains("You are not allowed to do this.", await browser.GetStringAsync(Page));
        Assert.False(await BelongsAsync(person, south));
    }

    [DbFact]
    public async Task Without_a_sign_in_the_page_leads_to_the_sign_in()
    {
        HttpResponseMessage answer = await site.Browser().GetAsync(Page);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Contains("/Account/Login", answer.Headers.Location!.OriginalString);
    }

    // ---- what the tests stand on -----------------------------------------------------------------------------------------------------------

    private async Task<T> WorkAsync<T>(Func<IServiceProvider, MatMailDbContext, Task<T>> work)
    {
        using IServiceScope scope = site.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<MatMailDbContext>());
    }

    private Task<long> CompanyAsync(string name, bool exact = false) => WorkAsync(async (services, _) =>
    {
        (Tenant? company, string? error) = await services.GetRequiredService<TenantService>().CreateAsync(exact ? name : $"{name} {Guid.NewGuid().ToString("N")[..8]}", null);
        Assert.Null(error);
        return company!.Id;
    });

    private Task<string> NameAsync(long company) => WorkAsync((_, db) => db.Tenants.Where(t => t.Id == company).Select(t => t.Name).SingleAsync());

    private Task<long> HomeAsync() => WorkAsync((_, db) => db.Users.IgnoreQueryFilters().Where(u => u.Username == PlatformFactory.AdminUser).Select(u => u.TenantId).SingleAsync());

    private Task<User> PersonAsync(long home, string name, bool confirmed = true) => WorkAsync(async (services, db) =>
    {
        string username = $"{name}-{Guid.NewGuid().ToString("N")[..8]}";
        (User? user, string? error) = await services.GetRequiredService<UserService>().CreateAsync(
            new UserInput { Username = username, DisplayName = username, Password = PlatformFactory.AdminPassword, RoleIds = [await RoleAsync(db, home)], CreateMailbox = false }, home);
        Assert.Null(error);
        user!.SetEmail(username + "@example.org", confirmed ? DateTime.UtcNow : null);
        await db.SaveChangesAsync();
        return user;
    });

    private static Task<long> RoleAsync(MatMailDbContext db, long company)
        => db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == company && r.Name == TenantService.UserRoleName).Select(r => r.Id).SingleAsync();

    private Task<int> JoinAsync(User person, long company) => WorkAsync(async (services, db) =>
    {
        db.TenantMemberships.Add(new TenantMembership { TenantId = company, UserId = person.Id });
        db.UserRoles.Add(new UserRole { UserId = person.Id, RoleId = await RoleAsync(db, company) });
        int saved = await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().InvalidateUser(person.Id);
        return saved;
    });

    private Task<long> InviteAsync(long company, string address) => WorkAsync(async (services, db) =>
    {
        var invitation = new TenantInvitation { TenantId = company, Identifier = address, RoleIds = [await RoleAsync(db, company)], ExpiresDate = DateTime.UtcNow.AddDays(7) };
        db.TenantInvitations.Add(invitation);
        await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().Clear();
        return invitation.Id;
    });

    private Task<InvitationState> StateAsync(long invitation)
        => WorkAsync((_, db) => db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == invitation).Select(i => i.State).SingleAsync());

    private Task<bool> BelongsAsync(User person, long company)
        => WorkAsync((_, db) => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == company && m.UserId == person.Id));

    private Task<long> MailboxAsync(long company, string name, MailboxType type, long? owner)
        => WorkAsync(async (services, _) => (await services.GetRequiredService<MailboxService>().CreateMailboxAsync(name, type, owner, company)).Id);

    private Task<int> GiveAsync(long company, long mailbox, long person, MailboxAccess access, long? giver) => WorkAsync(async (_, db) =>
    {
        var given = new MailboxPermission { TenantId = company, MailboxId = mailbox, UserId = person, Access = access };
        db.MailboxPermissions.Add(given);
        await db.SaveChangesAsync();
        return await db.MailboxPermissions.IgnoreQueryFilters().Where(p => p.Id == given.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.CreateUserId, giver));
    });

    private async Task<HttpClient> SignedInAsync(User person)
    {
        HttpClient browser = site.Browser();
        HttpResponseMessage answer = await SignIn.PostAsync(browser, "/Account/Login", "/Account/Login", new()
        {
            ["Input.LoginName"] = person.Username!,
            ["Input.Password"] = PlatformFactory.AdminPassword,
        });
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return browser;
    }

    private static Task<HttpResponseMessage> SwitchAsync(HttpClient browser, string page, long company, string returnUrl)
        => SignIn.PostAsync(browser, page, "/Account/SwitchTenant", new() { ["tenantId"] = company.ToString(CultureInfo.InvariantCulture), ["returnUrl"] = returnUrl });

    private static async Task PostAsync(HttpClient browser, string handler, string? field = null, long value = 0)
    {
        Dictionary<string, string> fields = field is null ? [] : new() { [field] = value.ToString(CultureInfo.InvariantCulture) };
        HttpResponseMessage answer = await SignIn.PostAsync(browser, "/Account", $"{Page}?handler={handler}", fields);
        Assert.Equal((handler, HttpStatusCode.Redirect), (handler, answer.StatusCode));
        Assert.Equal(Page, answer.Headers.Location!.OriginalString);
    }

    /// <summary>The companies of the popup, and which one is marked.</summary>
    private static List<(long Id, bool IsOpen)> Choices(string html)
        => ChoiceRegex().Matches(Between(html, Popup, "</body>")).Select(m => (long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value == "true")).ToList();

    private static string Card(string html, string name)
        => html.Split("<section class=\"mat-card mm-company-card\">").Skip(1).Single(c => c.Contains($">{name}</h2>")).Split("</section>")[0];

    private static string Field(string html, string name) => WebUtility.HtmlDecode(Regex.Match(html, $"name=\"{name}\" value=\"([^\"]*)\"").Groups[1].Value);

    private static string Between(string html, string start, string end)
    {
        int from = html.IndexOf(start, StringComparison.Ordinal);
        Assert.True(from >= 0, $"The page has no {start}");
        return html[from..html.IndexOf(end, from, StringComparison.Ordinal)];
    }

    [GeneratedRegex("name=\"tenantId\" value=\"(\\d+)\".*?aria-checked=\"(true|false)\"", RegexOptions.Singleline)]
    private static partial Regex ChoiceRegex();
}
