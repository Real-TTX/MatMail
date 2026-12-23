using System.Net;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// What a page offers works: every link somebody sees opens a page, and every form they can send is one they may send. An administrator of a company,
/// somebody who only uses mail and a platform administrator go through the whole application, with something of everything in it.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed partial class EveryPageTests(PlatformFactory site) : PeoplePagesFixture(site), IClassFixture<PlatformFactory>
{
    /// <summary>How many of the same page with other values (persons, days, orders of a list) are looked at.</summary>
    private const int OfEachKind = 3;

    /// <summary>What takes something away comes last: the other forms need it.</summary>
    private static readonly string[] TakesAway = ["Delete", "Remove", "Revoke", "Leave", "Withdraw", "Disconnect", "Clear", "Discard", "Decline", "Cancel", "/SwitchTenant", "/Logout"];

    [DbFact]
    public async Task An_administrator_of_a_company_can_use_everything_they_see()
    {
        (Company company, _) = await EverythingAsync();
        Walk walk = await UseEverythingAsync(company.Browser, forms: 45);

        // the walk has been where it should be, and nowhere else
        AssertVisited(walk, [.. AdministrationPages, .. AccountPages]);
        Assert.DoesNotContain(walk.Pages, page => page.StartsWith("/Platform", StringComparison.OrdinalIgnoreCase));
    }

    [DbFact]
    public async Task Somebody_who_only_uses_mail_can_use_everything_they_see()
    {
        (_, User jana) = await EverythingAsync();
        Walk walk = await UseEverythingAsync(await SignedInAsync(jana.Email!, Password), forms: 12);

        AssertVisited(walk, [.. AccountPages, .. MailPages]);
        Assert.DoesNotContain(walk.Pages, page => page.StartsWith("/Platform", StringComparison.OrdinalIgnoreCase) || page.StartsWith("/Admin", StringComparison.OrdinalIgnoreCase));
    }

    [DbFact]
    public async Task A_platform_administrator_can_use_everything_they_see()
    {
        await EverythingAsync();
        Walk walk = await UseEverythingAsync(await SignedInAsync(PlatformFactory.AdminUser, Password), forms: 35);

        AssertVisited(walk, [.. PlatformPages, "/Admin", "/Admin/Users", "/Account"]);
    }

    /// <summary>The button at the end of the way says the same as the one that led there.</summary>
    [DbFact]
    public async Task The_button_of_a_page_that_adds_something_reads_like_its_title()
    {
        (Company company, User jana) = await EverythingAsync();
        await AssertAsync(company.Browser, "/Admin/Users/New", "/Admin/Mailboxes/Edit", "/Admin/Domains/Edit", "/Admin/Accounts/Edit", "/Admin/Directories/Edit", "/Admin/Roles/Edit",
            "/Admin/Signatures/Edit", "/Admin/Templates/Edit", "/Admin/Relay/Edit");
        await AssertAsync(await SignedInAsync(jana.Email!, Password), "/Account/Rules/Edit");
        await AssertAsync(await SignedInAsync(PlatformFactory.AdminUser, Password), "/Platform/Tenants/Edit", "/Platform/Backup/Plan", "/Platform/Backup/Target");

        static async Task AssertAsync(HttpClient browser, params string[] pages)
        {
            foreach (string page in pages)
            {
                string html = await browser.GetStringAsync(page);
                string title = Text(Regex.Match(html, "<h1[^>]*>(.*?)</h1>", RegexOptions.Singleline)), button = Text(Regex.Match(html, "<button[^>]*mat-btn--primary[^>]*>(.*?)</button>", RegexOptions.Singleline));
                Assert.Equal((page, title), (page, button));
            }
        }

        static string Text(Match part) => WebUtility.HtmlDecode(Regex.Replace(part.Groups[1].Value, "<[^>]+>", " ")).Trim();
    }

    private static void AssertVisited(Walk walk, string[] pages) => Assert.Equal([], pages.Where(page => !walk.Pages.Contains(page)));

    private static readonly string[] AccountPages =
        ["/Account", "/Account/Companies", "/Account/Email", "/Account/Password", "/Account/Security", "/Account/Sessions", "/Account/Appearance", "/Account/App"];

    /// <summary>Only for somebody with a mailbox of their own.</summary>
    private static readonly string[] MailPages = ["/Mail", "/Account/MailPrograms", "/Account/Rules", "/Account/Rules/Edit"];

    private static readonly string[] AdministrationPages =
    [
        "/Admin", "/Admin/Users", "/Admin/Users/New", "/Admin/Users/Edit", "/Admin/Users/Guest", "/Admin/Users/Invitations", "/Admin/Mailboxes", "/Admin/Mailboxes/Edit",
        "/Admin/Mailboxes/Addresses", "/Admin/Mailboxes/Address", "/Admin/Mailboxes/Access", "/Admin/Mailboxes/Delegate", "/Admin/Domains", "/Admin/Domains/Edit",
        "/Admin/Accounts", "/Admin/Accounts/Edit", "/Admin/Directories", "/Admin/Directories/Edit", "/Admin/Roles", "/Admin/Roles/Edit", "/Admin/Signatures",
        "/Admin/Signatures/Edit", "/Admin/Templates", "/Admin/Templates/Edit", "/Admin/Relay", "/Admin/Relay/Edit", "/Admin/Queue", "/Admin/Queue/Details",
        "/Admin/Unassigned", "/Admin/Unassigned/Assign", "/Admin/Branding", "/Admin/Security", "/Admin/Logs", "/Admin/Transfers", "/Admin/Transfers/Details",
    ];

    private static readonly string[] PlatformPages =
    [
        "/Platform", "/Platform/Tenants", "/Platform/Tenants/Edit", "/Platform/Users", "/Platform/Mailboxes", "/Platform/Domains", "/Platform/Accounts", "/Platform/Queue",
        "/Platform/Transfers", "/Platform/Transfers/Details", "/Platform/Logs", "/Platform/Administrators", "/Platform/Administrators/Add",
        "/Platform/New", "/Platform/Connections", "/Platform/Settings", "/Platform/Settings/Certificate", "/Platform/Backup", "/Platform/Backup/Plans", "/Platform/Backup/Plan",
        "/Platform/Backup/Targets", "/Platform/Backup/Target", "/Platform/Backup/Restore",
    ];

    // ---- the walk --------------------------------------------------------------------------------------------------------------------------

    /// <param name="Pages">The addresses without their values.</param>
    /// <param name="Offers">Where a form (its address and its button) was seen first.</param>
    private sealed record Walk(HashSet<string> Pages, Dictionary<string, string> Offers, List<string> Wrong);

    /// <param name="forms">So many different forms there are at least: fewer mean that the walk no longer finds them.</param>
    private static async Task<Walk> UseEverythingAsync(HttpClient browser, int forms)
    {
        Walk walk = await FollowEveryLinkAsync(browser);
        Assert.True(walk.Wrong.Count == 0, "These links lead nowhere:\n" + string.Join("\n", walk.Wrong));

        List<string> refused = await SendEveryFormAsync(browser, walk, forms);
        Assert.True(refused.Count == 0, "These forms are offered and refused:\n" + string.Join("\n", refused));
        return walk;
    }

    private static async Task<Walk> FollowEveryLinkAsync(HttpClient browser)
    {
        var walk = new Walk(new(StringComparer.OrdinalIgnoreCase), new(StringComparer.OrdinalIgnoreCase), []);
        var kinds = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var known = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "/" };
        var open = new Queue<(string Address, string From)>([("/", "the start")]);
        while (open.TryDequeue(out (string Address, string From) next))
        {
            (string address, string? trouble, string html) = await OpenAsync(browser, next.Address);
            if (trouble is not null)
            {
                walk.Wrong.Add($"{next.Address} on {next.From}: {trouble}");
                continue;
            }

            walk.Pages.Add(PathOf(address));
            foreach (string offer in FormsOf(html, address).Select(f => f.Key))
            {
                walk.Offers.TryAdd(offer, address);
            }

            foreach (string link in Link().Matches(html).Select(m => WebUtility.HtmlDecode(m.Groups[1].Value).Split('#')[0]))
            {
                string target = Resolve(address, link);
                if (link.Length == 0 || !target.StartsWith('/') || !known.Add(target))
                {
                    continue;
                }

                // The same page with other values is the same page: a few of them are enough.
                string kind = PathOf(target) + "?" + string.Join("&", target.Split('?').Skip(1).SelectMany(q => q.Split('&')).Select(p => p.Split('=')[0]).Order());
                kinds[kind] = kinds.GetValueOrDefault(kind) + 1;
                if (kinds[kind] <= OfEachKind)
                {
                    open.Enqueue((target, address));
                }
            }
        }

        return walk;
    }

    /// <summary>Every form once, as it stands on its page, with the button it belongs to.</summary>
    private static async Task<List<string>> SendEveryFormAsync(HttpClient browser, Walk walk, int atLeast)
    {
        var refused = new List<string>();
        int sent = 0;
        foreach ((string offer, string page) in walk.Offers.OrderBy(o => Array.FindIndex(TakesAway, word => o.Key.Contains(word, StringComparison.OrdinalIgnoreCase))).ToList())
        {
            (string address, string? trouble, string html) = await OpenAsync(browser, page);
            Form? form = trouble is null ? FormsOf(html, address).FirstOrDefault(f => f.Key.Equals(offer, StringComparison.OrdinalIgnoreCase)) : null;
            if (form is null)
            {
                continue;   // an earlier form has taken it away, or done what it was for
            }

            sent++;
            HttpResponseMessage answer = await browser.PostAsync(form.Target, new FormUrlEncodedContent(form.Fields));
            string? wrong = answer.StatusCode == HttpStatusCode.Redirect
                ? form.Target.Contains("/Logout", StringComparison.OrdinalIgnoreCase) ? null : (await OpenAsync(browser, Resolve(address, answer.Headers.Location!.OriginalString))).Trouble
                : answer.IsSuccessStatusCode ? null : answer.StatusCode.ToString();
            if (wrong is not null)
            {
                refused.Add($"{form.Target} on {address}: {wrong}");
            }
        }

        Assert.True(sent >= atLeast, $"only {sent} forms were sent, {walk.Offers.Count} were seen");
        return refused;
    }

    /// <summary>Opens an address as a browser does; the trouble is what no link and no form may lead to.</summary>
    private static async Task<(string Address, string? Trouble, string Html)> OpenAsync(HttpClient browser, string address)
    {
        HttpResponseMessage answer = await browser.GetAsync(address);
        for (int i = 0; i < 5 && answer.StatusCode == HttpStatusCode.Redirect; i++)
        {
            address = Resolve(address, answer.Headers.Location!.OriginalString);
            answer = await browser.GetAsync(address);
        }

        string? trouble = answer.StatusCode != HttpStatusCode.OK ? answer.StatusCode.ToString()
            : PathOf(address) is "/Account/AccessDenied" or "/Account/Login" ? "leads to " + PathOf(address)
            : null;
        return (address, trouble, answer.Content.Headers.ContentType?.MediaType == "text/html" ? await answer.Content.ReadAsStringAsync() : string.Empty);
    }

    // ---- what a page offers ----------------------------------------------------------------------------------------------------------------

    /// <param name="Target">Where it goes, with the handler of its button.</param>
    private sealed record Form(string Target, IReadOnlyList<KeyValuePair<string, string>> Fields)
    {
        /// <summary>The same form of another row is the same form.</summary>
        public string Key => PathOf(Target) + "?" + HandlerName().Match(Target).Value;
    }

    private static IEnumerable<Form> FormsOf(string html, string page)
    {
        foreach (string form in PostForm().Matches(html).Select(m => m.Value))
        {
            string head = form[..(form.IndexOf('>') + 1)];
            string target = Resolve(page, Attribute(head, "action") is { Length: > 0 } action ? action : page);
            IReadOnlyList<KeyValuePair<string, string>> fields = new PageForm(form, "<form", target).Fields;
            IEnumerable<string> buttons = Button().Matches(form).Select(m => m.Value);
            if (Attribute(head, "id") is { } id)
            {
                buttons = buttons.Concat(Button().Matches(html).Select(m => m.Value).Where(b => Attribute(b, "form") == id));
            }

            foreach (string button in buttons.Where(b => Attribute(b, "type") is null or "submit" && !Regex.IsMatch(b, "\\sdisabled(=|\\s|>)")))
            {
                KeyValuePair<string, string>[] own = Attribute(button, "name") is { } name ? [new(name, Attribute(button, "value") ?? string.Empty)] : [];
                yield return new Form(Attribute(button, "formaction") is { } other ? Resolve(target, other) : target, [.. fields, .. own]);
            }
        }
    }

    /// <summary>An address of a link or a form on a page. Another site stays what it is.</summary>
    private static string Resolve(string page, string address)
    {
        if (!Uri.TryCreate(new Uri(new Uri("http://localhost"), page), address, out Uri? target))
        {
            return string.Empty;
        }

        return target is { Scheme: "http", Host: "localhost" } ? target.PathAndQuery : target.ToString();
    }

    private static string PathOf(string address) => address.Split('?')[0];

    private static string? Attribute(string tag, string name) => Regex.Match(tag, $"\\s{name}=\"([^\"]*)\"") is { Success: true } m ? WebUtility.HtmlDecode(m.Groups[1].Value) : null;

    [GeneratedRegex("<a\\b[^>]*?\\shref=\"([^\"]*)\"")]
    private static partial Regex Link();

    [GeneratedRegex("<form\\b[^>]*\\smethod=\"post\"[^>]*>.*?</form>", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex PostForm();

    [GeneratedRegex("<button\\b[^>]*>")]
    private static partial Regex Button();

    [GeneratedRegex("handler=\\w+", RegexOptions.IgnoreCase)]
    private static partial Regex HandlerName();

    // ---- something of everything -----------------------------------------------------------------------------------------------------------

    /// <summary>A company with an entry in every list, and Jana, who only uses mail there. Its servers are at an address where nothing answers.</summary>
    private async Task<(Company Company, User Jana)> EverythingAsync()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        string domain = company.Domain;
        User jana = await PersonAsync(company.Id, $"jana@{domain}", "Jana", mailbox: true), gina = await PersonAsync(other.Id, $"gina@{other.Domain}", "Gina", mailbox: true);
        await JoinAsync(gina, company.Id);
        await JoinAsync(jana, other.Id);
        await PersonAsync(company.Id, $"leo@{domain}", "Leo");
        long info = await SharedAsync(company.Id, "Info", $"info@{domain}");

        await WorkAsync(async (services, db) =>
        {
            DateTime now = DateTime.UtcNow;
            long own = await db.Mailboxes.Where(m => m.OwnerUserId == jana.Id).Select(m => m.Id).SingleAsync();
            long role = await RoleAsync(db, company.Id, TenantService.UserRoleName);
            db.MailboxAliases.Add(new MailboxAlias { TenantId = company.Id, MailboxId = info, Address = $"office@{domain}" });
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = company.Id, MailboxId = info, UserId = jana.Id, Access = MailboxAccess.Manage });
            db.TenantInvitations.Add(new TenantInvitation { TenantId = company.Id, Identifier = $"new@{other.Domain}", RoleIds = [role], ExpiresDate = now.AddDays(7) });
            db.Domains.Add(new Domain { TenantId = company.Id, Name = $"second-{domain}" });
            db.Roles.Add(new Role { TenantId = company.Id, Name = "Office", Permissions = [Permissions.MailUse, Permissions.QueueManage] });
            db.Signatures.Add(new Signature { TenantId = company.Id, Name = "Regards", Html = "<p>Regards</p>" });
            db.MailTemplates.Add(new MailTemplate { TenantId = company.Id, Name = "Paper", Html = "<p>{{Body}}</p>" });
            db.RelayRules.Add(new RelayRule { TenantId = company.Id, Name = "Printer", Network = "192.0.2.10" });
            db.MailAccounts.Add(new MailAccount
            {
                TenantId = company.Id, Name = "Provider", Address = $"old@{domain}", ReceiveHost = "127.0.0.1", ReceivePort = 1, ReceiveUsername = "old",
                LastSyncState = SyncState.Error, LastSyncDate = now, LastSyncMessage = "The sign-in failed.",
            });
            db.DirectoryConnections.Add(new DirectoryConnection { TenantId = company.Id, Name = "Office " + domain, Host = "127.0.0.1", Port = 1, Security = DirectorySecurity.None, BaseDn = "dc=example,dc=org" });

            foreach (OutboundStatus status in new[] { OutboundStatus.Pending, OutboundStatus.Failed, OutboundStatus.Sent })
            {
                db.OutboundMessages.Add(new OutboundMessage
                {
                    TenantId = company.Id, Subject = status.ToString(), EnvelopeFrom = jana.Email!, Recipients = ["b@example.net"], Status = status, NextAttemptDate = now.AddHours(1),
                });
            }

            db.MailTransfers.Add(new MailTransfer { TenantId = company.Id, Subject = "Hello", Sender = jana.Email!, Recipients = "b@example.net", RecipientCount = 1 });
            db.ActivityLogs.Add(new ActivityLog { TenantId = company.Id, Category = ActivityCategory.System, Message = "MatMail started.", Details = "One line." });

            Mailbox unassigned = await services.GetRequiredService<MailboxService>().GetUnassignedMailboxAsync(company.Id);
            long inbox = db.MailFolders.IgnoreQueryFilters().First(f => f.MailboxId == unassigned.Id && f.Kind == FolderKind.Inbox).Id;
            foreach (int uid in new[] { 901, 902 })
            {
                db.MailMessages.Add(new MailMessage { TenantId = company.Id, MailboxId = unassigned.Id, FolderId = inbox, Uid = uid, Subject = "Lost", EnvelopeRecipients = $"nobody{uid}@{domain}", ReceivedDate = now });
            }

            foreach (int position in new[] { 1, 2 })
            {
                db.MailRules.Add(new MailRule
                {
                    TenantId = company.Id, MailboxId = own, Name = "Rule " + position, Position = position,
                    Conditions = [new() { TenantId = company.Id, Value = "newsletter" }], Actions = [new() { TenantId = company.Id, Type = RuleActionType.MarkAsRead }],
                });
            }

            db.PushSubscriptions.Add(new PushSubscription { UserId = jana.Id, Endpoint = $"https://push.example.net/{domain}", P256dh = "key", Auth = "auth", DeviceName = "Chrome / Windows" });
            User person = db.Users.IgnoreQueryFilters().First(u => u.Id == jana.Id);
            Assert.Null((await services.GetRequiredService<AppPasswordService>().CreateAsync(person, "Phone")).Error);

            var target = new BackupTarget { Name = "Disk " + domain, Path = Path.Combine(Path.GetTempPath(), "matmail-nowhere-" + domain) };
            var plan = new BackupPlan { Name = "Nightly " + domain, Target = target };
            db.BackupPlans.Add(plan);
            db.BackupRuns.Add(new BackupRun { Plan = plan, PlanName = plan.Name, TargetName = target.Name, StartedDate = now, Status = BackupRunStatus.Failed, Message = "The folder is missing." });
            services.GetRequiredService<SessionCache>().Clear();
            return await db.SaveChangesAsync();
        });
        return (company, jana);
    }
}
