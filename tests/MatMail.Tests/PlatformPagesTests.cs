using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using MatMail.Versioning;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>What a test of the pages needs: people, companies and a browser that sends a form as a real one does.</summary>
internal sealed partial class PageDriver(PlatformFactory site)
{
    public async Task<T> WorkAsync<T>(Func<IServiceProvider, MatMailDbContext, Task<T>> work)
    {
        using IServiceScope scope = site.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<MatMailDbContext>());
    }

    public Task<T> ReadAsync<T>(Func<MatMailDbContext, Task<T>> query) => WorkAsync((_, db) => query(db));

    public Task<int> WriteAsync(Action<MatMailDbContext> change) => WorkAsync((_, db) =>
    {
        change(db);
        return db.SaveChangesAsync();
    });

    public static string New(string name) => $"{name} {Guid.NewGuid().ToString("N")[..8]}";

    public Task<Tenant> CompanyAsync(string name) => WorkAsync(async (services, _) =>
    {
        (Tenant? company, string? error) = await services.GetRequiredService<TenantService>().CreateAsync(New(name), null);
        Assert.Null(error);
        return company!;
    });

    public Task<long> HomeAsync() => ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Username == PlatformFactory.AdminUser).Select(u => u.TenantId).SingleAsync());

    /// <summary>A person with a confirmed address; without permissions: somebody who only has mail.</summary>
    public Task<User> PersonAsync(long home, string name, params string[] permissions) => WorkAsync(async (services, db) =>
    {
        var role = new Role { TenantId = home, Name = New("Role"), Permissions = permissions.Length == 0 ? [.. Permissions.UserDefaults] : permissions };
        db.Roles.Add(role);
        await db.SaveChangesAsync();
        string unique = $"{name}-{Guid.NewGuid().ToString("N")[..8]}";
        (User? user, string? error) = await services.GetRequiredService<UserService>().CreateAsync(
            new UserInput { Username = unique, DisplayName = unique, Password = PlatformFactory.AdminPassword, RoleIds = [role.Id], CreateMailbox = false }, home);
        Assert.Null(error);
        user!.SetEmail(unique + "@example.org", DateTime.UtcNow);
        await db.SaveChangesAsync();
        return user;
    });

    public async Task<HttpClient> SignedInAsync(string login = PlatformFactory.AdminUser, string password = PlatformFactory.AdminPassword)
    {
        HttpClient browser = site.Browser();
        const string page = "/Account/Login?local=1";   // with MatIdentity the page without it leads there
        HttpResponseMessage answer = await SignIn.PostAsync(browser, page, page, new() { ["Input.LoginName"] = login, ["Input.Password"] = password });
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return browser;
    }

    /// <summary>
    /// Sends the form of a page that holds <paramref name="mark"/>, with every hidden field it has: what is sent along without being seen is part of the form.
    /// </summary>
    public static async Task<HttpResponseMessage> SubmitAsync(HttpClient browser, string page, string mark, string? target = null, params (string Name, string Value)[] fields)
    {
        string html = await browser.GetStringAsync(page);
        string form = FormRegex().Matches(html).Select(m => m.Value).FirstOrDefault(f => f.Contains(mark, StringComparison.Ordinal)) ?? string.Empty;
        Assert.True(form.Length > 0, $"{page} has no form with {mark}");
        var sent = fields.Select(f => KeyValuePair.Create(f.Name, f.Value)).ToList();
        foreach (string input in HiddenRegex().Matches(form).Select(m => m.Value))
        {
            string name = Attribute(input, "name");
            if (name.Length > 0 && !fields.Any(f => f.Name == name))
            {
                sent.Add(KeyValuePair.Create(name, Attribute(input, "value")));
            }
        }

        string action = Attribute(form[..form.IndexOf('>')], "action");
        return await browser.PostAsync(target ?? (action.Length > 0 ? action : page), new FormUrlEncodedContent(sent));
    }

    /// <summary>The page as somebody reads it: the text without markup, with the notice that pops up.</summary>
    public static async Task<string> TextAsync(HttpClient browser, string page) => TextOf(await browser.GetStringAsync(page));

    public static string TextOf(string html) => BlankRegex().Replace(WebUtility.HtmlDecode(TagRegex().Replace(NoticeRegex().Replace(html, " $1 "), " ")), " ");

    private static string Attribute(string tag, string name) => WebUtility.HtmlDecode(Regex.Match(tag, $"\\s{name}=\"([^\"]*)\"").Groups[1].Value);

    [GeneratedRegex("<form\\b.*?</form>", RegexOptions.Singleline)]
    private static partial Regex FormRegex();

    [GeneratedRegex("<input\\b[^>]*type=\"hidden\"[^>]*>")]
    private static partial Regex HiddenRegex();

    [GeneratedRegex("<[^>]*data-toast=\"([^\"]*)\"[^>]*>")]
    private static partial Regex NoticeRegex();

    [GeneratedRegex("<[^>]*>")]
    private static partial Regex TagRegex();

    [GeneratedRegex("\\s+")]
    private static partial Regex BlankRegex();
}

