using System.ComponentModel.DataAnnotations;
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// The ways between the pages of a company: a number is that of the list it opens, whoever comes from a page goes back to one they may open, and what could
/// not be done is said where somebody waits for it.
/// </summary>
[Collection(PlatformWebCollection.Name)]
public sealed class AdminPagesTests(PlatformFactory site) : PeoplePagesFixture(site), IClassFixture<PlatformFactory>
{
    private readonly PlatformFactory _site = site;

    // ---- what belongs to this company only --------------------------------------------------------------------------------------------------

    private const string PasswordAgain = "Enter the password again: the server or its encryption has changed.";

    /// <summary>Whoever manages the accounts but never knew a password must not read it by naming a server of their own.</summary>
    [DbFact]
    public async Task The_password_of_an_external_account_only_goes_to_the_servers_it_was_given_for()
    {
        Company company = await CompanyAsync();
        PageForm form = (await FormAsync(company.Browser, "/Admin/Accounts/Edit")).With("Input.Name", "Provider").With("Input.Address", $"info@{company.Domain}")
            .With("Input.ReceiveHost", "imap.example.com").With("Input.ReceiveUsername", "info").With("Input.ReceivePassword", "provider-secret").With("Input.SendHost", "smtp.example.com");
        Assert.Equal("/Admin/Accounts", Target(await form.SendAsync(company.Browser)));
        Task<MailAccount> SavedAsync() => ReadAsync(db => db.MailAccounts.IgnoreQueryFilters().AsNoTracking().SingleAsync(a => a.TenantId == company.Id));
        MailAccount account = await SavedAsync();
        string page = $"/Admin/Accounts/Edit?id={account.Id}";
        async Task<PageForm> ChangedAsync((string Field, string Value)[] changes)
        {
            PageForm changed = await FormAsync(company.Browser, page);
            Array.ForEach(changes, c => changed.With("Input." + c.Field, c.Value));
            return changed;
        }

        async Task RefusedAsync(string field, params (string Field, string Value)[] changes)
        {
            MailAccount before = await SavedAsync();
            foreach (string? handler in new[] { "Test", null })
            {
                string html = await PageAsync(await (await ChangedAsync(changes)).SendAsync(company.Browser, handler));
                Assert.Equal((changes[0], PasswordAgain), (changes[0], ErrorAt(html, field)));
            }

            MailAccount after = await SavedAsync();
            Assert.Equal((before.ReceiveHost, before.SendHost, before.UpdateDate), (after.ReceiveHost, after.SendHost, after.UpdateDate));
        }

        async Task AcceptedAsync(params (string Field, string Value)[] changes)
            => Assert.Equal("/Admin/Accounts", Target(await (await ChangedAsync(changes)).SendAsync(company.Browser)));

        // the same servers keep it
        await AcceptedAsync(("Name", "Provider Ltd."), ("ReceiveHost", "IMAP.example.com"));
        Assert.Equal(account.ReceivePasswordProtected, (await SavedAsync()).ReceivePasswordProtected);

        // it goes to both of them, so a change of either asks for it
        await RefusedAsync("ReceivePassword", ("ReceiveHost", "imap.evil.test"));
        await RefusedAsync("ReceivePassword", ("ReceivePort", "1143"));
        await RefusedAsync("ReceivePassword", ("ReceiveSecurity", nameof(ConnectionSecurity.None)));
        await RefusedAsync("ReceivePassword", ("AllowInvalidCertificate", "true"));
        await RefusedAsync("ReceivePassword", ("SendHost", "smtp.evil.test"));
        await RefusedAsync("ReceivePassword", ("SendSecurity", nameof(ConnectionSecurity.None)));

        // not in two steps either: a server with a password of its own does not get the other one later
        await AcceptedAsync(("SendHost", "smtp.evil.test"), ("SendUsesReceiveCredentials", "false"), ("SendUsername", "me"), ("SendPassword", "mine"));
        await RefusedAsync("ReceivePassword", ("SendUsesReceiveCredentials", "true"));
        await RefusedAsync("SendPassword", ("SendHost", "smtp.example.com"));
        await AcceptedAsync(("Name", "Provider"));

        // whoever knows it may
        await AcceptedAsync(("SendHost", string.Empty), ("ReceiveHost", "imap2.example.com"), ("ReceivePassword", "provider-secret"));
        Assert.Equal("imap2.example.com", (await SavedAsync()).ReceiveHost);
    }

