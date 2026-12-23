using System.Net;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>A company of its own for each test, with a confirmed domain and an administrator who is signed in, and what the pages of people and mailboxes need.</summary>
public abstract class PeoplePagesFixture(PlatformFactory site)
{
    protected const string Password = PlatformFactory.AdminPassword;
    protected const string New = "/Admin/Users/New";

    /// <param name="Browser">Signed in as Ada, the administrator.</param>
    protected sealed record Company(long Id, string Domain, User Ada, HttpClient Browser);

    protected async Task<Company> CompanyAsync()
    {
        string domain = $"c{Guid.NewGuid().ToString("N")[..10]}.test";
        long id = await WorkAsync(async (services, db) =>
        {
            (Tenant? tenant, string? error) = await services.GetRequiredService<TenantService>().CreateAsync(domain, null);
            Assert.Null(error);
            db.Domains.Add(new Domain { TenantId = tenant!.Id, Name = domain, VerifiedDate = DateTime.UtcNow });
            await db.SaveChangesAsync();
            return tenant.Id;
        });
        User ada = await PersonAsync(id, $"ada@{domain}", "Ada", TenantService.AdministratorRoleName);
        return new Company(id, domain, ada, await SignedInAsync(ada.Email!, Password));
    }

    protected Task<User> PersonAsync(long company, string email, string name, string role = TenantService.UserRoleName, bool mailbox = false) => WorkAsync(async (services, db) =>
    {
        long roleId = await RoleAsync(db, company, role);
        (User? user, string? error) = await services.GetRequiredService<UserService>().CreateAsync(
            new UserInput { Email = email, DisplayName = name, Password = Password, RoleIds = [roleId], CreateMailbox = mailbox }, company);
        Assert.Null(error);
        return user!;
    });

    protected Task<int> JoinAsync(User person, long company) => WorkAsync(async (services, db) =>
    {
        db.TenantMemberships.Add(new TenantMembership { TenantId = company, UserId = person.Id });
        db.UserRoles.Add(new UserRole { UserId = person.Id, RoleId = await RoleAsync(db, company, TenantService.UserRoleName) });
        int saved = await db.SaveChangesAsync();
        services.GetRequiredService<SessionCache>().InvalidateUser(person.Id);
        return saved;
    });

    protected Task<long> SharedAsync(long company, string name, string address) => WorkAsync(async (services, _) =>
    {
        var mailboxes = services.GetRequiredService<MailboxService>();
        Mailbox box = await mailboxes.CreateMailboxAsync(name, MailboxType.Shared, null, company);
        Assert.Null(await mailboxes.AddAddressAsync(box, address, isPrimary: true));
        return box.Id;
    });

    protected static Task<long> RoleAsync(MatMailDbContext db, long company, string name)
        => db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == company && r.Name == name).Select(r => r.Id).SingleAsync();

    protected Task<T> ReadAsync<T>(Func<MatMailDbContext, Task<T>> read) => WorkAsync((_, db) => read(db));

    protected async Task<T> WorkAsync<T>(Func<IServiceProvider, MatMailDbContext, Task<T>> work)
    {
        using IServiceScope scope = site.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return await work(scope.ServiceProvider, scope.ServiceProvider.GetRequiredService<MatMailDbContext>());
    }

    protected Task<User?> UserAsync(string email) => ReadAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Email == email));

    protected async Task<HttpClient> SignedInAsync(string name, string password)
    {
        HttpClient browser = Anonymous();
        HttpResponseMessage answer = await SignInAsync(browser, name, password);
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return browser;
    }

    /// <summary>Somebody who is not signed in yet.</summary>
    protected HttpClient Anonymous() => site.Browser();

    protected static Task<HttpResponseMessage> SignInAsync(HttpClient browser, string name, string password)
        => SignIn.PostAsync(browser, "/Account/Login?local=1", "/Account/Login?local=1", new() { ["Input.LoginName"] = name, ["Input.Password"] = password });

    private protected static async Task<PageForm> FormAsync(HttpClient browser, string page) => new(await browser.GetStringAsync(page));

    /// <summary>The page that came back instead of a redirect: it asks, or something is wrong.</summary>
    protected static async Task<string> PageAsync(HttpResponseMessage answer)
    {
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        return await answer.Content.ReadAsStringAsync();
    }

    protected static string Target(HttpResponseMessage answer)
    {
        Assert.Equal(HttpStatusCode.Redirect, answer.StatusCode);
        return answer.Headers.Location!.OriginalString;
    }

    /// <summary>What stands in red below a field.</summary>
    protected static string ErrorAt(string html, string field)
        => WebUtility.HtmlDecode(Regex.Match(html, $"id=\"Input_{field}-err\"[^>]*>([^<]*)<").Groups[1].Value);

    /// <summary>The rows of the table of a page as text, one string for each, the cells with " | " between them.</summary>
    protected static List<string> Rows(string html)
        => Regex.Matches(html, "<tr data-row-href.*?</tr>|<tr>\\s*<td.*?</tr>", RegexOptions.Singleline)
            .Select(row => string.Join(" | ", Regex.Matches(row.Value, "<td[^>]*>(.*?)</td>", RegexOptions.Singleline).Select(cell => Text(cell.Groups[1].Value)))).ToList();

    protected static string Text(string html) => Regex.Replace(WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]+>", " ")), "\\s+", " ").Trim();
}