/// <summary>
/// The pages of the platform and the dashboard, used as somebody uses them: a new company and who runs it, the domains to confirm, the account the
/// messages of MatMail leave through, the platform administrators, and what the administration says is to do next.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class PlatformPagesTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    private const string EditPage = "/Platform/Tenants/Edit";
    private const string TheForm = "name=\"Input.Name\"";
    private readonly PageDriver _pages = new(site);

    private static string Id(long id) => id.ToString(CultureInfo.InvariantCulture);

    private Task<bool> ExistsAsync(string company) => _pages.ReadAsync(db => db.Tenants.AnyAsync(t => t.Name == company));

    // ---- companies -------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_new_company_with_myself_is_open_right_away()
    {
        HttpClient admin = await _pages.SignedInAsync();
        string name = PageDriver.New("Mine");
        HttpResponseMessage answer = await PageDriver.SubmitAsync(admin, EditPage, TheForm, null, ("Input.Name", name), ("Input.Administrator", "me"));
        Assert.Equal((HttpStatusCode.Redirect, "/Admin"), (answer.StatusCode, answer.Headers.Location?.OriginalString));

        string dashboard = await PageDriver.TextAsync(admin, "/Admin");
        Assert.Contains($"{name} was created.", dashboard);
        Assert.Contains("Add your domain.", dashboard);
        Assert.DoesNotContain("as a platform administrator", dashboard);   // it is one of their own companies

        // and it stands at their switcher, and in the list with who runs it
        Assert.Contains("admin", await PageDriver.TextAsync(admin, $"/Platform/Tenants?Search={Uri.EscapeDataString(name)}"));
    }

    [DbFact]
    public async Task A_new_company_gets_a_new_person_or_asks_somebody_who_has_an_account()
    {
        HttpClient admin = await _pages.SignedInAsync();
        User known = await _pages.PersonAsync(await _pages.HomeAsync(), "known");
        string fresh = $"boss-{Guid.NewGuid().ToString("N")[..8]}@example.net";
        foreach ((string email, string badge) in new[] { (fresh, string.Empty), (known.Email!, "Invited") })
        {
            string name = PageDriver.New("Customer");
            HttpResponseMessage answer = await PageDriver.SubmitAsync(admin, EditPage, TheForm, null,
                ("Input.Name", name), ("Input.Administrator", "other"), ("Input.AdminEmail", email), ("Input.AdminName", "The Boss"), ("Input.AdminPassword", "Boss-Passw0rd!"));
            Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
            string page = answer.Headers.Location!.OriginalString;
            Assert.StartsWith(EditPage, page);

            string text = await PageDriver.TextAsync(admin, page);
            Assert.Contains($"{name} was created.", text);
            Assert.Contains($"{email} {badge}", text);
            Assert.Contains("Open", text);
            Assert.Contains("Add me", text);   // the platform administrator does not belong to it
        }

        // the new person signs in with the address, the invited one is still who they were
        HttpClient boss = await _pages.SignedInAsync(fresh, "Boss-Passw0rd!");
        Assert.NotNull(boss);
        Assert.Equal(1, await _pages.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(u => u.Email == known.Email)));
    }

    [DbFact]
    public async Task A_refused_company_leaves_nothing_behind_and_keeps_what_was_typed()
    {
        HttpClient admin = await _pages.SignedInAsync();
        string name = PageDriver.New("Never");
        foreach ((string email, string password, string expected) in new[]
                 {
                     (string.Empty, "Boss-Passw0rd!", UserService.EmailMissing), ("no address", "Boss-Passw0rd!", AccountNames.EmailInvalid), ("never@example.net", "short", "at least 10 characters"),
                 })
        {
            HttpResponseMessage answer = await PageDriver.SubmitAsync(admin, EditPage, TheForm, null,
                ("Input.Name", name), ("Input.Administrator", "other"), ("Input.AdminEmail", email), ("Input.AdminName", "Never"), ("Input.AdminPassword", password));
            string html = await answer.Content.ReadAsStringAsync();
            Assert.Equal((email, HttpStatusCode.OK), (email, answer.StatusCode));
            Assert.Contains(expected, PageDriver.TextOf(html), StringComparison.OrdinalIgnoreCase);
            Assert.Contains($"value=\"{name}\"", html);
            Assert.False(await ExistsAsync(name));
            Assert.False(await _pages.ReadAsync(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Email == "never@example.net")));
        }

        // a name that is taken belongs to the field of the name
        Tenant taken = await _pages.CompanyAsync("Taken");
        HttpResponseMessage twice = await PageDriver.SubmitAsync(admin, EditPage, TheForm, null, ("Input.Name", taken.Name), ("Input.Administrator", "me"));
        Assert.Contains("A company with this name already exists.", PageDriver.TextOf(await twice.Content.ReadAsStringAsync()));
    }

    /// <summary>A page from before the update has other fields: what it sends must not make a company without the administrator who was typed.</summary>
    [DbFact]
    public async Task A_new_company_is_not_made_while_nobody_has_said_who_runs_it()
    {
        HttpClient admin = await _pages.SignedInAsync();
        string name = PageDriver.New("Old page");
        HttpResponseMessage answer = await PageDriver.SubmitAsync(admin, EditPage, TheForm, null, ("Input.Name", name), ("Input.AdminLogin", "boss"), ("Input.AdminPassword", "Boss-Passw0rd!"));
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        string html = await answer.Content.ReadAsStringAsync();
        Assert.Contains("Choose one of the options.", PageDriver.TextOf(html));
        Assert.DoesNotMatch("name=\"Input\\.Administrator\"[^>]*\\schecked", html);
        Assert.Matches("name=\"Input\\.Administrator\" value=\"me\"[^>]*\\schecked", await admin.GetStringAsync(EditPage));
        Assert.False(await ExistsAsync(name));
    }

    [DbFact]
    public async Task The_page_of_a_company_says_who_runs_it_and_lets_me_in()
    {
        Tenant company = await _pages.CompanyAsync("Lonely");
        HttpClient admin = await _pages.SignedInAsync();
        string page = $"{EditPage}?id={company.Id}";
        Assert.Contains("Nobody manages this company yet.", await PageDriver.TextAsync(admin, page));

        HttpResponseMessage added = await PageDriver.SubmitAsync(admin, page, TheForm, page + "&handler=AddMe");
        Assert.Equal(HttpStatusCode.Redirect, added.StatusCode);
        string text = await PageDriver.TextAsync(admin, page);
        Assert.Contains($"You belong to {company.Name} now.", text);
        Assert.DoesNotContain("Nobody manages this company yet.", text);
        Assert.DoesNotContain("Add me", text);
        Assert.Contains("Guest", text);
        Assert.True(await _pages.ReadAsync(db => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == company.Id && m.User!.Username == PlatformFactory.AdminUser)));
    }

    [DbFact]
    public async Task The_company_of_a_platform_administrator_stays_and_another_one_can_go()
    {
        HttpClient admin = await _pages.SignedInAsync();
        long home = await _pages.HomeAsync();
        string page = $"{EditPage}?id={home}";
        string own = await admin.GetStringAsync(page);
        Assert.DoesNotContain("Input.IsActive", own);   // what is refused is not offered
        Assert.DoesNotContain("handler=Delete", own);
        Assert.Equal(HttpStatusCode.Redirect, (await PageDriver.SubmitAsync(admin, page, TheForm, page + "&handler=Delete")).StatusCode);
        Assert.Contains(TenantService.HasPlatformAdministrator, await PageDriver.TextAsync(admin, page));

        // nor can it be switched off: everybody they work with would be out
        string name = await _pages.ReadAsync(db => db.Tenants.Where(t => t.Id == home).Select(t => t.Name).SingleAsync());
        HttpResponseMessage off = await PageDriver.SubmitAsync(admin, page, TheForm, null, ("Input.Name", name), ("Input.IsActive", "false"));
        Assert.Contains(TenantService.OwnStaysOn, PageDriver.TextOf(await off.Content.ReadAsStringAsync()));
        Assert.True(await _pages.ReadAsync(db => db.Tenants.Where(t => t.Id == home).Select(t => t.IsActive).SingleAsync()));

        Tenant other = await _pages.CompanyAsync("Gone");
        string theirs = $"{EditPage}?id={other.Id}";
        string offered = await admin.GetStringAsync(theirs);
        Assert.Contains("Input.IsActive", offered);
        Assert.Contains("handler=Delete", offered);
        HttpResponseMessage deleted = await PageDriver.SubmitAsync(admin, theirs, TheForm, theirs + "&handler=Delete");
        Assert.Equal("/Platform/Tenants", deleted.Headers.Location?.OriginalString);
        Assert.Contains($"{other.Name} was deleted.", await PageDriver.TextAsync(admin, "/Platform/Tenants"));
        Assert.False(await ExistsAsync(other.Name));

        // a page of a company that is gone says so and leads to the list
        HttpResponseMessage gone = await admin.GetAsync(theirs);
        Assert.Equal((HttpStatusCode.Redirect, "/Platform/Tenants"), (gone.StatusCode, gone.Headers.Location?.OriginalString));
        Assert.Contains("This entry no longer exists.", await PageDriver.TextAsync(admin, "/Platform/Tenants"));
    }

    [DbFact]
    public async Task Nothing_new_is_made_without_choosing_a_company()
    {
        Tenant company = await _pages.CompanyAsync("Chosen");
        HttpClient admin = await _pages.SignedInAsync();
        foreach ((string what, string form) in new[] { ("account", "/Admin/Accounts/Edit"), ("mailbox", "/Admin/Mailboxes/Edit"), ("domain", "/Admin/Domains/Edit"), ("user", "/Admin/Users/New") })
        {
            string page = $"/Platform/New?What={what}";
            HttpResponseMessage nothing = await PageDriver.SubmitAsync(admin, page, "name=\"TenantId\"");
            Assert.Equal((what, HttpStatusCode.OK), (what, nothing.StatusCode));
            Assert.Contains("Choose a company.", PageDriver.TextOf(await nothing.Content.ReadAsStringAsync()));

            HttpResponseMessage chosen = await PageDriver.SubmitAsync(admin, page, "name=\"TenantId\"", null, ("TenantId", Id(company.Id)));
            Assert.Equal((what, form), (what, chosen.Headers.Location?.OriginalString));
        }
    }

    // ---- domains, settings, administrators, people -----------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_domain_waits_until_the_platform_confirms_it()
    {
        Tenant company = await _pages.CompanyAsync("Domains");
        string name = $"d{Guid.NewGuid().ToString("N")[..8]}.example";
        await _pages.WriteAsync(db => db.Domains.Add(new Domain { TenantId = company.Id, Name = name }));
        long id = await _pages.ReadAsync(db => db.Domains.IgnoreQueryFilters().Where(d => d.Name == name).Select(d => d.Id).SingleAsync());
        Task<bool> ConfirmedAsync() => _pages.ReadAsync(db => db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Id == id && d.VerifiedDate != null));

        HttpClient admin = await _pages.SignedInAsync();
        Assert.Contains("Domains to confirm:", await PageDriver.TextAsync(admin, "/Platform"));
        const string waiting = "/Platform/Domains?Status=waiting";
        string list = await admin.GetStringAsync(waiting);
        Assert.Contains($"Does {name} belong to {company.Name}?", WebUtility.HtmlDecode(list));
        Assert.False(await ConfirmedAsync());

        HttpResponseMessage answer = await PageDriver.SubmitAsync(admin, waiting, $"name=\"id\" value=\"{id}\"");
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        Assert.Contains("Status=waiting", answer.Headers.Location!.OriginalString);   // back to the ones that still wait
        string after = await PageDriver.TextAsync(admin, answer.Headers.Location.OriginalString);
        Assert.Contains("The domain is confirmed.", after);
        Assert.DoesNotContain(name, after);
        Assert.True(await ConfirmedAsync());
    }

    [DbFact]
    public async Task Whoever_confirms_a_domain_reads_who_has_an_address_of_it_elsewhere()
    {
        Tenant company = await _pages.CompanyAsync("Owns it"), other = await _pages.CompanyAsync("Typed it");
        string name = $"d{Guid.NewGuid().ToString("N")[..8]}.example";
        await _pages.WriteAsync(db => db.Domains.Add(new Domain { TenantId = company.Id, Name = name }));
        long id = await _pages.ReadAsync(db => db.Domains.IgnoreQueryFilters().Where(d => d.Name == name).Select(d => d.Id).SingleAsync());
        User elsewhere = await _pages.PersonAsync(other.Id, "elsewhere"), proven = await _pages.PersonAsync(other.Id, "proven"), own = await _pages.PersonAsync(company.Id, "own"), boss = await _pages.PersonAsync(company.Id, "boss", [.. Permissions.All]);
        foreach (User person in new[] { elsewhere, own, proven })
        {
            DateTime? confirmed = person == proven ? DateTime.UtcNow : null;   // a link reached them there: the address is theirs
            await _pages.WorkAsync((_, db) => db.Users.IgnoreQueryFilters().Where(u => u.Id == person.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, $"{person.Username}@{name}").SetProperty(u => u.EmailConfirmedDate, confirmed)));
        }

        const string sentence = "People of other companies have an unconfirmed e-mail of this domain:";
        string who = $"{elsewhere.DisplayName} ({other.Name})", waiting = $"/Platform/Domains?Status=waiting&TenantId={Id(company.Id)}";
        HttpClient admin = await _pages.SignedInAsync();
        string list = WebUtility.HtmlDecode(await admin.GetStringAsync(waiting));
        Assert.Contains($"Does {name} belong to {company.Name}? {sentence} {who}\"", list);   // the question, and nobody else in it
        Assert.Contains(who, PageDriver.TextOf(list));

        // the name leads to the account, in its company
        HttpResponseMessage there = await PageDriver.SubmitAsync(admin, waiting, $"/Admin/Users/Edit?id={Id(elsewhere.Id)}\"");
        Assert.Equal($"/Admin/Users/Edit?id={Id(elsewhere.Id)}", there.Headers.Location?.OriginalString);
        Assert.Contains(elsewhere.DisplayName, await PageDriver.TextAsync(admin, there.Headers.Location!.OriginalString));

        // the page of the domain says it too, to the platform. The company reads that it waits, not who is in another one.
        await PageDriver.SubmitAsync(admin, waiting, $"/Admin/Domains/Edit?id={Id(id)}\"");
        string page = $"/Admin/Domains/Edit?id={Id(id)}";
        Assert.Contains($"{sentence} {who}", await PageDriver.TextAsync(admin, page));
        string theirs = await PageDriver.TextAsync(await _pages.SignedInAsync(boss.Email!), page);
        Assert.Contains("Not confirmed", theirs);
        Assert.DoesNotContain(sentence, theirs);
        Assert.DoesNotContain(elsewhere.DisplayName, theirs);

        // it can be confirmed all the same: nobody is moved, and the account stays named where the domain is
        await PageDriver.SubmitAsync(admin, waiting, $"name=\"id\" value=\"{Id(id)}\"");
        Assert.True(await _pages.ReadAsync(db => db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Id == id && d.VerifiedDate != null)));
        User still = await _pages.ReadAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == elsewhere.Id));
        Assert.Equal((other.Id, $"{elsewhere.Username}@{name}"), (still.TenantId, still.Email));
        await PageDriver.SubmitAsync(admin, $"/Platform/Domains?TenantId={Id(company.Id)}", $"/Admin/Domains/Edit?id={Id(id)}\"");
        Assert.Contains(who, await PageDriver.TextAsync(admin, page));
    }

    [DbFact]
    public async Task The_messages_of_MatMail_leave_through_the_account_that_was_chosen()
    {
        Tenant company = await _pages.CompanyAsync("Sender");
        string address = $"system-{Guid.NewGuid().ToString("N")[..8]}@example.net";
        await _pages.WriteAsync(db => db.MailAccounts.AddRange(
            new MailAccount { TenantId = company.Id, Name = "Sends", Address = address, SendHost = "smtp.example.net" },
            new MailAccount { TenantId = company.Id, Name = "Only fetches", Address = "fetch-" + address },
            new MailAccount { TenantId = company.Id, Name = "For backups", Address = "backup-" + address, SendHost = "smtp.example.net", Role = MailAccountRole.Backup }));
        long id = await _pages.ReadAsync(db => db.MailAccounts.IgnoreQueryFilters().Where(a => a.Address == address).Select(a => a.Id).SingleAsync());
        Task<long?> UsedAsync() => _pages.WorkAsync(async (services, _) => await services.GetRequiredService<SystemMailSetting>().ChosenAsync());

        HttpClient admin = await _pages.SignedInAsync();
        const string page = "/Platform/Settings";
        string text = await PageDriver.TextAsync(admin, page);
        Assert.Contains($"{address} – {company.Name}", text);
        Assert.DoesNotContain("fetch-" + address, text);
        Assert.DoesNotContain("backup-" + address, text);

        async Task<HttpResponseMessage> SaveAsync(string account)
        {
            string html = await admin.GetStringAsync(page);
            var fields = Regex.Matches(html, "<input\\b[^>]*name=\"(Input\\.[A-Za-z]+)\"[^>]*>")
                .Where(m => !m.Value.Contains("checkbox") && !m.Value.Contains("hidden"))
                .Select(m => (m.Groups[1].Value, WebUtility.HtmlDecode(Regex.Match(m.Value, "\\svalue=\"([^\"]*)\"").Groups[1].Value)))
                .Append(("Input.SystemMailAccountId", account)).ToArray();
            return await PageDriver.SubmitAsync(admin, page, "name=\"Input.SystemMailAccountId\"", null, fields);
        }

        Assert.Equal(HttpStatusCode.Redirect, (await SaveAsync(Id(id))).StatusCode);
        Assert.Equal(id, await UsedAsync());
        Assert.Contains($"value=\"{id}\" selected", (await admin.GetStringAsync(page)).Replace(" selected=\"selected\" value=\"" + id + "\"", $" value=\"{id}\" selected"));

        // one that is not offered is refused, and the setting stays
        HttpResponseMessage wrong = await SaveAsync("987654");
        Assert.Equal(HttpStatusCode.OK, wrong.StatusCode);
        Assert.Equal(id, await UsedAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await SaveAsync(string.Empty)).StatusCode);
        Assert.Null(await UsedAsync());
    }

    [DbFact]
    public async Task A_platform_administrator_is_looked_at_before_they_get_the_right()
    {
        Tenant company = await _pages.CompanyAsync("Partner");
        User person = await _pages.PersonAsync(company.Id, "partner");
        HttpClient admin = await _pages.SignedInAsync();
        const string list = "/Platform/Administrators", add = list + "/Add", field = "name=\"Email\"";
        Task<bool> IsOneAsync() => _pages.ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == person.Id).Select(u => u.IsSystemAdmin).SingleAsync());

        // only one: they are marked as oneself, and nobody can take the right away from them
        string only = await admin.GetStringAsync(list);
        Assert.Contains("You", PageDriver.TextOf(only));
        Assert.DoesNotContain("Remove the right", only);

        HttpResponseMessage nobody = await PageDriver.SubmitAsync(admin, add, field, null, ("Email", "nobody@example.net"));
        Assert.Contains(PlatformAdminService.NoAccount, PageDriver.TextOf(await nobody.Content.ReadAsStringAsync()));

        HttpResponseMessage found = await PageDriver.SubmitAsync(admin, add, field, null, ("Email", person.Email!));
        string second = await found.Content.ReadAsStringAsync();
        Assert.Contains(person.DisplayName, second);
        Assert.Contains($"The administrators of {company.Name} manage this account.", PageDriver.TextOf(second));
        Assert.Contains($"name=\"personId\" value=\"{person.Id}\"", second);
        Assert.False(await IsOneAsync());

        HttpResponseMessage given = await PageDriver.SubmitAsync(admin, add, field, add + "?handler=Give", ("personId", Id(person.Id)));
        Assert.Equal(list, given.Headers.Location?.OriginalString);
        Assert.True(await IsOneAsync());

        // they came into a company by the right: the tick is there, and taking the right away ends that as well
        await _pages.WorkAsync(async (services, db) =>
        {
            Tenant opened = await _pages.CompanyAsync("Opened");
            long role = await TenantService.AdministratorRoleIdAsync(db, opened.Id);
            MembershipService.AddMember(db, opened.Id, person.Id, [role]);
            return await db.SaveChangesAsync();
        });
        string row = $"name=\"personId\" value=\"{person.Id}\"";
        string html = await admin.GetStringAsync(list);
        Assert.Contains("Also remove them from: Opened", PageDriver.TextOf(html));
        Assert.Contains($"away from {person.DisplayName}? The account stays.", PageDriver.TextOf(html));
        HttpResponseMessage taken = await PageDriver.SubmitAsync(admin, list, row, null, ("leaveCompanies", "true"));
        Assert.Equal(list, taken.Headers.Location?.OriginalString);
        Assert.False(await IsOneAsync());
        Assert.False(await _pages.ReadAsync(db => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.UserId == person.Id)));
    }

    [DbFact]
    public async Task The_people_of_the_platform_are_found_in_every_company_they_work_in()
    {
        (Tenant home, Tenant other) = (await _pages.CompanyAsync("Home"), await _pages.CompanyAsync("Other"));
        User person = await _pages.PersonAsync(home.Id, "both");
        await _pages.WriteAsync(db => db.TenantMemberships.Add(new TenantMembership { TenantId = other.Id, UserId = person.Id }));
        HttpClient admin = await _pages.SignedInAsync();

        foreach (string page in new[] { $"/Platform/Users?TenantId={home.Id}", $"/Platform/Users?TenantId={other.Id}", $"/Platform/Users?Status=members&Search={person.DisplayName}" })
        {
            string text = await PageDriver.TextAsync(admin, page);
            Assert.Contains(person.Email!, text);
            Assert.Matches($"{home.Name},? {other.Name}", text);   // at home first
        }

        Assert.DoesNotContain(person.Email!, await PageDriver.TextAsync(admin, $"/Platform/Users?Status=identity&Search={person.DisplayName}"));
        Assert.DoesNotContain(person.Email!, await PageDriver.TextAsync(admin, $"/Platform/Users?Status=unconfirmed&Search={person.DisplayName}"));
        await _pages.WorkAsync(async (_, db) =>
        {
            (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == person.Id)).SetEmail(person.Email, null);
            return await db.SaveChangesAsync();
        });
        Assert.Contains(person.Email!, await PageDriver.TextAsync(admin, $"/Platform/Users?Status=unconfirmed&Search={person.DisplayName}"));
    }

    // ---- the dashboard ---------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_next_steps_appear_and_go_and_everybody_sees_only_their_own()
    {
        AppConfig config = site.Services.GetRequiredService<AppConfig>();
        bool direct = config.Queue.AllowDirectDelivery;
        config.Queue.AllowDirectDelivery = false;
        try
        {
            Tenant company = await _pages.CompanyAsync("Beginner");
            User boss = await _pages.PersonAsync(company.Id, "boss", [.. Permissions.All]);
            HttpClient browser = await _pages.SignedInAsync(boss.Username!);
            async Task<string> StepsAsync(HttpClient who)
            {
                string html = await who.GetStringAsync("/Admin");
                int from = html.IndexOf("Next steps", StringComparison.Ordinal);
                Assert.True(from > 0, "The dashboard has no next steps");
                return PageDriver.TextOf(html[from..html.IndexOf("</section>", from, StringComparison.Ordinal)]);
            }

            string steps = await StepsAsync(browser);
            foreach (string step in new[] { "Add your domain.", "Add the account MatMail fetches your mail from.", "Add more people.", "People without a mailbox: 1" })
            {
                Assert.Contains(step, steps);
            }

            // the domain, an account that fails, a second person: what is done goes, what is broken comes first
            await _pages.WriteAsync(db =>
            {
                db.Domains.Add(new Domain { TenantId = company.Id, Name = $"b{Guid.NewGuid().ToString("N")[..8]}.example" });
                db.MailAccounts.Add(new MailAccount { TenantId = company.Id, Name = "Provider", Address = "a@example.net", LastSyncState = SyncState.Error });
            });
            User second = await _pages.PersonAsync(company.Id, "second", Permissions.DomainsManage);
            steps = await StepsAsync(browser);
            Assert.StartsWith("Next steps Provider reports an error. Check", steps);
            Assert.DoesNotContain("Add", steps);
            Assert.Contains("People without a mailbox: 1", steps);   // the second one has no mail here

            // somebody who only looks after the domains is not asked about the rest
            Assert.Contains("Everything is set up.", await StepsAsync(await _pages.SignedInAsync(second.Username!)));

            await _pages.WorkAsync(async (services, db) =>
            {
                foreach (User person in new[] { boss, second })
                {
                    await services.GetRequiredService<MailboxService>().CreateMailboxAsync(person.DisplayName, MailboxType.Personal, person.Id, company.Id);
                }

                return await db.MailAccounts.IgnoreQueryFilters().Where(a => a.TenantId == company.Id).ExecuteUpdateAsync(set => set.SetProperty(a => a.LastSyncState, SyncState.Ok));
            });
            Assert.Contains("Everything is set up.", await StepsAsync(browser));
        }
        finally
        {
            config.Queue.AllowDirectDelivery = direct;
        }
    }

    [DbFact]
    public async Task The_dashboard_shows_the_events_without_the_sign_ins_and_nobody_without_a_right_gets_in()
    {
        Tenant company = await _pages.CompanyAsync("Events");
        User boss = await _pages.PersonAsync(company.Id, "boss", [.. Permissions.All]);
        await _pages.WriteAsync(db => db.ActivityLogs.Add(new ActivityLog { TenantId = company.Id, Category = ActivityCategory.Admin, Message = "Something was changed." }));
        HttpClient browser = await _pages.SignedInAsync(boss.Username!);
        string text = await PageDriver.TextAsync(browser, "/Admin");
        Assert.Contains("Something was changed.", text);
        Assert.DoesNotContain("signed in", text);
        Assert.Contains("signed in", await PageDriver.TextAsync(browser, "/Admin/Logs"));

        User plain = await _pages.PersonAsync(company.Id, "plain");
        HttpResponseMessage refused = await (await _pages.SignedInAsync(plain.Username!)).GetAsync("/Admin");
        Assert.Equal((HttpStatusCode.Redirect, "/Account/AccessDenied"), (refused.StatusCode, refused.Headers.Location?.OriginalString));
    }

    // ---- connections without MatIdentity ---------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Without_MatIdentity_the_page_says_so_and_what_to_do()
    {
        HttpClient admin = await _pages.SignedInAsync();
        string html = await admin.GetStringAsync("/Platform/Connections"), text = PageDriver.TextOf(html);
        Assert.Contains("MatIdentity is not connected. Everybody signs in with a password.", text);
        Assert.Contains("MATIDENTITY_AUTHORITY=https://id.example.com MATIDENTITY_CLIENT_ID=matmail MATIDENTITY_CLIENT_SECRET=", text);
        Assert.Contains("http://localhost/signin-oidc", text);   // the address this platform administrator has opened MatMail under
        Assert.DoesNotContain("New people through MatIdentity", text);
        Assert.Contains("data-connections", html);   // the area of the shared package, below "Technical details"
        Assert.Contains("Not connected", await PageDriver.TextAsync(admin, "/Platform"));
    }
}