    /// <summary>
    /// "Test connection" and a wrong field show the form again, and no page carries a password. "Save" would keep the old one and say that all is well, so
    /// the new one is still there although its field is empty.
    /// </summary>
    [DbFact]
    public async Task A_typed_password_is_saved_after_a_test_and_after_a_wrong_field()
    {
        Company company = await CompanyAsync();
        async Task<PageForm> AgainAsync(PageForm form, string? handler = null)
        {
            string html = await PageAsync(await form.SendAsync(company.Browser, handler));
            Assert.DoesNotContain("secret-", html);
            Assert.Contains("Empty: the password you typed.", html);
            return new PageForm(html);
        }

        // nothing listens there: the connection is refused at once
        PageForm account = (await FormAsync(company.Browser, "/Admin/Accounts/Edit")).With("Input.Name", "Provider").With("Input.Address", $"info@{company.Domain}")
            .With("Input.ReceiveHost", "127.0.0.1").With("Input.ReceivePort", 1).With("Input.ReceiveUsername", "info").With("Input.ReceivePassword", "secret-1")
            .With("Input.SendHost", "127.0.0.1").With("Input.SendPort", 1).With("Input.SendUsesReceiveCredentials", "false").With("Input.SendUsername", "out").With("Input.SendPassword", "secret-2");
        Assert.Equal("/Admin/Accounts", Target(await (await AgainAsync(account, "Test")).SendAsync(company.Browser)));
        Assert.Equal(("secret-1", "secret-2"), await AccountAsync());

        string edit = $"/Admin/Accounts/Edit?id={await ReadAsync(db => db.MailAccounts.IgnoreQueryFilters().Where(a => a.TenantId == company.Id).Select(a => a.Id).SingleAsync())}";
        account = (await FormAsync(company.Browser, edit)).With("Input.Name", "").With("Input.ReceivePassword", "secret-3").With("Input.SendPassword", "secret-4");
        account = await AgainAsync(await AgainAsync(await AgainAsync(account), "Test"), "Test");   // however often
        Assert.Equal("/Admin/Accounts", Target(await account.With("Input.Name", "Provider").SendAsync(company.Browser)));
        Assert.Equal(("secret-3", "secret-4"), await AccountAsync());
        Assert.Equal("/Admin/Accounts", Target(await (await FormAsync(company.Browser, edit)).SendAsync(company.Browser)));   // nothing typed
        Assert.Equal(("secret-3", "secret-4"), await AccountAsync());

        PageForm directory = (await FormAsync(company.Browser, "/Admin/Directories/Edit")).With("Input.Name", "Office").With("Input.Host", "127.0.0.1").With("Input.Port", 1)
            .With("Input.BaseDn", "dc=example,dc=com").With("Input.BindDn", "cn=reader").With("Input.BindPassword", "secret-5");
        Assert.Equal("/Admin/Directories", Target(await (await AgainAsync(directory, "Test")).SendAsync(company.Browser)));
        Assert.Equal("secret-5", await StoredAsync(db => db.DirectoryConnections.IgnoreQueryFilters().Where(d => d.TenantId == company.Id).Select(d => d.BindPasswordProtected).SingleAsync()));

        async Task<(string?, string?)> AccountAsync() => (
            await StoredAsync(db => db.MailAccounts.IgnoreQueryFilters().Where(a => a.TenantId == company.Id).Select(a => a.ReceivePasswordProtected).SingleAsync()),
            await StoredAsync(db => db.MailAccounts.IgnoreQueryFilters().Where(a => a.TenantId == company.Id).Select(a => a.SendPasswordProtected).SingleAsync()));
    }

    private Task<string?> StoredAsync(Func<MatMailDbContext, Task<string?>> read)
        => WorkAsync(async (services, db) => services.GetRequiredService<SecretProtector>().Unprotect(await read(db)));

    /// <summary>The same on the platform: the place of the backups, their passphrase, and the first administrator of a company.</summary>
    [DbFact]
    public async Task On_the_platform_a_typed_password_outlives_the_form_as_well()
    {
        HttpClient admin = await SignedInAsync(PlatformFactory.AdminUser, Password);
        string name = Guid.NewGuid().ToString("N");
        async Task<PageForm> AgainAsync(PageForm form, string? handler = null)
        {
            string html = await PageAsync(await form.SendAsync(admin, handler));
            Assert.DoesNotContain("secret-", html);
            return new PageForm(html);
        }

        PageForm target = (await FormAsync(admin, "/Platform/Backup/Target")).With("Input.Name", name).With("Input.Kind", nameof(BackupTargetKind.Smb)).With("Input.Host", "nas.invalid")
            .With("Input.Share", "backups").With("Input.Username", "matmail").With("Input.Password", "secret-1");
        Target(await (await AgainAsync(await AgainAsync(target, "Test"), "Shares")).SendAsync(admin));
        Assert.Equal("secret-1", await StoredAsync(db => db.BackupTargets.Where(t => t.Name == name).Select(t => t.PasswordProtected).SingleAsync()));

        long targetId = await ReadAsync(db => db.BackupTargets.Where(t => t.Name == name).Select(t => t.Id).SingleAsync());
        PageForm plan = (await FormAsync(admin, "/Platform/Backup/Plan")).With("Input.TargetId", targetId).With("Input.IsActive", null).With("Input.Encrypt", "true")
            .With("Input.Passphrase", "secret-22").With("Input.PassphraseRepeat", "secret-22");
        Assert.Equal("/Platform/Backup/Plans", Target(await (await AgainAsync(plan)).With("Input.Name", name).SendAsync(admin)));
        Assert.Equal("secret-22", await StoredAsync(db => db.BackupPlans.Where(p => p.Name == name).Select(p => p.PassphraseProtected).SingleAsync()));

        // two that differ are not kept: neither of them is what was meant
        plan = await AgainAsync((await FormAsync(admin, "/Platform/Backup/Plan")).With("Input.Name", name + "-2").With("Input.TargetId", targetId).With("Input.Encrypt", "true")
            .With("Input.Passphrase", "secret-22").With("Input.PassphraseRepeat", "secret-23"));
        Assert.Contains("at least 8 characters", ErrorAt(await PageAsync(await plan.SendAsync(admin)), "Passphrase"));

        PageForm company = (await FormAsync(admin, "/Platform/Tenants/Edit")).With("Input.Administrator", MatMail.Pages.Platform.Tenants.EditModel.SomebodyElse)
            .With("Input.AdminEmail", $"boss@{name}.test").With("Input.AdminName", "Boss").With("Input.AdminPassword", "secret-Passw0rd");
        Target(await (await AgainAsync(company)).With("Input.Name", name).SendAsync(admin));
        await SignedInAsync($"boss@{name}.test", "secret-Passw0rd");
    }

