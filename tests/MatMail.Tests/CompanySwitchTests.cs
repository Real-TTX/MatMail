using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using MatMail.Controls;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Infrastructure;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.RazorPages.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// Who am I, where am I, where else may I go, and which mailboxes do I see: the person and the company in the shell, the popup, the bar in a foreign company,
/// what changes the company of a session and what a form of before still does, and the page "Companies and mailboxes" with its invitations. Every test has
/// people and companies of its own.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed partial class CompanySwitchTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    private const string Page = "/Account/Companies";
    private const string Switch = "id=\"nav-switch\"";
    private const string Line = "class=\"mat-switcher mm-company\"";
    private const string Popup = "id=\"nav-switch-menu\"";
    private const string Group = "id=\"nav-switch-companies\"";
    private const string Bar = "class=\"mm-company-bar\"";

    // ---- the company in the shell ----------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_company_stands_in_the_switcher_of_the_menu_and_several_are_a_choice_in_its_popup()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "ann");
        HttpClient browser = await SignedInAsync(person);

        // one company: its name stands above the area, and the popup has the areas alone
        string html = await browser.GetStringAsync("/Account");
        Assert.Equal((await NameAsync(north), "My account"), Place(html));
        Assert.Equal(["mail", "account"], Areas(html));
        Assert.DoesNotContain(Group, html);
        Assert.DoesNotContain("mm-topbar-company", html);

        // a second company: the same popup holds both, the open one marked, and the company in the top bar opens it as well
        await JoinAsync(person, south);
        html = await browser.GetStringAsync("/Account");
        Assert.Equal((await NameAsync(north), "My account"), Place(html));
        Assert.Equal([(north, true), (south, false)], Choices(html));
        Assert.Equal((1, 1, 2), (Regex.Count(html, Switch), Regex.Count(html, Popup), Regex.Count(html, "data-menu-toggle=\"nav-switch-menu\"")));
        Assert.Contains("mm-topbar-company", html);
        Assert.DoesNotContain("All companies", html);   // the platform is for its administrators

        // changing it keeps the page of the own account and marks the other one
        HttpResponseMessage switched = await SwitchAsync(browser, "/Account", south, "/Account");
        Assert.Equal("/Account", switched.Headers.Location!.OriginalString);
        html = await browser.GetStringAsync("/Account");
        Assert.Contains($"You are in {await NameAsync(south)} now.", html);
        Assert.Equal((await NameAsync(south), "My account"), Place(html));
        Assert.Equal([(north, false), (south, true)], Choices(html));
        Assert.EndsWith($" · {await NameAsync(south)}", WebUtility.HtmlDecode(Between(html, "<title>", "</title>")));
    }

    /// <summary>The companies stand between the own areas and what somebody administers; without anything to choose the company is a line.</summary>
    [DbFact]
    public async Task The_popup_has_the_areas_then_the_companies_then_the_administration()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User boss = await PersonAsync(north, "boss", administrator: true), idle = await PersonAsync(north, "ida");
        await JoinAsync(boss, south);
        string html = await (await SignedInAsync(boss)).GetStringAsync("/Admin");
        Assert.Equal(["mail", "account", "admin"], Areas(html));
        Assert.InRange(html.IndexOf(Group, StringComparison.Ordinal), html.IndexOf("data-nav-set=\"account\"", StringComparison.Ordinal), html.IndexOf("data-nav-set=\"admin\"", StringComparison.Ordinal));
        Assert.Contains("aria-expanded=\"true\" aria-controls=\"nav-switch-companies\"", html);   // a few are seen at once
        Assert.DoesNotContain("hidden", Between(html, Group, ">"));

        // no right to use mail and one company: one area, nothing to choose
        await WithoutRolesAsync(idle, north);
        HttpClient browser = await SignedInAsync(idle);
        html = await browser.GetStringAsync("/Account");
        Assert.Contains(await NameAsync(north), Between(html, Line, "</a>"));
        Assert.DoesNotContain(Switch, html);
        Assert.DoesNotContain(Popup, html);

        // still one area, but several companies: the switcher is there for them; many of them wait behind their entry
        await JoinAsync(idle, south);
        html = await browser.GetStringAsync("/Account");
        Assert.DoesNotContain(Line, html);
        Assert.Equal((await NameAsync(north), "My account"), Place(html));
        Assert.Equal([(north, true), (south, false)], Choices(html));
        for (int more = 2; more <= ShellCompanies.ShownAtOnce; more++)
        {
            await JoinAsync(idle, await CompanyAsync("More"));
        }

        html = await browser.GetStringAsync("/Account");
        Assert.Equal(ShellCompanies.ShownAtOnce + 1, Choices(html).Count);
        Assert.Contains("aria-expanded=\"false\" aria-controls=\"nav-switch-companies\"", html);
        Assert.Contains("hidden", Between(html, Group, ">"));
    }

    /// <summary>The person is told by the address they sign in with, a company in the popup by the address there, else by what somebody is there.</summary>
    [DbFact]
    public async Task Below_the_person_stands_the_address_and_below_a_company_what_tells_it_apart()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "ann"), nameless = await PersonAsync(north, "ned", email: false);

        // the address is with the person, the role stands in their menu, and the switcher says the name of the company and no more
        HttpClient browser = await SignedInAsync(person);
        string html = await browser.GetStringAsync("/Account");
        Assert.Equal(person.Email, Shown(Between(html, "class=\"mat-user__role\"", "</span>")));
        Assert.Contains($"title=\"{person.Email}\"", Between(html, "class=\"mat-user\"", ">"));
        Assert.Equal((await NameAsync(north), "My account"), Place(html));
        Assert.Equal([person.Email!, "Mail only"], Small(Between(html, "class=\"mat-menu__head\"", "<a ")));

        // without a mailbox there a company is told by the role, with one by its address, which is what others write to
        await MailboxAsync(north, "Own", MailboxType.Personal, person.Id, person.Email);
        await JoinAsync(person, south);
        Assert.Equal([person.Email!, "Mail only"], Lines(await browser.GetStringAsync("/Account")));
        await MailboxAsync(south, "Own abroad", MailboxType.Personal, person.Id, "abroad-" + person.Email);
        await SwitchAsync(browser, "/Account", south, "/Account");
        html = await browser.GetStringAsync("/Account");
        Assert.Equal([person.Email!, "abroad-" + person.Email], Lines(html));
        Assert.Equal((await NameAsync(south), "My account"), Place(html));
        Assert.Equal(person.Email, Shown(Between(html, "class=\"mat-user__role\"", "</span>")));

        // without an address the account is told by the username
        Assert.Equal(nameless.Username, Shown(Between(await (await SignedInAsync(nameless)).GetStringAsync("/Account"), "class=\"mat-user__role\"", "</span>")));

        // a platform administrator: on the platform, which is about all companies, and in a company they do not belong to
        HttpClient admin = await AdministratorAsync();
        Assert.Equal(("All companies", "Platform"), Place(await admin.GetStringAsync("/Platform")));
        await SwitchAsync(admin, "/Account", south, "/Account");
        html = await admin.GetStringAsync("/Account");
        Assert.Equal((await NameAsync(south), "My account"), Place(html));
        Assert.Equal("As platform administrator", Lines(html)[^1]);
        Assert.Contains("Platform administrator", Small(Between(html, "class=\"mat-menu__head\"", "<a ")));
    }

    [DbFact]
    public async Task An_open_invitation_stands_in_the_popup_with_its_number_and_puts_a_dot_on_the_switcher()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "bea");
        HttpClient browser = await SignedInAsync(person);
        string html = await browser.GetStringAsync("/Mail");
        Assert.Contains("hidden", Between(html, "class=\"mat-switcher__dot\"", ">"));
        Assert.DoesNotContain("Open invitations", Between(html, Popup, "</body>"));

        await InviteAsync(south, person.Email!);
        html = await browser.GetStringAsync("/Mail");
        Assert.DoesNotContain("hidden", Between(html, "class=\"mat-switcher__dot\"", ">"));
        string entry = Between(Between(html, Popup, "</body>"), "href=\"/Account/Companies\"", "</a>");
        Assert.Contains("<span>Open invitations</span>", entry);
        Assert.Contains("Open invitations: 1", entry);
        Assert.Contains("Open invitations: 1", Between(html, "mm-topbar-company", ">"));   // where the menu is a drawer the top bar says it
        Assert.Empty(Choices(html));   // invited is not in it yet: there is still one company, and nothing to choose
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
        foreach (string page in new[] { "/Mail", "/Admin", "/Admin/Domains", "/Account", Page })
        {
            string html = await admin.GetStringAsync(page);
            string bar = Between(html, Bar, "<main");
            Assert.Contains($"You are in <strong>{await NameAsync(foreign)}</strong> as a platform administrator.", bar);
            if (page == "/Mail")
            {
                Assert.Equal((home.ToString(CultureInfo.InvariantCulture), "/Mail"), (Field(bar, "tenantId"), Field(bar, "returnUrl")));   // from the mail to the own mail
            }
            else
            {
                Assert.Contains("href=\"/Platform/Tenants\"", bar);   // a link: opening the platform goes home by itself
                Assert.DoesNotContain("<form", bar);
            }

            Assert.Equal([(home, false), (foreign, true)], Choices(html).Where(c => c.Id == home || c.Id == foreign));   // the popup names it below their own, marked
        }

        // the platform is about all companies: no bar, and none of them is marked
        string platform = await admin.GetStringAsync("/Platform");
        Assert.DoesNotContain(Bar, platform);
        Assert.DoesNotContain(Choices(platform), c => c.IsOpen);
        Assert.Contains("aria-checked=\"true\" data-nav-set=\"platform\"", Between(platform, Popup, "</body>"));

        // the button of the bar leads home
        await SwitchAsync(admin, "/Mail", home, "/Mail");
        Assert.DoesNotContain(Bar, await admin.GetStringAsync("/Mail"));
    }

    /// <summary>
    /// A platform administrator finds the companies they do not belong to in the switcher as well, or the way to the list when there are many of them. Who
    /// belongs where is still told apart, and nobody else learns that there are others.
    /// </summary>
    [DbFact]
    public async Task A_platform_administrator_comes_from_the_switcher_into_every_company()
    {
        (long foreign, long closed, long home) = (await CompanyAsync("Foreign"), await CompanyAsync("Closed"), await HomeAsync());
        await WorkAsync((_, db) => db.Tenants.Where(t => t.Id == closed).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));
        for (int more = 0; more < ShellCompanies.ShownAtOnce; more++)
        {
            await CompanyAsync("More");
        }

        // what the session is told: all others that are switched on, and only for somebody of the platform
        User member = await PersonAsync(foreign, "mia");
        await WorkAsync(async (_, db) =>
        {
            User administrator = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Username == PlatformFactory.AdminUser);
            List<CompanyChoice> own = await MembershipService.CompaniesOfAsync(db, administrator), others = await MembershipService.OthersOfAsync(db, administrator, own, int.MaxValue);
            Assert.Contains(others, o => o.Id == foreign && o.Address is null && !o.IsHome);
            Assert.DoesNotContain(others, o => o.Id == closed || own.Any(c => c.Id == o.Id));
            Assert.Equal(2, (await MembershipService.OthersOfAsync(db, administrator, own, 2)).Count);
            Assert.Empty(await MembershipService.OthersOfAsync(db, member, [], int.MaxValue));
            return true;
        });

        // too many for the popup: their own, and the way to all of them; the one that is open stands there, and it leads to its administration
        HttpClient admin = site.Browser();
        await SignIn.LocalAsync(admin, "/Account/Login");
        string html = await admin.GetStringAsync("/Mail");
        Assert.Equal([(home, true)], Choices(html));
        Assert.Contains("href=\"/Platform/Tenants\"", Between(html, Group, "</div>"));
        Assert.Contains("mm-topbar-company", html);
        await SwitchAsync(admin, "/Mail", foreign, "/Admin");
        html = await admin.GetStringAsync("/Mail");
        Assert.Equal([(home, false), (foreign, true)], Choices(html));
        Assert.Equal(["/Mail", "/Admin"], Regex.Matches(Between(html, Group, "</div>"), "name=\"returnUrl\" value=\"([^\"]*)\"").Select(m => m.Groups[1].Value));

        html = await (await SignedInAsync(member)).GetStringAsync("/Mail");
        Assert.DoesNotContain(Group, html);
        Assert.DoesNotContain("/Platform", html);
    }

    // ---- what changes the company of a session, and what does not ---------------------------------------------------------------------------

    [DbFact]
    public async Task Opening_the_platform_leaves_the_foreign_company()
    {
        (long foreign, long home) = (await CompanyAsync("Foreign"), await HomeAsync());
        HttpClient admin = await AdministratorAsync();
        foreach (string page in new[] { "/Platform/Tenants", "/platform/", "/Platform/Tenants/Edit?Id=" + foreign.ToString(CultureInfo.InvariantCulture) + "&x=%C3%A4%20b" })
        {
            await SwitchAsync(admin, "/Account", foreign, "/Admin");
            Assert.Equal(foreign, await OpenAsync(admin));

            HttpResponseMessage answer = await VisitAsync(admin, page);
            Assert.Equal((page, HttpStatusCode.Redirect, page), (page, answer.StatusCode, answer.Headers.Location?.OriginalString));   // to the same page, once
            Assert.Equal((page, HttpStatusCode.OK), (page, (await VisitAsync(admin, page)).StatusCode));
            Assert.Equal((page, home), (page, await OpenAsync(admin)));
        }

        // a company they belong to is one of their own: it stays open
        User administrator = await WorkAsync((_, db) => db.Users.IgnoreQueryFilters().SingleAsync(u => u.Username == PlatformFactory.AdminUser));
        await JoinAsync(administrator, foreign);
        await SwitchAsync(admin, "/Account", foreign, "/Admin");
        Assert.Equal(HttpStatusCode.OK, (await VisitAsync(admin, "/Platform/Tenants")).StatusCode);
        Assert.Equal(foreign, await OpenAsync(admin));

        // the platform itself is in none of them, and every one of them can be chosen from there
        List<(long Id, bool IsOpen)> choices = Choices(await admin.GetStringAsync("/Platform/Tenants"));
        Assert.Contains((foreign, false), choices);
        Assert.DoesNotContain(choices, c => c.IsOpen);
    }

    /// <summary>The pages of the platform are about all companies: which one is open now is no news there, and nobody asked for it.</summary>
    [DbFact]
    public async Task Whoever_goes_to_the_platform_does_not_read_which_company_is_open()
    {
        (long foreign, long home) = (await CompanyAsync("Foreign"), await HomeAsync());
        string notice = $"You are in {await NameAsync(home)} now.";
        HttpClient admin = await AdministratorAsync();
        foreach ((string target, bool says) in new[] { ("/Platform/Tenants", false), ("/Account", true) })
        {
            await SwitchAsync(admin, "/Account", foreign, "/Account");
            await admin.GetStringAsync("/Account");
            Assert.Equal(target, (await SwitchAsync(admin, "/Account", home, target)).Headers.Location!.OriginalString);
            Assert.Equal((target, says), (target, WebUtility.HtmlDecode(await admin.GetStringAsync(target)).Contains(notice, StringComparison.Ordinal)));
            Assert.Equal(home, await OpenAsync(admin));
        }
    }

    [DbFact]
    public async Task A_get_never_switches_except_a_page_of_the_platform_out_of_a_foreign_company()
    {
        (long north, long foreign) = (await CompanyAsync("North"), await CompanyAsync("Foreign", slug: "foreign"));
        HttpClient admin = await AdministratorAsync();
        await SwitchAsync(admin, "/Account", foreign, "/Admin");

        // a script, a tool, a page the browser fetches ahead of a click, a page that is none
        foreach ((string page, string? accept, string? purpose) in new[]
        {
            ("/Platform/Backup?handler=Status", "application/json", null), ("/Platform/Tenants", null, null), ("/Platform/Tenants", "*/*", null),
            ("/Platform/Tenants", "text/html", "prefetch"), ("/Platform/Tenants", "text/html", "prefetch;prerender"), ("/Platform/Nowhere", "text/html", null), ("/Platformer", "text/html", null),
        })
        {
            HttpResponseMessage answer = await VisitAsync(admin, page, accept, purpose);
            Assert.NotEqual((page, accept, purpose, HttpStatusCode.Redirect), (page, accept, purpose, answer.StatusCode));
            Assert.Equal((page, accept, purpose, foreign), (page, accept, purpose, await OpenAsync(admin)));
        }

        // neither does any other page, whatever stands behind it
        foreach (string page in new[] { "/", "/Mail", $"/Mail?company={north}", "/Admin", "/Account", Page, $"/Account/SwitchTenant?tenantId={north}", $"/Admin?__company={north}", "/t/foreign" })
        {
            await VisitAsync(admin, page);
            Assert.Equal((page, foreign), (page, await OpenAsync(admin)));
        }

        // somebody who is no platform administrator gets no page of the platform, and no other company
        User person = await PersonAsync(north, "ann");
        await JoinAsync(person, foreign);
        HttpClient browser = await SignedInAsync(person);
        await SwitchAsync(browser, "/Account", foreign, "/Account");
        Assert.Contains("/Account/AccessDenied", (await VisitAsync(browser, "/Platform/Tenants")).Headers.Location!.OriginalString);
        Assert.Equal(foreign, await OpenAsync(browser));
    }

    [DbFact]
    public async Task The_address_of_a_company_starts_the_session_there_only_for_those_who_belong_to_it()
    {
        string slug = "west-" + Guid.NewGuid().ToString("N")[..8];
        (long north, long west) = (await CompanyAsync("North"), await CompanyAsync("West", slug: slug));
        User member = await PersonAsync(north, "ann"), stranger = await PersonAsync(north, "bob");
        await JoinAsync(member, west);
        async Task<string?> LeadsToAsync(HttpClient browser, string address) => (await VisitAsync(browser, address)).Headers.Location?.OriginalString;

        // nobody is signed in: its sign-in page, whatever the name is; the session starts there for a member, at home for everybody else
        Assert.Equal("/Account/Login?t=" + slug, await LeadsToAsync(site.Browser(), "/t/" + slug));
        Assert.Equal("/Account/Login?t=no%20such", await LeadsToAsync(site.Browser(), "/t/no%20such"));
        HttpClient ann = await SignedInAsync(member, "/Account/Login?t=" + slug), bob = await SignedInAsync(stranger, "/Account/Login?t=" + slug);
        Assert.Equal((west, north), (await OpenAsync(ann), await OpenAsync(bob)));

        // signed in already: a member comes to the mail of that company, which asks before it changes; nothing has changed yet
        await SwitchAsync(ann, "/Account", north, "/Account");
        Assert.Equal($"/Mail?company={west}", await LeadsToAsync(ann, "/t/" + slug));
        Assert.Equal($"/Mail?company={west}", await LeadsToAsync(ann, "/T/" + slug.ToUpperInvariant() + "/"));
        Assert.Equal(north, await OpenAsync(ann));

        // somebody who does not belong to it, and a name nobody has: the same answer
        foreach (string address in new[] { "/t/" + slug, "/t/no-such-company" })
        {
            Assert.Equal((address, "/"), (address, await LeadsToAsync(bob, address)));
            Assert.Contains("This company cannot be opened.", await bob.GetStringAsync("/Account"));
            Assert.Equal(north, await OpenAsync(bob));
        }

        // invited there: the page that asks for the answer, and no word about what cannot be opened
        await InviteAsync(west, stranger.Email!);
        await bob.GetStringAsync("/Account");
        Assert.Equal(Page, await LeadsToAsync(bob, "/t/" + slug));
        Assert.DoesNotContain("This company cannot be opened.", await bob.GetStringAsync(Page));
        Assert.Equal("/", await LeadsToAsync(bob, "/t/no-such-company"));

        // the same for somebody who signs in on the page of the company that has invited them
        HttpClient later = await SignedInAsync(stranger, "/Account/Login?t=" + slug);
        Assert.Equal(Page, await LeadsToAsync(later, "/Account/Login?t=" + slug));
        Assert.DoesNotContain("You do not belong to", await later.GetStringAsync(Page));

        // without the right to use mail where they are now: the page with the companies
        await WithoutRolesAsync(member, north);
        Assert.Equal(Page, await LeadsToAsync(ann, "/t/" + slug));
    }

    [DbFact]
    public async Task Somebody_of_the_platform_who_is_in_a_company_does_not_read_that_it_cannot_be_opened()
    {
        string slug = "west-" + Guid.NewGuid().ToString("N")[..8];
        long west = await CompanyAsync("West", slug: slug);
        HttpClient admin = await AdministratorAsync();
        await SwitchAsync(admin, "/Account", west, "/Account");
        await admin.GetStringAsync("/Account");

        Assert.Equal($"/Mail?company={west}", (await VisitAsync(admin, "/t/" + slug)).Headers.Location!.OriginalString);
        Assert.Equal("/", (await VisitAsync(admin, "/Account/Login?t=" + slug)).Headers.Location!.OriginalString);
        string html = await admin.GetStringAsync("/Account");
        Assert.DoesNotContain("This company cannot be opened.", html);
        Assert.DoesNotContain("You do not belong to", html);
    }

    [DbFact]
    public async Task Somebody_a_visited_company_binds_to_a_second_factor_goes_home_again()
    {
        (long north, long strict) = (await CompanyAsync("North"), await CompanyAsync("Strict"));
        User person = await PersonAsync(north, "ann");
        await JoinAsync(person, strict);
        await WorkAsync((_, db) => db.Tenants.Where(t => t.Id == strict).ExecuteUpdateAsync(set => set.SetProperty(t => t.TwoFactorMode, TwoFactorMode.Everyone)));

        HttpClient browser = await SignedInAsync(person);
        await SwitchAsync(browser, "/Account", strict, "/Account");
        foreach (string page in new[] { "/", "/Mail", Page, "/Account/Login", "/Account/Login?again=1", "/Account/Login?again=1&returnUrl=%2FAccount%2FSecurity", "/t/nowhere", "/Account/SwitchTenant" })
        {
            Assert.Equal((page, "/Account/Security"), (page, await EndsAtAsync(browser, page)));   // held there, and never sent round in circles
        }

        // the popup is on that page, and its choice counts
        string held = await browser.GetStringAsync("/Account/Security");
        Assert.Equal([(north, false), (strict, true)], Choices(held));
        HttpResponseMessage answer = await SwitchAsync(browser, "/Account/Security", north, Field(Between(held, Popup, "</form>"), "returnUrl"));
        Assert.Equal("/Account/Security", answer.Headers.Location!.OriginalString);
        Assert.Equal(north, await OpenAsync(browser));
        Assert.Equal("/Mail", await EndsAtAsync(browser, "/"));
    }

    // ---- a form that was opened while another company was open ------------------------------------------------------------------------------

    [DbFact]
    public async Task A_form_filled_in_for_another_company_changes_nothing()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User boss = await PersonAsync(north, "boss", administrator: true);
        await JoinAsync(boss, south, administrator: true);
        foreach (long company in new[] { north, south })
        {
            await QueueAsync(company, OutboundStatus.Sent);
            await QueueAsync(company, OutboundStatus.Failed);
        }

        // two tabs of one browser: the queue of the one company is open while the other tab changes to the other company
        HttpClient browser = await SignedInAsync(boss);
        Dictionary<string, string> before = await SignIn.HiddenFieldsAsync(browser, "/Admin/Queue");
        Assert.Equal(north.ToString(CultureInfo.InvariantCulture), before[CompanyField.Name]);
        await SwitchAsync(browser, "/Account", south, "/Admin");
        var unnamed = new Dictionary<string, string>(before);
        unnamed.Remove(CompanyField.Name);

        foreach (Dictionary<string, string> hidden in new[] { before, unnamed })
        {
            foreach (string handler in new[] { "ClearFinished", "RetryAllFailed" })
            {
                HttpResponseMessage answer = await SignIn.PostAsync(browser, hidden, "/Admin/Queue?handler=" + handler);
                Assert.Equal((HttpStatusCode.Redirect, "/Admin"), (answer.StatusCode, answer.Headers.Location!.OriginalString));
                Assert.Contains($"You are working in {await NameAsync(south)} now. Nothing was changed.", await browser.GetStringAsync("/Admin"));
            }

            HttpResponseMessage added = await SignIn.PostAsync(browser, hidden, "/Admin/Domains/Edit", new() { ["Input.Name"] = "wrong-tab.example", ["Input.Kind"] = "Local" });
            Assert.Equal("/Admin", added.Headers.Location!.OriginalString);
        }

        Assert.Equal([OutboundStatus.Sent, OutboundStatus.Failed], await QueueOfAsync(north));
        Assert.Equal([OutboundStatus.Sent, OutboundStatus.Failed], await QueueOfAsync(south));
        Assert.False(await WorkAsync((_, db) => db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Name == "wrong-tab.example")));

        // the form of the company that is open does what it says, there and only there
        await SignIn.PostAsync(browser, "/Admin/Queue", "/Admin/Queue?handler=ClearFinished");
        await SignIn.PostAsync(browser, "/Admin/Queue", "/Admin/Queue?handler=RetryAllFailed");
        Assert.Equal([OutboundStatus.Pending], await QueueOfAsync(south));
        Assert.Equal([OutboundStatus.Sent, OutboundStatus.Failed], await QueueOfAsync(north));
    }

    [DbFact]
    public async Task Every_form_of_the_administration_and_of_the_rules_is_turned_away_when_it_is_for_another_company()
    {
        long foreign = await CompanyAsync("Foreign");
        HttpClient admin = await AdministratorAsync();
        Dictionary<string, string> before = await SignIn.HiddenFieldsAsync(admin, "/Admin/Domains/Edit"), unnamed = new(before);
        unnamed.Remove(CompanyField.Name);
        await SwitchAsync(admin, "/Account", foreign, "/Admin");
        int logged = await WorkAsync((_, db) => db.ActivityLogs.IgnoreQueryFilters().CountAsync());

        List<(string Address, string Area)> handlers = await PostHandlersAsync();
        Assert.True(handlers.Count > 40, $"{handlers.Count} handlers");
        foreach ((string address, string area) in handlers)
        {
            foreach (Dictionary<string, string> hidden in new[] { before, unnamed })
            {
                HttpResponseMessage answer = await SignIn.PostAsync(admin, hidden, address);
                Assert.Equal((address, HttpStatusCode.Redirect, area), (address, answer.StatusCode, answer.Headers.Location?.OriginalString));
            }
        }

        // nothing ran: not even the line that says what a platform administrator did in this company
        Assert.Equal(logged, await WorkAsync((_, db) => db.ActivityLogs.IgnoreQueryFilters().CountAsync()));
        Assert.Equal(foreign, await OpenAsync(admin));
    }

    /// <summary>A rule can send every message of a company away: what somebody from outside does with the rules is written down there like everything else.</summary>
    [DbFact]
    public async Task What_a_platform_administrator_does_with_the_rules_of_a_foreign_company_stands_in_its_log()
    {
        (long foreign, long home) = (await CompanyAsync("Rules"), await HomeAsync());
        User root = await WorkAsync((_, db) => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Username == PlatformFactory.AdminUser));
        HttpClient admin = await AdministratorAsync();
        await JoinAsync(root, foreign);
        Task<List<string>> LinesAsync(long company) => WorkAsync((_, db) => db.ActivityLogs.IgnoreQueryFilters().Where(a => a.TenantId == company && a.Message.Contains("/Account/Rules")).OrderBy(a => a.Id).Select(a => a.Message).ToListAsync());

        foreach (long company in new[] { foreign, home })
        {
            long box = await MailboxAsync(company, "Info " + company, MailboxType.Shared, null);
            await GiveAsync(company, box, root.Id, MailboxAccess.Manage, null);
            if (await OpenAsync(admin) != company)
            {
                await SwitchAsync(admin, "/Account", company, "/Account");
            }

            string edit = $"/Account/Rules/Edit?mailboxId={box}";
            HttpResponseMessage saved = await SignIn.PostAsync(admin, edit, edit, new()
            {
                ["Input.Name"] = "Away", ["Input.IsActive"] = "true", ["Input.Match"] = "All",
                ["Input.Conditions[0].Field"] = "From", ["Input.Conditions[0].Operator"] = "Contains", ["Input.Conditions[0].Value"] = "@",
                ["Input.Actions[0].Type"] = "ForwardTo", ["Input.Actions[0].Value"] = "away@example.com",
            });
            Assert.Equal(HttpStatusCode.Redirect, saved.StatusCode);
            long rule = await WorkAsync((_, db) => db.MailRules.IgnoreQueryFilters().Where(r => r.MailboxId == box).Select(r => r.Id).SingleAsync());
            await SignIn.PostAsync(admin, $"/Account/Rules?mailboxId={box}", $"/Account/Rules?handler=Toggle&id={rule}");
            Assert.False(await WorkAsync((_, db) => db.MailRules.IgnoreQueryFilters().Where(r => r.Id == rule).Select(r => r.IsActive).SingleAsync()));
            await SignIn.PostAsync(admin, $"/Account/Rules/Edit?id={rule}", $"/Account/Rules/Edit?handler=Delete&id={rule}");
            Assert.False(await WorkAsync((_, db) => db.MailRules.IgnoreQueryFilters().AnyAsync(r => r.Id == rule)));
        }

        List<string> lines = await LinesAsync(foreign);
        Assert.Equal(3, lines.Count);
        Assert.All(lines, line => Assert.StartsWith($"Platform administrator '{PlatformFactory.AdminUser}' in this tenant: POST /Account/Rules", line));
        Assert.Contains("/Account/Rules/Edit", lines[0]);
        Assert.Contains("handler=Toggle", lines[1]);
        Assert.Contains("handler=Delete", lines[2]);
        Assert.Empty(await LinesAsync(home));   // at home they are one of the people

        await WorkAsync(async (services, db) =>
        {
            services.GetRequiredService<SessionCache>().InvalidateUser(root.Id);
            await db.MailboxPermissions.IgnoreQueryFilters().Where(p => p.UserId == root.Id).ExecuteDeleteAsync();
            return await db.TenantMemberships.IgnoreQueryFilters().Where(m => m.UserId == root.Id && m.TenantId == foreign).ExecuteDeleteAsync();
        });
    }

    [DbFact]
    public async Task Every_form_that_is_shown_says_its_company_also_after_an_error_and_with_a_file()
    {
        long foreign = await CompanyAsync("Foreign");
        await QueueAsync(foreign, OutboundStatus.Failed);
        HttpClient admin = await AdministratorAsync();
        await SwitchAsync(admin, "/Account", foreign, "/Admin");

        int forms = 0;
        foreach (string page in (await PostHandlersAsync()).Select(h => h.Address.Split('?')[0]).Distinct())
        {
            HttpResponseMessage answer = await admin.GetAsync(page);
            if (answer.StatusCode == HttpStatusCode.OK)   // the others are about one thing and want its number
            {
                forms += OwnForms(await answer.Content.ReadAsStringAsync(), page, foreign);
            }
        }

        Assert.True(forms >= 14, $"{forms} forms");   // the eleven pages that make something new or hold settings, and the queue with its three
        Assert.Equal(3, OwnForms(await admin.GetStringAsync("/Admin/Queue"), "/Admin/Queue", foreign));   // the row and the two hidden forms the buttons below the list belong to

        // the page comes back with an error: the form is still for this company
        HttpResponseMessage refused = await SignIn.PostAsync(admin, "/Admin/Domains/Edit", "/Admin/Domains/Edit", new() { ["Input.Name"] = "" });
        Assert.Equal(HttpStatusCode.OK, refused.StatusCode);
        Assert.Equal(1, OwnForms(await refused.Content.ReadAsStringAsync(), "/Admin/Domains/Edit", foreign));

        // with a file the fields travel in parts, the company among them
        Dictionary<string, string> hidden = await SignIn.HiddenFieldsAsync(admin, "/Admin/Branding");
        await SwitchAsync(admin, "/Account", await HomeAsync(), "/Admin");
        Assert.Equal("/Admin", (await UploadLogoAsync(admin, hidden)).Headers.Location!.OriginalString);
        Assert.False(await WorkAsync((_, db) => db.TenantBrandings.IgnoreQueryFilters().AnyAsync(b => b.Website == "https://logo.example")));
        await SwitchAsync(admin, "/Account", foreign, "/Admin");
        Assert.NotEqual("/Admin", (await UploadLogoAsync(admin, hidden)).Headers.Location?.OriginalString);
        Assert.Equal(foreign, await WorkAsync((_, db) => db.TenantBrandings.IgnoreQueryFilters().Where(b => b.Website == "https://logo.example").Select(b => b.TenantId).SingleAsync()));

        // a body that is no form names no company
        using var json = new StringContent("{\"__company\":" + foreign.ToString(CultureInfo.InvariantCulture) + "}", MediaTypeHeaderValue.Parse("application/json"));
        Assert.Equal("/Admin", (await admin.PostAsync("/Admin/Queue?handler=ClearFinished", json)).Headers.Location!.OriginalString);
    }

    /// <summary>The usual case of somebody with two companies: an administrator at home, only mail in the other one. "No access" would tell them nothing.</summary>
    [DbFact]
    public async Task Somebody_who_may_not_administer_the_open_company_still_reads_what_became_of_the_form()
    {
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User boss = await PersonAsync(north, "boss", administrator: true);
        await JoinAsync(boss, south);
        HttpClient browser = await SignedInAsync(boss);
        Dictionary<string, string> before = await SignIn.HiddenFieldsAsync(browser, "/Admin/Domains/Edit");
        await SwitchAsync(browser, "/Account", south, "/Account");
        await browser.GetStringAsync("/Account");   // reads the notice of the change

        HttpResponseMessage answer = await SignIn.PostAsync(browser, before, "/Admin/Domains/Edit", new() { ["Input.Name"] = "wrong-tab-too.example" });
        Assert.Equal("/Account", answer.Headers.Location!.OriginalString);
        Assert.Contains($"You are working in {await NameAsync(south)} now. Nothing was changed.", await browser.GetStringAsync("/Account"));

        // with the number of the open company it is the right that is missing, and nobody without a session gets as far as this
        Assert.Contains("/Account/AccessDenied", (await SignIn.PostAsync(browser, "/Account", "/Admin/Domains/Edit")).Headers.Location!.OriginalString);
        Assert.Contains("/Account/Login", (await site.Browser().PostAsync("/Admin/Domains/Edit", new FormUrlEncodedContent(before))).Headers.Location!.OriginalString);
        Assert.False(await WorkAsync((_, db) => db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Name == "wrong-tab-too.example")));
    }

    [DbFact]
    public async Task A_name_full_of_markup_is_text_in_line_switcher_popup_and_bar()
    {
        const string evil = "<b>Nord</b> & \"Süd\" <script>alert(1)</script>";
        long marked = await CompanyAsync(evil, exact: true);
        User person = await PersonAsync(marked, "cem"), idle = await PersonAsync(marked, "ida");
        await WithoutRolesAsync(idle, marked);
        HttpClient browser = await SignedInAsync(person);

        async Task HoldsAsTextAsync(HttpClient who, string page, string start, string end)
        {
            string html = await who.GetStringAsync(page);
            Assert.DoesNotContain("<b>Nord", html);
            Assert.DoesNotContain("<script>alert(1)", html);
            Assert.Contains(evil, WebUtility.HtmlDecode(Between(html, start, end)));
        }

        await HoldsAsTextAsync(await SignedInAsync(idle), "/Account", Line, "</a>");
        await HoldsAsTextAsync(browser, "/Account", Switch, "</button>");
        await HoldsAsTextAsync(browser, Page, "mm-company-card", "</section>");
        await JoinAsync(person, await CompanyAsync("Second"));
        await HoldsAsTextAsync(browser, "/Account", Group, "</form>");
        await HoldsAsTextAsync(browser, "/Account", "mm-topbar-company", "</button>");

        HttpClient admin = site.Browser();
        await SignIn.LocalAsync(admin, "/Account/Login");
        await SwitchAsync(admin, "/Account", marked, "/Admin");
        await HoldsAsTextAsync(admin, "/Admin", Bar, "</a>");
        await HoldsAsTextAsync(admin, "/Mail", Bar, "</form>");
    }

    /// <summary>Beside a drawer there is no breadcrumb: every page below another one says where back is, also where its address does not tell.</summary>
    [DbTheory]
    [InlineData("/Admin/Domains/Edit", "/Admin/Domains")]
    [InlineData("/Platform/Backup/RestoreConfirm", "/Platform/Backup/Restore")]
    public async Task The_page_above_is_the_way_back_beside_a_drawer(string page, string above)
        => Assert.Contains($"href=\"{above}\"", Between(await (await AdministratorAsync()).GetStringAsync(page), "class=\"mat-btn mat-btn--ghost mm-back\"", ">"));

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

    /// <summary>Out of the other company again: a platform administrator may open every page at home, somebody who only uses mail there gets no other one.</summary>
    [DbTheory]
    [InlineData("/Mail", "/Mail", "/Mail")]
    [InlineData("/Account/Companies", "/Account/Companies", "/Account/Companies")]
    [InlineData("/Platform/Tenants", "/Platform/Tenants", "/")]
    [InlineData("/platform/tenants/", "/platform/tenants/", "/")]
    [InlineData("/Admin", "/Admin", "/")]
    [InlineData("/Admin/Users", "/Admin/Users", "/")]
    [InlineData("https://elsewhere.example/Mail", "/", "/")]
    [InlineData("//elsewhere.example/Mail", "/", "/")]
    [InlineData("/\\elsewhere.example/Mail", "/", "/")]
    [InlineData("javascript:alert(1)", "/", "/")]
    [InlineData("", "/", "/")]
    [InlineData("/Mail?q=a%2Fb#mailbox=8", "/Mail?q=a%2Fb#mailbox=8", "/Mail?q=a%2Fb#mailbox=8")]
    [InlineData("/Mail?q=für#büro", "/Mail?q=f%C3%BCr#b%C3%BCro", "/Mail?q=f%C3%BCr#b%C3%BCro")]
    [InlineData("/Account/../Platform", "/Platform", "/")]
    [InlineData("/.//elsewhere.example/Mail", "/", "/")]
    [InlineData("/Mail/..//elsewhere.example", "/", "/")]
    [InlineData("/%00", "/", "/")]
    public async Task The_way_back_is_only_a_page_the_person_may_open_there(string asked, string administrator, string mailOnly)
    {
        (long north, long south, long home) = (await CompanyAsync("North"), await CompanyAsync("South"), await HomeAsync());
        User person = await PersonAsync(north, "ann");
        await JoinAsync(person, south, administrator: true);
        foreach ((HttpClient browser, long back, string target) in new[] { (await AdministratorAsync(), home, administrator), (await SignedInAsync(person), north, mailOnly) })
        {
            await SwitchAsync(browser, "/Account", south, "/Admin");
            Assert.Equal(target, (await SwitchAsync(browser, "/Account", back, asked)).Headers.Location!.OriginalString);
            Assert.Equal(back, await OpenAsync(browser));
            Assert.Equal(HttpStatusCode.OK, (await FollowAsync(browser, target)).StatusCode);   // and it opens: never "No access"
        }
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
        long invitation = await InviteAsync(south, person.Email!, await PersonAsync(south, "sue")), unwanted = await InviteAsync(west, person.Email!), foreign = await InviteAsync(south, other.Email!);
        HttpClient browser = await SignedInAsync(person);

        string html = await browser.GetStringAsync(Page);
        Assert.Contains($"{await NameAsync(south)} has invited you.", html);
        Assert.Equal(2, Regex.Count(html, "handler=Accept"));
        List<string> terms = Small(html).FindAll(line => line.Contains("valid until"));
        Assert.Single(terms, line => line.StartsWith("By sue", StringComparison.Ordinal));
        Assert.Single(terms, line => line.StartsWith("Role: Mail only · valid until ", StringComparison.Ordinal));   // whoever sent it is gone: nobody is named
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
        Assert.DoesNotContain(Group, html);   // one company is left: nothing to choose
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
        Assert.Contains($"data-confirm=\"Add yourself to {await NameAsync(foreign)} as an administrator?\"", card);   // like the page of the platform
        Assert.DoesNotContain("Guest", card);
        Assert.DoesNotContain("handler=Leave", card);
        Assert.Equal(foreign.ToString(CultureInfo.InvariantCulture), Field(card, "tenantId"));

        // the page was opened before another tab changed the company
        long other = await CompanyAsync("Other");
        await PostAsync(admin, "AddMe", "tenantId", other);
        Assert.Contains($"You are working in {await NameAsync(foreign)} now. Nothing was changed.", await admin.GetStringAsync(Page));
        await PostAsync(admin, "AddMe");
        Assert.Contains("Nothing was changed.", await admin.GetStringAsync(Page));
        Assert.Equal(0, await WorkAsync((_, db) => db.TenantMemberships.IgnoreQueryFilters().CountAsync(m => m.TenantId == other || m.TenantId == foreign)));

        await PostAsync(admin, "AddMe", "tenantId", foreign);
        html = await admin.GetStringAsync(Page);
        Assert.Contains($"You belong to {await NameAsync(foreign)} now.", html);
        Assert.DoesNotContain(Bar, html);
        Assert.Contains("Guest", Card(html, await NameAsync(foreign)));

        // somebody else posts the same: refused
        (long north, long south) = (await CompanyAsync("North"), await CompanyAsync("South"));
        User person = await PersonAsync(north, "lea");
        HttpClient browser = await SignedInAsync(person);
        await PostAsync(browser, "AddMe", "tenantId", north);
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

    private Task<long> CompanyAsync(string name, bool exact = false, string? slug = null) => WorkAsync(async (services, db) =>
    {
        (Tenant? company, string? error) = await services.GetRequiredService<TenantService>().CreateAsync(exact ? name : $"{name} {Guid.NewGuid().ToString("N")[..8]}", null);
        Assert.Null(error);
        if (slug is not null)
        {
            await db.Tenants.Where(t => t.Id == company!.Id).ExecuteUpdateAsync(set => set.SetProperty(t => t.Slug, slug));
        }

        return company!.Id;
    });

    private Task<string> NameAsync(long company) => WorkAsync((_, db) => db.Tenants.Where(t => t.Id == company).Select(t => t.Name).SingleAsync());

    private Task<long> HomeAsync() => WorkAsync((_, db) => db.Users.IgnoreQueryFilters().Where(u => u.Username == PlatformFactory.AdminUser).Select(u => u.TenantId).SingleAsync());

    private Task<User> PersonAsync(long home, string name, bool confirmed = true, bool administrator = false, bool email = true) => WorkAsync(async (services, db) =>
    {
        string username = $"{name}-{Guid.NewGuid().ToString("N")[..8]}";
        (User? user, string? error) = await services.GetRequiredService<UserService>().CreateAsync(
            new UserInput { Username = username, DisplayName = username, Password = PlatformFactory.AdminPassword, RoleIds = [await RoleAsync(db, home, administrator)], CreateMailbox = false }, home);
        Assert.Null(error);
        if (email)
        {
            user!.SetEmail(username + "@example.org", confirmed ? DateTime.UtcNow : null);
            await db.SaveChangesAsync();
        }

        return user!;
    });

    private static Task<long> RoleAsync(MatMailDbContext db, long company, bool administrator = false)
    {
        string name = administrator ? TenantService.AdministratorRoleName : TenantService.UserRoleName;
        return db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == company && r.Name == name).Select(r => r.Id).SingleAsync();
    }

    private Task<int> JoinAsync(User person, long company, bool administrator = false) => WorkAsync(async (services, db) =>
    {
        db.TenantMemberships.Add(new TenantMembership { TenantId = company, UserId = person.Id });
        db.UserRoles.Add(new UserRole { UserId = person.Id, RoleId = await RoleAsync(db, company, administrator) });
        int saved = await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().InvalidateUser(person.Id);
        return saved;
    });

    private Task<long> InviteAsync(long company, string address, User? by = null) => WorkAsync(async (services, db) =>
    {
        var invitation = new TenantInvitation { TenantId = company, Identifier = address, RoleIds = [await RoleAsync(db, company)], ExpiresDate = DateTime.UtcNow.AddDays(7), CreateUserId = by?.Id };
        db.TenantInvitations.Add(invitation);
        await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().Clear();
        return invitation.Id;
    });

    private Task<InvitationState> StateAsync(long invitation)
        => WorkAsync((_, db) => db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == invitation).Select(i => i.State).SingleAsync());

    private Task<bool> BelongsAsync(User person, long company)
        => WorkAsync((_, db) => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == company && m.UserId == person.Id));

    private Task<long> MailboxAsync(long company, string name, MailboxType type, long? owner, string? address = null) => WorkAsync(async (services, db) =>
    {
        long id = (await services.GetRequiredService<MailboxService>().CreateMailboxAsync(name, type, owner, company)).Id;
        if (address is not null)
        {
            db.MailboxAliases.Add(new MailboxAlias { TenantId = company, MailboxId = id, Address = address, IsPrimary = true });
            await db.SaveChangesAsync();
            services.GetRequiredService<SessionCache>().Clear();
        }

        return id;
    });

    private Task<int> QueueAsync(long company, OutboundStatus status) => WorkAsync((_, db) =>
    {
        db.OutboundMessages.Add(new OutboundMessage { TenantId = company, EnvelopeFrom = "from@example.org", Recipients = ["to@example.com"], Subject = "Queued", Raw = [1], SizeBytes = 1, Status = status, NextAttemptDate = DateTime.UtcNow });
        return db.SaveChangesAsync();
    });

    private Task<List<OutboundStatus>> QueueOfAsync(long company)
        => WorkAsync((_, db) => db.OutboundMessages.IgnoreQueryFilters().Where(o => o.TenantId == company).OrderBy(o => o.Id).Select(o => o.Status).ToListAsync());

    /// <summary>Every handler that takes a form below /Admin and /Account/Rules, and where a form that is turned away leads.</summary>
    private async Task<List<(string Address, string Area)>> PostHandlersAsync()
    {
        var loader = site.Services.GetRequiredService<PageLoader>();
        var handlers = new List<(string, string)>();
        foreach (PageActionDescriptor page in site.Services.GetRequiredService<IActionDescriptorCollectionProvider>().ActionDescriptors.Items.OfType<PageActionDescriptor>())
        {
            string area = page.ViewEnginePath.StartsWith("/Admin/", StringComparison.Ordinal) ? "/Admin" : page.ViewEnginePath.StartsWith("/Account/Rules/", StringComparison.Ordinal) ? "/Account/Rules" : string.Empty;
            if (area.Length > 0)
            {
                CompiledPageActionDescriptor compiled = await loader.LoadAsync(page, EndpointMetadataCollection.Empty);
                handlers.AddRange(compiled.HandlerMethods.Where(h => HttpMethods.IsPost(h.HttpMethod))
                    .Select(h => ("/" + page.AttributeRouteInfo!.Template + (h.Name is null ? string.Empty : "?handler=" + h.Name), area)));
            }
        }

        return handlers;
    }

    /// <summary>Counts the forms of a page that lead back to the page itself; every one of them has to be for the company.</summary>
    private static int OwnForms(string html, string page, long company)
    {
        List<string> own = Regex.Matches(html, "<form\\b[^>]*method=\"post\".*?</form>", RegexOptions.Singleline).Select(m => m.Value).Where(f => !Regex.IsMatch(f, "^<form[^>]*action=\"/Account/(?!Rules)")).ToList();
        Assert.All(own, form => Assert.True(Field(form, CompanyField.Name + "\" type=\"hidden") == company.ToString(CultureInfo.InvariantCulture), $"{page}: {form}"));
        return own.Count;
    }

    private static Task<HttpResponseMessage> UploadLogoAsync(HttpClient browser, Dictionary<string, string> hidden)
    {
        var form = new MultipartFormDataContent();
        foreach ((string name, string value) in hidden.Append(new("Input.Website", "https://logo.example")))
        {
            form.Add(new StringContent(value), name);
        }

        form.Add(new ByteArrayContent([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 0]), "Logo", "logo.png");
        return browser.PostAsync("/Admin/Branding", form);
    }

    private Task<int> GiveAsync(long company, long mailbox, long person, MailboxAccess access, long? giver) => WorkAsync(async (_, db) =>
    {
        var given = new MailboxPermission { TenantId = company, MailboxId = mailbox, UserId = person, Access = access };
        db.MailboxPermissions.Add(given);
        await db.SaveChangesAsync();
        return await db.MailboxPermissions.IgnoreQueryFilters().Where(p => p.Id == given.Id).ExecuteUpdateAsync(set => set.SetProperty(p => p.CreateUserId, giver));
    });

    private async Task<HttpClient> AdministratorAsync()
    {
        HttpClient browser = site.Browser();
        await SignIn.LocalAsync(browser, "/Account/Login");
        return browser;
    }

    private async Task WithoutRolesAsync(User person, long company)
    {
        await WorkAsync((_, db) => db.UserRoles.IgnoreQueryFilters().Where(r => r.UserId == person.Id && r.Role!.TenantId == company).ExecuteDeleteAsync());
        site.Services.GetRequiredService<SessionCache>().InvalidateUser(person.Id);
    }

    /// <summary>Opens an address the way a browser does it for a person.</summary>
    private static Task<HttpResponseMessage> VisitAsync(HttpClient browser, string address, string? accept = "text/html,application/xhtml+xml,*/*;q=0.8", string? purpose = null)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        if (accept is not null)
        {
            request.Headers.TryAddWithoutValidation("Accept", accept);
        }

        if (purpose is not null)
        {
            request.Headers.TryAddWithoutValidation("Sec-Purpose", purpose);
        }

        return browser.SendAsync(request);
    }

    private static async Task<HttpResponseMessage> FollowAsync(HttpClient browser, string address)
    {
        address = await EndsAtAsync(browser, address);
        Assert.DoesNotContain("AccessDenied", address);
        return await VisitAsync(browser, address);
    }

    /// <summary>Follows the redirects like a browser, and gives up when they do not end.</summary>
    private static async Task<string> EndsAtAsync(HttpClient browser, string address)
    {
        for (int step = 0; step < 6; step++)
        {
            HttpResponseMessage answer = await VisitAsync(browser, address);
            if (answer.StatusCode != HttpStatusCode.Redirect)
            {
                Assert.Equal((address, HttpStatusCode.OK), (address, answer.StatusCode));
                return address;
            }

            address = answer.Headers.Location!.OriginalString;
        }

        return "round in circles";
    }

    /// <summary>The company the session has open, as its pages say it.</summary>
    private static async Task<long> OpenAsync(HttpClient browser)
        => long.Parse(Regex.Match(await browser.GetStringAsync("/Account/Security"), "data-company=\"(\\d+)\"").Groups[1].Value, CultureInfo.InvariantCulture);

    private async Task<HttpClient> SignedInAsync(User person, string page = "/Account/Login")
    {
        HttpClient browser = site.Browser();
        HttpResponseMessage answer = await SignIn.PostAsync(browser, page, page, new()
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
        => !html.Contains(Group, StringComparison.Ordinal) ? [] : ChoiceRegex().Matches(Between(html, Group, "</div>")).Select(m => (long.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture), m.Groups[2].Value == "true")).ToList();

    /// <summary>What stands below the names of the companies in the popup.</summary>
    private static List<string> Lines(string html) => Small(Between(html, Group, "</div>"));

    /// <summary>What the switcher at the foot of the menu says: the company, and the area.</summary>
    private static (string Company, string Area) Place(string html)
    {
        string button = Between(html, Switch, "</button>");
        return (Small(button).Single(), Regex.Match(button, "class=\"mat-switcher__name\">([^<]*)<").Groups[1].Value);
    }

    /// <summary>The areas of the popup, in their order.</summary>
    private static List<string> Areas(string html) => Regex.Matches(Between(html, Popup, "</body>"), "data-nav-set=\"([a-z]+)\"").Select(m => m.Groups[1].Value).ToList();

    private static List<string> Small(string html) => Regex.Matches(html, "<small[^>]*>(.*?)</small>").Select(m => WebUtility.HtmlDecode(m.Groups[1].Value)).ToList();

    private static string Shown(string html) => WebUtility.HtmlDecode(html[(html.IndexOf('>') + 1)..]);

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