/// <summary>The page of the connections while MatIdentity is connected: who is, and where new people go.</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class ConnectedPagesTests(IdentityPlatformFactory site) : IClassFixture<IdentityPlatformFactory>
{
    private const string Page = "/Platform/Connections";
    private const string TheForm = "name=\"Company\"";
    private const string Warning = "Choose a company, or new people are turned away.";
    private readonly PageDriver _pages = new(site);

    [DbFact]
    public async Task Connected_shows_who_and_asks_where_new_people_go()
    {
        HttpClient admin = await _pages.SignedInAsync();
        long home = await _pages.HomeAsync();
        string text = await PageDriver.TextAsync(admin, Page);
        Assert.Contains("Connected with identity.test.", text);
        Assert.Contains("Everybody signs in with MatIdentity or with a password.", text);
        Assert.Contains("MatIdentity Connected", await PageDriver.TextAsync(admin, "/Platform"));
        Assert.Contains("Connected people: 0 of 1", text);
        Assert.DoesNotContain(Warning, text);   // there is only one company: that is where they go
        Assert.DoesNotContain(Warning, await PageDriver.TextAsync(admin, "/Platform"));
        Assert.DoesNotContain("The secret is missing.", text);

        // a second company and nothing chosen: nobody can tell any more, and the page says what that means
        Tenant second = await _pages.CompanyAsync("Second");
        string name = $"n{Guid.NewGuid().ToString("N")[..8]}.example";
        await _pages.WriteAsync(db => db.Domains.Add(new Domain { TenantId = second.Id, Name = name }));
        text = await PageDriver.TextAsync(admin, Page);
        Assert.Contains(Warning, text);
        Assert.Contains($"{name} – {second.Name}", text);
        Assert.Contains(Warning, await PageDriver.TextAsync(admin, "/Platform"));   // where a platform administrator looks first

        HttpResponseMessage nothing = await PageDriver.SubmitAsync(admin, Page, TheForm, null, ("Company", string.Empty));
        Assert.Contains("Choose a company.", PageDriver.TextOf(await nothing.Content.ReadAsStringAsync()));

        // a company and a released domain, then nobody
        long domain = await _pages.ReadAsync(db => db.Domains.IgnoreQueryFilters().Where(d => d.Name == name).Select(d => d.Id).SingleAsync());
        HttpResponseMessage saved = await PageDriver.SubmitAsync(admin, Page, TheForm, null,
            ("Company", home.ToString(CultureInfo.InvariantCulture)), ("Domains", domain.ToString(CultureInfo.InvariantCulture)));
        Assert.Equal((HttpStatusCode.Redirect, Page), (saved.StatusCode, saved.Headers.Location?.OriginalString));
        Assert.DoesNotContain(Warning, await PageDriver.TextAsync(admin, Page));
        NewPeopleView view = await ViewAsync();
        Assert.Equal((home, false, true), (view.CompanyId, view.Nobody, view.Domains.Single(d => d.Id == domain).Released));

        await PageDriver.SubmitAsync(admin, Page, TheForm, null, ("Company", "nobody"));
        view = await ViewAsync();
        Assert.Equal((null, true, false), (view.CompanyId, view.Nobody, view.Domains.Single(d => d.Id == domain).Released));
        Assert.DoesNotContain(Warning, await PageDriver.TextAsync(admin, Page));   // that was decided
        Assert.DoesNotContain(Warning, await PageDriver.TextAsync(admin, "/Platform"));

        await _pages.WorkAsync(async (_, db) =>
        {
            (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Username == PlatformFactory.AdminUser)).ExternalSubject = "subject-of-admin";
            return await db.SaveChangesAsync();
        });
        Assert.Contains("Connected people: 1 of 1", await PageDriver.TextAsync(admin, Page));
        Assert.Contains("admin", await PageDriver.TextAsync(admin, "/Platform/Users?Status=identity"));
    }

    [DbFact]
    public async Task A_MatIdentity_that_does_not_answer_is_not_called_connected()
    {
        HttpClient admin = await _pages.SignedInAsync();
        site.IdentityAnswers = false;
        try
        {
            string text = await PageDriver.TextAsync(admin, Page);
            Assert.Contains("identity.test does not answer. Until it does, only a password works.", text);
            Assert.DoesNotContain("Connected with", text);
            Assert.DoesNotContain("Everybody signs in with MatIdentity", text);
            Assert.Contains("Company for new people", text);   // what is set stays within reach
            Assert.Contains("MatIdentity Does not answer", await PageDriver.TextAsync(admin, "/Platform"));

            // the page after an error says it as well
            HttpResponseMessage nothing = await PageDriver.SubmitAsync(admin, Page, TheForm, null, ("Company", string.Empty));
            Assert.Contains("identity.test does not answer.", PageDriver.TextOf(await nothing.Content.ReadAsStringAsync()));
        }
        finally
        {
            site.IdentityAnswers = true;
        }

        Assert.Contains("Connected with identity.test.", await PageDriver.TextAsync(admin, Page));
    }

    private Task<NewPeopleView> ViewAsync() => _pages.WorkAsync(async (services, _) => (await services.GetRequiredService<NewPeopleService>().GetAsync())!);
}

/// <summary>With <c>MATIDENTITY_AUTHORITY</c>, but without the secret: MatIdentity would refuse every sign-in.</summary>
public sealed class NoSecretPlatformFactory : PlatformFactory
{
    public NoSecretPlatformFactory()
        : base(withKey: true, authority: IdentityPlatformFactory.Authority)
        => Environment.SetEnvironmentVariable(MatPlatformSettings.ClientSecretVariable, null);
}

[Collection(PlatformWebCollection.Name)]
public sealed class SecretMissingPagesTests(NoSecretPlatformFactory site) : IClassFixture<NoSecretPlatformFactory>
{
    [DbFact]
    public async Task A_missing_secret_is_named()
    {
        var pages = new PageDriver(site);
        HttpClient admin = await pages.SignedInAsync();
        string text = await PageDriver.TextAsync(admin, "/Platform/Connections");
        Assert.Contains("The secret is missing. Set MATIDENTITY_CLIENT_SECRET and restart MatMail.", text);
        Assert.DoesNotContain("Connected with", text);
        Assert.DoesNotContain("New people through MatIdentity", text);
        Assert.Contains("Not connected", await PageDriver.TextAsync(admin, "/Platform"));
    }
}