    // ---- what a form takes -----------------------------------------------------------------------------------------------------------------

    /// <summary>The database refuses a text that is too long: an error page would take everything with it that was typed.</summary>
    [DbFact]
    public async Task No_field_takes_more_than_its_column()
    {
        (Type Form, Type Entity, (string Field, string Column)[] Others)[] forms =
        [
            (typeof(MatMail.Pages.Admin.Signatures.EditModel.InputModel), typeof(Signature), []),
            (typeof(MatMail.Pages.Admin.Templates.EditModel.InputModel), typeof(MailTemplate), []),
            (typeof(MatMail.Pages.Admin.Relay.EditModel.InputModel), typeof(RelayRule), []),
            (typeof(MatMail.Pages.Admin.Accounts.EditModel.InputModel), typeof(MailAccount), []),
            (typeof(MatMail.Pages.Admin.Directories.EditModel.InputModel), typeof(DirectoryConnection), []),
            (typeof(MatMail.Pages.Platform.Backup.PlanModel.InputModel), typeof(BackupPlan), []),
            (typeof(MatMail.Pages.Platform.Backup.TargetModel.InputModel), typeof(BackupTarget), [("LocalFolder", "Path"), ("ShareFolder", "Path")]),
        ];
        List<string> tooLong = await ReadAsync(db => Task.FromResult(forms.SelectMany(form => form.Form.GetProperties()
            .Where(field => field.PropertyType == typeof(string) && field.Name != "Address")   // an address is checked as one
            .Select(field => (Field: field, Column: db.Model.FindEntityType(form.Entity)!.FindProperty(form.Others.FirstOrDefault(o => o.Field == field.Name).Column ?? field.Name)))
            .Where(f => f.Column?.ClrType == typeof(string) && f.Column.GetMaxLength() is int limit && !(f.Field.GetCustomAttribute<StringLengthAttribute>()?.MaximumLength <= limit))
            .Select(f => $"{form.Entity.Name}.{f.Field.Name}")).ToList()));
        Assert.Empty(tooLong);

        // a browser keeps to the length, a script does not: what was typed stays, and a sentence says what is wrong
        Company company = await CompanyAsync();
        PageForm form = await FormAsync(company.Browser, "/Admin/Signatures/Edit");
        Assert.Contains("maxlength=\"200\"", Regex.Match(await company.Browser.GetStringAsync("/Admin/Signatures/Edit"), "<input[^>]*name=\"Input.Name\"[^>]*>").Value);
        string html = await PageAsync(await form.With("Input.Name", new string('x', 201)).With("Input.Html", "<p>typed for half an hour</p>").SendAsync(company.Browser));
        Assert.Equal("The text is too long.", ErrorAt(html, "Name"));
        Assert.Contains("typed for half an hour", html);
    }

    [DbFact]
    public async Task An_empty_number_is_asked_for_in_the_language_of_the_page()
    {
        Company company = await CompanyAsync();
        PageForm form = (await FormAsync(company.Browser, "/Admin/Accounts/Edit")).With("Input.ReceivePort", "");
        Assert.Equal("Enter a number.", ErrorAt(await PageAsync(await form.SendAsync(company.Browser)), "ReceivePort"));

        company.Browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd("de-DE");
        Assert.Equal("Geben Sie eine Zahl ein.", ErrorAt(await PageAsync(await form.SendAsync(company.Browser)), "ReceivePort"));
        Assert.Equal("Dieser Wert ist nicht gültig.", ErrorAt(await PageAsync(await form.With("Input.ReceivePort", "many").SendAsync(company.Browser)), "ReceivePort"));
    }

    // ---- a company that is gone ------------------------------------------------------------------------------------------------------------

