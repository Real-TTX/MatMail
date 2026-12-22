using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.MailServer.Outbound;
using MatMail.Services;
using MatMail.Tests.Support;
using MatMail.Versioning;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using MimeKit;

namespace MatMail.Tests;

/// <summary>
/// The own account (<see cref="AccountService"/>): it is saved from every company, and its address changes only for the person themselves – with the
/// password, with a link that reached the new address, once, and never with a link to a host somebody else has chosen.
/// </summary>
public partial class AccountServiceTests : IAsyncLifetime
{
    private const string Password = TwoFactorTestExtensions.Password;
    private const string Jana = "jana@outside.test";
    private const string Server = "https://mail.example.test";   // the name in the configuration of the test host

    private readonly TestClock _clock = new();
    private TestHost _host = null!;
    private Seed _seed = null!;
    private SmtpSink _outside = null!;
    private long _home, _other;

    public async Task InitializeAsync()
    {
        _outside = SmtpSink.Start();
        _host = await TestHost.CreateAsync(configureServices: services =>
        {
            services.AddSingleton<TimeProvider>(_clock);
            services.AddScoped(sp => new SystemMail(
                sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<AppConfig>(), new LocalMx(), sp.GetRequiredService<ILogger<SystemMail>>(),
                new OutboundWorkerOptions { DirectPort = _outside.Port, DirectTimeout = TimeSpan.FromSeconds(10) }));
        });
        _seed = await _host.SeedAsync();
        _home = _seed.Tenant.Id;
        using IServiceScope scope = _host.Scope();
        _other = (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Company B", null)).Tenant!.Id;
    }

    public async Task DisposeAsync()
    {
        await _outside.DisposeAsync();
        await _host.DisposeAsync();
    }

    // ---- the link --------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_foreign_address_counts_only_after_the_link_and_only_for_the_person_who_asked()
    {
        Assert.Equal(new EmailRequest(EmailRequestStatus.LinkSent), await RequestAsync(_seed.Alice, " Jana@Outside.test "));

        MimeMessage message = Assert.Single(Sent());
        Assert.Equal((Jana, "Confirm your e-mail address"), (message.To.Mailboxes.Single().Address, message.Subject));
        Assert.StartsWith("Somebody wants to sign in to MatMail at mail.example.test with this address.", message.TextBody);
        Assert.Contains("If this was not you, there is nothing to do.", message.TextBody);
        string token = TokenOf(message);

        // until then it is only a wish
        await AssertEmailAsync(_seed.Alice, null, confirmed: false, pending: Jana);
        Assert.False((await _host.SignInAsync(Jana, Password, SignInPurpose.Web)).Succeeded);

        // Bob opens it in his browser: neither he nor Alice gets the address
        Assert.Null(await AsAsync(_seed.Bob, account => account.AddressOfLinkAsync(token)));
        Assert.Equal(AccountService.LinkInvalid, await ConfirmAsync(_seed.Bob, token));
        await AssertEmailAsync(_seed.Bob, null, confirmed: false, pending: null);
        await AssertEmailAsync(_seed.Alice, null, confirmed: false, pending: Jana);

        foreach (string? nonsense in new[] { null, "", "nonsense", token[..^4] + "AAAA" })
        {
            Assert.Equal(AccountService.LinkInvalid, await ConfirmAsync(_seed.Alice, nonsense));
        }

        Assert.Equal(Jana, await AsAsync(_seed.Alice, account => account.AddressOfLinkAsync(token)));   // looking at it does not use it
        Assert.Null(await ConfirmAsync(_seed.Alice, token));

        await AssertEmailAsync(_seed.Alice, Jana, confirmed: true, pending: null);
        Assert.Equal(_seed.Alice.Id, (await _host.SignInAsync(Jana, Password, SignInPurpose.Web)).User?.Id);
        Assert.Equal(_seed.Alice.Id, (await _host.SignInAsync("alice", Password, SignInPurpose.Web)).User?.Id);
        ActivityLog entry = await _host.ReadAsync(db => db.ActivityLogs.AsNoTracking().SingleAsync(l => l.Message.Contains("from now on")));
        Assert.Equal((ActivityCategory.Auth, _home, $"'alice' signs in with {Jana} from now on."), (entry.Category, entry.TenantId, entry.Message));
    }

    [DbFact]
    public async Task Nobody_in_the_company_of_the_person_who_asked_can_read_the_link()
    {
        Task<int> MessagesAsync() => _host.ReadAsync(db => db.MailMessages.CountAsync());
        int before = await MessagesAsync();

        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Alice, Jana)).Status);
        string token = TokenOf(Assert.Single(Sent()));

        Assert.Equal((0, 0), await _host.ReadAsync(async db => (await db.OutboundMessages.CountAsync(), await db.MailTransfers.CountAsync())));
        Assert.Equal(before, await MessagesAsync());
        List<string> log = await _host.ReadAsync(db => db.ActivityLogs.Select(l => l.Message + " " + l.Details).ToListAsync());
        Assert.DoesNotContain(log, line => line.Contains(Jana) || line.Contains(token));

        // the table of the people says that a link is open, not the link
        Assert.DoesNotContain(token, JsonSerializer.Serialize(await _host.ReloadAsync(_seed.Alice)));
    }

    [DbFact]
    public async Task A_link_nobody_took_leaves_the_account_as_it_was()
    {
        await RequestAsync(_seed.Alice, Jana);
        _outside.RecipientReply = address => $"550 5.1.1 {address} unknown";

        Assert.Equal(new EmailRequest(EmailRequestStatus.Refused, SystemMail.LinkNotSent), await RequestAsync(_seed.Alice, "wrong@outside.test"));

        await AssertEmailAsync(_seed.Alice, null, confirmed: false, pending: Jana);   // the link that did arrive is still good
        Assert.Null(await ConfirmAsync(_seed.Alice, TokenOf(Assert.Single(Sent()))));
    }

    public enum End { ADay, ItsUse, AnotherAddress, AnotherRequest, TakenMeanwhile, DomainOfAnotherCompany, DomainOfTheOwnCompany, Cancelled, Directory }

    [DbTheory]
    [InlineData(End.ADay)]
    [InlineData(End.ItsUse)]
    [InlineData(End.AnotherAddress)]
    [InlineData(End.AnotherRequest)]
    [InlineData(End.TakenMeanwhile)]
    [InlineData(End.DomainOfAnotherCompany)]
    [InlineData(End.DomainOfTheOwnCompany)]
    [InlineData(End.Cancelled)]
    [InlineData(End.Directory)]
    public async Task A_link_ends_after_a_day_after_its_use_when_the_address_changed_and_when_it_was_taken_meanwhile(End end)
    {
        string token = await LinkAsync(_seed.Alice, Jana, age: end == End.ADay ? AccountService.LinkLifetime + TimeSpan.FromMinutes(1) : TimeSpan.Zero);
        string? stays = null;
        switch (end)
        {
            case End.ADay:
                break;
            case End.ItsUse:
                Assert.Null(await ConfirmAsync(_seed.Alice, token));
                stays = Jana;
                break;
            case End.AnotherAddress:
                await ChangeAsync(_seed.Alice, u => u.SetEmail("alice@elsewhere.test", null));   // by an administrator
                stays = "alice@elsewhere.test";
                break;
            case End.AnotherRequest:
                await LinkAsync(_seed.Alice, "alice@elsewhere.test");
                break;
            case End.TakenMeanwhile:
                await ChangeAsync(_seed.Bob, u => u.SetEmail(Jana, null));
                break;
            case End.DomainOfAnotherCompany:
                await DomainAsync(_other, "outside.test", confirmed: true);
                break;
            case End.DomainOfTheOwnCompany:
                await DomainAsync(_home, "outside.test", confirmed: true);
                break;
            case End.Cancelled:
                await AsAsync(_seed.Alice, async account => { await account.CancelEmailAsync(); return 0; });
                break;
            case End.Directory:
                long directory = await DirectoryAsync();
                await ChangeAsync(_seed.Alice, u => u.DirectoryId = directory);
                break;
        }

        User before = await _host.ReloadAsync(_seed.Alice);
        Assert.Null(await AsAsync(_seed.Alice, account => account.AddressOfLinkAsync(token)));
        Assert.Equal(AccountService.LinkInvalid, await ConfirmAsync(_seed.Alice, token));
        User after = await _host.ReloadAsync(_seed.Alice);
        Assert.Equal((stays, before.EmailConfirmedDate, before.PendingEmail), (after.Email, after.EmailConfirmedDate, after.PendingEmail));
    }

    [DbFact]
    public async Task A_link_works_until_shortly_before_the_day_is_over()
    {
        string token = await LinkAsync(_seed.Alice, Jana, age: AccountService.LinkLifetime - TimeSpan.FromMinutes(10));

        Assert.Null(await ConfirmAsync(_seed.Alice, token));
    }

    [DbFact]
    public async Task A_used_link_does_not_confirm_the_address_again_after_its_domain_was_deleted()
    {
        await DomainAsync(_home, "outside.test", confirmed: false);
        string used = await LinkAsync(_seed.Alice, Jana);
        Assert.Null(await ConfirmAsync(_seed.Alice, used));
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, [.. Permissions.All]))
        {
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            await db.Domains.Where(d => d.Name == "outside.test").ExecuteUpdateAsync(set => set.SetProperty(d => d.VerifiedDate, DateTime.UtcNow));
            long domain = await db.Domains.Where(d => d.Name == "outside.test").Select(d => d.Id).SingleAsync();
            await scope.ServiceProvider.GetRequiredService<DomainService>().DeleteAsync(domain);
        }

        await AssertEmailAsync(_seed.Alice, Jana, confirmed: false, pending: null);
        Assert.Equal(AccountService.LinkInvalid, await ConfirmAsync(_seed.Alice, used));

        // Another link for the address she has: nothing is asked, only the address itself has to be reached. The used one stays used.
        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Alice, Jana, new Reauthentication(null, null, null, null))).Status);
        string fresh = TokenOf(Sent()[^1]);
        Assert.Equal(Jana, (await ViewAsync(_seed.Alice)).PendingEmail);
        Assert.Equal(AccountService.LinkInvalid, await ConfirmAsync(_seed.Alice, used));
        Assert.Null(await ConfirmAsync(_seed.Alice, fresh));
        await AssertEmailAsync(_seed.Alice, Jana, confirmed: true, pending: null);
        Assert.Equal(new EmailRequest(EmailRequestStatus.Unchanged), await RequestAsync(_seed.Alice, Jana));
        Assert.Equal(1, await _host.ReadAsync(db => db.ActivityLogs.CountAsync(l => l.Message.Contains("from now on"))));   // the address did not change with the second one
    }

    [DbFact]
    public async Task A_browser_that_goes_away_while_confirming_does_not_lose_the_link()
    {
        await ChangeAsync(_seed.Alice, u => u.SetEmail("old@outside.test", DateTime.UtcNow));
        string token = await LinkAsync(_seed.Alice, Jana);
        using var gone = new CancellationTokenSource();
        await using DatabaseTrouble.HeldUser held = await _host.HoldAsync(_seed.Alice);

        Task<string?> confirming = AsAsync(_seed.Alice, account => account.ConfirmEmailAsync(token, gone.Token));
        await held.WaitForAsync(confirming);
        await gone.CancelAsync();
        await held.ReleaseAsync();

        Assert.Null(await confirming);
        await AssertEmailAsync(_seed.Alice, Jana, confirmed: true, pending: null);
        Assert.Equal("old@outside.test", Sent()[^1].To.Mailboxes.Single().Address);   // and the old address is told
    }

    [DbFact]
    public async Task Confirming_twice_at_once_counts_once_and_an_address_goes_to_one_person_only()
    {
        for (int round = 0; round < 4; round++)
        {
            string address = $"same{round}@outside.test";
            (User User, string Token)[] links = [(_seed.Alice, await LinkAsync(_seed.Alice, address)), (_seed.Bob, await LinkAsync(_seed.Bob, address))];

            string?[] results = await Task.WhenAll(links.Concat(links).Select(link => Task.Run(() => ConfirmAsync(link.User, link.Token))));

            Assert.Single(results, r => r is null);
            Assert.All(results.Where(r => r is not null), r => Assert.Equal(AccountService.LinkInvalid, r));
            Assert.Equal(1, await _host.ReadAsync(db => db.Users.CountAsync(u => u.Email == address)));
            _clock.Advance(TimeSpan.FromHours(1));
        }
    }

    [DbFact]
    public async Task A_link_that_arrived_stays_good_when_another_tab_could_not_send_one()
    {
        (Task arrived, TaskCompletionSource late) = HoldFirstMail();
        int answered = 0;
        _outside.DataReply = () => Interlocked.Increment(ref answered) == 2 ? "550 no" : null;

        Task<EmailRequest> first = RequestAsync(_seed.Alice, Jana);
        await arrived.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Alice, Jana)).Status);
        string token = TokenOf(Sent()[^1]);
        late.SetResult();

        Assert.Equal(new EmailRequest(EmailRequestStatus.Refused, SystemMail.LinkNotSent), await first);
        await AssertEmailAsync(_seed.Alice, null, confirmed: false, pending: Jana);
        Assert.Null(await ConfirmAsync(_seed.Alice, token));
    }

    [DbFact]
    public async Task An_address_that_changes_while_the_link_is_on_its_way_ends_the_request()
    {
        (Task arrived, TaskCompletionSource late) = HoldFirstMail();

        Task<EmailRequest> request = RequestAsync(_seed.Alice, Jana);
        await arrived.WaitAsync(TimeSpan.FromSeconds(20));
        await ChangeAsync(_seed.Alice, u => u.SetEmail("other@outside.test", DateTime.UtcNow));
        late.SetResult();

        Assert.Equal(EmailRequestStatus.Refused, (await request).Status);
        Assert.Equal(AccountService.LinkInvalid, await ConfirmAsync(_seed.Alice, TokenOf(Sent()[^1])));
        await AssertEmailAsync(_seed.Alice, "other@outside.test", confirmed: true, pending: null);
    }

    // ---- where it leads --------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_link_never_leads_to_a_host_no_platform_administrator_used()
    {
        // The request names a host of somebody else: whoever asks can write anything there.
        Assert.StartsWith(Server + "/Account/ConfirmEmail?token=", await LinkUrlAsync("https://evil.test"));

        await LearnAsync("http://matmail:9933");                 // the name of a container: only good for whoever uses it as well
        Assert.StartsWith(Server + "/", await LinkUrlAsync("https://evil.test"));
        Assert.StartsWith("http://matmail:9933/", await LinkUrlAsync("http://matmail:9933"));

        await LearnAsync("https://Mail.Example.org");
        Assert.StartsWith("https://mail.example.org/", await LinkUrlAsync("https://evil.test"));
        Assert.StartsWith("https://mail.example.org/", await LinkUrlAsync("https://mail.example.org:443"));
        _clock.Advance(TimeSpan.FromHours(2));
        Assert.StartsWith("https://mail.example.org/", await LinkUrlAsync("https://mail.example.org@evil.test"));
        Assert.StartsWith("https://mail.example.org/", await LinkUrlAsync("http://mail.example.org"));   // the same name without https: nobody has used that

        // five are kept, the newest first, and a restart does not forget them
        foreach (string address in new[] { "https://one.example.org", "https://two.example.org", "https://three.example.org", "https://four.example.org:8443" })
        {
            await LearnAsync(address);
        }

        string stored = (await _host.ReadAsync(db => SystemSettings.GetAsync(db, SystemSettings.WebAddresses)))!;
        Assert.Equal(
            ["https://four.example.org:8443", "https://three.example.org", "https://two.example.org", "https://one.example.org", "https://mail.example.org"],
            JsonSerializer.Deserialize<string[]>(stored)!);
        var restarted = ActivatorUtilities.CreateInstance<WebAddress>(_host.Services);
        Assert.Equal("https://four.example.org:8443", await restarted.ForLinksAsync());
    }

    [DbTheory]
    [InlineData("https://mail.platform.test/", "https://mail.platform.test")]
    [InlineData("javascript:alert(1)", Server)]
    [InlineData(null, Server)]
    public async Task The_address_the_platform_says_comes_first(string? published, string expected)
    {
        var platform = new MatPlatform.MatPlatformSettings { AppId = "matmail", AppPublicUrl = published?.TrimEnd('/') };

        Assert.Equal(expected, await ActivatorUtilities.CreateInstance<WebAddress>(_host.Services, platform).ForLinksAsync());
    }

    // ---- who asks --------------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_stolen_session_does_not_change_the_address()
    {
        const string stolen = "thief@outside.test";
        await ChangeAsync(_seed.Alice, u => u.SetEmail(Jana, DateTime.UtcNow));

        foreach (string? password in new[] { null, "wrong-password" })
        {
            Assert.Equal(SignInService.WrongPasswordMessage, (await RequestAsync(_seed.Alice, stolen, new Reauthentication(password, null, null, null))).Error);
        }

        _clock.Advance(TimeSpan.FromHours(2));
        EnrolledUser alice = await _host.EnrolAsync(_clock, _seed.Alice);
        Assert.Equal(TwoFactorService.WrongCodeMessage, (await RequestAsync(_seed.Alice, stolen)).Error);
        Assert.Equal(TwoFactorService.WrongCodeMessage, (await RequestAsync(_seed.Alice, stolen, new Reauthentication(Password, alice.WrongCode(_clock), null, null))).Error);
        Assert.Empty(Sent());
        await AssertEmailAsync(_seed.Alice, Jana, confirmed: true, pending: null);

        // Alice herself has both – and whoever reads the old address is told
        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Alice, "new@outside.test", new Reauthentication(Password, alice.CodeNow(_clock), null, null))).Status);
        Assert.Null(await ConfirmAsync(_seed.Alice, TokenOf(Sent()[^1])));
        MimeMessage told = Sent()[^1];
        Assert.Equal((2, Jana, "Your e-mail for signing in was changed"), (Sent().Count, told.To.Mailboxes.Single().Address, told.Subject));
        Assert.Equal("You sign in to MatMail with new@outside.test now. If this was not you, tell your administrator.", told.TextBody!.Trim());
    }

    [DbFact]
    public async Task Somebody_without_a_password_shows_a_fresh_sign_in_through_MatIdentity_instead()
    {
        await ChangeAsync(_seed.Alice, u => (u.PasswordHash, u.ExternalSubject) = (string.Empty, "sub-alice"));
        long Asked(int minutesAgo) => _clock.GetUtcNow().AddMinutes(-minutesAgo).ToUnixTimeSeconds();
        Guid local = await SessionAsync(_seed.Alice, null);
        Guid fresh = await SessionAsync(_seed.Alice, IdentityToken(Asked(minutesAgo: 1)));
        Guid silent = await SessionAsync(_seed.Alice, IdentityToken(Asked(minutesAgo: 600)));   // signed in again without being asked for anything
        Guid withoutTime = await SessionAsync(_seed.Alice, IdentityToken(null));
        Guid bobs = await SessionAsync(_seed.Bob, IdentityToken(Asked(minutesAgo: 1)));

        Task<string?> ProveAsync(Guid? session, string? password = null)
            => InHomeAsync(service => service.ConfirmIdentityAsync(_seed.Alice.Id, new Reauthentication(password, null, session, null)));

        foreach (Guid? session in new Guid?[] { null, local, silent, bobs, Guid.NewGuid() })
        {
            Assert.Equal(TwoFactorService.SignInAgainMessage, await ProveAsync(session));
            Assert.Equal(TwoFactorService.SignInAgainMessage, await ProveAsync(session, "timing-only-password"));
        }

        Assert.Null(await ProveAsync(fresh));
        Assert.Null(await ProveAsync(withoutTime));   // MatIdentity says no time: the session itself is new
        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Alice, Jana, new Reauthentication(null, null, fresh, null))).Status);

        // with a second factor here the code is asked for as well
        EnrolledUser alice = await _host.EnrolAsync(_clock, _seed.Alice, keepSession: fresh);
        Assert.Equal(TwoFactorService.WrongCodeMessage, await ProveAsync(fresh));
        Assert.Null(await InHomeAsync(service => service.ConfirmIdentityAsync(_seed.Alice.Id, new Reauthentication(null, alice.CodeNow(_clock), fresh, null))));

        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(TwoFactorService.SignInAgainMessage, await ProveAsync(fresh));

        // where a password is kept, only the password counts
        Assert.Equal(
            SignInService.WrongPasswordMessage,
            await InHomeAsync(service => service.ConfirmIdentityAsync(_seed.Bob.Id, new Reauthentication(null, null, bobs, null))));
    }

    [DbFact]
    public async Task The_old_address_is_told_in_the_own_mailbox_and_an_unproven_one_not_at_all()
    {
        Assert.Equal(EmailRequestStatus.Changed, (await RequestAsync(_seed.Alice, $"alice@{TestHost.Domain}")).Status);
        Assert.Null(await ConfirmAsync(_seed.Alice, await LinkAsync(_seed.Alice, Jana)));

        MailMessage told = await _host.ReadAsync(db => db.MailMessages.AsNoTracking().SingleAsync());
        Assert.Equal((_seed.AliceMailbox.Id, "Your e-mail for signing in was changed"), (told.MailboxId, told.Subject));
        Assert.Single(Sent());   // only the link

        await ChangeAsync(_seed.Bob, u => u.SetEmail("bob@elsewhere.test", null));
        Assert.Null(await ConfirmAsync(_seed.Bob, await LinkAsync(_seed.Bob, "bob@outside.test")));
        Assert.Equal(["bob@outside.test"], Sent().Skip(1).Select(m => m.To.Mailboxes.Single().Address));
    }

    // ---- which address ---------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_address_of_a_domain_registered_here_comes_from_an_administrator_and_the_own_mailbox_counts_at_once()
    {
        await DomainAsync(_other, "company-b.test", confirmed: true);
        await DomainAsync(_other, "claimed.test", confirmed: false);
        await MailboxAsync(_other, _seed.Alice.Id, "alice@company-b.test");
        await MailboxAsync(_home, _seed.Alice.Id, "alice@unconfirmed.test");

        async Task RefusedAsync(string address, string error) => Assert.Equal((address, error), (address, (await RequestAsync(_seed.Alice, address)).Error));
        await RefusedAsync("not an address", AccountNames.EmailInvalid);
        await RefusedAsync($"free@{TestHost.Domain}", AccountService.OnlyAnAdministrator);
        await RefusedAsync($"bob@{TestHost.Domain}", AccountNames.EmailTaken);
        await RefusedAsync($"info@{TestHost.Domain}", AccountNames.EmailTaken);
        await RefusedAsync("somebody@company-b.test", AccountNames.EmailTaken);
        _clock.Advance(TimeSpan.FromHours(1));
        await RefusedAsync("alice@company-b.test", AccountService.SignsInAlready);
        await AssertEmailAsync(_seed.Alice, null, confirmed: false, pending: null);

        // the own mailbox proves it, as far as its domain is confirmed
        Assert.Equal(new EmailRequest(EmailRequestStatus.Changed), await RequestAsync(_seed.Alice, "alice@unconfirmed.test"));
        await AssertEmailAsync(_seed.Alice, "alice@unconfirmed.test", confirmed: false, pending: null);
        Assert.Equal(new EmailRequest(EmailRequestStatus.Changed), await RequestAsync(_seed.Alice, $"ALICE@{TestHost.Domain}"));
        await AssertEmailAsync(_seed.Alice, $"alice@{TestHost.Domain}", confirmed: true, pending: null);
        Assert.Equal(new EmailRequest(EmailRequestStatus.Unchanged), await RequestAsync(_seed.Alice, $"alice@{TestHost.Domain}", new Reauthentication(null, null, null, null)));
        Assert.Empty(Sent());

        // a domain another company has only written down keeps nobody from their own address
        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Alice, "alice@claimed.test")).Status);
    }

    [DbFact]
    public async Task Trying_addresses_is_limited()
    {
        for (int i = 0; i < 5; i++)
        {
            Assert.Equal(AccountNames.EmailTaken, (await RequestAsync(_seed.Alice, $"bob@{TestHost.Domain}")).Error);   // refused ones count
        }

        Assert.Equal(AccountService.TooManyLinks, (await RequestAsync(_seed.Alice, $"bob@{TestHost.Domain}")).Error);
        Assert.Equal(AccountService.TooManyLinks, (await RequestAsync(_seed.Alice, Jana)).Error);
        Assert.Empty(Sent());

        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Bob, "bob@outside.test")).Status);   // everybody has their own five
        _clock.Advance(TimeSpan.FromHours(1));
        Assert.Equal(EmailRequestStatus.LinkSent, (await RequestAsync(_seed.Alice, Jana)).Status);
    }

    [DbFact]
    public async Task Somebody_of_a_directory_confirms_the_address_they_have_and_gets_no_other_one()
    {
        long directory = await DirectoryAsync();
        await ChangeAsync(_seed.Alice, u =>
        {
            u.DirectoryId = directory;
            u.SetEmail(Jana, null);
        });

        Assert.Equal(AccountService.EmailFromDirectory, (await RequestAsync(_seed.Alice, "other@outside.test")).Error);
        Assert.Equal(UserService.DirectoryPasswordMessage, await AsAsync(_seed.Alice, account => account.ChangePasswordAsync(Password, "Another-Passw0rd!", null, null)));

        Assert.Null(await ConfirmAsync(_seed.Alice, await LinkAsync(_seed.Alice, Jana)));
        AccountView view = await ViewAsync(_seed.Alice);
        Assert.Equal((Jana, true, "alice", "Office directory"), (view.Email, view.EmailConfirmed, view.Username, view.DirectoryName));
    }

    [DbFact]
    public async Task The_address_that_is_offered_is_the_one_of_the_own_mailbox_else_the_contact_address()
    {
        Assert.Equal($"alice@{TestHost.Domain}", await AsAsync(_seed.Alice, account => account.SuggestEmailAsync()));
        await RequestAsync(_seed.Alice, $"alice@{TestHost.Domain}");
        Assert.Null(await AsAsync(_seed.Alice, account => account.SuggestEmailAsync()));

        User carol = await _host.CreateUserAsync(_home, "carol");
        await MailboxAsync(_other, carol.Id, "carol@company-b.test");   // she signs in with it already
        Assert.Null(await AsAsync(carol, account => account.SuggestEmailAsync()));
        await ChangeAsync(carol, u => u.ContactEmail = "Carol@Outside.test");
        Assert.Equal("carol@outside.test", await AsAsync(carol, account => account.SuggestEmailAsync()));
        await ChangeAsync(carol, u => u.ContactEmail = "no address");
        Assert.Null(await AsAsync(carol, account => account.SuggestEmailAsync()));
    }

    // ---- everything else, from another company ---------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Profile_look_language_and_password_are_saved_while_another_company_is_open()
    {
        async Task ThereAsync(Func<AccountService, Task> act) => await AsAsync(_seed.Alice, async account => { await act(account); return 0; }, _other);
        var details = new AccountDetails("Ms", " Dr. ", "Alice", "Example", "Head", "", "1", "2", null);

        await ThereAsync(async account =>
        {
            Assert.Null(await account.SaveProfileAsync(" Alice Example ", "alice@outside.test", details));
            Assert.Equal(UserService.NameMissing, await account.SaveProfileAsync(" ", null, details));
            Assert.Equal(UserService.ContactInvalid, await account.SaveProfileAsync("Alice", "no address", details));
            await account.SaveAppearanceAsync(new AppearanceInput { Mode = "dark", Accent = "nonsense", Culture = "xx", TextSize = "large", Density = "compact", TimeZone = "Mars/Base", ShowPreviews = false, ReadingPane = "right", ConversationView = true });
        });
        AccountView view = await AsAsync(_seed.Alice, account => account.GetAsync(), _other);
        Assert.Equal(("Alice Example", "alice@outside.test", "Home"), (view.DisplayName, view.ContactEmail, view.HomeCompany));
        Assert.Equal(details with { Title = "Dr.", Department = null }, view.Details);
        User saved = await _host.ReloadAsync(_seed.Alice);
        Assert.Equal(("dark", "default", (string?)null, "large", "compact"), (saved.ThemeMode, saved.ThemeAccent, saved.Culture, saved.TextSize, saved.Density));
        Assert.Equal(((string?)null, false, "right", true), (saved.TimeZone, saved.ShowPreviews, saved.ReadingPane, saved.ConversationView));

        await ThereAsync(account => account.SaveThemeModeAsync("light"));
        await ThereAsync(account => account.SaveLanguageAsync("de-DE"));
        saved = await _host.ReloadAsync(_seed.Alice);
        Assert.Equal(("light", "de-DE", _home), (saved.ThemeMode, saved.Culture, saved.TenantId));

        // the password: the old one is needed, and the other sessions end
        Guid here = await SessionAsync(_seed.Alice, null), elsewhere = await SessionAsync(_seed.Alice, null), bobs = await SessionAsync(_seed.Bob, null);
        const string next = "Another-Passw0rd!";
        await ThereAsync(async account =>
        {
            Assert.Equal(2, (await account.ListSessionsAsync()).Count);
            Assert.NotNull(await account.ChangePasswordAsync(Password, "short", here, null));
            Assert.Equal(SignInService.WrongPasswordMessage, await account.ChangePasswordAsync("wrong-password", next, here, null));
            Assert.Null(await account.ChangePasswordAsync(Password, next, here, null));
            Assert.Equal([here], (await account.ListSessionsAsync()).Select(s => s.Token));
            Assert.False(await account.EndSessionAsync(elsewhere));
            Assert.False(await account.EndSessionAsync(bobs));
            await account.EndOtherSessionsAsync(here);
            Assert.True(await account.EndSessionAsync(here));
        });
        Assert.True((await _host.SignInAsync("alice", next, SignInPurpose.Web)).Succeeded);
        Assert.False((await _host.SignInAsync("alice", Password, SignInPurpose.Web)).Succeeded);
        Assert.Equal(bobs, await _host.ReadAsync(db => db.UserSessions.Select(s => s.Token).SingleAsync()));

        // and the address
        Assert.Equal(EmailRequestStatus.LinkSent, (await AsAsync(_seed.Alice, account => account.RequestEmailAsync(Jana, new Reauthentication(next, null, null, null)), _other)).Status);
        Assert.Null(await AsAsync(_seed.Alice, account => account.ConfirmEmailAsync(TokenOf(Sent()[^1])), _other));
        await AssertEmailAsync(_seed.Alice, Jana, confirmed: true, pending: null);
    }

    [DbFact]
    public async Task A_password_is_not_changed_while_the_other_sessions_go_on()
    {
        const string next = "Another-Passw0rd!";
        await SessionAsync(_seed.Alice, null);
        Task<string?> SaveAsync() => AsAsync(_seed.Alice, account => account.ChangePasswordAsync(Password, next, null, null));

        await _host.FailOnDeleteAsync("UserSession");
        await Assert.ThrowsAnyAsync<Exception>(SaveAsync);
        await _host.WorkAgainAsync();
        Assert.True((await _host.SignInAsync("alice", Password, SignInPurpose.Web)).Succeeded);

        Assert.Null(await SaveAsync());
        Assert.True((await _host.SignInAsync("alice", next, SignInPurpose.Web)).Succeeded);
        Assert.Equal(0, await _host.ReadAsync(db => db.UserSessions.CountAsync()));
    }

    [DbFact]
    public async Task Somebody_without_a_password_here_gets_none_by_changing_it()
    {
        await ChangeAsync(_seed.Alice, u => u.PasswordHash = string.Empty);

        foreach (string typed in new[] { "", Password })
        {
            Assert.Equal(AccountService.NoPasswordHere, await AsAsync(_seed.Alice, account => account.ChangePasswordAsync(typed, "Another-Passw0rd!", null, null)));
        }

        Assert.False((await ViewAsync(_seed.Alice)).HasPassword);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>Something the person does themselves, in the tenant they have open.</summary>
    private async Task<T> AsAsync<T>(User user, Func<AccountService, Task<T>> act, long? open = null)
    {
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
        using IServiceScope scope = _host.Scope(c => c.RunAs(user.Id, open ?? user.TenantId, displayName: user.DisplayName));
        return await act(scope.ServiceProvider.GetRequiredService<AccountService>());
    }

    private Task<AccountView> ViewAsync(User user) => AsAsync(user, account => account.GetAsync());

    private Task<EmailRequest> RequestAsync(User user, string address, Reauthentication? proof = null)
        => AsAsync(user, account => account.RequestEmailAsync(address, proof ?? new Reauthentication(Password, null, null, "127.0.0.1")));

    private Task<string?> ConfirmAsync(User user, string? token) => AsAsync(user, account => account.ConfirmEmailAsync(token));

    /// <summary>What the link for this address carries.</summary>
    /// <param name="age">How long ago it was asked for: what protects the link looks at the real time.</param>
    private async Task<string> LinkAsync(User user, string address, TimeSpan age = default)
    {
        _clock.Advance(-age);
        Assert.Equal(new EmailRequest(EmailRequestStatus.LinkSent), await RequestAsync(user, address));
        _clock.Advance(age);
        Assert.Equal(address, Sent()[^1].To.Mailboxes.Single().Address);
        return TokenOf(Sent()[^1]);
    }

    /// <summary>The other mail server takes its time with the first mail: it has arrived, and is answered when the source says so.</summary>
    private (Task Arrived, TaskCompletionSource Answer) HoldFirstMail()
    {
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _outside.BeforeDataReply = () => arrived.TrySetResult() ? answer.Task : Task.CompletedTask;
        return (arrived.Task, answer);
    }

    /// <summary>The link Alice gets when she asks with a request to this address.</summary>
    private async Task<string> LinkUrlAsync(string requestedAs)
    {
        var accessor = _host.Services.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext();
        SetAddress(accessor.HttpContext.Request, requestedAs);
        try
        {
            await LinkAsync(_seed.Alice, Jana);
            return LinkIn(Sent()[^1]);
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    private Task LearnAsync(string address)
    {
        HttpRequest request = new DefaultHttpContext().Request;
        SetAddress(request, address);
        return _host.Services.GetRequiredService<WebAddress>().LearnAsync(request);
    }

    private static void SetAddress(HttpRequest request, string address)
    {
        string[] parts = address.Split("://");
        (request.Scheme, request.Host) = (parts[0], new HostString(parts[1]));
    }

    private IReadOnlyList<MimeMessage> Sent() => _outside.Messages.Select(m => MimeMessage.Load(new MemoryStream(Encoding.UTF8.GetBytes(m.Data)))).ToList();

    private static string LinkIn(MimeMessage message) => LinkRegex().Match(message.TextBody!).Value;

    private static string TokenOf(MimeMessage message) => LinkIn(message).Split("?token=")[1];

    private async Task AssertEmailAsync(User user, string? email, bool confirmed, string? pending)
    {
        AccountView view = await ViewAsync(user);
        Assert.Equal((email, confirmed, pending), (view.Email, view.EmailConfirmed, view.PendingEmail));
    }

    private async Task<T> InHomeAsync<T>(Func<TwoFactorService, Task<T>> act)
    {
        using IServiceScope scope = _host.Scope(c => c.RunAsSystemInTenant(_home));
        return await act(scope.ServiceProvider.GetRequiredService<TwoFactorService>());
    }

    private Task ChangeAsync(User user, Action<User> change) => _host.WriteAsync(async db => change(await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == user.Id)));

    private Task DomainAsync(long tenantId, string name, bool confirmed)
        => _host.WriteAsync(db =>
        {
            db.Domains.Add(DomainService.New(tenantId, name, confirmed));
            return Task.CompletedTask;
        });

    private Task MailboxAsync(long tenantId, long ownerId, string address)
        => _host.WriteAsync(db =>
        {
            var mailbox = new Mailbox { TenantId = tenantId, Name = address, Type = MailboxType.Personal, OwnerUserId = ownerId };
            db.MailboxAliases.Add(new MailboxAlias { TenantId = tenantId, Mailbox = mailbox, Address = address, CanSend = true });
            return Task.CompletedTask;
        });

    private async Task<long> DirectoryAsync()
    {
        await _host.WriteAsync(db =>
        {
            db.DirectoryConnections.Add(new DirectoryConnection
            {
                TenantId = _home, Name = "Office directory", Host = "ldap.example.test", Port = 389, BaseDn = FakeDirectory.People,
                UserFilter = "(objectClass=inetOrgPerson)", LoginAttribute = "uid", DisplayNameAttribute = "cn",
            });
            return Task.CompletedTask;
        });
        return await _host.ReadAsync(db => db.DirectoryConnections.Select(d => d.Id).SingleAsync());
    }

    private async Task<Guid> SessionAsync(User user, string? identityToken)
    {
        var session = new UserSession
        {
            Token = Guid.NewGuid(), UserId = user.Id, TenantId = user.TenantId, LastSeenDate = DateTime.UtcNow, ExpiresDate = _clock.GetUtcNow().UtcDateTime.AddDays(1),
            IdentityToken = identityToken,
        };
        await _host.WriteAsync(db =>
        {
            db.UserSessions.Add(session);
            return Task.CompletedTask;
        });
        return session.Token;
    }

    /// <summary>An ID token as MatIdentity sends it; its signature was checked at the sign-in.</summary>
    private static string IdentityToken(long? authenticatedAt)
    {
        var claims = new Dictionary<string, object> { ["sub"] = "sub-alice" };
        if (authenticatedAt is not null)
        {
            claims["auth_time"] = authenticatedAt;
        }

        return string.Join('.', Base64UrlEncoder.Encode("""{"alg":"RS256","typ":"JWT"}"""), Base64UrlEncoder.Encode(JsonSerializer.Serialize(claims)), "c2lnbmF0dXJl");
    }

    [GeneratedRegex(@"https?://\S+")]
    private static partial Regex LinkRegex();

    private sealed class LocalMx : IMxResolver
    {
        public Task<MxLookup> ResolveAsync(string domain, CancellationToken cancel) => Task.FromResult(new MxLookup(["127.0.0.1"]));
    }
}

/// <summary>The pages of the own account in the whole app: they save while another company is open, and only a platform administrator teaches an address.</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class AccountPagesTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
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
}
