using System.IO.Compression;
using System.Net;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>The first tenant and its administrator (<see cref="SetupService"/>), as the setup page and the unattended start make them.</summary>
public class SetupTests : IAsyncLifetime
{
    private const string Password = TwoFactorTestExtensions.Password;
    private TestHost _host = null!;

    public async Task InitializeAsync() => _host = await TestHost.CreateAsync();

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [DbFact]
    public async Task A_refused_first_try_leaves_an_empty_database()
    {
        Assert.Equal("The e-mail address is not valid.", (await SetUpAsync("anna@", createMailbox: true)).Error);
        Assert.Equal("Enter an e-mail address.", (await SetUpAsync("  ")).Error);
        Assert.Equal("Name is required.", (await SetUpAsync("anna@example.com", company: " ")).Error);
        Assert.Equal("Name is required.", (await SetUpAsync("anna@example.com", name: " ", createMailbox: true)).Error);
        Assert.Equal(SignInService.PasswordTooShortMessage, (await SetUpAsync("anna@example.com", createMailbox: true, password: "short")).Error);

        Assert.False(_host.Services.GetRequiredService<SetupState>().HasUsers);
        Assert.Equal((0, 0, 0, 0, 0), await _host.ReadAsync(async db => (
            await db.Tenants.CountAsync(), await db.Users.CountAsync(), await db.Roles.CountAsync(), await db.Mailboxes.CountAsync(), await db.Domains.CountAsync())));

        // the second try works, with the same names
        (long? userId, string? error) = await SetUpAsync(" Anna@Example.com ", createMailbox: true);
        Assert.Null(error);
        Assert.True(_host.Services.GetRequiredService<SetupState>().HasUsers);
        SignInOutcome signedIn = await _host.SignInAsync("anna@example.com", Password, SignInPurpose.Web);
        Assert.Equal((SignInStatus.Success, userId), (signedIn.Status, signedIn.User?.Id));

        // and it is the only one
        Assert.Equal("The installation is already set up.", (await SetUpAsync("bert@example.org", company: "Other")).Error);
        Assert.Equal(1, await _host.ReadAsync(db => db.Tenants.CountAsync()));
    }

    [DbFact]
    public async Task The_first_administrator_has_a_confirmed_address_and_a_mailbox_only_when_it_is_wanted()
    {
        (long? userId, string? error) = await SetUpAsync("anna@example.com", createMailbox: true);
        Assert.Null(error);

        User anna = await UserAsync(userId);
        Assert.Equal(("anna@example.com", null, true, true), (anna.Email, anna.Username, anna.EmailConfirmedDate is not null, anna.IsSystemAdmin));
        Domain domain = await _host.ReadAsync(db => db.Domains.SingleAsync());
        Assert.Equal(("example.com", true), (domain.Name, domain.VerifiedDate is not null));
        Assert.Equal("anna@example.com", await _host.ReadAsync(db => db.MailboxAliases.Where(a => a.Mailbox!.OwnerUserId == userId).Select(a => a.Address).SingleAsync()));
        Assert.Equal(TenantService.AdministratorRoleName, await _host.ReadAsync(db => db.UserRoles.Where(r => r.UserId == userId).Select(r => r.Role!.Name).SingleAsync()));
    }

    [DbTheory]
    [InlineData("anna@gmail.example", "anna@gmail.example", null)]
    [InlineData("admin", null, "admin")]   // the unattended start may give a username
    public async Task Without_a_mailbox_no_domain_is_registered(string name, string? email, string? username)
    {
        (long? userId, string? error) = await SetUpAsync(name);

        Assert.Null(error);
        User user = await UserAsync(userId);
        Assert.Equal((email, username, email is not null), (user.Email, user.Username, user.EmailConfirmedDate is not null));
        Assert.Equal((0, 0), await _host.ReadAsync(async db => (await db.Domains.CountAsync(), await db.Mailboxes.CountAsync(m => m.Type != MailboxType.Unassigned))));
        Assert.True((await _host.SignInAsync(name, Password, SignInPurpose.Web)).Succeeded);
    }

    [DbFact]
    public async Task Two_who_set_up_at_once_end_with_one_installation()
    {
        (long? UserId, string? Error)[] both = await Task.WhenAll(SetUpAsync("anna@example.com", company: "A"), SetUpAsync("bert@example.org", company: "B"));

        Assert.Single(both, r => r.UserId is not null);
        Assert.Single(both, r => r.Error == "The installation is already set up.");
        Assert.Equal((1, 1), await _host.ReadAsync(async db => (await db.Tenants.CountAsync(), await db.Users.CountAsync())));
    }

    private async Task<(long? UserId, string? Error)> SetUpAsync(
        string email, bool createMailbox = false, string company = "Home", string name = "Anna", string password = Password)
    {
        using IServiceScope scope = _host.Services.CreateScope();   // nobody is signed in
        return await scope.ServiceProvider.GetRequiredService<SetupService>().CreateFirstAdministratorAsync(company, name, email, createMailbox, password);
    }

    private Task<User> UserAsync(long? id) => _host.ReadAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Id == id));
}

/// <summary>Restoring a backup instead of setting up.</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class SetupUploadTests(EmptySiteFactory site) : IClassFixture<EmptySiteFactory>
{
    /// <summary>Whoever moves to a new server picks the wrong file sometimes: the page says so in its own language, not in what a script reads.</summary>
    [DbTheory]
    [InlineData("en-US", "This is not a backup of MatMail")]
    [InlineData("de-DE", "Das ist kein Backup von MatMail")]
    public async Task A_file_that_is_no_backup_is_named_as_such(string culture, string expected)
    {
        HttpClient browser = site.Browser();
        browser.DefaultRequestHeaders.AcceptLanguage.ParseAdd(culture);
        string token = Regex.Match(await browser.GetStringAsync("/Account/Setup"), "__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"").Groups[1].Value;

        HttpResponseMessage letter = await UploadAsync("this is a letter"u8.ToArray());
        Assert.Equal((HttpStatusCode.BadRequest, "text/plain", expected + "."), (letter.StatusCode, letter.Content.Headers.ContentType?.MediaType, await letter.Content.ReadAsStringAsync()));

        using var archive = new MemoryStream();
        using (var zip = new ZipArchive(archive, ZipArchiveMode.Create, leaveOpen: true))
        {
            zip.CreateEntry("letter.txt");
        }

        string upload = Regex.Match(await (await UploadAsync(archive.ToArray())).Content.ReadAsStringAsync(), "\"id\":\"([^\"]+)\"").Groups[1].Value;
        string page = WebUtility.HtmlDecode(await browser.GetStringAsync("/Account/Setup?upload=" + upload));
        Assert.Contains(expected, page);
        Assert.DoesNotContain("manifest.json", page);

        Task<HttpResponseMessage> UploadAsync(byte[] file)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, "/Account/Setup?handler=Upload&name=letter.zip") { Content = new ByteArrayContent(file) };
            request.Headers.Add("X-CSRF-TOKEN", token);
            return browser.SendAsync(request);
        }
    }
}
