using MatMail.Data;
using MatMail.MailServer.Outbound;
using MatMail.Services;
using MatMail.Tests.Support;
using MatMail.Versioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using MimeKit;

namespace MatMail.Tests;

/// <summary>What MatMail writes itself (<see cref="SystemMail"/>): through which account it goes, and that nobody here can read it on the way.</summary>
public class SystemMailTests : IAsyncLifetime
{
    private const string To = "jana@outside.test";
    private const string Link = "https://mail.example.test/Account/ConfirmEmail?t=secret-token";

    private TestHost _host = null!;
    private Seed _seed = null!;
    private SmtpSink _provider = null!, _direct = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _seed = await _host.SeedAsync();
        _provider = SmtpSink.Start();
        _direct = SmtpSink.Start();
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
        await _direct.DisposeAsync();
        await _host.DisposeAsync();
    }

    [DbFact]
    public async Task A_message_that_goes_out_leaves_no_trace_here()
    {
        await AccountAsync("provider@example.test");

        Assert.True(await SendAsync());

        SinkMessage sent = Assert.Single(_provider.Messages);
        Assert.Equal(("provider@example.test", To), (sent.MailFrom, Assert.Single(sent.Recipients)));
        MimeMessage message = MimeMessage.Load(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sent.Data)));
        Assert.Equal(("Confirm your address", Link), (message.Subject, message.TextBody!.Trim()));
        Assert.Null(message.HtmlBody);
        Assert.Empty(_direct.Messages);
        await AssertNoTraceAsync();
    }

    [DbFact]
    public async Task A_message_nobody_takes_is_a_no_without_a_trace()
    {
        await AccountAsync("provider@example.test");
        _provider.RecipientReply = address => $"550 5.1.1 {address} unknown";

        Assert.False(await SendAsync());

        Assert.Empty(_provider.Messages);
        await AssertNoTraceAsync();
        Assert.False(await SendAsync("not an address"));
    }

    [DbFact]
    public async Task With_several_companies_only_the_account_of_the_platform_is_used()
    {
        long first = await AccountAsync("first@example.test");
        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null((await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Company B", null)).Error);
        }

        // the account belongs to one company, whose administrators can read it: the message goes directly
        Assert.True(await SendAsync());
        Assert.Empty(_provider.Messages);
        Assert.Equal("postmaster@mail.example.test", Assert.Single(_direct.Messages).MailFrom);

        await _host.WriteAsync(db => SystemSettings.SetAsync(db, SystemSettings.SystemMailAccount, first.ToString(System.Globalization.CultureInfo.InvariantCulture)));
        Assert.True(await SendAsync());
        Assert.Equal("first@example.test", Assert.Single(_provider.Messages).MailFrom);
        Assert.Single(_direct.Messages);
    }

    [DbFact]
    public async Task An_account_for_a_backup_or_one_that_is_switched_off_is_not_taken_by_itself()
    {
        await AccountAsync("backup@example.test", a => a.Role = MailAccountRole.Backup);
        await AccountAsync("off@example.test", a => a.IsEnabled = false);

        Assert.True(await SendAsync());

        Assert.Empty(_provider.Messages);
        Assert.Single(_direct.Messages);
    }

    [DbFact]
    public async Task A_message_to_a_person_lies_in_their_own_mailbox_at_home()
    {
        await Mail().DeliverAsync(_seed.Alice.Id, "An invitation", "Sign in to answer it.");

        MailMessage message = await _host.ReadAsync(db => db.MailMessages.AsNoTracking().SingleAsync());
        Assert.Equal((_seed.AliceMailbox.Id, "An invitation", "postmaster@mail.example.test"), (message.MailboxId, message.Subject, message.FromAddress));

        // somebody without a mailbox: nothing, and no error
        User carol = await _host.CreateUserAsync(_seed.Tenant.Id, "carol");
        await Mail().DeliverAsync(carol.Id, "An invitation", "Sign in to answer it.");
        Assert.Equal(1, await _host.ReadAsync(db => db.MailMessages.CountAsync()));
    }

    [Theory]
    [InlineData("Jana Example", "Jana Example")]
    [InlineData(null, "")]
    [InlineData("  Jana\r\n\r\nhttps://evil.example/login  ", "Jana https evil.example/login")]
    [InlineData("WWW.evil.example", "evil.example")]
    [InlineData("jana@evil.example", "jana evil.example")]
    [InlineData("Ja\u202Ena\u0007\u200B", "Jana")]
    public void A_name_is_one_harmless_line(string? name, string expected) => Assert.Equal(expected, SystemMail.Plain(name));

    [Fact]
    public void A_long_name_is_cut_without_breaking_a_character()
    {
        Assert.Equal(new string('a', 59) + "…", SystemMail.Plain(new string('a', 200)));
        Assert.Equal(new string('a', 60), SystemMail.Plain(new string('a', 60)));
        Assert.Equal(new string('a', 58) + "…", SystemMail.Plain(new string('a', 58) + "\U0001F600\U0001F600\U0001F600"));
    }

    [Fact]
    public void Trying_is_limited_for_each_person_and_thing_over_a_sliding_window()
    {
        var clock = new TestClock();
        var limiter = new TryLimiter(clock);
        bool Try(string what = "link", long person = 1) => limiter.Allow(what, person, 3, TimeSpan.FromHours(1));

        Assert.True(Try());
        clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True(Try());
        Assert.True(Try());
        Assert.False(Try());
        Assert.True(Try(person: 2));
        Assert.True(Try(what: "people"));

        clock.Advance(TimeSpan.FromMinutes(30));   // the first try is an hour ago; the refused one does not count
        Assert.True(Try());
        Assert.False(Try());
        clock.Advance(TimeSpan.FromHours(1));
        Assert.True(Try());
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    private SystemMail Mail() => new(
        _host.Services.GetRequiredService<IServiceScopeFactory>(), _host.Config, new LocalMx(), _host.Services.GetRequiredService<ILogger<SystemMail>>(),
        new OutboundWorkerOptions { DirectPort = _direct.Port, DirectTimeout = TimeSpan.FromSeconds(10) });

    private Task<bool> SendAsync(string to = To) => Mail().SendOutAsync(to, "Confirm your address", Link);

    private async Task<long> AccountAsync(string address, Action<MailAccount>? change = null)
    {
        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var account = new MailAccount
        {
            TenantId = _seed.Tenant.Id, Name = address, Address = address, ReceiveProtocol = ReceiveProtocol.None, ReceiveUsername = "relay-user",
            ReceivePasswordProtected = scope.ServiceProvider.GetRequiredService<SecretProtector>().Protect("relay-password"),
            SendHost = "127.0.0.1", SendPort = _provider.Port, SendSecurity = ConnectionSecurity.None,
        };
        change?.Invoke(account);
        db.MailAccounts.Add(account);
        await db.SaveChangesAsync();
        return account.Id;
    }

    /// <summary>The administrators of a company read the queue, the transfers, the log and the mailboxes: the link is in none of them.</summary>
    private async Task AssertNoTraceAsync()
        => Assert.Equal((0, 0, 0, 0), await _host.ReadAsync(async db => (
            await db.OutboundMessages.CountAsync(), await db.MailTransfers.CountAsync(), await db.MailMessages.CountAsync(),
            await db.ActivityLogs.CountAsync(l => l.Message.Contains(To) || (l.Details != null && (l.Details.Contains(To) || l.Details.Contains("secret-token")))))));

    private sealed class LocalMx : IMxResolver
    {
        public Task<MxLookup> ResolveAsync(string domain, CancellationToken cancel) => Task.FromResult(new MxLookup(["127.0.0.1"]));
    }
}