    /// <summary>What MatIdentity said about somebody is kept in a file of its own, which no foreign key empties.</summary>
    [DbFact]
    public async Task With_a_company_goes_what_matidentity_said_about_its_people()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User guest = await PersonAsync(other.Id, $"guest@{other.Domain}", "Guest");
        await JoinAsync(guest, company.Id);
        MatAccess access = _site.Services.GetRequiredService<MatAccess>();
        foreach (User person in new[] { company.Ada, guest })
        {
            await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == person.Id).ExecuteUpdateAsync(set => set.SetProperty(u => u.ExternalSubject, "subject-" + person.Id)));
            var said = new ClaimsPrincipal(new ClaimsIdentity([new Claim("permissions", "mail.use")], "test"));
            await access.RememberAsync(new MatIdentityPerson("subject-" + person.Id, person.Email, person.DisplayName, null, "user", null, said));
        }

        Assert.Null(await WorkAsync((services, _) => services.GetRequiredService<TenantService>().DeleteAsync(company.Id)));

        Assert.Null(await access.GetAsync("subject-" + company.Ada.Id));
        Assert.NotNull(await access.GetAsync("subject-" + guest.Id));   // at home elsewhere
    }

    [DbFact]
    public async Task A_relay_rule_takes_no_domain_of_another_company()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        async Task<HttpResponseMessage> SaveAsync(string domains) => await (await FormAsync(company.Browser, "/Admin/Relay/Edit"))
            .With("Input.Name", "Office").With("Input.Network", "192.168.1.0/24").With("Input.AllowedSenderDomains", domains).SendAsync(company.Browser);

        Assert.Equal($"{other.Domain} belongs to another company.", ErrorAt(await PageAsync(await SaveAsync($"{company.Domain}\n{other.Domain}")), "AllowedSenderDomains"));
        Assert.Equal("/Admin/Relay", Target(await SaveAsync($"{company.Domain}\nprinters.test")));
        Assert.Equal(1, await ReadAsync(db => db.RelayRules.IgnoreQueryFilters().CountAsync(r => r.TenantId == company.Id)));
    }

    [DbFact]
    public async Task A_change_of_the_branding_stands_in_the_log_of_the_company()
    {
        Company company = await CompanyAsync();
        Assert.Equal("/Admin/Branding", Target(await (await FormAsync(company.Browser, "/Admin/Branding")).With("Input.BrandName", "Our name").SendAsync(company.Browser)));
        Assert.Equal([company.Id], await ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters()
            .Where(a => a.UserId == company.Ada.Id && a.Message == "The branding of the tenant was changed.").Select(a => a.TenantId).ToArrayAsync()));
    }

    // ---- mail nobody could be found for ----------------------------------------------------------------------------------------------------

    /// <summary>A message in a folder of "Unassigned".</summary>
    private Task<long> LostAsync(long company, string subject, string recipients, FolderKind kind = FolderKind.Inbox) => WorkAsync(async (services, db) =>
    {
        Mailbox unassigned = await services.GetRequiredService<MailboxService>().GetUnassignedMailboxAsync(company);
        long folder = await db.MailFolders.IgnoreQueryFilters().Where(f => f.MailboxId == unassigned.Id && f.Kind == kind).Select(f => f.Id).SingleAsync();
        long uid = 1 + (await db.MailMessages.IgnoreQueryFilters().Where(m => m.FolderId == folder).MaxAsync(m => (long?)m.Uid) ?? 0);
        var message = new MailMessage
        {
            TenantId = company, MailboxId = unassigned.Id, FolderId = folder, Uid = uid, Subject = subject, EnvelopeRecipients = recipients, ReceivedDate = DateTime.UtcNow,
        };
        db.MailMessages.Add(message);
        await db.SaveChangesAsync();
        return message.Id;
    });

    [DbFact]
    public async Task The_line_of_mail_that_waits_says_so_and_leads_to_where_it_is_handed_out()
    {
        Company company = await CompanyAsync();
        long message = await LostAsync(company.Id, "Offer", $"nobody@{company.Domain}");
        long line = await ReadAsync(async db =>
        {
            await db.MailMessages.IgnoreQueryFilters().Where(m => m.Id == message).ExecuteUpdateAsync(set => set.SetProperty(m => m.MessageIdHeader, "offer@sender.test"));
            var transfer = new MailTransfer
            {
                TenantId = company.Id, Direction = TransferDirection.Inbound, Channel = TransferChannel.SmtpServer, Status = TransferStatus.Unassigned, Sender = "x@sender.test",
                Recipients = $"nobody@{company.Domain}", RecipientCount = 1, Subject = "Offer", MessageIdHeader = "offer@sender.test", Detail = "Delivered to Unassigned (unassigned).",
            };
            db.MailTransfers.Add(transfer);
            await db.SaveChangesAsync();
            return transfer.Id;
        });
        string assign = $"/Admin/Unassigned/Assign?id={message}";
        Task<string> DetailsAsync(HttpClient browser) => browser.GetStringAsync($"/Admin/Transfers/Details?id={line}");

        string details = await DetailsAsync(company.Browser);
        Assert.Matches("mat-pill--warn[^>]*>\\s*Unassigned", details);
        Assert.Contains(assign, details);
        Assert.Contains("No mailbox has this address.", details);
        Assert.Contains("Offer", await company.Browser.GetStringAsync("/Admin/Transfers?Status=Unassigned"));

        // not on the platform, which belongs to no company, and not when somebody has taken it already
        HttpClient platform = _site.Browser();
        await SignIn.LocalAsync(platform, "/Account/Login");
        Assert.DoesNotContain(assign, await platform.GetStringAsync($"/Platform/Transfers/Details?id={line}"));
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        Assert.Equal("/Admin/Unassigned", Target(await (await FormAsync(company.Browser, assign)).With("Input.MailboxId", info.ToString()).SendAsync(company.Browser)));
        Assert.DoesNotContain(assign, await DetailsAsync(company.Browser));
    }

    private Task<string[]> AddressesAsync(long mailbox)
        => ReadAsync(db => db.MailboxAliases.IgnoreQueryFilters().Where(a => a.MailboxId == mailbox).OrderBy(a => a.Address).Select(a => a.Address).ToArrayAsync());

    private Task<string[]> SubjectsAsync(long mailbox)
        => ReadAsync(db => db.MailMessages.IgnoreQueryFilters().Where(m => m.MailboxId == mailbox).OrderBy(m => m.Subject).Select(m => m.Subject).ToArrayAsync());

    [DbFact]
    public async Task Assigning_says_which_address_the_mailbox_cannot_have_and_leaves_the_mail_of_somebody_else()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        User jana = await PersonAsync(company.Id, $"jana@{company.Domain}", "Jana");
        long first = await LostAsync(company.Id, "One", $"{jana.Email}, sales@{company.Domain}");
        await LostAsync(company.Id, "Two", jana.Email!);
        await LostAsync(company.Id, "Three", $"sales@{company.Domain}");

        Assert.Equal("/Admin/Unassigned", Target(await AssignAsync(first)));
        string html = await company.Browser.GetStringAsync("/Admin/Unassigned");
        Assert.Contains($"Assigned to “Info”: 2. Jana signs in with {jana.Email}. Enter another e-mail there first.", Warning(html));
        Assert.Equal([$"info@{company.Domain}", $"sales@{company.Domain}"], await AddressesAsync(info));
        Assert.Equal(["One", "Three"], await SubjectsAsync(info));   // what is only for Jana waits for her

        // somebody of another company who has an address of ours: that it cannot be, not who it is
        User sven = await PersonAsync(other.Id, $"sven@{other.Domain}", "Sven Secret");
        await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == sven.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, $"sven@{company.Domain}").SetProperty(u => u.EmailConfirmedDate, DateTime.UtcNow)));
        await AssignAsync(await LostAsync(company.Id, "Four", $"sven@{company.Domain}"));
        html = await company.Browser.GetStringAsync("/Admin/Unassigned");
        Assert.Contains($"Assigned to “Info”: 1. sven@{company.Domain}: {AccountNames.AddressSignsIn}", Warning(html));
        Assert.DoesNotContain("Secret", html);

        async Task<HttpResponseMessage> AssignAsync(long id)
            => await (await FormAsync(company.Browser, $"/Admin/Unassigned/Assign?id={id}")).With("Input.MailboxId", info).SendAsync(company.Browser);
    }

    [DbFact]
    public async Task Assigning_to_the_mailbox_that_has_the_address_already_is_nothing_to_speak_of()
    {
        Company company = await CompanyAsync();
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        long first = await LostAsync(company.Id, "One", $"info@{company.Domain}");
        await LostAsync(company.Id, "Two", $"info@{company.Domain}");
        await LostAsync(company.Id, "Thrown away", $"info@{company.Domain}", FolderKind.Trash);

        await (await FormAsync(company.Browser, $"/Admin/Unassigned/Assign?id={first}")).With("Input.MailboxId", info).SendAsync(company.Browser);
        string html = await company.Browser.GetStringAsync("/Admin/Unassigned");
        Assert.Contains("data-toast=\"Assigned to “Info”: 2\"", WebUtility.HtmlDecode(html));
        Assert.Equal(["One", "Two"], await SubjectsAsync(info));
        Assert.Equal([$"info@{company.Domain}"], await AddressesAsync(info));
    }

    private static string Warning(string html) => WebUtility.HtmlDecode(Regex.Match(html, "mat-alert--warning.*?</div>", RegexOptions.Singleline).Value);

    // ---- the numbers of the dashboard ------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Every_number_of_the_dashboard_is_that_of_the_list_it_opens()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben", mailbox: true);
        User off = await PersonAsync(company.Id, $"off@{company.Domain}", "Off"), guest = await PersonAsync(other.Id, $"gina@{other.Domain}", "Gina");
        await JoinAsync(guest, company.Id);
        await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        await LostAsync(company.Id, "One", "nobody@example.org");
        await LostAsync(company.Id, "Two", "nobody@example.org", FolderKind.Junk);
        await WorkAsync(async (_, db) =>
        {
            await db.Users.IgnoreQueryFilters().Where(u => u.Id == off.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.IsActive, false).SetProperty(u => u.Email, (string?)null).SetProperty(u => u.Username, off.DisplayName + off.Id));
            db.MailAccounts.Add(new MailAccount { TenantId = company.Id, Name = "Provider", Address = "a@example.net" });
            foreach (OutboundStatus status in new[] { OutboundStatus.Pending, OutboundStatus.Sending, OutboundStatus.Failed, OutboundStatus.Sent, OutboundStatus.Cancelled })
            {
                db.OutboundMessages.Add(new OutboundMessage { TenantId = company.Id, Subject = status.ToString(), EnvelopeFrom = "a@example.org", Recipients = ["b@example.net"], Status = status, NextAttemptDate = DateTime.UtcNow });
            }

            return await db.SaveChangesAsync();
        });

        string html = await company.Browser.GetStringAsync("/Admin");
        List<(string Label, string Address, int Number)> tiles = Regex
            .Matches(html, "<a class=\"mat-stat\" href=\"([^\"]+)\"><span[^>]*>([^<]+)</span><span[^>]*>(\\d+)</span>")
            .Select(m => (m.Groups[2].Value, WebUtility.HtmlDecode(m.Groups[1].Value), int.Parse(m.Groups[3].Value))).ToList();
        Assert.Equal(["People 4", "Mailboxes 3", "Domains 1", "External accounts 1", "Queue 3"], tiles.Select(t => $"{t.Label} {t.Number}"));
        List<(string Label, string Address, int Number)> steps = Regex
            .Matches(html, "<span>([^<]+): (\\d+)</span>\\s*<a[^>]*href=\"([^\"]+)\"", RegexOptions.Singleline)
            .Select(m => (m.Groups[1].Value, WebUtility.HtmlDecode(m.Groups[3].Value), int.Parse(m.Groups[2].Value))).ToList();
        Assert.Equal(["Unassigned messages 1", "People without a mailbox 2"], steps.Select(s => $"{s.Label} {s.Number}"));

        foreach ((string label, string address, int number) in tiles.Concat(steps))
        {
            Assert.Equal((label, number), (label, await CountOfListAsync(address)));
        }

        async Task<int> CountOfListAsync(string address)
        {
            string list = await company.Browser.GetStringAsync(address);
            int rows = Rows(list).Count, told = int.Parse(Regex.Match(list, "mat-toolbar__info[^>]*>(\\d+) match").Groups[1].Value);
            Assert.Equal((address, told), (address, rows));
            return told;
        }
    }

    [DbFact]
    public async Task The_list_behind_a_zero_says_that_everything_is_sent_unless_something_failed()
    {
        Company company = await CompanyAsync();
        Assert.Contains("Everything is sent.", await company.Browser.GetStringAsync("/Admin/Queue?status=waiting"));

        await WorkAsync(async (_, db) =>
        {
            db.OutboundMessages.Add(new OutboundMessage { TenantId = company.Id, Subject = "Lost", EnvelopeFrom = "a@example.org", Recipients = ["b@example.net"], Status = OutboundStatus.Failed, NextAttemptDate = DateTime.UtcNow });
            return await db.SaveChangesAsync();
        });
        string html = await company.Browser.GetStringAsync("/Admin/Queue?status=waiting");
        Assert.DoesNotContain("Everything is sent.", html);
        Assert.Empty(Rows(html));
    }

    [DbFact]
    public async Task Without_a_mailbox_are_those_who_wait_for_one()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben"), gina = await PersonAsync(other.Id, $"gina@{other.Domain}", "Gina"), helper;
        await JoinAsync(gina, company.Id);
        await WorkAsync(async (_, db) =>
        {
            db.Roles.Add(new Role { TenantId = company.Id, Name = "Only domains", Permissions = [Permissions.DomainsManage] });
            return await db.SaveChangesAsync();
        });
        helper = await PersonAsync(company.Id, $"helper@{company.Domain}", "Helper", "Only domains");

        // somebody of the platform who has added themselves to look after things here
        User root = await ReadAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Username == PlatformFactory.AdminUser));
        await JoinAsync(root, company.Id);

        string list = await company.Browser.GetStringAsync("/Admin/Users?show=nomailbox");
        Assert.Equal(["Ada", "Ben", "Gina"], Rows(list).Select(r => r.Split(' ')[0]));
        Assert.DoesNotContain(helper.Email!, list);
        Assert.Contains("People without a mailbox: 3<", await company.Browser.GetStringAsync("/Admin"));

        // a second role with mail is enough
        await WorkAsync(async (_, db) =>
        {
            db.UserRoles.Add(new UserRole { UserId = helper.Id, RoleId = await RoleAsync(db, company.Id, TenantService.UserRoleName) });
            return await db.SaveChangesAsync();
        });
        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Users?show=nomailbox")), r => r.StartsWith("Helper"));
        Assert.True(ben.IsActive);
    }

    // ---- mailboxes -------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_catch_all_is_never_shown_as_the_address_of_a_mailbox()
    {
        Company company = await CompanyAsync();
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        await WorkAsync(async (services, db) =>
        {
            Mailbox box = await db.Mailboxes.IgnoreQueryFilters().SingleAsync(m => m.Id == info);
            var mailboxes = services.GetRequiredService<MailboxService>();
            Assert.Null(await mailboxes.AddAddressAsync(box, $"sales@{company.Domain}", isPrimary: false));
            Assert.Null(await mailboxes.AddAddressAsync(box, $"*@{company.Domain}", isPrimary: false));
            return await db.MailboxAliases.IgnoreQueryFilters().Where(a => a.Address == $"info@{company.Domain}").ExecuteDeleteAsync();   // no other one becomes the main one
        });

        Assert.Contains(Rows(await company.Browser.GetStringAsync("/Admin/Mailboxes")), r => r.StartsWith($"Info sales@{company.Domain} +1 |"));
        foreach (string page in new[] { "Edit", "Access" })
        {
            Assert.Contains($"Shared · sales@{company.Domain}", WebUtility.HtmlDecode(await company.Browser.GetStringAsync($"/Admin/Mailboxes/{page}?id={info}")));
        }

        HttpClient platform = await SignedInAsync(PlatformFactory.AdminUser, Password);
        string text = Text(await platform.GetStringAsync($"/Platform/Mailboxes?TenantId={company.Id}"));
        Assert.Contains($"sales@{company.Domain} +1", text);
        Assert.DoesNotContain($"*@{company.Domain}", text);
    }

    [DbFact]
    public async Task Whoever_makes_their_own_mailbox_ends_on_a_page_they_may_open()
    {
        Company company = await CompanyAsync();
        await WorkAsync(async (_, db) =>
        {
            db.Roles.Add(new Role { TenantId = company.Id, Name = "Mailboxes", Permissions = [Permissions.MailUse, Permissions.MailboxesManage] });
            return await db.SaveChangesAsync();
        });
        User lena = await PersonAsync(company.Id, $"lena@{company.Domain}", "Lena", "Mailboxes");
        HttpClient browser = await SignedInAsync(lena.Email!, Password);

        string page = $"/Admin/Mailboxes/Edit?owner={lena.Id}", html = await browser.GetStringAsync(page);   // where the mail client leads
        Assert.DoesNotContain("/Admin/Users", html);
        Assert.Contains("href=\"/Admin/Mailboxes\"", html);
        string next = Target(await new PageForm(html).SendAsync(browser));
        Assert.StartsWith("/Admin/Mailboxes/Access?id=", next, StringComparison.OrdinalIgnoreCase);
        html = await PageAsync(await browser.GetAsync(next));
        Assert.Contains("The mailbox was created.", html);
        Assert.StartsWith($"Lena {lena.Email} | Full control", Assert.Single(Rows(html)));
    }

    // ---- people ----------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_way_back_to_a_guest_keeps_the_tab()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        User gina = await PersonAsync(other.Id, $"gina@{other.Domain}", "Gina");
        await JoinAsync(gina, company.Id);
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");

        string back = Target(await (await FormAsync(company.Browser, $"/Admin/Mailboxes/Delegate?from=person&userId={gina.Id}")).With("Input.Id", info).SendAsync(company.Browser));
        Assert.Equal($"/Admin/Users/Guest?id={gina.Id}&tab=mailboxes", Target(await company.Browser.GetAsync(back)), ignoreCase: true);
        Assert.StartsWith("Info", Assert.Single(Rows(await company.Browser.GetStringAsync($"/Admin/Users/Guest?id={gina.Id}&tab=mailboxes"))));
    }

    [DbFact]
    public async Task Nobody_the_directory_has_switched_off_is_offered_a_mailbox()
    {
        Company company = await CompanyAsync();
        User ben = await PersonAsync(company.Id, $"ben@{company.Domain}", "Ben");
        string page = $"/Admin/Users/Edit?id={ben.Id}&tab=mailboxes", offer = $"/Admin/Mailboxes/Edit?owner={ben.Id}";
        Assert.Contains(offer, await company.Browser.GetStringAsync(page));

        await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == ben.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DirectoryDisabledDate, DateTime.UtcNow)));
        string html = await company.Browser.GetStringAsync(page);
        Assert.Contains("Ben has no mailbox.", html);
        Assert.DoesNotContain(offer, html);
        Assert.Equal("/Admin/Mailboxes", Target(await company.Browser.GetAsync(offer)));   // what stood behind the button
    }

    /// <summary>"Somebody signs in with this address" says who has an account in another company, wherever it stands.</summary>
    [DbFact]
    public async Task The_address_of_a_mailbox_counts_as_a_look_up_too()
    {
        (Company company, Company other) = (await CompanyAsync(), await CompanyAsync());
        string claimed = $"u{Guid.NewGuid().ToString("N")[..8]}.test", known = $"sven@{claimed}";
        await WorkAsync(async (_, db) =>
        {
            db.Domains.Add(new Domain { TenantId = company.Id, Name = claimed });   // nobody has confirmed it
            return await db.SaveChangesAsync();
        });
        await PersonAsync(other.Id, $"sven@{other.Domain}", "Sven");
        await ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Email == $"sven@{other.Domain}").ExecuteUpdateAsync(s => s.SetProperty(u => u.Email, known).SetProperty(u => u.EmailConfirmedDate, DateTime.UtcNow)));
        long info = await SharedAsync(company.Id, "Info", $"info@{company.Domain}");
        string addressPage = $"/Admin/Mailboxes/Address?mailboxId={info}";

        // An answer costs a try, also on the way: one is left, and it is taken.
        Assert.Equal(AccountNames.AddressSignsIn, await TypeAsync(addressPage, "Address", known));
        await WorkAsync((services, _) =>
        {
            var tries = services.GetRequiredService<TryLimiter>();
            int left = 0;
            while (tries.Allow("people-lookup", company.Ada.Id, 30, TimeSpan.FromHours(1)))
            {
                left++;
            }

            Assert.Equal(29, left);
            return Task.FromResult(0);
        });

        foreach (string address in new[] { known, $"nobody@{claimed}" })
        {
            Assert.Equal(PeopleService.TooManyMessage, await TypeAsync(addressPage, "Address", address));
            Assert.Equal(PeopleService.TooManyMessage, await TypeAsync("/Admin/Mailboxes/Edit", "Address", address));
            PageForm person = (await FormAsync(company.Browser, New)).With("Input.DisplayName", "Kim").With("Input.Email", $"kim@{company.Domain}").With("Input.Password", Password)
                .With("Input.PrimaryAddress", address);
            Assert.Equal(PeopleService.TooManyMessage, ErrorAt(await PageAsync(await person.SendAsync(company.Browser)), "PrimaryAddress"));
        }

        Assert.Null(await UserAsync($"kim@{company.Domain}"));

        // a message to the address is no way around: the mail is assigned, the address is not, and what is only for it goes on waiting
        long first = await LostAsync(company.Id, "One", $"{known}, sales@example.org, office@{company.Domain}");
        await LostAsync(company.Id, "Two", known);
        await (await FormAsync(company.Browser, $"/Admin/Unassigned/Assign?id={first}")).With("Input.MailboxId", info).SendAsync(company.Browser);
        string assigned = Warning(await company.Browser.GetStringAsync("/Admin/Unassigned"));
        Assert.Contains($"{known}: {PeopleService.TooManyMessage}", assigned);
        Assert.Contains($"sales@example.org: {MailboxService.NotOurDomain}", assigned);   // nothing is looked up there, so nothing is counted
        Assert.Equal([$"info@{company.Domain}", $"office@{company.Domain}"], await AddressesAsync(info));
        Assert.Equal(["One"], await SubjectsAsync(info));

        // in the own domain nothing is counted, and an address that stays as it is asks nothing
        Assert.Equal(string.Empty, await TypeAsync(addressPage, "Address", $"sales@{company.Domain}"));
        long id = await WorkAsync(async (services, db) =>
        {
            Mailbox box = await db.Mailboxes.IgnoreQueryFilters().SingleAsync(m => m.Id == info);
            Assert.Null(await services.GetRequiredService<MailboxService>().AddAddressAsync(box, $"old@{claimed}", isPrimary: false));
            return await db.MailboxAliases.IgnoreQueryFilters().Where(a => a.Address == $"old@{claimed}").Select(a => a.Id).SingleAsync();
        });
        PageForm same = await FormAsync(company.Browser, $"{addressPage}&id={id}");
        Assert.Equal($"old@{claimed}", same["Input.Address"]);
        Assert.StartsWith("/Admin/Mailboxes/Addresses", Target(await same.SendAsync(company.Browser)), StringComparison.OrdinalIgnoreCase);

        async Task<string> TypeAsync(string page, string field, string address)
        {
            HttpResponseMessage answer = await (await FormAsync(company.Browser, page)).With("Input.Name", "Sales").With("Input.Address", address).SendAsync(company.Browser);
            return answer.StatusCode == HttpStatusCode.Redirect ? string.Empty : ErrorAt(await PageAsync(answer), field);
        }
    }

    /// <summary>The limit is for somebody who types: a directory with a whole department goes on giving each their address.</summary>
    [DbFact]
    public async Task An_import_is_no_look_up()
    {
        Company company = await CompanyAsync();
        string claimed = $"u{Guid.NewGuid().ToString("N")[..8]}.test";
        await WorkAsync(async (services, db) =>
        {
            db.Domains.Add(new Domain { TenantId = company.Id, Name = claimed });
            await db.SaveChangesAsync();
            services.GetRequiredService<CurrentUser>().RunAs(company.Ada.Id, company.Id, false, Permissions.All);
            var mailboxes = services.GetRequiredService<MailboxService>();
            for (int i = 0; i < 40; i++)
            {
                Assert.Null((await mailboxes.CreateSharedAsync($"Box {i}", $"box{i}@{claimed}")).Error);
            }

            return 0;
        });
    }
}