/// <summary>
/// The pages of people and mailboxes as an administrator uses them: a person with a mailbox and a role takes one page, a question never loses what was
/// typed, and who can open a mailbox and why stands in the list, at the mailbox and at the person.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class PeoplePagesTests(PlatformFactory site) : PeoplePagesFixture(site), IClassFixture<PlatformFactory>
{
    // ---- add a person ----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task One_page_adds_a_person_with_mailbox_and_role()
    {
        Company company = await CompanyAsync();
        long administrator = await ReadAsync(db => RoleAsync(db, company.Id, TenantService.AdministratorRoleName));
        PageForm form = await FormAsync(company.Browser, New);

        // the usual answers stand there already: a mailbox, the role for mail only, and the password is theirs after the first sign-in
        Assert.Equal(("true", "true"), (form["Input.CreateMailbox"], form["Input.MustChangePassword"]));
        Assert.Equal(await ReadAsync(db => RoleAsync(db, company.Id, TenantService.UserRoleName)), long.Parse(form["Input.RoleId"]!));

        string email = $"jana@{company.Domain}";
        string page = Target(await form.With("Input.DisplayName", "Jana Example").With("Input.Email", email).With("Input.Password", Password).With("Input.RoleId", administrator).SendAsync(company.Browser));

        User jana = (await UserAsync(email))!;
        Assert.Equal($"/Admin/Users/Edit?id={jana.Id}", page, ignoreCase: true);
        Assert.Equal((company.Id, true, null), (jana.TenantId, jana.MustChangePassword, jana.Username));
        Assert.Equal([administrator], await ReadAsync(db => db.UserRoles.Where(r => r.UserId == jana.Id).Select(r => r.RoleId).ToArrayAsync()));

        // what to pass on stands there once, without the password
        string html = await company.Browser.GetStringAsync(page);
        Assert.Contains("Give Jana Example these details.", html);
        Assert.Contains("Jana Example was added.", html);
        Assert.DoesNotContain(Password, html);
        Assert.DoesNotContain("these details.", await company.Browser.GetStringAsync(page));

        // which mailbox they have and why, at the person and in the list of the mailboxes
        Assert.Equal([$"Jana Example {email} | Full control | Own mailbox", "Unassigned | Read and edit | Through the role Administrator"], Rows(html));
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Mailboxes")), r => r.StartsWith($"Jana Example {email} | Jana Example | Personal"));
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Users")), r => r.StartsWith($"Jana Example {email} | Administrator | {email} | Never"));
        Assert.Equal(HttpStatusCode.Redirect, (await SignInAsync(Anonymous(), email, Password)).StatusCode);
    }

    [DbFact]
    public async Task An_error_stands_at_its_field_and_nothing_is_made()
    {
        Company company = await CompanyAsync();
        (string Field, string? Value, string Error)[] wrong =
        [
            ("DisplayName", "", UserService.NameMissing),
            ("Email", "", UserService.EmailMissing),
            ("Email", "eva@", AccountNames.EmailInvalid),
            ("Email", company.Ada.Email, "This person already belongs to your company."),
            ("Username", "eva b", AccountNames.UsernameInvalid),
            ("Password", "short", SignInService.PasswordTooShortMessage),
            ("PrimaryAddress", "eva@elsewhere.test", MailboxService.NotOurDomain),
        ];
        foreach ((string field, string? value, string error) in wrong)
        {
            PageForm form = (await FormAsync(company.Browser, New)).With("Input.DisplayName", "Eva").With("Input.Email", $"eva@{company.Domain}").With("Input.Password", Password);
            string html = await PageAsync(await form.With("Input." + field, value).SendAsync(company.Browser));

            Assert.Equal((field, value, error), (field, value, ErrorAt(html, field)));
            Assert.DoesNotContain(Password, html);   // the page never says a password
            Assert.Null(await UserAsync($"eva@{company.Domain}"));
        }

        // whoever is here already is one click away
        PageForm known = (await FormAsync(company.Browser, New)).With("Input.Email", company.Ada.Email);
        Assert.Contains($"/Admin/Users/Edit?id={company.Ada.Id}\"", await PageAsync(await known.SendAsync(company.Browser)));
    }

    [DbFact]
    public async Task An_address_elsewhere_becomes_an_invitation_with_the_same_words_before_anything_else_is_wrong()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User gina = await PersonAsync(other.Id, $"gina@{other.Domain}", "Gina Secret");

        async Task<string> AskAsync(string email)
            => await PageAsync(await (await FormAsync(company.Browser, New)).With("Input.Email", email).SendAsync(company.Browser));   // no name, no password

        // somebody who has an account, and nobody at all in the domain of another company: the same page
        string known = await AskAsync(gina.Email!), nobody = await AskAsync($"nobody@{other.Domain}");
        Assert.Contains("This person gets an invitation. You can create a mailbox once they have accepted.", known);
        Assert.DoesNotContain("data-validation-summary", known);
        Assert.DoesNotContain("Gina", known);
        Assert.Equal(Text(MainOf(nobody)).Replace("nobody@", "gina@"), Text(MainOf(known)));
        Assert.Contains("If this person has no account here yet, the company of their e-mail address has to add them first.", known);

        // back: everything typed is still there; and on: the invitation waits in the list
        string back = await PageAsync(await new PageForm(known).SendAsync(company.Browser, "Form"));
        Assert.Equal(gina.Email, new PageForm(back)["Input.Email"]);
        Assert.Equal("/Admin/Users/Invitations", Target(await new PageForm(known).SendAsync(company.Browser, "Invite")));
        string list = await company.Browser.GetStringAsync("/Admin/Users/Invitations");
        Assert.Contains("The invitation is ready. Ask the person to sign in.", list);
        string row = Assert.Single(Rows(list));
        Assert.StartsWith($"{gina.Email} | Mail only | Ada | ", row);
        Assert.Contains("| Waiting |", row);
        Assert.Contains("<span class=\"mat-nav__badge\">1</span>", list);

        // taking it back
        PageForm withdraw = new(list, "handler=Withdraw");
        Assert.Equal("/Admin/Users/Invitations", Target(await withdraw.SendAsync(company.Browser)));
        list = await company.Browser.GetStringAsync("/Admin/Users/Invitations");
        Assert.Contains("| Withdrawn", Assert.Single(Rows(list)));
        Assert.DoesNotContain("mat-nav__badge", list);
    }

    [DbFact]
    public async Task A_mailbox_without_an_owner_is_asked_about_and_nothing_typed_is_lost()
    {
        Company company = await CompanyAsync();
        string email = $"info@{company.Domain}";
        long box = await SharedAsync(company.Id, "Old office", email);
        await WorkAsync(async (services, db) =>
        {
            await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == box).ExecuteUpdateAsync(s => s.SetProperty(m => m.Type, MailboxType.Personal));
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = company.Id, MailboxId = box, UserId = company.Ada.Id, Access = MailboxAccess.Read });
            return await db.SaveChangesAsync();
        });

        PageForm form = (await FormAsync(company.Browser, New)).With("Input.DisplayName", "Finn").With("Input.Email", email).With("Input.Password", Password).With("Input.Phone", "+49 1");
        string question = await PageAsync(await form.SendAsync(company.Browser));
        Assert.Contains("There is a mailbox with this address (messages: 0). Finn gets it.", question);
        Assert.Contains("These people keep their access: Ada", question);
        Assert.DoesNotContain(Password, question);
        Assert.Null(await UserAsync(email));

        // back to the form: the password is not shown, but it is not lost either; and it asks again, because nobody has said yes
        PageForm back = new(await PageAsync(await new PageForm(question).SendAsync(company.Browser, "Form")));
        Assert.Equal(("Finn", email, "+49 1", ""), (back["Input.DisplayName"], back["Input.Email"], back["Input.Phone"], back["Input.Password"]));
        question = await PageAsync(await back.SendAsync(company.Browser));
        Assert.Contains("Finn gets it.", question);

        string page = Target(await new PageForm(question).SendAsync(company.Browser));
        User finn = (await UserAsync(email))!;
        Assert.Equal("+49 1", finn.Phone);
        Assert.Equal((finn.Id, "Old office"), await ReadAsync(async db => (await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == box).Select(m => m.OwnerUserId).SingleAsync(), "Old office")));
        Assert.Contains("Finn was added and got the mailbox Old office.", WebUtility.HtmlDecode(await company.Browser.GetStringAsync(page)));
        Assert.Equal(HttpStatusCode.Redirect, (await SignInAsync(Anonymous(), email, Password)).StatusCode);
        Assert.Equal(["Finn | Full control | Own mailbox", "Ada | Read | Access given on"], Rows(await company.Browser.GetStringAsync($"/Admin/Mailboxes/Access?id={box}")).Select(Short));

        // The name in front, without the address, and without the day of the access.
        static string Short(string row) => Regex.Replace(Regex.Replace(row, " \\S+@\\S+", ""), "given on .*", "given on");
    }

    [DbFact]
    public async Task Without_a_domain_a_person_is_added_without_a_mailbox()
    {
        Company company = await CompanyAsync();
        await ReadAsync(db => db.Domains.IgnoreQueryFilters().Where(d => d.TenantId == company.Id).ExecuteDeleteAsync());

        string html = await company.Browser.GetStringAsync(New);
        Assert.Contains("Add a domain first.", html);
        Assert.Contains("href=\"/Admin/Domains/Edit\"", html);

        string email = $"kim@{Guid.NewGuid():N}.test";
        PageForm form = new PageForm(html).With("Input.DisplayName", "Kim").With("Input.Email", email).With("Input.Password", Password).With("Input.CreateMailbox", "true");
        string page = Target(await form.SendAsync(company.Browser));
        Assert.Contains("Kim has no mailbox.", await company.Browser.GetStringAsync(page));
    }

    // ---- the page of a person --------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_page_of_a_person_leads_on_where_there_is_none()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User guest = await PersonAsync(other.Id, $"gina@{other.Domain}", "Gina");
        User stranger = await PersonAsync(other.Id, $"sven@{other.Domain}", "Sven");
        await JoinAsync(guest, company.Id);

        foreach ((string page, string target) in new[]
                 {
                     ("/Admin/Users/Edit", "/Admin/Users/New"),
                     ($"/Admin/Users/Edit?id={guest.Id}", $"/Admin/Users/Guest?id={guest.Id}"),
                     ($"/Admin/Users/Edit?id={stranger.Id}", "/Admin/Users"),
                     ($"/Admin/Users/Guest?id={stranger.Id}", "/Admin/Users"),
                     ($"/Admin/Users/Guest?id={company.Ada.Id}", "/Admin/Users"),
                 })
        {
            Assert.Equal((page, target), (page, Target(await company.Browser.GetAsync(page))), StringPairs.IgnoreCase);
        }

        Assert.Contains("This entry no longer exists.", await company.Browser.GetStringAsync("/Admin/Users"));
    }

    [DbFact]
    public async Task A_name_that_stops_working_is_asked_about_first()
    {
        Company company = await CompanyAsync();
        User kim = await PersonAsync(company.Id, "kim@mail.test", "Kim");
        string page = $"/Admin/Users/Edit?id={kim.Id}";
        Assert.Contains("Not confirmed", await company.Browser.GetStringAsync(page));

        PageForm form = (await FormAsync(company.Browser, page)).With("Input.Email", $"kim@{company.Domain}").With("Input.Password", "Another-Passw0rd!");
        string question = await PageAsync(await form.SendAsync(company.Browser));
        Assert.Contains("Mail programs and devices that use “kim@mail.test” need the new name.", WebUtility.HtmlDecode(question));
        Assert.DoesNotContain("Another-Passw0rd!", question);
        Assert.NotNull(await UserAsync("kim@mail.test"));

        // another name than the one that was agreed to is asked about again
        Assert.Contains("person-names", await PageAsync(await new PageForm(question).With("Input.Email", $"kim.two@{company.Domain}").SendAsync(company.Browser)));

        Assert.Equal("/Admin/Users", Target(await new PageForm(question).SendAsync(company.Browser)));
        Assert.Contains($"Kim signs in with kim@{company.Domain} now.", await company.Browser.GetStringAsync("/Admin/Users"));
        Assert.Equal(HttpStatusCode.Redirect, (await SignInAsync(Anonymous(), $"kim@{company.Domain}", "Another-Passw0rd!")).StatusCode);

        // somebody else's name is no question, it is an error at the field
        string taken = await PageAsync(await (await FormAsync(company.Browser, page)).With("Input.Email", company.Ada.Email).SendAsync(company.Browser));
        Assert.Equal(AccountNames.EmailTaken, ErrorAt(taken, "Email"));
    }

    [DbTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Deleting_a_person_deletes_the_mailbox_only_when_somebody_says_so(bool withMailbox)
    {
        Company company = await CompanyAsync();
        User kim = await PersonAsync(company.Id, $"kim@{company.Domain}", "Kim", mailbox: true);
        long box = await ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerUserId == kim.Id).Select(m => m.Id).SingleAsync());

        PageForm form = await FormAsync(company.Browser, $"/Admin/Users/Edit?id={kim.Id}");
        Assert.Equal("false", form["DeleteMailbox"]);   // off until somebody ticks it
        Assert.Equal("/Admin/Users", Target(await form.With("DeleteMailbox", withMailbox ? "true" : "false").SendAsync(company.Browser, "Delete")));

        Assert.Null(await UserAsync(kim.Email!));
        Assert.Equal(withMailbox ? [] : [null], await ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == box).Select(m => m.OwnerUserId).ToArrayAsync()));
        string list = await company.Browser.GetStringAsync("/Admin/Mailboxes");
        Assert.Equal(!withMailbox, Rows(list).Any(r => r.StartsWith($"Kim kim@{company.Domain} No owner | Nobody")));
    }

    [DbFact]
    public async Task A_guest_has_roles_and_mailboxes_here_and_leaves_without_the_account()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User gina = await PersonAsync(other.Id, $"gina@{other.Domain}", "Gina");
        await JoinAsync(gina, company.Id);
        long administrator = await ReadAsync(db => RoleAsync(db, company.Id, TenantService.AdministratorRoleName));

        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Users")), r => r.StartsWith($"Gina {gina.Email} Guest | Mail only | No mailbox | –"));
        string page = $"/Admin/Users/Guest?id={gina.Id}", html = await company.Browser.GetStringAsync(page);
        Assert.Contains("The company this person comes from manages the account.", html);
        Assert.Contains("Gina has no mailbox.", html);
        foreach (string field in new[] { "Password", "Email", "DisplayName", "IsActive" })
        {
            Assert.DoesNotContain($"name=\"Input.{field}\"", html);
        }

        Assert.Equal("/Admin/Users", Target(await new PageForm(html).With("RoleIds", administrator).SendAsync(company.Browser)));
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Users")), r => r.StartsWith($"Gina {gina.Email} Guest | Administrator"));

        Assert.Equal("/Admin/Users", Target(await (await FormAsync(company.Browser, page)).SendAsync(company.Browser, "Remove")));
        Assert.DoesNotContain(gina.Email!, await company.Browser.GetStringAsync("/Admin/Users"));
        Assert.Equal(other.Id, (await UserAsync(gina.Email!))!.TenantId);
    }

    [DbFact]
    public async Task Nobody_takes_the_people_away_from_themselves()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        Task<long> IdAsync(Company at, string role) => ReadAsync(db => RoleAsync(db, at.Id, role));

        // at home: another role without the people is refused at the top of the page, and the role is still there
        string page = $"/Admin/Users/Edit?id={company.Ada.Id}";
        PageForm form = (await FormAsync(company.Browser, page)).With("Input.RoleIds", await IdAsync(company, TenantService.UserRoleName));
        Assert.Contains(UserService.OwnRole, Text(await PageAsync(await form.SendAsync(company.Browser))));
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Users")), r => r.StartsWith($"Ada {company.Ada.Email} | Administrator"));
        Assert.Equal("/Admin/Users", Target(await (await FormAsync(company.Browser, page)).With("Input.JobTitle", "Boss").SendAsync(company.Browser)));

        // the same as a guest who manages the other company
        await JoinAsync(company.Ada, other.Id);
        (long administrator, long mail) = (await IdAsync(other, TenantService.AdministratorRoleName), await IdAsync(other, TenantService.UserRoleName));
        PageForm guest = await FormAsync(other.Browser, $"/Admin/Users/Guest?id={company.Ada.Id}");
        Assert.Equal("/Admin/Users", Target(await guest.With("RoleIds", administrator).SendAsync(other.Browser)));
        PageForm visit = new(await company.Browser.GetStringAsync("/Account/Companies"), $"value=\"{other.Id}\"");
        await visit.SendAsync(company.Browser);
        PageForm own = await FormAsync(company.Browser, $"/Admin/Users/Guest?id={company.Ada.Id}");
        Assert.Contains(UserService.OwnRole, Text(await PageAsync(await own.With("RoleIds", mail).SendAsync(company.Browser))));

        // somebody else can
        guest = await FormAsync(other.Browser, $"/Admin/Users/Guest?id={company.Ada.Id}");
        Assert.Equal("/Admin/Users", Target(await guest.With("RoleIds", mail).SendAsync(other.Browser)));
        Assert.Contains(await ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters().Where(a => a.TenantId == other.Id).Select(a => a.Message).ToListAsync()),
            m => m == $"The roles of '{company.Ada.Email}' were changed.");
    }

    /// <summary>Whoever sits down at the open browser of an administrator must not make the account their own: the account page asks, and this page is no way round it.</summary>
    [DbFact]
    public async Task Ones_own_password_and_address_need_more_than_an_open_browser()
    {
        Company company = await CompanyAsync();
        (string page, string address) = ($"/Admin/Users/Edit?id={company.Ada.Id}", $"ada.new@{company.Domain}");
        Task<User> AdaAsync() => ReadAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == company.Ada.Id));

        foreach ((string field, string value) in new[] { ("Email", address), ("Password", "Another-Passw0rd!") })
        {
            User before = await AdaAsync();
            string asks = await PageAsync(await (await FormAsync(company.Browser, page)).With("Input." + field, value).SendAsync(company.Browser));
            Assert.Contains("name=\"Proof.Password\"", asks);
            Assert.DoesNotContain(SignInService.WrongPasswordMessage, Text(asks));   // nothing was wrong yet
            Assert.DoesNotContain("Another-Passw0rd!", asks);

            string wrong = await PageAsync(await new PageForm(asks).With("Proof.Password", "Not-my-Passw0rd").SendAsync(company.Browser));
            Assert.Contains(SignInService.WrongPasswordMessage, Text(wrong));
            User still = await AdaAsync();
            Assert.Equal((before.Email, before.PasswordHash), (still.Email, still.PasswordHash));

            Assert.Equal("/Admin/Users", Target(await new PageForm(wrong).With("Proof.Password", Password).SendAsync(company.Browser)));
        }

        await SignedInAsync(address, "Another-Passw0rd!");

        // the rest of the page asks for nothing, and disconnecting oneself is a matter of the account page
        Assert.Equal("/Admin/Users", Target(await (await FormAsync(company.Browser, page)).With("Input.JobTitle", "Boss").SendAsync(company.Browser)));
        await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == company.Ada.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.ExternalSubject, "sub-ada-" + company.Id)));
        Assert.Equal("/Account/Connect", Target(await (await FormAsync(company.Browser, page)).SendAsync(company.Browser, "Disconnect")));
        Assert.NotNull((await AdaAsync()).ExternalSubject);
    }

    /// <summary>Somebody waits for a link to another address and gets one from the administrator meanwhile: the old link is no news any more.</summary>
    [DbFact]
    public async Task An_address_from_the_administrator_ends_the_wait_for_another_one()
    {
        Company company = await CompanyAsync();
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben");
        Task<string?> PendingAsync() => ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == ben.Id).Select(u => u.PendingEmail).SingleAsync());
        await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == ben.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.PendingEmail, "ben@mail.test")));
        string page = $"/Admin/Users/Edit?id={ben.Id}";

        Assert.Equal("/Admin/Users", Target(await (await FormAsync(company.Browser, page)).With("Input.JobTitle", "Driver").SendAsync(company.Browser)));
        Assert.Equal("ben@mail.test", await PendingAsync());

        string question = await PageAsync(await (await FormAsync(company.Browser, page)).With("Input.Email", $"ben.two@{company.Domain}").SendAsync(company.Browser));
        Assert.Equal("/Admin/Users", Target(await new PageForm(question).SendAsync(company.Browser)));
        Assert.Null(await PendingAsync());
    }

    [DbFact]
    public async Task Nobody_gets_at_the_account_of_somebody_who_has_more_rights()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        long role = await WorkAsync(async (_, db) =>
        {
            var people = new Role { TenantId = company.Id, Name = "People", Permissions = [Permissions.UsersManage] };
            db.Roles.Add(people);
            await db.SaveChangesAsync();
            return people.Id;
        });
        User helper = await PersonAsync(company.Id, $"helper@{company.Domain}", "Helper", "People");
        await PersonAsync(company.Id, $"mia@{company.Domain}", "Mia");
        HttpClient browser = await SignedInAsync(helper.Email!, Password);

        // a new password would be the way to Ada's rights: the page says so at once, without a button to save or to delete
        string page = $"/Admin/Users/Edit?id={company.Ada.Id}";
        string html = await browser.GetStringAsync(page);
        Assert.Contains(UserService.MoreRights, html);
        Assert.DoesNotContain("data-dialog-open=\"person-delete\"", html);
        Assert.Contains("data-dialog-open=\"person-delete\"", await company.Browser.GetStringAsync($"/Admin/Users/Edit?id={helper.Id}"));
        PageForm form = new(html);
        Assert.Contains("mat-alert--danger", await PageAsync(await form.With("Input.Password", "Another-Pw-123").SendAsync(browser)));
        foreach (string handler in new[] { "Delete", "ResetTwoFactor", "Disconnect" })
        {
            Target(await form.SendAsync(browser, handler));
        }

        // and nobody reaches it past the page
        await WorkAsync(async (services, db) =>
        {
            services.GetRequiredService<CurrentUser>().RunAs(helper.Id, company.Id, permissions: [Permissions.UsersManage]);
            var users = services.GetRequiredService<UserService>();
            Assert.Equal(UserService.MoreRights, await users.UpdateAsync(company.Ada.Id, new UserInput { DisplayName = "Ada", Email = company.Ada.Email, Password = "Another-Pw-123", IsActive = true }));
            Assert.Equal(UserService.MoreRights, await users.DeleteAsync(company.Ada.Id, false));
            Assert.Equal(UserService.MoreRights, await services.GetRequiredService<TwoFactorService>().ResetAsync(company.Ada.Id));
            Assert.Equal(UserService.MoreRights, await services.GetRequiredService<ExternalSignInService>().DisconnectAsync(company.Ada.Id, byAdministrator: true));
            return 0;
        });
        await SignedInAsync(company.Ada.Email!, Password);

        // people without more rights are the helper's work, also for a helper without mail
        User mia = (await UserAsync($"mia@{company.Domain}"))!;
        Assert.Equal("/Admin/Users", Target(await (await FormAsync(browser, $"/Admin/Users/Edit?id={mia.Id}")).With("Input.Password", "Another-Pw-123").SendAsync(browser)));

        // a guest who manages the company stays, too
        await JoinAsync(other.Ada, company.Id);
        long administrator = await ReadAsync(db => RoleAsync(db, company.Id, TenantService.AdministratorRoleName));
        string guest = $"/Admin/Users/Guest?id={other.Ada.Id}";
        await (await FormAsync(company.Browser, guest)).With("RoleIds", administrator).SendAsync(company.Browser);
        string visitor = await browser.GetStringAsync(guest);
        Assert.Contains(UserService.MoreRights, visitor);
        Assert.DoesNotContain("data-dialog-open=\"guest-remove\"", visitor);
        Assert.Contains("data-dialog-open=\"guest-remove\"", await company.Browser.GetStringAsync(guest));
        HttpResponseMessage removed = await new PageForm(visitor).SendAsync(browser, "Remove");
        Assert.Contains(UserService.MoreRights, Text(await browser.GetStringAsync(Target(removed))));

        // nor do they lose a role that the helper could give
        await WorkAsync(async (_, db) =>
        {
            db.UserRoles.Add(new UserRole { UserId = other.Ada.Id, RoleId = role });
            return await db.SaveChangesAsync();
        });
        Assert.Contains(UserService.MoreRights, Text(await PageAsync(await (await FormAsync(browser, guest)).With("RoleIds", administrator).SendAsync(browser))));
        Assert.True(await ReadAsync(db => db.UserRoles.IgnoreQueryFilters().AnyAsync(r => r.UserId == other.Ada.Id && r.RoleId == role)));
        Assert.True(await ReadAsync(db => db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.UserId == other.Ada.Id && m.TenantId == company.Id)));
    }

    [DbFact]
    public async Task A_text_that_is_too_long_is_refused_and_not_an_error_page()
    {
        Company company = await CompanyAsync();
        (string tooLong, string email) = (new string('a', 201), $"long@{company.Domain}");
        PageForm Person(PageForm form) => form.With("Input.DisplayName", "Long").With("Input.Email", email).With("Input.Password", Password);

        Assert.Equal(UserService.NameTooLong, ErrorAt(await PageAsync(await Person(await FormAsync(company.Browser, New)).With("Input.DisplayName", tooLong).SendAsync(company.Browser)), "DisplayName"));
        Assert.Contains(AccountNames.TextTooLong, Text(await PageAsync(await Person(await FormAsync(company.Browser, New)).With("Input.Salutation", tooLong).SendAsync(company.Browser))));
        Assert.Null(await UserAsync(email));

        string page = $"/Admin/Users/Edit?id={company.Ada.Id}";
        Assert.Contains(AccountNames.TextTooLong, Text(await PageAsync(await (await FormAsync(company.Browser, page)).With("Input.Department", tooLong).SendAsync(company.Browser))));

        PageForm mailbox = (await FormAsync(company.Browser, "/Admin/Mailboxes/Edit")).With("Input.Address", email);
        Assert.Equal(MailboxService.NameTooLong, ErrorAt(await PageAsync(await mailbox.With("Input.Name", tooLong).SendAsync(company.Browser)), "Name"));
        long box = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        PageForm change = await FormAsync(company.Browser, $"/Admin/Mailboxes/Edit?id={box}");
        Assert.Equal(MailboxService.NameTooLong, ErrorAt(await PageAsync(await change.With("Input.Name", tooLong).SendAsync(company.Browser)), "Name"));

        PageForm role = await FormAsync(company.Browser, "/Admin/Roles/Edit");
        Assert.Equal(UserService.NameTooLong, ErrorAt(await PageAsync(await role.With("Input.Name", new string('a', 101)).SendAsync(company.Browser)), "Name"));
    }

    [DbFact]
    public async Task A_new_address_for_somebody_counts_as_a_look_up()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben");
        string page = $"/Admin/Users/Edit?id={ben.Id}";
        async Task<string> TypeAsync(string email) => ErrorAt(await PageAsync(await (await FormAsync(company.Browser, page)).With("Input.Email", email).SendAsync(company.Browser)), "Email");

        Assert.Equal(AccountNames.EmailTaken, await TypeAsync(other.Ada.Email!));
        await WorkAsync((services, _) =>
        {
            var tries = services.GetRequiredService<TryLimiter>();
            while (tries.Allow("people-lookup", company.Ada.Id, 30, TimeSpan.FromHours(1)))
            {
            }

            return Task.FromResult(0);
        });
        Assert.Equal(PeopleService.TooManyMessage, await TypeAsync(other.Ada.Email!));
        Assert.Equal(PeopleService.TooManyMessage, await TypeAsync("nobody@mail.test"));

        // in the own domain, and with the address as it is, everything goes on
        Assert.Equal(AccountNames.EmailTaken, await TypeAsync(company.Ada.Email!));
        Assert.Equal("/Admin/Users", Target(await (await FormAsync(company.Browser, page)).With("Input.JobTitle", "Joiner").SendAsync(company.Browser)));
    }

    [DbFact]
    public async Task A_storage_limit_stays_what_was_typed_in_a_language_with_a_decimal_comma()
    {
        Company company = await CompanyAsync();
        long box = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        company.Browser.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "de-DE");
        PageForm form = await FormAsync(company.Browser, $"/Admin/Mailboxes/Edit?id={box}");

        // a number field sends 1.5 whatever the language; saved a second time without a change it is still the same
        await form.With("Input.QuotaGb", "1.5").SendAsync(company.Browser);
        string html = await company.Browser.GetStringAsync($"/Admin/Mailboxes/Edit?id={box}");
        Assert.Contains("lang=\"de\"", html);
        await new PageForm(html).SendAsync(company.Browser);
        Assert.Equal(1536L * 1024 * 1024, await ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == box).Select(m => m.QuotaBytes).SingleAsync()));
    }

    [DbFact]
    public async Task Nobody_puts_a_permission_into_a_role_that_they_do_not_hold()
    {
        Company company = await CompanyAsync();
        async Task<long> MakeAsync(string name, params string[] permissions) => await WorkAsync(async (_, db) =>
        {
            var role = new Role { TenantId = company.Id, Name = name, Permissions = permissions };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            return role.Id;
        });
        async Task<string[]> HeldAsync(long id) => await ReadAsync(db => db.Roles.IgnoreQueryFilters().AsNoTracking().Where(r => r.Id == id).Select(r => r.Permissions).SingleAsync());
        long own = await MakeAsync("Roles only", Permissions.RolesManage, Permissions.MailUse);
        long other = await MakeAsync("Others", Permissions.DomainsManage, Permissions.MailUse);
        User helper = await PersonAsync(company.Id, $"helper@{company.Domain}", "Helper", "Roles only");
        HttpClient browser = await SignedInAsync(helper.Email!, Password);

        // what somebody else gave stays, what one holds can go, and no role grows by what one does not hold: it could be the own one
        Assert.Equal("/Admin/Roles", Target(await (await FormAsync(browser, $"/Admin/Roles/Edit?id={other}")).With("Input.Permissions", Permissions.SecurityManage).SendAsync(browser)));
        Assert.Equal([Permissions.DomainsManage], await HeldAsync(other));
        Assert.Equal("/Admin/Roles", Target(await (await FormAsync(browser, $"/Admin/Roles/Edit?id={own}")).With("Input.Permissions", Permissions.UsersManage).SendAsync(browser)));
        Assert.DoesNotContain(Permissions.UsersManage, await HeldAsync(own));

        // the administrators of a company cannot give up the people and the roles, everything else they can
        long administrator = await ReadAsync(db => RoleAsync(db, company.Id, TenantService.AdministratorRoleName));
        Assert.Equal("/Admin/Roles", Target(await (await FormAsync(company.Browser, $"/Admin/Roles/Edit?id={administrator}")).With("Input.Permissions", Permissions.MailUse).SendAsync(company.Browser)));
        Assert.Equal(new[] { Permissions.MailUse, Permissions.RolesManage, Permissions.UsersManage }, (await HeldAsync(administrator)).Order(StringComparer.Ordinal));
    }

    /// <summary>What a role gives, everybody who has it gets: the log of the company says who changed one.</summary>
    [DbFact]
    public async Task Every_change_of_a_role_leaves_a_line_in_the_log_of_the_company()
    {
        Company company = await CompanyAsync();
        company.Browser.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "de-DE");
        async Task ChangeAsync(long? id, string? name, string? handler = null)
        {
            PageForm form = await FormAsync(company.Browser, "/Admin/Roles/Edit" + (id is null ? "" : $"?id={id}"));
            Assert.Equal("/Admin/Roles", Target(await (name is null ? form : form.With("Input.Name", name)).SendAsync(company.Browser, handler)));
        }

        await ChangeAsync(null, "Office");
        long office = await ReadAsync(db => RoleAsync(db, company.Id, "Office"));
        await ChangeAsync(office, "Front office");
        await ChangeAsync(await ReadAsync(db => RoleAsync(db, company.Id, TenantService.UserRoleName)), null);
        await ChangeAsync(office, null, "Delete");

        List<ActivityLog> lines = await ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters().AsNoTracking().Where(a => a.TenantId == company.Id && a.Message.StartsWith("The role ")).OrderBy(a => a.Id).ToListAsync());
        Assert.Equal(["The role 'Office' was created.", "The role 'Front office' was changed.", "The role 'User' was changed.", "The role 'Front office' was deleted."], lines.Select(a => a.Message));
        Assert.All(lines, a => Assert.Equal((company.Ada.Id, ActivityCategory.Admin), (a.UserId, a.Category)));
        Assert.Contains("Die Rolle Front office wurde geändert.", WebUtility.HtmlDecode(await company.Browser.GetStringAsync("/Admin/Logs")));
    }

    [DbFact]
    public async Task A_built_in_role_keeps_its_name_and_a_role_is_found_by_what_one_reads()
    {
        Company company = await CompanyAsync();
        long mail = await ReadAsync(db => RoleAsync(db, company.Id, TenantService.UserRoleName));

        // the people of the sign-in, of an invitation and of MatIdentity find it by its name
        string page = $"/Admin/Roles/Edit?id={mail}";
        PageForm form = await FormAsync(company.Browser, page);
        Assert.Null(form["Input.Name"]);
        Assert.Equal("/Admin/Roles", Target(await form.With("Input.Name", "Staff").SendAsync(company.Browser)));
        Assert.Equal(mail, await ReadAsync(db => RoleAsync(db, company.Id, TenantService.UserRoleName)));

        // a second one that reads the same would be no help; any other can be made and renamed
        PageForm second = await FormAsync(company.Browser, "/Admin/Roles/Edit");
        Assert.Equal("A role with this name already exists.", ErrorAt(await PageAsync(await second.With("Input.Name", "mail ONLY").SendAsync(company.Browser)), "Name"));
        Assert.Equal("/Admin/Roles", Target(await second.With("Input.Name", "Office").With("Input.Description", "Answers the phone").SendAsync(company.Browser)));

        async Task<List<string>> ListAsync(string query) => Rows(await company.Browser.GetStringAsync("/Admin/Roles" + query)).ConvertAll(r => r.Split(" | ")[0]);
        Assert.Equal(["Administrator Manages this company.", "Mail only Uses mail, manages nothing.", "Office Answers the phone"], await ListAsync(""));
        Assert.Equal(["Office Answers the phone", "Mail only Uses mail, manages nothing.", "Administrator Manages this company."], await ListAsync("?sort=name_desc"));
        Assert.Equal(["Mail only Uses mail, manages nothing."], await ListAsync("?search=mail%20only"));
        Assert.Equal(["Office Answers the phone"], await ListAsync("?search=PHONE"));
        Assert.Empty(await ListAsync("?search=user"));
    }

    /// <summary>The role everybody gets can be given more than mail, and may have been before its name was fixed: then nothing may call it harmless.</summary>
    [DbFact]
    public async Task The_role_for_mail_only_is_called_that_only_while_it_is_true()
    {
        Company company = await CompanyAsync();
        long mail = await ReadAsync(db => RoleAsync(db, company.Id, TenantService.UserRoleName)), office = await WorkAsync(async (_, db) =>
        {
            var role = new Role { TenantId = company.Id, Name = "Office", Permissions = [Permissions.MailUse] };
            db.Roles.Add(role);
            await db.SaveChangesAsync();
            return role.Id;
        });
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben");
        await WorkAsync((_, db) =>
        {
            db.UserRoles.Add(new UserRole { UserId = ben.Id, RoleId = office });
            return db.SaveChangesAsync();
        });
        async Task<string> RolesOfBenAsync() => Rows(await company.Browser.GetStringAsync("/Admin/Users")).Single(r => r.StartsWith("Ben ")).Split(" | ")[1];
        async Task<string> OfferedAsync() => Text(Regex.Match(await company.Browser.GetStringAsync(New), $"name=\"Input.RoleId\" value=\"{mail}\".*?</label>", RegexOptions.Singleline).Value);

        Assert.Equal("Office", await RolesOfBenAsync());   // beside another role "Mail only" would contradict it
        Assert.EndsWith("Mail only Uses mail, manages nothing.", await OfferedAsync());

        string page = $"/Admin/Roles/Edit?id={mail}";
        Assert.Equal("/Admin/Roles", Target(await (await FormAsync(company.Browser, page)).With("Input.Permissions", Permissions.UsersManage).SendAsync(company.Browser)));

        Assert.Equal("Office, User", await RolesOfBenAsync());
        Assert.EndsWith("> User", "> " + (await OfferedAsync()).Split("/> ")[^1]);
        foreach (string address in new[] { New, page, "/Admin/Roles", "/Admin/Users", $"/Admin/Users/Edit?id={ben.Id}", "/Admin/Directories/Edit" })
        {
            string html = await company.Browser.GetStringAsync(address);
            Assert.False(html.Contains("Mail only") || html.Contains("manages nothing") || html.Contains("no administration"), address);
        }

        // and a new role does not take the name it gets back with its old permissions
        PageForm second = await FormAsync(company.Browser, "/Admin/Roles/Edit");
        Assert.Equal("A role with this name already exists.", ErrorAt(await PageAsync(await second.With("Input.Name", "Mail only").SendAsync(company.Browser)), "Name"));
        Target(await (await FormAsync(company.Browser, page)).With("Input.Permissions", Permissions.MailUse).SendAsync(company.Browser));
        Assert.Equal("Office", await RolesOfBenAsync());

        // nor the one it would get with more of them, which is another one in German
        company.Browser.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "de-DE");
        PageForm third = await FormAsync(company.Browser, "/Admin/Roles/Edit");
        Assert.Equal("Eine Rolle mit diesem Namen gibt es schon.", ErrorAt(await PageAsync(await third.With("Input.Name", "Benutzer").SendAsync(company.Browser)), "Name"));
    }

    /// <summary>Whoever has no password here would be led to a page that has no form for them, whatever they open.</summary>
    [DbFact]
    public async Task Nobody_has_to_change_a_password_they_do_not_have()
    {
        Company company = await CompanyAsync();
        User karl = await PersonAsync(company.Id, $"karl@{company.Domain}", "Karl");
        await WorkAsync((_, db) => db.Users.IgnoreQueryFilters().Where(u => u.Id == karl.Id).ExecuteUpdateAsync(set => set.SetProperty(u => u.PasswordHash, string.Empty).SetProperty(u => u.ExternalSubject, "sub-karl")));
        string page = $"/Admin/Users/Edit?id={karl.Id}";
        async Task<PageForm> TickedAsync() => (await FormAsync(company.Browser, page)).With("Input.MustChangePassword", "true");

        Assert.Equal("Set a password first.", ErrorAt(await PageAsync(await (await TickedAsync()).SendAsync(company.Browser)), "Password"));
        Assert.False((await UserAsync(karl.Email!))!.MustChangePassword);

        Assert.Equal("/Admin/Users", Target(await (await TickedAsync()).With("Input.Password", "Another-Pw-123").SendAsync(company.Browser)));
        Assert.True((await UserAsync(karl.Email!))!.MustChangePassword);

        // whoever was ticked before this was refused: the box is empty, and the next change is saved
        await WorkAsync((_, db) => db.Users.IgnoreQueryFilters().Where(u => u.Id == karl.Id).ExecuteUpdateAsync(set => set.SetProperty(u => u.PasswordHash, string.Empty)));
        Assert.Equal("/Admin/Users", Target(await (await FormAsync(company.Browser, page)).With("Input.DisplayName", "Karl Ohne").SendAsync(company.Browser)));
        Assert.False((await UserAsync(karl.Email!))!.MustChangePassword);
    }

    [DbFact]
    public async Task A_new_password_says_how_many_app_passwords_go_on_working()
    {
        Company company = await CompanyAsync();
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben");
        async Task<string> SaveAsync(string? password)
        {
            Target(await (await FormAsync(company.Browser, $"/Admin/Users/Edit?id={ben.Id}")).With("Input.Password", password).SendAsync(company.Browser));
            return await company.Browser.GetStringAsync("/Admin/Users");
        }

        Assert.DoesNotContain("app password", await SaveAsync("Another-Pw-123"));
        foreach (string name in new[] { "Phone", "Laptop" })
        {
            await WorkAsync(async (services, _) =>
            {
                Assert.Null((await services.GetRequiredService<AppPasswordService>().CreateAsync(ben, name)).Error);
                return 0;
            });
        }

        Assert.Contains("Ben was saved. 2 app passwords still work.", await SaveAsync("Another-Pw-456"));
        Assert.DoesNotContain("app password", await SaveAsync(null));   // nothing has changed for them
    }

    // ---- mailboxes -------------------------------------------------------------------------------------------------------------------------

    /// <summary>The page of such a guest offers to create a mailbox: the way must not end at a sentence that is not true.</summary>
    [DbFact]
    public async Task A_guest_who_is_switched_off_at_home_can_get_a_mailbox_of_their_own()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User guest = await PersonAsync(other.Id, $"guest@{other.Domain}", "Gina Guest");
        await JoinAsync(guest, company.Id);
        await WorkAsync((_, db) => db.Users.IgnoreQueryFilters().Where(u => u.Id == guest.Id).ExecuteUpdateAsync(set => set.SetProperty(u => u.IsActive, false)));
        string page = $"/Admin/Mailboxes/Edit?owner={guest.Id}";
        Assert.Contains($"href=\"{page}\"", await company.Browser.GetStringAsync($"/Admin/Users/Guest?id={guest.Id}&tab=mailboxes"), StringComparison.OrdinalIgnoreCase);

        PageForm form = await FormAsync(company.Browser, page);
        Target(await form.With("Input.Address", $"gina@{company.Domain}").SendAsync(company.Browser));

        Assert.Equal(guest.Id, await ReadAsync(db => db.MailboxAliases.IgnoreQueryFilters().Where(a => a.Address == $"gina@{company.Domain}").Select(a => a.Mailbox!.OwnerUserId).SingleAsync()));
    }

    [DbFact]
    public async Task What_is_switched_off_is_said_where_somebody_looks_for_it()
    {
        Company company = await CompanyAsync();
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben", mailbox: true), cleo = await PersonAsync(company.Id, $"cleo@{company.Domain}", "Cleo");
        (long own, long unassigned) = await ReadAsync(async db => (
            await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerUserId == ben.Id).Select(m => m.Id).SingleAsync(),
            await db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == company.Id && m.Type == MailboxType.Unassigned).Select(m => m.Id).SingleAsync()));
        Assert.Equal($"/Admin/Mailboxes/Access?id={own}", Target(await (await FormAsync(company.Browser, $"/Admin/Mailboxes/Delegate?mailboxId={own}")).With("Input.Id", cleo.Id).SendAsync(company.Browser)), ignoreCase: true);

        // a person who cannot sign in is no name of somebody who can open it, and marked where all of them stand
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Mailboxes")), r => r.StartsWith($"Ben ben@{company.Domain} | Ben, Cleo | "));
        Assert.Equal("/Admin/Users", Target(await (await FormAsync(company.Browser, $"/Admin/Users/Edit?id={cleo.Id}")).With("Input.IsActive", "false").SendAsync(company.Browser)));
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Mailboxes")), r => r.StartsWith($"Ben ben@{company.Domain} | Ben | "));
        Assert.Contains(Rows(await company.Browser.GetStringAsync($"/Admin/Mailboxes/Access?id={own}")), r => r.StartsWith($"Cleo cleo@{company.Domain} Inactive | "));

        // a mailbox nobody can open says so on its page and at the person it belongs to
        Assert.Equal("/Admin/Mailboxes", Target(await (await FormAsync(company.Browser, $"/Admin/Mailboxes/Edit?id={own}")).With("Input.IsActive", "false").SendAsync(company.Browser)));
        string access = await company.Browser.GetStringAsync($"/Admin/Mailboxes/Access?id={own}");
        Assert.Contains("This mailbox is switched off. Nobody can open it.", access);
        Assert.DoesNotContain("These people may use the mailbox.", access);
        string person = await company.Browser.GetStringAsync($"/Admin/Users/Edit?id={ben.Id}&tab=mailboxes");
        Assert.Contains("The mailbox of Ben is switched off.", person);
        Assert.Contains($"/Admin/Mailboxes/Edit?id={own}\"", person);

        // an access to "Unassigned" from before can be taken away on the pages, and nothing else
        await WorkAsync(async (_, db) =>
        {
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = company.Id, MailboxId = unassigned, UserId = ben.Id, Access = MailboxAccess.Read });
            return await db.SaveChangesAsync();
        });
        foreach ((string page, string way) in new[]
                 {
                     ($"/Admin/Mailboxes/Access?id={unassigned}", $"/Admin/Mailboxes/Delegate?mailboxId={unassigned}&userId={ben.Id}"),
                     ($"/Admin/Users/Edit?id={ben.Id}&tab=mailboxes", $"/Admin/Mailboxes/Delegate?from=person&mailboxId={unassigned}&userId={ben.Id}"),
                 })
        {
            Assert.Contains($"href=\"{WebUtility.HtmlEncode(way)}\"", await company.Browser.GetStringAsync(page));
            string html = await company.Browser.GetStringAsync(way);
            Assert.Contains(MailboxAccessService.RolesDecide, html);
            Assert.DoesNotContain("name=\"Input.Access\"", html);
        }

        await (await FormAsync(company.Browser, $"/Admin/Mailboxes/Delegate?mailboxId={unassigned}&userId={ben.Id}")).SendAsync(company.Browser, "Delete");
        Assert.DoesNotContain(Rows(await company.Browser.GetStringAsync($"/Admin/Mailboxes/Access?id={unassigned}")), r => r.StartsWith("Ben"));
    }

    [DbFact]
    public async Task The_list_says_who_can_open_a_mailbox_and_unassigned_comes_last()
    {
        Company company = await CompanyAsync();
        long box = await SharedAsync(company.Id, "Zebra", $"zebra@{company.Domain}");
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Mailboxes")), r => r.StartsWith($"Zebra zebra@{company.Domain} | Nobody | Shared"));

        // four people: two names and a number, all of them on the page of the mailbox
        foreach (string name in new[] { "Ben", "Cleo", "Dora", "Emil" })
        {
            User person = await PersonAsync(company.Id, $"{name}@{company.Domain}", name);
            PageForm give = (await FormAsync(company.Browser, $"/Admin/Mailboxes/Delegate?mailboxId={box}")).With("Input.Id", person.Id);
            Assert.Equal($"/Admin/Mailboxes/Access?id={box}", Target(await give.SendAsync(company.Browser)), ignoreCase: true);
        }

        List<string> rows = Rows(await company.Browser.GetStringAsync("/Admin/Mailboxes"));
        Assert.StartsWith($"Zebra zebra@{company.Domain} | Ben, Cleo, +2 | Shared", rows[0]);
        Assert.StartsWith("Unassigned | Ada | –", rows[^1]);
        Assert.StartsWith("Unassigned | Ada", Rows(await company.Browser.GetStringAsync("/Admin/Mailboxes?sort=name_desc"))[^1]);

        string access = await company.Browser.GetStringAsync($"/Admin/Mailboxes/Access?id={box}");
        Assert.Equal(["Ben", "Cleo", "Dora", "Emil"], Rows(access).Select(r => r.Split(' ')[0]));
        Assert.All(Rows(access), r => Assert.Contains(" | Read, edit and send | By Ada, since ", r));

        // "Unassigned" is opened by a role: it says by which, and there is nothing to give
        long unassigned = await ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == company.Id && m.Type == MailboxType.Unassigned).Select(m => m.Id).SingleAsync());
        access = await company.Browser.GetStringAsync($"/Admin/Mailboxes/Access?id={unassigned}");
        Assert.EndsWith("| Through the role Administrator", Assert.Single(Rows(access)));
        Assert.DoesNotContain("Delegate?mailboxId", access);
        Assert.Equal("/Admin/Mailboxes", Target(await company.Browser.GetAsync($"/Admin/Mailboxes/Delegate?mailboxId={unassigned}")));
    }

    [DbFact]
    public async Task An_access_is_given_changed_and_taken_away_from_both_sides()
    {
        Company company = await CompanyAsync();
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben");
        long box = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        string person = $"/Admin/Users/Edit?id={ben.Id}&tab=mailboxes";

        // from the person: back to the person
        Assert.Contains($"/Admin/Mailboxes/Delegate?from=person&amp;userId={ben.Id}", await company.Browser.GetStringAsync(person));
        PageForm give = await FormAsync(company.Browser, $"/Admin/Mailboxes/Delegate?from=person&userId={ben.Id}");
        Assert.Equal("Choose a mailbox.", ErrorAt(await PageAsync(await give.SendAsync(company.Browser)), "Id"));
        Assert.Equal(person, Target(await give.With("Input.Id", box).With("Input.Access", "Manage").SendAsync(company.Browser)), ignoreCase: true);
        string html = await company.Browser.GetStringAsync(person);
        Assert.Contains($"/Admin/Mailboxes/Delegate?from=person&amp;mailboxId={box}&amp;userId={ben.Id}", html);
        Assert.StartsWith($"Info info@{company.Domain} | Full control | By Ada, since ", Assert.Single(Rows(html)));
        Assert.Contains("There is no other mailbox.", await company.Browser.GetStringAsync($"/Admin/Mailboxes/Delegate?from=person&userId={ben.Id}"));

        // from the mailbox: back to the mailbox; full control says what ends with it
        string page = $"/Admin/Mailboxes/Delegate?mailboxId={box}&userId={ben.Id}", mailbox = $"/Admin/Mailboxes/Access?id={box}";
        Assert.Contains("Take this access away? Forwarding rules are switched off.", await company.Browser.GetStringAsync(page));
        Assert.Equal(mailbox, Target(await (await FormAsync(company.Browser, page)).With("Input.Access", "Read").SendAsync(company.Browser)), ignoreCase: true);
        Assert.Contains("| Read | By Ada", Assert.Single(Rows(await company.Browser.GetStringAsync(mailbox))));
        Assert.DoesNotContain("Forwarding rules", await company.Browser.GetStringAsync(page));
        Assert.Equal(mailbox, Target(await (await FormAsync(company.Browser, page)).SendAsync(company.Browser, "Delete")), ignoreCase: true);
        html = await company.Browser.GetStringAsync(mailbox);
        Assert.Contains("Nobody can open this mailbox yet.", html);
        Assert.Equal("/Admin/Mailboxes", Target(await company.Browser.GetAsync(page)));

        // the administrator made it and cannot open it: one button, like for anybody else
        Assert.Contains("You have no access yourself.", html);
        Assert.Equal(mailbox, Target(await new PageForm(html, "handler=GiveMe").SendAsync(company.Browser)), ignoreCase: true);
        html = await company.Browser.GetStringAsync(mailbox);
        Assert.DoesNotContain("You have no access yourself.", html);
        Assert.Contains("| Read, edit and send | By Ada", Assert.Single(Rows(html)));
    }

    [DbFact]
    public async Task A_mailbox_is_made_with_its_address_or_not_at_all()
    {
        Company company = await CompanyAsync();
        User kim = await PersonAsync(company.Id, $"kim@{company.Domain}", "Kim");
        const string page = "/Admin/Mailboxes/Edit";
        int before = await CountAsync();

        PageForm form = (await FormAsync(company.Browser, page)).With("Input.Name", "Sales");
        Assert.Equal(UserService.EmailMissing, ErrorAt(await PageAsync(await form.SendAsync(company.Browser)), "Address"));
        Assert.Equal(MailboxService.NotOurDomain, ErrorAt(await PageAsync(await form.With("Input.Address", "sales@elsewhere.test").SendAsync(company.Browser)), "Address"));
        Assert.Equal(before, await CountAsync());

        // a shared one: next is who may use it
        string access = Target(await form.With("Input.Address", $"sales@{company.Domain}").SendAsync(company.Browser));
        Assert.StartsWith("/Admin/Mailboxes/Access?id=", access, StringComparison.OrdinalIgnoreCase);
        Assert.Contains($"Shared · sales@{company.Domain}", WebUtility.HtmlDecode(await company.Browser.GetStringAsync(access)));

        // one for a person comes from their page with everything filled in, and goes back there
        PageForm own = await FormAsync(company.Browser, $"{page}?owner={kim.Id}");
        Assert.Equal(("Kim", $"kim@{company.Domain}"), (own["Input.Name"], own["Input.Address"]));
        string back = Target(await own.SendAsync(company.Browser));
        Assert.Equal($"/Admin/Users/Edit?id={kim.Id}&tab=mailboxes", back, ignoreCase: true);
        Assert.Equal([$"Kim kim@{company.Domain} | Full control | Own mailbox"], Rows(await company.Browser.GetStringAsync(back)));

        // a second one is told in the list, not on an empty form
        Assert.Equal("/Admin/Mailboxes", Target(await company.Browser.GetAsync($"{page}?owner={kim.Id}")));
        Assert.Contains(MailboxService.HasMailbox, await company.Browser.GetStringAsync("/Admin/Mailboxes"));

        Task<int> CountAsync() => ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.TenantId == company.Id));
    }

    [DbFact]
    public async Task A_mailbox_changes_its_owner_after_a_question_and_the_other_changes_are_kept()
    {
        Company company = await CompanyAsync();
        User kim = await PersonAsync(company.Id, $"kim@{company.Domain}", "Kim", mailbox: true), ben = await PersonAsync(company.Id, "ben.orders@mail.test", "Ben");
        long box = await ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerUserId == kim.Id).Select(m => m.Id).SingleAsync());
        Task<string> NowAsync() => ReadAsync(async db => string.Join(" ", await db.Mailboxes.IgnoreQueryFilters().Where(m => m.Id == box).Select(m => m.Name + ":" + m.OwnerUserId).ToListAsync()));

        PageForm form = (await FormAsync(company.Browser, $"/Admin/Mailboxes/Edit?id={box}")).With("Input.Name", "Orders").With("Input.OwnerUserId", ben.Id);

        // Kim signs in with its address: nobody is asked for a yes to something that cannot be, and Kim is one click away
        string refused = await PageAsync(await form.SendAsync(company.Browser));
        Assert.Equal($"Kim signs in with {kim.Email}. Enter another e-mail there first.", ErrorAt(refused, "OwnerUserId"));
        Assert.DoesNotContain("gets this mailbox", refused);
        Assert.Contains($"/Admin/Users/Edit?id={kim.Id}\"", refused);
        PageForm person = (await FormAsync(company.Browser, $"/Admin/Users/Edit?id={kim.Id}")).With("Input.Email", "kim.orders@mail.test");
        Assert.Equal("/Admin/Users", Target(await person.SendAsync(company.Browser)));   // no question: the address goes on signing in as the one of the mailbox

        string question = await PageAsync(await form.SendAsync(company.Browser));
        Assert.Contains("Ben gets this mailbox with all messages.", question);
        Assert.Equal($"Kim:{kim.Id}", await NowAsync());

        // a yes to Ben is no yes to somebody else
        Assert.Contains("Ada gets this mailbox", await PageAsync(await new PageForm(question).With("Input.OwnerUserId", company.Ada.Id).SendAsync(company.Browser)));
        Assert.Equal($"Kim:{kim.Id}", await NowAsync());

        Assert.Equal("/Admin/Mailboxes", Target(await new PageForm(question).SendAsync(company.Browser)));
        Assert.Equal($"Orders:{ben.Id}", await NowAsync());
        Assert.Contains("Kim has no mailbox.", await company.Browser.GetStringAsync($"/Admin/Users/Edit?id={kim.Id}&tab=mailboxes"));
    }

    [DbFact]
    public async Task An_address_somebody_signs_in_with_names_them_only_when_they_are_ours()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        long box = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        User kim = await PersonAsync(company.Id, $"kim@{company.Domain}", "Kim");
        string page = $"/Admin/Mailboxes/Address?mailboxId={box}";

        string html = await PageAsync(await (await FormAsync(company.Browser, page)).With("Input.Address", kim.Email).SendAsync(company.Browser));
        Assert.Equal($"Kim signs in with {kim.Email}. Enter another e-mail there first.", ErrorAt(html, "Address"));
        Assert.Contains($"/Admin/Users/Edit?id={kim.Id}\"", html);

        // somebody elsewhere whose e-mail is in our domain: that it is taken, not by whom
        User sven = await PersonAsync(other.Id, $"sven@{other.Domain}", "Sven Secret");
        await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == sven.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, $"sven@{company.Domain}").SetProperty(u => u.EmailConfirmedDate, DateTime.UtcNow)));
        html = await PageAsync(await (await FormAsync(company.Browser, page)).With("Input.Address", $"sven@{company.Domain}").SendAsync(company.Browser));
        Assert.Equal(AccountNames.AddressSignsIn, ErrorAt(html, "Address"));
        Assert.DoesNotContain("Secret", html);
    }

    [DbFact]
    public async Task What_belongs_to_another_company_is_not_there()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        long box = await SharedAsync(other.Id, "Foreign", $"info@{other.Domain}");
        User sven = await PersonAsync(other.Id, $"sven@{other.Domain}", "Sven");
        foreach (string page in new[]
                 {
                     $"/Admin/Mailboxes/Edit?id={box}", $"/Admin/Mailboxes/Addresses?id={box}", $"/Admin/Mailboxes/Address?mailboxId={box}", $"/Admin/Mailboxes/Access?id={box}",
                     $"/Admin/Mailboxes/Delegate?mailboxId={box}", $"/Admin/Mailboxes/Delegate?from=person&userId={sven.Id}", $"/Admin/Mailboxes/Edit?owner={sven.Id}",
                 })
        {
            Assert.Equal((page, "/Admin/Mailboxes"), (page, Target(await company.Browser.GetAsync(page))));
        }

        PageForm form = await FormAsync(company.Browser, $"/Admin/Mailboxes/Edit?id={await SharedAsync(company.Id, "Ours", $"ours@{company.Domain}")}");
        await form.With("Id", box).SendAsync(company.Browser, "Delete");
        Assert.True(await ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.Id == box)));
    }

    private static string MainOf(string html) => html[html.IndexOf("<main", StringComparison.Ordinal)..html.IndexOf("</main>", StringComparison.Ordinal)];
}

/// <summary>Adding people where MatIdentity signs them in: a password is a choice then.</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class PeoplePagesWithIdentityTests(IdentityPlatformFactory site) : PeoplePagesFixture(site), IClassFixture<IdentityPlatformFactory>
{
    [DbFact]
    public async Task Without_a_password_a_person_is_invited_in_the_same_words()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        Assert.Contains("Empty: the person gets an invitation and signs in through MatIdentity.", await company.Browser.GetStringAsync(New));

        async Task<string> AskAsync(string email)
            => await PageAsync(await (await FormAsync(company.Browser, New)).With("Input.DisplayName", "Jana").With("Input.Email", email).SendAsync(company.Browser));

        // free, or of another company: the same page. Only there it says that an account has to be made elsewhere first, whether there is one or not:
        // for a free address that would be wrong, MatIdentity signs the person in.
        string free = await AskAsync("jana@mail.test"), foreign = await AskAsync($"jana@{other.Domain}"), known = await AskAsync(other.Ada.Email!);
        const string elsewhere = "If this person has no account here yet, the company of their e-mail address has to add them first. ";
        Assert.Contains("This person gets an invitation. You can create a mailbox once they have accepted.", free);
        Assert.DoesNotContain(elsewhere, Text(free));
        Assert.Contains(elsewhere, Text(foreign));
        Assert.Equal(Text(foreign).Replace(elsewhere, "").Replace(other.Domain, "mail.test"), Text(free));
        Assert.Equal(Text(foreign).Replace("jana@", "ada@"), Text(known));

        // whoever is here already is no invitation
        Assert.Equal("This person already belongs to your company.", ErrorAt(await AskAsync(company.Ada.Email!), "Email"));

        // with a password it is a person at once
        PageForm form = (await FormAsync(company.Browser, New)).With("Input.DisplayName", "Jana").With("Input.Email", $"jana@{company.Domain}").With("Input.Password", Password);
        Assert.StartsWith("/Admin/Users/Edit?id=", Target(await form.SendAsync(company.Browser)), StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>Pairs of texts without a look at large and small letters (the address of a page is written "Id=" or "id=").</summary>
internal sealed class StringPairs : IEqualityComparer<(string, string)>
{
    public static readonly StringPairs IgnoreCase = new();

    public bool Equals((string, string) x, (string, string) y)
        => string.Equals(x.Item1, y.Item1, StringComparison.OrdinalIgnoreCase) && string.Equals(x.Item2, y.Item2, StringComparison.OrdinalIgnoreCase);

    public int GetHashCode((string, string) pair) => StringComparer.OrdinalIgnoreCase.GetHashCode(pair.Item1);
}
