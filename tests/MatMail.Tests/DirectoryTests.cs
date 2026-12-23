using System.Net;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Directories;
using MatMail.Messaging;
using MatMail.Pages.Admin.Directories;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Mvc.ViewFeatures;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Logging.Abstractions;

namespace MatMail.Tests;

public class LdapFilterTests
{
    [Theory]
    [InlineData("fry", "fry")]
    [InlineData("a*b", "a\\2ab")]
    [InlineData("(uid=*)", "\\28uid=\\2a\\29")]
    [InlineData("back\\slash", "back\\5cslash")]
    [InlineData("nul\0", "nul\\00")]
    [InlineData("Müller", "M\\c3\\bcller")]
    [InlineData("fry)(uid=*", "fry\\29\\28uid=\\2a")]
    public void What_a_person_types_cannot_change_the_filter_around_it(string value, string expected)
        => Assert.Equal(expected, LdapFilter.Escape(value));

    [Fact]
    public void Filters_are_joined_and_put_in_brackets()
    {
        Assert.Equal("(a=1)", LdapFilter.And("a=1"));
        Assert.Equal("(&(a=1)(b=2))", LdapFilter.And("(a=1)", "b=2", null, "  "));
        Assert.Equal("(objectClass=*)", LdapFilter.And(null, ""));
    }

    [Theory]
    [InlineData("(a=1)", true)]
    [InlineData("(&(a=1)(|(b=2)(c=3)))", true)]
    [InlineData("(a=1", false)]
    [InlineData("a=1)", false)]
    [InlineData("(a=\\29)", true)]
    [InlineData("a=1", false)]
    [InlineData("", false)]
    public void A_filter_is_checked_for_its_brackets(string filter, bool balanced) => Assert.Equal(balanced, LdapFilter.IsBalanced(filter));

    [Theory]
    [InlineData("CN=Fry,OU=People,DC=x", "cn=fry, ou=people ,dc=X", true)]
    [InlineData("CN=Fry,OU=People", "CN=Fry,OU=Other", false)]
    [InlineData(null, "CN=Fry", false)]
    public void Names_of_entries_compare_the_way_directories_do(string? first, string? second, bool same) => Assert.Equal(same, LdapFilter.SameDn(first, second));
}

public class DirectoryMappingTests
{
    private static DirectoryConnection Active() => new()
    {
        LoginAttribute = "sAMAccountName",
        DisplayNameAttribute = "displayName",
        EmailAttribute = "mail",
        FirstNameAttribute = "givenName",
        LastNameAttribute = "sn",
        JobTitleAttribute = "title",
        PhoneAttribute = "telephoneNumber",
        MobileAttribute = "mobile",
        DepartmentAttribute = "department",
    };

    [Fact]
    public void An_entry_becomes_a_person_through_the_mapper()
    {
        DirectoryEntry entry = DirectoryEntry.Of(
            "CN=Max Mustermann,OU=Staff,DC=firma,DC=test",
            ("sAMAccountName", ["MMustermann"]), ("displayName", ["Max Mustermann"]), ("mail", ["max@firma.test"]), ("givenName", ["Max"]), ("sn", ["Mustermann"]),
            ("title", ["Chef"]), ("telephoneNumber", ["+49 30 1234"]), ("department", ["Leitung"]), ("objectGUID", ["3f2c0a8e-0000-4000-8000-000000000001"]));

        DirectoryUser user = DirectoryService.MapUser(Active(), entry)!;

        Assert.Equal("mmustermann", user.Login);                       // logins are compared in lower case
        Assert.Equal("Max Mustermann", user.DisplayName);
        Assert.Equal("max@firma.test", user.Email);
        Assert.Equal("Chef", user.JobTitle);
        Assert.Equal("+49 30 1234", user.Phone);
        Assert.Null(user.Mobile);                                      // the entry has none
        Assert.Equal("3f2c0a8e-0000-4000-8000-000000000001", user.Uid);
        Assert.False(user.Disabled);
    }

    [Theory]
    [InlineData("512", false)]
    [InlineData("514", true)]     // normal account + disabled
    [InlineData("66050", true)]
    [InlineData("66048", false)]  // password never expires
    [InlineData("", false)]
    public void An_account_that_active_directory_has_disabled_is_told(string control, bool disabled)
    {
        DirectoryEntry entry = DirectoryEntry.Of("CN=X", ("sAMAccountName", ["x"]), ("userAccountControl", [control]));

        Assert.Equal(disabled, DirectoryService.MapUser(Active(), entry)!.Disabled);
    }

    [Fact]
    public async Task The_test_counts_only_the_people_who_can_sign_in_and_says_how_many_accounts_are_switched_off()
    {
        var directory = new FakeDirectory();
        directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        directory.AddPerson("leela", "Turanga Leela", "leela@example.test");
        directory.AddPerson("bender", "Bender Rodriguez", "bender@example.test", control: 514);
        directory.AddPerson("guest", "Guest", control: 66082);
        var service = new DirectoryService(directory, new SecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        DirectoryConnection dir = Active();
        dir.Host = "ldap.example.test";
        dir.BaseDn = FakeDirectory.People;
        dir.UserFilter = "(objectClass=inetOrgPerson)";
        dir.LoginAttribute = "uid";
        dir.DisplayNameAttribute = "cn";

        DirectoryCheck check = await service.TestAsync(dir);

        Assert.True(check.Ok, check.Message);
        Assert.Equal(2, check.Users);
        Assert.Contains("2 people can sign in", check.Message);
        Assert.Equal(new[] { "fry", "leela" }, check.Sample.Select(p => p.Login).Order().ToArray());
        Assert.Contains("2 accounts are disabled in the directory", string.Join(' ', check.Notes));
    }

    [Fact]
    public async Task A_directory_with_nobody_who_can_sign_in_is_no_success()
    {
        var directory = new FakeDirectory();
        directory.AddPerson("bender", "Bender Rodriguez", control: 514);
        var service = new DirectoryService(directory, new SecretProtector(new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider()));
        DirectoryConnection dir = Active();
        dir.Host = "ldap.example.test";
        dir.BaseDn = FakeDirectory.People;
        dir.UserFilter = "(objectClass=inetOrgPerson)";
        dir.LoginAttribute = "uid";

        DirectoryCheck check = await service.TestAsync(dir);

        Assert.False(check.Ok);
        Assert.Equal(0, check.Users);
        Assert.Contains(check.Notes, n => n.StartsWith("No person was found"));
    }

    [Fact]
    public void Without_a_login_an_entry_is_no_person_and_without_a_name_the_login_is_the_name()
    {
        Assert.Null(DirectoryService.MapUser(Active(), DirectoryEntry.Of("CN=No Login", ("displayName", ["No Login"]))));
        Assert.Equal("anna", DirectoryService.MapUser(Active(), DirectoryEntry.Of("CN=Anna", ("sAMAccountName", ["anna"])))!.DisplayName);
    }
}

/// <summary>People of a directory sign in with its passwords; what that makes of the users (against a directory in memory).</summary>
public class DirectoryProvisioningTests : IAsyncLifetime
{
    private readonly FakeDirectory _directory = new();
    private readonly TestClock _clock = new();
    private TestHost _host = null!;
    private Seed _seed = null!;
    private long _connectionId;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync(configureServices: s =>
        {
            s.AddSingleton<IDirectoryClientFactory>(_directory);
            s.AddSingleton<TimeProvider>(_clock);
        });
        _seed = await _host.SeedAsync();
        await AddConnectionAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task AddConnectionAsync(Action<DirectoryConnection>? change = null)
    {
        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var dir = new DirectoryConnection
        {
            TenantId = _seed.Tenant.Id,
            Name = "Office directory",
            Host = "ldap.example.test",
            Port = 389,
            BaseDn = FakeDirectory.People,
            UserFilter = "(objectClass=inetOrgPerson)",
            LoginAttribute = "uid",
            DisplayNameAttribute = "cn",
            EmailAttribute = "mail",
            FirstNameAttribute = "givenName",
            LastNameAttribute = "sn",
            PhoneAttribute = "telephoneNumber",
            JobTitleAttribute = null,
            MobileAttribute = null,
            DepartmentAttribute = null,
        };
        change?.Invoke(dir);
        db.DirectoryConnections.Add(dir);
        await db.SaveChangesAsync();
        _connectionId = dir.Id;
    }

    private async Task<SignInOutcome> SignInAsync(string login, string password, SignInPurpose purpose = SignInPurpose.Web, string ip = "192.0.2.5")
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<SignInService>().ValidateCredentialsAsync(login, password, ip, purpose);
    }

    private async Task<SignInOutcome> SignInOnPageAsync(string login, string password, long? companyId)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<SignInService>().ValidateCredentialsAsync(login, password, "192.0.2.5", companyId: companyId);
    }

    private Task<User?> UserAsync(string login)
        => _host.ReadAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().Include(u => u.UserRoles).FirstOrDefaultAsync(u => u.Username == login));

    private Task UpdateConnectionAsync(Action<DirectoryConnection> change)
        => _host.WriteAsync(async db => change(await db.DirectoryConnections.IgnoreQueryFilters().SingleAsync(d => d.Id == _connectionId)));

    /// <summary>An open session and a device that is told about new mail.</summary>
    private Task AddSessionAsync(long userId)
        => _host.WriteAsync(db =>
        {
            db.UserSessions.Add(new UserSession { Token = Guid.NewGuid(), UserId = userId, TenantId = _seed.Tenant.Id, ExpiresDate = DateTime.UtcNow.AddDays(1), LastSeenDate = DateTime.UtcNow });
            db.PushSubscriptions.Add(new PushSubscription { UserId = userId, Endpoint = "https://push.example.test/" + Guid.NewGuid(), P256dh = "p", Auth = "a", DeviceName = "Phone" });
            return Task.CompletedTask;
        });

    private Task<int> SessionsAndDevicesAsync(long userId)
        => _host.ReadAsync(async db => await db.UserSessions.CountAsync(s => s.UserId == userId) + await db.PushSubscriptions.CountAsync(s => s.UserId == userId));

    // ---- the first sign-in makes the user ------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_person_of_the_directory_signs_in_the_first_time_and_has_a_user_afterwards()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test", phone: "+49 1");

        SignInOutcome outcome = await SignInAsync("FRY", "fry");

        Assert.True(outcome.Succeeded);
        User user = (await UserAsync("fry"))!;
        Assert.Equal(_seed.Tenant.Id, user.TenantId);
        Assert.Equal("Philip Fry", user.DisplayName);
        Assert.Equal("Philip", user.FirstName);
        Assert.Equal(("fry@example.test", true, null), AddressesOf(user));   // confirmed by the mailbox he gets, in a confirmed domain
        Assert.Equal("+49 1", user.Phone);
        Assert.Equal(_connectionId, user.DirectoryId);
        Assert.Equal("cn=Philip Fry," + FakeDirectory.People, user.DirectoryDn);
        Assert.False(string.IsNullOrEmpty(user.DirectoryUid));

        // the plain user role of the tenant, a personal mailbox with the address of the directory (example.test is a domain of the tenant)
        Role role = (await _host.ReadAsync(db => db.Roles.IgnoreQueryFilters().AsNoTracking().SingleAsync(r => r.Id == user.UserRoles.Single().RoleId)));
        Assert.Equal(TenantService.UserRoleName, role.Name);
        Mailbox mailbox = await _host.ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.OwnerUserId == user.Id));
        Assert.Equal(MailboxType.Personal, mailbox.Type);
        Assert.Equal("fry@example.test", await _host.ReadAsync(db => db.MailboxAliases.IgnoreQueryFilters().Where(a => a.MailboxId == mailbox.Id && a.IsPrimary).Select(a => a.Address).SingleAsync()));

        // the second time it is the same user, and the same password
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.Equal(1, await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(u => u.Username == "fry")));
    }

    [DbFact]
    public async Task The_same_new_person_signing_in_many_times_at_once_gets_one_user_and_every_sign_in_works()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");

        SignInOutcome[] outcomes = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => SignInAsync("fry", "fry")));

        Assert.All(outcomes, outcome => Assert.True(outcome.Succeeded));
        Assert.Equal(1, await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(u => u.Username == "fry")));
        Assert.Equal(1, await _host.ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.Type == MailboxType.Personal && m.Name == "Philip Fry")));
    }

    [DbFact]
    public async Task A_wrong_password_makes_no_user_and_the_password_of_the_directory_is_the_only_one()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");

        Assert.False((await SignInAsync("fry", "not-it")).Succeeded);
        Assert.Null(await UserAsync("fry"));
        Assert.False((await SignInAsync("fry", "")).Succeeded);

        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        // the user has a password hash of their own, which nobody knows: neither the empty password nor the one of the directory plus an a is taken
        Assert.False((await SignInAsync("fry", "fry-but-not")).Succeeded);

        // changed in the directory: the new one is good at once, the old one is not any more
        _directory.Passwords["cn=Philip Fry," + FakeDirectory.People] = "new-secret-1";
        Assert.False((await SignInAsync("fry", "fry")).Succeeded);
        Assert.True((await SignInAsync("fry", "new-secret-1")).Succeeded);
    }

    [DbFact]
    public async Task Somebody_whom_the_group_does_not_let_in_is_not_made_a_user()
    {
        string crew = $"cn=ship_crew,{FakeDirectory.People}";
        await UpdateConnectionAsync(d => d.AllowedGroupDn = crew);
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test", groups: [crew]);
        _directory.AddPerson("professor", "Hubert Farnsworth", "professor@example.test");

        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.False((await SignInAsync("professor", "professor")).Succeeded);
        Assert.Null(await UserAsync("professor"));
    }

    [DbFact]
    public async Task The_member_list_of_a_group_does_it_too_when_the_person_has_no_memberOf()
    {
        string crew = $"cn=ship_crew,{FakeDirectory.People}";
        await UpdateConnectionAsync(d => { d.AllowedGroupDn = crew; d.GroupLookup = GroupLookup.GroupMembers; });
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        _directory.AddPerson("professor", "Hubert Farnsworth", "professor@example.test");
        _directory.AddGroup("ship_crew", fry.Dn);

        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.False((await SignInAsync("professor", "professor")).Succeeded);
    }

    [DbFact]
    public async Task An_account_that_is_disabled_in_the_directory_does_not_sign_in()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test", control: 514);

        Assert.False((await SignInAsync("fry", "fry")).Succeeded);
        Assert.Null(await UserAsync("fry"));
    }

    [DbFact]
    public async Task What_the_login_could_mean_to_a_filter_means_nothing()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");

        Assert.False((await SignInAsync("*", "fry")).Succeeded);
        Assert.False((await SignInAsync("fry)(uid=*", "fry")).Succeeded);
        Assert.False((await SignInAsync("f*", "fry")).Succeeded);
        Assert.Null(await UserAsync("fry"));
    }

    [DbFact]
    public async Task Without_the_permission_to_create_users_only_the_imported_ones_sign_in()
    {
        await UpdateConnectionAsync(d => d.CreateUsersOnSignIn = false);
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        _directory.AddPerson("leela", "Turanga Leela", "leela@example.test");

        using (IServiceScope scope = _host.Scope())
        {
            var provisioner = scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>();
            DirectoryConnection dir = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().DirectoryConnections.IgnoreQueryFilters().SingleAsync();
            (User? user, string? error, _) = await provisioner.CreateUserAsync(dir, DirectoryService.MapUser(dir, fry)!);
            Assert.Null(error);
            Assert.NotNull(user);
        }

        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.False((await SignInAsync("leela", "leela")).Succeeded);
        Assert.Null(await UserAsync("leela"));
    }

    [DbFact]
    public async Task A_login_that_another_user_has_is_not_taken_over()
    {
        _directory.AddPerson("alice", "Alice Directory", "alice@example.test");

        // alice is a local user of the seed, with a password of her own
        Assert.True((await SignInAsync("alice", "Test-Passw0rd!")).Succeeded);
        Assert.False((await SignInAsync("alice", "alice")).Succeeded);

        User alice = (await UserAsync("alice"))!;
        Assert.Null(alice.DirectoryId);
        Assert.Equal(_seed.Alice.Id, alice.Id);
    }

    [DbFact]
    public async Task A_person_who_has_a_new_login_in_the_directory_is_still_the_same_user()
    {
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test", uuid: "11111111-2222-3333-4444-555555555555");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        long id = (await UserAsync("fry"))!.Id;

        // renamed there: another uid, the same entry (and a moved one: another distinguished name)
        DirectoryEntry renamed = DirectoryEntry.Of(
            $"cn=Philip Fry,ou=moved,{FakeDirectory.People}",
            ("objectClass", ["inetOrgPerson"]), ("uid", ["pfry"]), ("cn", ["Philip Fry"]), ("mail", ["fry@example.test"]), ("entryUUID", ["11111111-2222-3333-4444-555555555555"]));
        _directory.Replace(fry, renamed);

        Assert.True((await SignInAsync("pfry", "fry")).Succeeded);

        Assert.Equal(1, await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(u => u.DirectoryId == _connectionId)));
        User user = (await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == id)));
        Assert.Equal("pfry", user.Username);
        Assert.Equal(renamed.Dn, user.DirectoryDn);
    }

    [DbFact]
    public async Task A_directory_that_goes_away_in_the_middle_of_the_comparison_blocks_nobody_and_says_so()
    {
        foreach (string login in new[] { "fry", "leela", "bender" })
        {
            _directory.AddPerson(login, login + " Before", $"{login}@example.test");
            Assert.True((await SignInAsync(login, login)).Succeeded);
        }

        foreach (DirectoryEntry person in _directory.Entries.ToList())
        {
            Change(person, person.First("uid")!, "Renamed");
        }

        int asked = 0;
        _directory.OnSearch = _ => _directory.Down = ++asked == 2;
        DirectorySyncResult result = await SyncAsync();

        Assert.False(result.Ok);
        Assert.Contains("No connection", result.Message);
        foreach (string login in new[] { "fry", "leela", "bender" })
        {
            Assert.Null((await UserAsync(login))!.DirectoryDisabledDate);
        }

        _directory.OnSearch = null;
        _directory.Down = false;
        result = await SyncAsync();
        Assert.True(result.Ok);
        Assert.Equal((3, 0), (result.Users, result.Blocked));
        Assert.Equal("Renamed", (await UserAsync("bender"))!.DisplayName);
    }

    [DbFact]
    public async Task Whoever_gets_the_login_of_somebody_who_has_left_does_not_get_the_account_too()
    {
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        long id = (await UserAsync("fry"))!.Id;
        _directory.Remove(fry);
        AddPersonWithLogins("Yancy Fry", "Password-of-Yancy", "fry", "yancy");

        Assert.False((await SignInAsync("fry", "Password-of-Yancy")).Succeeded);
        DirectorySyncResult result = await SyncAsync();
        Assert.Equal((1, 0), (result.Blocked, result.Updated));
        Assert.False((await SignInAsync("fry", "Password-of-Yancy")).Succeeded);
        Assert.Equal("Philip Fry", (await UserAsync("fry"))!.DisplayName);

        // Whatever else he is called there: he is nobody here yet, and the name is not free.
        Assert.False((await SignInAsync("yancy", "Password-of-Yancy")).Succeeded);

        // The import says that the name is taken, and once the old account is gone he gets one of his own.
        Assert.Equal(ImportModel.PersonState.Taken, (await ImportListAsync())["fry"]);
        Assert.Contains($"fry: {AccountNames.UsernameTaken}", await ImportAsync(switchExisting: true, asPlatform: false, "fry"));
        await _host.WriteAsync(async db => await db.Users.Where(u => u.Id == id).ExecuteDeleteAsync());
        Assert.Equal("Yancy Fry", (await SignInAsync("fry", "Password-of-Yancy")).User?.DisplayName);
    }

    /// <summary>Many directories name an entry by the login: whoever gets the login of somebody who has left then stands at the very same place, only the id tells them apart.</summary>
    [DbFact]
    public async Task An_entry_at_the_place_of_somebody_who_has_left_does_not_get_the_account_either()
    {
        DirectoryEntry Smith(string name, string id, string login = "psmith") => DirectoryEntry.Of(
            $"uid=psmith,{FakeDirectory.People}", ("objectClass", ["inetOrgPerson"]), ("uid", [login]), ("cn", [name]), ("mail", [$"{login}@example.test"]), ("entryUUID", [id]));

        DirectoryEntry paula = Smith("Paula Smith", "11111111-1111-1111-1111-111111111111");
        _directory.Entries.Add(paula);
        _directory.Passwords[paula.Dn] = "Password-of-Paula";
        User account = (await SignInAsync("psmith", "Password-of-Paula")).User!;
        string appPassword;
        using (IServiceScope scope = _host.ScopeAs(account))
        {
            (string? wrong, string? made) = await scope.ServiceProvider.GetRequiredService<TwoFactorService>().CreateAppPasswordAsync(account.Id, "Phone", "Password-of-Paula", "192.0.2.5");
            Assert.Null(wrong);
            appPassword = made!;
        }

        Assert.True((await SignInAsync("psmith", appPassword, SignInPurpose.Protocol)).Succeeded);

        // she leaves and somebody new gets the login, whether a comparison came between or not
        foreach (bool compared in new[] { false, true })
        {
            _directory.Remove(paula);
            if (compared)
            {
                await SyncAsync();
            }

            _directory.Entries.Add(Smith("Peter Smith", "22222222-2222-2222-2222-222222222222"));
            _directory.Passwords[paula.Dn] = "Password-of-Peter";
            Assert.False((await SignInAsync("psmith", "Password-of-Peter")).Succeeded);
            DirectorySyncResult result = await SyncAsync();
            Assert.Equal((compared ? 0 : 1, 0, 0), (result.Blocked, result.Updated, result.UnblockedAgain));
            Assert.False((await SignInAsync("psmith", "Password-of-Peter")).Succeeded);
            Assert.False((await SignInAsync("psmith", appPassword, SignInPurpose.Protocol)).Succeeded);
            Assert.Equal("Paula Smith", (await UserAsync("psmith"))!.DisplayName);
        }

        Assert.Equal(ImportModel.PersonState.Taken, (await ImportListAsync())["psmith"]);
        Assert.Contains($"psmith: {AccountNames.UsernameTaken}", await ImportAsync(switchExisting: true, asPlatform: false, "psmith"));

        // with a login of his own he is somebody new, at whatever place, and she is not touched
        _directory.Replace(paula, Smith("Peter Smith", "22222222-2222-2222-2222-222222222222", "peter"));
        User peter = (await SignInAsync("peter", "Password-of-Peter")).User!;
        Assert.NotEqual(account.Id, peter.Id);
        Assert.Equal((0, 0), ((await SyncAsync()).UnblockedAgain, (await SyncAsync()).Blocked));
        Assert.NotNull((await UserAsync("psmith"))!.DirectoryDisabledDate);

        // and back again she is who she was
        _directory.Entries.Add(DirectoryEntry.Of($"uid=psmith,ou=back,{FakeDirectory.People}", ("objectClass", ["inetOrgPerson"]), ("uid", ["psmith"]), ("cn", ["Paula Smith"]), ("entryUUID", ["11111111-1111-1111-1111-111111111111"])));
        Assert.Equal(1, (await SyncAsync()).UnblockedAgain);
        Assert.True((await SignInAsync("psmith", appPassword, SignInPurpose.Protocol)).Succeeded);
    }

    [DbFact]
    public async Task What_the_directory_says_is_taken_over_at_every_sign_in_but_what_it_does_not_say_stays()
    {
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test", phone: "+49 1");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        await _host.WriteAsync(async db => (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Username == "fry")).Department = "Delivery");   // an administrator wrote it
        _directory.Replace(fry, DirectoryEntry.Of(fry.Dn, ("objectClass", ["inetOrgPerson"]), ("uid", ["fry"]), ("cn", ["Philip J. Fry"]), ("mail", ["fry@example.test"]), ("telephoneNumber", ["+49 2"])));

        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        User user = (await UserAsync("fry"))!;
        Assert.Equal("Philip J. Fry", user.DisplayName);
        Assert.Equal("+49 2", user.Phone);
        Assert.Equal("Delivery", user.Department);   // the connection has no attribute for it
    }

    // ---- who may go on signing in ----------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_user_whom_the_directory_has_taken_out_cannot_sign_in_any_more_and_the_sessions_end()
    {
        string crew = $"cn=ship_crew,{FakeDirectory.People}";
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test", groups: [crew]);
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        long userId = (await UserAsync("fry"))!.Id;
        await AddSessionAsync(userId);
        await AddSessionAsync(_seed.Alice.Id);

        // now only the crew is let in, and he is not in it any more
        await UpdateConnectionAsync(d => d.AllowedGroupDn = crew);
        _directory.Replace(fry, DirectoryEntry.Of(fry.Dn, ("objectClass", ["inetOrgPerson"]), ("uid", ["fry"]), ("cn", ["Philip Fry"]), ("entryUUID", [fry.First("entryUUID")!])));

        DirectorySyncResult result = await SyncAsync();

        Assert.True(result.Ok);
        Assert.Equal(1, result.Blocked);
        Assert.NotNull((await UserAsync("fry"))!.DirectoryDisabledDate);
        Assert.Equal(0, await SessionsAndDevicesAsync(userId));   // a lost phone does not go on showing who writes
        Assert.Equal(2, await SessionsAndDevicesAsync(_seed.Alice.Id));
        Assert.False((await SignInAsync("fry", "fry")).Succeeded);

        // back in the group: the next comparison lets him in again
        _directory.Replace(_directory.Entries.Single(e => e.Dn == fry.Dn), DirectoryEntry.Of(fry.Dn, ("objectClass", ["inetOrgPerson"]), ("uid", ["fry"]), ("cn", ["Philip Fry"]), ("memberOf", [crew]), ("entryUUID", [fry.First("entryUUID")!])));
        result = await SyncAsync();
        Assert.Equal(1, result.UnblockedAgain);
        Assert.Null((await UserAsync("fry"))!.DirectoryDisabledDate);
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        List<string> lines = await _host.ReadAsync(db => db.ActivityLogs.Where(l => l.UserId == userId && l.TenantId == _seed.Tenant.Id).Select(l => l.Message).ToListAsync());
        Assert.Single(lines, l => l.StartsWith("User 'fry@example.test' was blocked"));
        Assert.Single(lines, l => l.StartsWith("User 'fry@example.test' can sign in again"));
    }

    [DbFact]
    public async Task A_mail_program_that_is_signed_in_loses_its_session_when_the_directory_lets_the_person_go()
    {
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        MailUser? user;
        using (IServiceScope scope = _host.Scope())
        {
            user = await scope.ServiceProvider.GetRequiredService<MailAccessService>().AuthenticateAsync("fry", "fry", "192.0.2.5");
        }

        Assert.NotNull(user);   // IMAP and SMTP sessions stay open for hours: what the directory decides has to reach them
        using (IServiceScope scope = _host.Scope())
        {
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<MailAccessService>().RefreshAsync(user));
        }

        _directory.Remove(fry);
        await SyncAsync();

        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MailAccessService>().RefreshAsync(user));
        }
    }

    [DbFact]
    public async Task A_person_who_is_gone_from_the_directory_is_blocked_but_not_deleted()
    {
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        _directory.Remove(fry);
        DirectorySyncResult result = await SyncAsync();

        Assert.Equal(1, result.Blocked);
        Assert.NotNull(await UserAsync("fry"));
        Assert.False((await SignInAsync("fry", "fry")).Succeeded);
    }

    [DbFact]
    public async Task A_directory_that_cannot_be_reached_changes_nothing_and_says_so()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        _directory.Down = true;
        DirectorySyncResult result = await SyncAsync();

        Assert.False(result.Ok);
        Assert.Contains("No connection", result.Message);
        Assert.Null((await UserAsync("fry"))!.DirectoryDisabledDate);
        Assert.False((await SignInAsync("fry", "fry")).Succeeded);   // nobody can check the password
    }

    private async Task<DirectorySyncResult> SyncAsync()
    {
        using IServiceScope scope = _host.Scope();
        DirectoryConnection dir = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().DirectoryConnections.IgnoreQueryFilters().SingleAsync();
        return await scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>().SyncAsync(dir);
    }

    // ---- mail programs ------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Mail_programs_that_sign_in_again_and_again_are_not_a_question_to_the_directory_each_time()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        int binds = _directory.Binds;

        for (int i = 0; i < 5; i++)
        {
            Assert.True((await SignInAsync("fry", "fry", SignInPurpose.Protocol)).Succeeded);
        }

        Assert.Equal(binds + 1, _directory.Binds);                                          // the first IMAP sign-in asked, the others did not
        Assert.False((await SignInAsync("fry", "wrong", SignInPurpose.Protocol)).Succeeded);   // a password that was not the good one is never remembered
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);                           // the web always asks
        Assert.Equal(binds + 3, _directory.Binds);
    }

    [DbFact]
    public async Task Somebody_who_has_two_factor_authentication_signs_in_to_mail_programs_with_an_app_password_only()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        User fry = (await UserAsync("fry"))!;
        await _host.WriteAsync(db => { db.UserTotps.Add(new UserTotp { UserId = fry.Id, Secret = "secret", ConfirmedDate = DateTime.UtcNow }); return Task.CompletedTask; });

        SignInOutcome web = await SignInAsync("fry", "fry");
        SignInOutcome protocol = await SignInAsync("fry", "fry", SignInPurpose.Protocol);

        Assert.True(web.SecondFactorPending);     // the directory checks the password, the code is MatMail's
        Assert.False(protocol.Succeeded);
    }

    /// <summary>A person the directory finds by more than one login (a second <c>uid</c>): the first one is the username here.</summary>
    private DirectoryEntry AddPersonWithLogins(string name, string password, params string[] logins)
    {
        DirectoryEntry entry = DirectoryEntry.Of(
            $"cn={name},{FakeDirectory.People}", ("objectClass", ["inetOrgPerson"]), ("uid", logins), ("cn", [name]), ("entryUUID", [Guid.NewGuid().ToString()]));
        _directory.Entries.Add(entry);
        _directory.Passwords[entry.Dn] = password;
        return entry;
    }

    [DbFact]
    public async Task Another_login_of_the_same_person_is_no_way_around_the_app_password()
    {
        AddPersonWithLogins("Philip Fry", "fry", "fry", "philip");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        User fry = (await UserAsync("fry"))!;
        Assert.Equal(fry.Id, (await SignInAsync("philip", "fry", SignInPurpose.Protocol)).User?.Id);
        await _host.WriteAsync(db => { db.UserTotps.Add(new UserTotp { UserId = fry.Id, Secret = "secret", ConfirmedDate = DateTime.UtcNow }); return Task.CompletedTask; });

        Assert.False((await SignInAsync("philip", "fry", SignInPurpose.Protocol)).Succeeded);
        Assert.True((await SignInAsync("philip", "fry")).SecondFactorPending);
    }

    // ---- a local user switches to the directory ---------------------------------------------------------------------------------

    [DbFact]
    public async Task A_local_user_who_is_linked_to_the_directory_signs_in_with_its_password_and_not_with_the_old_one()
    {
        _directory.AddPerson("alice", "Alice Directory", "alice@example.test", password: "directory-secret");
        await AddSessionAsync(_seed.Alice.Id);
        Assert.True((await SignInAsync("alice", "Test-Passw0rd!")).Succeeded);

        string? error;
        using (IServiceScope scope = _host.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            DirectoryConnection dir = await db.DirectoryConnections.IgnoreQueryFilters().SingleAsync();
            DirectoryUser person = (await scope.ServiceProvider.GetRequiredService<DirectoryService>().FindUserAsync(dir, "alice")).User!;
            User alice = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _seed.Alice.Id);
            error = await scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>().LinkAsync(dir, person, alice);
        }

        Assert.Null(error);
        User linked = (await UserAsync("alice"))!;
        Assert.Equal(_connectionId, linked.DirectoryId);
        Assert.Equal("Alice Directory", linked.DisplayName);
        Assert.Equal(0, await SessionsAndDevicesAsync(_seed.Alice.Id));   // the next sign-in is one of the new kind
        Assert.False((await SignInAsync("alice", "Test-Passw0rd!")).Succeeded);
        Assert.True((await SignInAsync("alice", "directory-secret")).Succeeded);
        Assert.Equal(1, await _host.ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerUserId == _seed.Alice.Id)));   // the mailbox stays
    }

    [DbFact]
    public async Task A_local_user_linked_by_the_address_has_the_login_of_the_directory_and_nobody_else_there_gets_in()
    {
        // the logins of the directory are addresses, and its "alice" is somebody else than the person who has this username here
        DirectoryEntry entry = _directory.AddPerson("alice@corp.test", "Alice Directory", password: "directory-secret");
        _directory.AddPerson("alice", "Alice Other", password: "other-secret");
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).SetEmail("alice@corp.test", null));
        using (IServiceScope scope = _host.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            DirectoryConnection dir = await db.DirectoryConnections.IgnoreQueryFilters().SingleAsync();
            User alice = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _seed.Alice.Id);
            Assert.Null(await scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>().LinkAsync(dir, DirectoryService.MapUser(dir, entry)!, alice));
        }

        Assert.Equal("alice@corp.test", (await _host.ReloadAsync(_seed.Alice)).Username);
        Assert.Equal(_seed.Alice.Id, (await SignInAsync("alice@corp.test", "directory-secret")).User?.Id);

        // her entry is gone: the other Alice does not get her account
        _directory.Remove(entry);
        Assert.False((await SignInAsync("alice@corp.test", "other-secret")).Succeeded);
        Assert.NotEqual(_seed.Alice.Id, (await SignInAsync("alice", "other-secret")).User?.Id);
        Assert.Equal("Alice Directory", (await _host.ReloadAsync(_seed.Alice)).DisplayName);
    }

    [DbFact]
    public async Task Somebody_who_is_a_user_of_a_directory_already_is_not_linked_again()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        DirectoryConnection dir = await db.DirectoryConnections.IgnoreQueryFilters().SingleAsync();
        User fry = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Username == "fry");
        string? error = await scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>().LinkAsync(dir, DirectoryService.MapUser(dir, _directory.Entries.Single(e => e.First("uid") == "fry"))!, fry);

        Assert.Equal(DirectoryProvisioner.HasDirectory, error);
    }

    // ---- the pages of users ---------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Nobody_sets_a_password_of_a_user_the_directory_signs_in()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        User fry = (await UserAsync("fry"))!;

        using IServiceScope scope = _host.Scope();
        var users = scope.ServiceProvider.GetRequiredService<UserService>();
        string? changed = await users.ChangePasswordAsync(fry.Id, "A-Very-Long-Passw0rd");
        string? updated = await users.UpdateAsync(fry.Id, new UserInput { Username = "fry", DisplayName = "Philip Fry", Password = "A-Very-Long-Passw0rd", MustChangePassword = true });

        Assert.Equal(UserService.DirectoryPasswordMessage, changed);
        Assert.Equal(UserService.DirectoryPasswordMessage, updated);
        Assert.False((await SignInAsync("fry", "A-Very-Long-Passw0rd")).Succeeded);
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        // a save without a password is fine, and a user of a directory never has to choose a new password
        Assert.Null(await users.UpdateAsync(fry.Id, new UserInput { Username = "fry", DisplayName = "Philip J. Fry", MustChangePassword = true }));
        Assert.False((await UserAsync("fry"))!.MustChangePassword);
    }

    [DbFact]
    public async Task When_a_directory_is_deleted_its_people_stay_and_get_a_password_from_an_administrator()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        await _host.WriteAsync(async db => await db.DirectoryConnections.IgnoreQueryFilters().Where(d => d.Id == _connectionId).ExecuteDeleteAsync());

        User fry = (await UserAsync("fry"))!;
        Assert.Null(fry.DirectoryId);
        Assert.False((await SignInAsync("fry", "fry")).Succeeded);   // nobody knows the password of the user now

        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<UserService>().UpdateAsync(fry.Id, new UserInput { Username = "fry", DisplayName = "Philip Fry", Password = "A-Very-Long-Passw0rd" }));
        }

        Assert.True((await SignInAsync("fry", "A-Very-Long-Passw0rd")).Succeeded);
    }

    [DbFact]
    public async Task Whoever_the_directory_has_locked_out_comes_in_with_a_new_password_once_it_is_deleted_and_not_before()
    {
        DirectoryEntry gone = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        _directory.AddPerson("leela", "Turanga Leela", "leela@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.True((await SignInAsync("leela", "leela")).Succeeded);
        User fry = (await UserAsync("fry"))!, leela = (await UserAsync("leela"))!;
        string appPassword = await OpenSessionSupport.CreateAppPasswordAsync(_host, fry);
        _directory.Remove(gone);
        Assert.Equal(1, (await SyncAsync()).Blocked);

        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            Assert.IsType<RedirectToPageResult>(await EditOf(scope, "ldap.example.test").OnPostDeleteAsync());
        }

        // they have left: deleting the directory is no way back, and the password nobody has ever seen is none
        Assert.False((await SignInAsync("fry", "fry")).Succeeded);
        Assert.False((await SignInAsync("fry", appPassword, SignInPurpose.Protocol)).Succeeded);
        Assert.False((await _host.ReloadAsync(fry)).HasPassword);
        Assert.False((await _host.ReloadAsync(leela)).HasPassword);

        // what the question before the deletion says: they need a password
        using (IServiceScope scope = _host.Scope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserService>();
            Assert.Null(await users.UpdateAsync(fry.Id, new UserInput { Username = "fry", Email = fry.Email, DisplayName = "Philip Fry" }));
            Assert.NotNull((await _host.ReloadAsync(fry)).DirectoryDisabledDate);
            Assert.Null(await users.UpdateAsync(fry.Id, new UserInput { Username = "fry", Email = fry.Email, DisplayName = "Philip Fry", Password = "A-Very-Long-Passw0rd" }));
        }

        Assert.Null((await _host.ReloadAsync(fry)).DirectoryDisabledDate);
        Assert.True((await SignInAsync("fry", "A-Very-Long-Passw0rd")).Succeeded);
        Assert.False((await SignInAsync("leela", "leela")).Succeeded);
    }

    // ---- whom a typed password goes to -------------------------------------------------------------------------------------------

    private async Task<long> AddCompanyAsync(string name, params Domain[] domains)
    {
        using IServiceScope scope = _host.Scope();
        (Tenant? tenant, string? error) = await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync(name, null);
        Assert.Null(error);
        await _host.WriteAsync(db =>
        {
            db.Domains.AddRange(domains.Select(d => new Domain { TenantId = tenant!.Id, Name = d.Name, VerifiedDate = d.VerifiedDate }));
            return Task.CompletedTask;
        });
        return tenant!.Id;
    }

    /// <summary>The servers that see a name and a password when somebody signs in with them.</summary>
    private async Task<string[]> AskedAsync(string login, SignInPurpose purpose, long? pageOf = null)
    {
        _directory.AskedHosts.Clear();
        using IServiceScope scope = _host.Scope();
        Assert.False((await scope.ServiceProvider.GetRequiredService<SignInService>().ValidateCredentialsAsync(login, "Typed-Passw0rd!", "192.0.2.5", purpose, pageOf)).Succeeded);
        return _directory.AskedHosts.Distinct().ToArray();
    }

    [DbTheory]
    [InlineData(SignInPurpose.Web)]
    [InlineData(SignInPurpose.Protocol)]
    public async Task A_password_goes_only_to_the_directory_of_the_company_the_name_belongs_to(SignInPurpose purpose)
    {
        const string home = "ldap.example.test", theirs = "ldap.example.org";
        long here = _seed.Tenant.Id;
        foreach (string login in new[] { "somebody", "somebody@example.test", "somebody@example.org", "somebody@waiting.test", "somebody@corp.test" })
        {
            _directory.AddPerson(login, "Somebody " + login);   // everybody is found: what keeps a password away is that nobody asks
        }

        // One company at all: it is clear whom everybody means.
        foreach (string login in new[] { "somebody", "somebody@example.test", "somebody@corp.test" })
        {
            Assert.Equal([home], await AskedAsync(login, purpose));
        }

        // Another company without a directory: an address that is nobody's says nothing any more.
        long other = await AddCompanyAsync("Company B", new Domain { Name = "example.org", VerifiedDate = DateTime.UtcNow }, new Domain { Name = "waiting.test" });
        Assert.Equal([home], await AskedAsync("somebody", purpose));
        Assert.Equal([home], await AskedAsync("somebody@example.test", purpose));
        Assert.Empty(await AskedAsync("somebody@example.org", purpose));
        Assert.Empty(await AskedAsync("somebody@corp.test", purpose));

        // Both have one: a plain name says nothing either, and a domain that is only typed in is no proof.
        await AddConnectionAsync(d => { d.TenantId = other; d.Host = theirs; });
        Assert.Empty(await AskedAsync("somebody", purpose));
        Assert.Equal([home], await AskedAsync("somebody@example.test", purpose));
        Assert.Equal([theirs], await AskedAsync("somebody@example.org", purpose));
        Assert.Empty(await AskedAsync("somebody@waiting.test", purpose));
        Assert.Empty(await AskedAsync("somebody@corp.test", purpose));

        // Not even while theirs lets in only people who were imported: somebody of theirs who is not yet types the same name.
        await UpdateConnectionAsync(d => d.CreateUsersOnSignIn = false);
        Assert.Empty(await AskedAsync("somebody", purpose));
        Assert.Empty(await AskedAsync("somebody", purpose, other));
        await UpdateConnectionAsync(d => d.CreateUsersOnSignIn = true);

        // On the page of a company only its directory is asked, and not for the address of another one.
        foreach ((long company, string host, string foreign) in new[] { (here, home, "somebody@example.org"), (other, theirs, "somebody@example.test") })
        {
            Assert.Equal([host], await AskedAsync("somebody", purpose, company));
            Assert.Equal([host], await AskedAsync("somebody@corp.test", purpose, company));
            Assert.Empty(await AskedAsync(foreign, purpose, company));
        }

        // A company that is switched off lets nobody in and gets no password.
        await _host.WriteAsync(async db => (await db.Tenants.SingleAsync(t => t.Id == other)).IsActive = false);
        Assert.Empty(await AskedAsync("somebody@example.org", purpose));
        Assert.Empty(await AskedAsync("somebody", purpose, other));
        Assert.Equal([home], await AskedAsync("somebody", purpose));
    }

    private async Task<Mailbox> AddMailboxAsync(long tenantId, long ownerId, string address)
    {
        using IServiceScope scope = _host.Scope();
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
        Mailbox mailbox = await mailboxes.CreateMailboxAsync(address, MailboxType.Personal, ownerId, tenantId);
        Assert.Null(await mailboxes.AddAddressAsync(mailbox, address, isPrimary: true));
        return mailbox;
    }

    /// <summary>
    /// A company gives somebody of its own directory the address of a person of another company (while nobody has confirmed the domain there, nothing keeps it
    /// from doing so): the password that person types must not arrive at its directory.
    /// </summary>
    [DbFact]
    public async Task A_company_that_writes_down_somebody_elses_address_does_not_get_their_password()
    {
        const string jana = "jana@company-b.test", home = "ldap.example.test", theirs = "ldap.example.org";
        long other = await AddCompanyAsync("Company B", new Domain { Name = "company-b.test" });
        await AddConnectionAsync(d => { d.TenantId = other; d.Host = theirs; });
        await _host.WriteAsync(async db => (await db.DirectoryConnections.SingleAsync(d => d.Id == _connectionId)).CreateMailbox = false);
        _directory.AddPerson("puppet", "Puppet Doe", password: "Password-of-Puppet");
        Assert.True((await SignInOnPageAsync("puppet", "Password-of-Puppet", _seed.Tenant.Id)).Succeeded);
        User puppet = (await UserAsync("puppet"))!;
        Assert.Equal(_seed.Tenant.Id, puppet.TenantId);
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, [.. Permissions.All]))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<UserService>().UpdateAsync(puppet.Id, new UserInput { Username = "puppet", Email = jana, DisplayName = "Puppet" }));
        }

        // Nobody has confirmed the domain yet: it may be the puppet's own address, but not on the page of a company they have nothing to do with.
        Assert.Equal(puppet.Id, (await SignInAsync(jana, "Password-of-Puppet")).User?.Id);
        Assert.Equal([theirs], await AskedAsync(jana, SignInPurpose.Web, other));

        await _host.WriteAsync(async db => (await db.Domains.SingleAsync(d => d.Name == "company-b.test")).VerifiedDate = DateTime.UtcNow);

        foreach (long? page in new long?[] { null, other, _seed.Tenant.Id })
        {
            Assert.DoesNotContain(home, await AskedAsync(jana, SignInPurpose.Web, page));
        }

        Assert.Equal([theirs], await AskedAsync(jana, SignInPurpose.Protocol));
        Assert.Equal(puppet.Id, (await SignInAsync("puppet", "Password-of-Puppet")).User?.Id);

        // Without a directory in company B nobody there could mean it, and it is a login name of before the domain was confirmed – not on the page of B, though,
        // and not when somebody of B calls it their own.
        await _host.WriteAsync(async db => (await db.DirectoryConnections.SingleAsync(d => d.TenantId == other)).IsActive = false);
        foreach (long? page in new long?[] { null, _seed.Tenant.Id })
        {
            Assert.Equal(puppet.Id, (await SignInOnPageAsync(jana, "Password-of-Puppet", page)).User?.Id);
        }

        Assert.Empty(await AskedAsync(jana, SignInPurpose.Web, other));
        User real = await _host.CreateUserAsync(other, "jana");
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == real.Id)).ContactEmail = " Jana@company-b.test");
        Assert.Empty(await AskedAsync(jana, SignInPurpose.Web));
        Assert.Empty(await AskedAsync(jana, SignInPurpose.Protocol));

        // A mailbox that company B has given them there is another matter: whose address it is says the company of the domain.
        await _host.WriteAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == puppet.Id)).SetEmail(null, null);
            db.TenantMemberships.Add(new TenantMembership { TenantId = other, UserId = puppet.Id });
        });
        await AddMailboxAsync(other, puppet.Id, "guest@company-b.test");
        foreach (long? page in new long?[] { null, other })
        {
            Assert.Equal(puppet.Id, (await SignInOnPageAsync("guest@company-b.test", "Password-of-Puppet", page)).User?.Id);
        }
    }

    /// <summary>Two companies can each have somebody with the same username in their directory. Only one of the two has it here, and that says nothing about who types it on the page of the other company.</summary>
    [DbFact]
    public async Task A_username_typed_on_the_page_of_a_company_means_nobody_of_the_directory_of_another_one()
    {
        const string home = "ldap.example.test";
        long other = await AddCompanyAsync("Company B");
        await AddConnectionAsync(d => { d.TenantId = other; d.Host = "ldap.example.org"; });
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInOnPageAsync("fry", "fry", _seed.Tenant.Id)).Succeeded);
        User fry = (await UserAsync("fry"))!;
        Assert.Equal(_seed.Tenant.Id, fry.TenantId);

        // not the server of the one who has the name, and not that of the page either: nobody new there could have it
        Assert.Empty(await AskedAsync(" Fry", SignInPurpose.Web, other));
        foreach (long? page in new long?[] { null, _seed.Tenant.Id })
        {
            Assert.Equal([home], await AskedAsync("fry", SignInPurpose.Web, page));
            Assert.Equal(fry.Id, (await SignInOnPageAsync("fry", "fry", page)).User?.Id);
        }

        // a guest there is one of those the page is for, and a password that is checked here goes nowhere
        await _host.WriteAsync(db =>
        {
            db.TenantMemberships.Add(new TenantMembership { TenantId = other, UserId = fry.Id });
            return Task.CompletedTask;
        });
        Assert.Equal(fry.Id, (await SignInOnPageAsync("fry", "fry", other)).User?.Id);
        Assert.Equal(_seed.Alice.Id, (await SignInOnPageAsync("alice", TestMailClients.Password, other)).User?.Id);
    }

    [DbFact]
    public async Task Whoever_owns_the_mailbox_of_an_address_comes_before_somebody_of_a_directory_it_is_only_written_down_for()
    {
        const string address = "max@company-b.test";
        long other = await AddCompanyAsync("Company B", new Domain { Name = "company-b.test" });
        User max = await _host.CreateUserAsync(other, "max");
        await AddMailboxAsync(other, max.Id, address);
        _directory.AddPerson("puppet", "Puppet Doe");
        Assert.True((await SignInAsync("puppet", "puppet")).Succeeded);
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Username == "puppet")).SetEmail(address, null));
        await _host.WriteAsync(async db => (await db.Domains.SingleAsync(d => d.Name == "company-b.test")).VerifiedDate = DateTime.UtcNow);

        foreach (SignInPurpose purpose in Enum.GetValues<SignInPurpose>())
        {
            Assert.Empty(await AskedAsync(address, purpose));
            await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == max.Id)).FailedLoginCount = 0);
            Assert.Equal(max.Id, (await SignInAsync(address, TwoFactorTestExtensions.Password, purpose)).User?.Id);
        }

        // Within one company as well: a login of the directory that is the address of somebody else's mailbox.
        const string alice = $"alice@{TestHost.Domain}";
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Username == "puppet")).Username = alice);
        Assert.Empty(await AskedAsync(alice, SignInPurpose.Web));
        Assert.Equal(_seed.Alice.Id, (await SignInAsync(alice, TwoFactorTestExtensions.Password)).User?.Id);

        // Somebody with a password here is found by their old name as before: it is checked here and goes nowhere.
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).Username = "bob@company-b.test");
        Assert.Equal(_seed.Bob.Id, (await SignInOnPageAsync("bob@company-b.test", TwoFactorTestExtensions.Password, other)).User?.Id);
    }

    [DbFact]
    public async Task Somebody_new_belongs_to_the_company_whose_directory_took_the_password_whatever_company_is_open()
    {
        long other = await AddCompanyAsync("Company B");
        await AddConnectionAsync(d => { d.TenantId = other; d.Host = "ldap.example.org"; });
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test", password: "Password-of-Fry");

        // Bob is signed in at home while Fry signs in on the page of the other company.
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob))
        {
            var signIn = scope.ServiceProvider.GetRequiredService<SignInService>();
            Assert.False((await signIn.ValidateCredentialsAsync("fry", "Password-of-Fry")).Succeeded);   // both companies have a directory: which one does he mean?
            SignInOutcome fry = await signIn.ValidateCredentialsAsync("fry", "Password-of-Fry", companyId: other);
            Assert.True(fry.Succeeded);
            Assert.Equal((other, _connectionId), (fry.User!.TenantId, fry.User.DirectoryId!.Value));
        }

        User user = (await UserAsync("fry"))!;
        Assert.Equal((null, "fry@example.test"), (user.Email, user.ContactEmail));   // example.test is a domain of the first company
        Assert.True((await SignInAsync("fry", "Password-of-Fry")).Succeeded);        // he has an account now, and it says which directory knows him
    }

    // ---- the address of the directory ----------------------------------------------------------------------------------------------

    private static (string? Email, bool Confirmed, string? Contact) AddressesOf(User user) => (user.Email, user.EmailConfirmedDate is not null, user.ContactEmail);

    private DirectoryEntry Change(DirectoryEntry old, string uid, string name, string? mail = null, string? phone = null)
    {
        DirectoryEntry changed = DirectoryEntry.Of(
            old.Dn, ("objectClass", ["inetOrgPerson"]), ("uid", [uid]), ("cn", [name]), ("mail", mail is null ? [] : [mail]), ("telephoneNumber", phone is null ? [] : [phone]),
            ("entryUUID", [old.First("entryUUID")!]));
        _directory.Replace(old, changed);
        return changed;
    }

    [DbFact]
    public async Task The_address_of_the_directory_is_the_one_of_the_account_only_while_nothing_speaks_against_it()
    {
        await UpdateConnectionAsync(d => d.CreateMailbox = false);
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "Fry@Example.test");
        _directory.AddPerson("leela", "Turanga Leela", "leela@example.org");   // no domain of the company
        _directory.AddPerson("bender", "Bender Rodriguez", "info@example.test");   // the shared mailbox
        foreach (string login in new[] { "fry", "leela", "bender" })
        {
            Assert.True((await SignInAsync(login, login)).Succeeded);
        }

        Assert.Equal(("fry@example.test", false, null), AddressesOf((await UserAsync("fry"))!));
        Assert.Equal((null, false, "leela@example.org"), AddressesOf((await UserAsync("leela"))!));
        Assert.Equal((null, false, "info@example.test"), AddressesOf((await UserAsync("bender"))!));
        Assert.True((await SignInAsync("fry@example.test", "fry")).Succeeded);

        // confirmed, and the directory says the same as before: it stays confirmed
        Task ConfirmAsync() => _host.WriteAsync(async db =>
        {
            User user = await db.Users.SingleAsync(u => u.Username == "fry");
            user.SetEmail(user.Email, DateTime.UtcNow);
        });
        await ConfirmAsync();
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        await SyncAsync();
        Assert.Equal(("fry@example.test", true, null), AddressesOf((await UserAsync("fry"))!));

        // another one: nobody has confirmed that
        fry = Change(fry, "fry", "Philip Fry", "philip@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.Equal(("philip@example.test", false, null), AddressesOf((await UserAsync("fry"))!));

        // one he cannot have: he keeps his, but the company may give it to somebody else now
        await ConfirmAsync();
        Change(fry, "fry", "Philip Fry", "info@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.Equal(("philip@example.test", false, "info@example.test"), AddressesOf((await UserAsync("fry"))!));
    }

    [DbFact]
    public async Task Somebody_with_an_own_mailbox_keeps_its_address()
    {
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        Change(fry, "fry", "Philip Fry", "philip@example.test");
        await SyncAsync();

        Assert.Equal(("fry@example.test", true, "philip@example.test"), AddressesOf((await UserAsync("fry"))!));
        Assert.Equal((await UserAsync("fry"))!.Id, (await SignInAsync("fry@example.test", "fry")).User?.Id);
    }

    [DbFact]
    public async Task One_conflict_does_not_stop_the_comparison_and_the_sign_in_goes_on()
    {
        await UpdateConnectionAsync(d => d.CreateMailbox = false);
        DirectoryEntry fry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        DirectoryEntry bender = _directory.AddPerson("bender", "Bender Rodriguez");
        DirectoryEntry leela = _directory.AddPerson("leela", "Turanga Leela");
        foreach (string login in new[] { "fry", "bender", "leela" })
        {
            Assert.True((await SignInAsync(login, login)).Succeeded);
        }

        // Fry gets the login of Bob and the address of Alice, Bender a name nobody can store; Leela, who comes last, only a new login and a phone.
        Change(fry, "bob", "Philip Fry", $"alice@{TestHost.Domain}", "+49 1");
        Change(bender, "bender", new string('B', 300));
        Change(leela, "tleela", "Turanga Leela", phone: "+49 3");

        DirectorySyncResult result = await SyncAsync();

        Assert.True(result.Ok, result.Message);
        Assert.Equal((3, 2, 0), (result.Users, result.Updated, result.Blocked));
        Assert.Equal([$"fry@example.test: {AccountNames.UsernameTaken}", "bender: What the directory says could not be saved."], result.Notes);
        User philip = (await UserAsync("fry"))!;
        Assert.Equal(("fry@example.test", false, $"alice@{TestHost.Domain}"), AddressesOf(philip));
        Assert.Equal("+49 1", philip.Phone);
        Assert.Equal("Bender Rodriguez", (await UserAsync("bender"))!.DisplayName);
        Assert.Equal("+49 3", (await UserAsync("tleela"))!.Phone);

        // The sign-in goes on for everybody, and the names of Alice and Bob are still theirs.
        Assert.Equal(philip.Id, (await SignInAsync("fry", "fry")).User?.Id);
        Assert.True((await SignInAsync("bender", "bender")).Succeeded);
        Assert.True((await SignInAsync("tleela", "leela")).Succeeded);
        Assert.Equal(_seed.Bob.Id, (await SignInAsync("bob", "Test-Passw0rd!")).User?.Id);
        Assert.Equal(_seed.Alice.Id, (await SignInAsync($"alice@{TestHost.Domain}", "Test-Passw0rd!")).User?.Id);
        Assert.False((await SignInAsync("bob", "fry")).Succeeded);

        // The next comparison says it again, and what was in the way is gone some day.
        Assert.Contains($"fry@example.test: {AccountNames.UsernameTaken}", (await SyncAsync()).Notes);
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).Username = "robert");
        Assert.DoesNotContain((await SyncAsync()).Notes, n => n.Contains(AccountNames.UsernameTaken));
        Assert.Equal(philip.Id, (await UserAsync("bob"))!.Id);
    }

    // ---- somebody who is here already ------------------------------------------------------------------------------------------------

    private static ImportModel ImportOf(IServiceScope scope, long id)
        => Prepare(new ImportModel(
            scope.ServiceProvider.GetRequiredService<MatMailDbContext>(), scope.ServiceProvider.GetRequiredService<DirectoryService>(),
            scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>(), scope.ServiceProvider.GetRequiredService<IStringLocalizer<SharedResource>>()) { Id = id });

    /// <summary>What the import page says of everybody, by login.</summary>
    private async Task<Dictionary<string, ImportModel.PersonState>> ImportListAsync()
    {
        using IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage);
        ImportModel page = ImportOf(scope, _connectionId);
        Assert.IsType<PageResult>(await page.OnGetAsync());
        return page.People.ToDictionary(p => p.Person.Login, p => p.State);
    }

    /// <summary>Imports people as an administrator of the company does, or as the platform. Returns what the page says.</summary>
    private async Task<string> ImportAsync(bool switchExisting, bool asPlatform, params string[] logins)
    {
        using IServiceScope scope = asPlatform ? _host.Scope(c => c.RunAsSystemInTenant(_seed.Tenant.Id)) : _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage);
        ImportModel page = ImportOf(scope, _connectionId);
        page.Input = new ImportModel.ImportInput { Selected = logins, SwitchExisting = switchExisting, CreateMailbox = false };
        Assert.IsType<RedirectToPageResult>(await page.OnPostAsync());
        return (string)page.TempData[NoticeExtensions.TextKey]!;
    }

    [DbFact]
    public async Task Somebody_who_is_here_already_is_not_made_twice()
    {
        User jana = await _host.CreateUserAsync(_seed.Tenant.Id, "jana");
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == jana.Id)).SetEmail("jana@example.test", null));
        long other = await AddCompanyAsync("Company B");
        User elsewhere = await _host.CreateUserAsync(other, "max");
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == elsewhere.Id)).SetEmail("max@corp.test", null));

        _directory.AddPerson("jdoe", "Jana Doe", "jana@example.test", password: "Password-of-Jana");
        _directory.AddPerson("alice-d", "Alice Directory", $"alice@{TestHost.Domain}");                      // the address of her mailbox
        _directory.AddPerson("bob", "Bob Directory");
        _directory.AddPerson("mmuster", "Max Muster", "max@corp.test", password: "Password-of-Max");   // somebody of another company typed this address
        int before = await _host.ReadAsync(db => db.Users.CountAsync());

        Assert.False((await SignInAsync("jdoe", "Password-of-Jana")).Succeeded);
        Assert.False((await SignInAsync("alice-d", "alice-d")).Succeeded);
        Assert.Equal(before, await _host.ReadAsync(db => db.Users.CountAsync()));
        Assert.Equal(1, await _host.ReadAsync(db => db.ActivityLogs.CountAsync(a => a.Message.Contains("'jdoe'") && a.Message.EndsWith(DirectoryProvisioner.HereAlready))));
        Assert.True((await SignInAsync("mmuster", "Password-of-Max")).Succeeded);

        // The import says so and offers to switch the person.
        Dictionary<string, ImportModel.PersonState> list = await ImportListAsync();
        Assert.Equal(ImportModel.PersonState.SameAddress, list["jdoe"]);
        Assert.Equal(ImportModel.PersonState.SameAddress, list["alice-d"]);
        Assert.Equal(ImportModel.PersonState.Local, list["bob"]);
        Assert.Equal(ImportModel.PersonState.Imported, list["mmuster"]);
        string refused = await ImportAsync(switchExisting: false, asPlatform: false, "jdoe");
        Assert.Contains($"jdoe: {DirectoryProvisioner.HereAlready}", refused);
        Assert.Null((await _host.ReloadAsync(jana)).DirectoryId);

        string switched = await ImportAsync(switchExisting: true, asPlatform: false, "jdoe");
        Assert.StartsWith("Added: 0. Switched to the directory: 1.", switched);
        User linked = await _host.ReloadAsync(jana);
        Assert.Equal((_connectionId, "jdoe", "jana@example.test"), (linked.DirectoryId!.Value, linked.Username, linked.Email));
        Assert.Equal(jana.Id, (await SignInAsync("jdoe", "Password-of-Jana")).User?.Id);
        Assert.Equal(jana.Id, (await SignInAsync("jana@example.test", "Password-of-Jana")).User?.Id);
        Assert.False((await SignInAsync("jdoe", TwoFactorTestExtensions.Password)).Succeeded);
    }

    [DbFact]
    public async Task Whose_address_waits_in_a_mailbox_without_an_owner_gets_no_second_one_and_the_import_says_so()
    {
        long waiting = 0;
        await _host.WriteAsync(async db =>
        {
            var box = new Mailbox { TenantId = _seed.Tenant.Id, Name = "Fry before", Type = MailboxType.Personal };
            box.Aliases.Add(new MailboxAlias { TenantId = _seed.Tenant.Id, Address = "fry@example.test", IsPrimary = true });
            db.Mailboxes.Add(box);
            await db.SaveChangesAsync();
            waiting = box.Id;
        });
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        _directory.AddPerson("leela", "Turanga Leela", "leela@example.test");
        _directory.AddPerson("bender", "Bender", "bender@elsewhere.test");
        Task<int> OwnAsync(string login) => _host.ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().CountAsync(m => m.OwnerUser!.Username == login));

        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            ImportModel page = ImportOf(scope, _connectionId);
            page.Input = new ImportModel.ImportInput { Selected = ["fry", "leela", "bender"], CreateMailbox = true };
            Assert.IsType<RedirectToPageResult>(await page.OnPostAsync());
            string said = (string)page.TempData[NoticeExtensions.TextKey]!;
            Assert.StartsWith("Added: 3. Switched to the directory: 0. Left out: 0.", said);
            Assert.Contains($"fry: {UserService.MailboxWaitsForSomebody}", said);   // who manages mailboxes as well reads that it is there
            Assert.Contains($"bender: {MailboxService.NotOurDomain}", said);
            Assert.DoesNotContain("leela", said);
            Assert.Equal(nameof(NoticeKind.Warn), page.TempData[NoticeExtensions.KindKey]);
        }

        // Fry can get the waiting one now: a mailbox of their own, even an empty one, would stand in the way
        Assert.Equal((0, 1, 1), (await OwnAsync("fry"), await OwnAsync("leela"), await OwnAsync("bender")));
        User fry = (await UserAsync("fry"))!;
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.MailboxesManage))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MailboxService>().SetOwnerAsync(waiting, fry.Id));
        }

        Assert.Equal(1, await OwnAsync("fry"));
    }

    [DbFact]
    public async Task What_cannot_be_stored_of_one_person_keeps_nobody_else_out()
    {
        _directory.AddPerson("bender", new string('B', 300));
        _directory.AddPerson("alice", "Alice " + new string('A', 300));
        _directory.AddPerson("leela", "Turanga Leela");

        Assert.False((await SignInAsync("bender", "bender")).Succeeded);   // an answer, not an error
        string text = await ImportAsync(switchExisting: true, asPlatform: false, "bender", "alice", "leela");

        Assert.StartsWith("Added: 1. Switched to the directory: 0. Left out: 2.", text);
        Assert.Contains($"bender: {DirectoryProvisioner.NotStorable}", text);
        Assert.Contains($"alice: {DirectoryProvisioner.NotStorable}", text);
        Assert.Null(await UserAsync("bender"));
        Assert.True((await SignInAsync("leela", "leela")).Succeeded);
        Assert.Equal(_seed.Alice.Id, (await SignInAsync("alice", "Test-Passw0rd!")).User?.Id);
    }

    [DbFact]
    public async Task An_import_that_the_directory_leaves_in_the_middle_makes_nobody_and_says_why()
    {
        _directory.AddPerson("fry", "Philip Fry");
        _directory.AddPerson("leela", "Turanga Leela");
        _directory.OnSearch = _ => _directory.Down = true;   // the first question is answered, the second connection fails

        string text = await ImportAsync(switchExisting: false, asPlatform: false, "fry", "leela");

        Assert.StartsWith("ldap.example.test cannot be reached (Connection refused).", text);
        Assert.Null(await UserAsync("fry"));
    }

    [DbFact]
    public async Task An_address_somebody_wrote_into_their_entry_does_not_take_the_account_of_another_person()
    {
        // Mallory may change her own entry and writes the address of Alice into it. The administrator chooses everybody and "switch who is here already".
        string address = $"alice@{TestHost.Domain}";
        _directory.AddPerson("mallory", "Mallory Doe", address);
        _directory.AddPerson("alice", "Alice Directory", address);

        string text = await ImportAsync(switchExisting: true, asPlatform: false, "mallory", "alice");

        Assert.StartsWith("Added: 0. Switched to the directory: 0. Left out: 2.", text);
        Assert.Contains("“Alice”", text);   // it names the person several entries say they are
        Assert.Null((await _host.ReloadAsync(_seed.Alice)).DirectoryId);
        Assert.False((await SignInAsync("mallory", "mallory")).Succeeded);

        // chosen alone it is clear
        Assert.StartsWith("Added: 0. Switched to the directory: 1.", await ImportAsync(switchExisting: true, asPlatform: false, "alice"));
        Assert.Equal(_seed.Alice.Id, (await SignInAsync("alice", "alice")).User?.Id);
    }

    [DbFact]
    public async Task An_imported_person_signs_in_although_somebody_elsewhere_has_a_mailbox_with_their_login()
    {
        // The logins of the directory are addresses of a domain that another company has only typed in.
        long other = await AddCompanyAsync("Company B", new Domain { Name = "corp.test" });
        User squatter = await _host.CreateUserAsync(other, "squatter");
        using (IServiceScope scope = _host.Scope())
        {
            var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
            Mailbox mailbox = await mailboxes.CreateMailboxAsync("Not Jana", MailboxType.Personal, squatter.Id, other);
            Assert.Null(await mailboxes.AddAddressAsync(mailbox, "jana@corp.test", isPrimary: true));
        }

        _directory.AddPerson("jana@corp.test", "Jana Doe", password: "Password-of-Jana");
        Assert.StartsWith("Added: 1.", await ImportAsync(switchExisting: false, asPlatform: false, "jana@corp.test"));

        Assert.Equal("Jana Doe", (await SignInAsync("jana@corp.test", "Password-of-Jana")).User?.DisplayName);
    }

    [DbFact]
    public async Task An_entry_without_a_usable_name_makes_nobody()
    {
        using IServiceScope scope = _host.Scope();
        DirectoryConnection dir = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().DirectoryConnections.IgnoreQueryFilters().SingleAsync();
        var provisioner = scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>();
        DirectoryUser entry = DirectoryService.MapUser(dir, _directory.AddPerson("fry", "Philip Fry"))!;

        foreach (string login in new[] { " ", new string('a', 321) })
        {
            Assert.Equal((null, DirectoryProvisioner.NoUsableName, null), await provisioner.CreateUserAsync(dir, entry with { Login = login }));
        }

        Assert.Null((await provisioner.CreateUserAsync(dir, entry)).Error);
    }

    // ---- platform administrators --------------------------------------------------------------------------------------------------------

    private Task MakePlatformAdministratorAsync(User user) => _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == user.Id)).IsSystemAdmin = true);

    [DbFact]
    public async Task A_directory_does_not_take_over_a_platform_administrator_by_import()
    {
        _directory.AddPerson("alice", "Alice Directory", password: "directory-secret");
        await MakePlatformAdministratorAsync(_seed.Alice);

        string refused = await ImportAsync(switchExisting: true, asPlatform: false, "alice");

        Assert.StartsWith("Added: 0. Switched to the directory: 0.", refused);
        Assert.Contains(UserService.OnlyPlatform, refused);
        User alice = await _host.ReloadAsync(_seed.Alice);
        Assert.Equal((null, "Alice"), (alice.DirectoryId, alice.DisplayName));
        Assert.False((await SignInAsync("alice", "directory-secret")).Succeeded);
        Assert.True((await SignInAsync("alice", "Test-Passw0rd!")).Succeeded);

        // the platform may do it
        Assert.StartsWith("Added: 0. Switched to the directory: 1.", await ImportAsync(switchExisting: true, asPlatform: true, "alice"));
        Assert.True((await SignInAsync("alice", "directory-secret")).Succeeded);
    }

    [DbFact]
    public async Task A_directory_is_no_way_to_more_rights()
    {
        Role administrators = await _host.ReadAsync(db => db.Roles.IgnoreQueryFilters().SingleAsync(r => r.TenantId == _seed.Tenant.Id && r.Name == TenantService.AdministratorRoleName));
        await _host.WriteAsync(db =>
        {
            db.UserRoles.Add(new UserRole { UserId = _seed.Alice.Id, RoleId = administrators.Id });
            return Task.CompletedTask;
        });
        _directory.AddPerson("alice", "Alice Directory", password: "directory-secret");
        _directory.AddPerson("fry", "Philip Fry");

        // whoever manages the directories only: no administrator from it, neither now nor at the first sign-in, and no administrator taken over by it
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            ImportModel import = ImportOf(scope, _connectionId);
            import.Input = new ImportModel.ImportInput { Selected = ["fry"], RoleIds = [administrators.Id], CreateMailbox = false };
            await import.OnPostAsync();
            Assert.Null(await UserAsync("fry"));

            EditModel edit = EditOf(scope, "ldap.example.test");
            edit.Input.DefaultRoleIds = [administrators.Id];
            Assert.IsType<PageResult>(await edit.OnPostAsync());
            Assert.Single(edit.ModelState["Input.DefaultRoleIds"]!.Errors);
        }

        Assert.Contains(UserService.MoreRights, await ImportAsync(switchExisting: true, asPlatform: false, "alice"));
        Assert.Null((await _host.ReloadAsync(_seed.Alice)).DirectoryId);

        // and one that signs in an administrator stays as it is
        Assert.StartsWith("Added: 0. Switched to the directory: 1.", await ImportAsync(switchExisting: true, asPlatform: true, "alice"));
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            EditModel edit = EditOf(scope, "ldap.evil.test");
            Assert.IsType<RedirectToPageResult>(await edit.OnPostAsync());
            Assert.Equal(DirectoryProvisioner.MoreRights, edit.TempData[NoticeExtensions.TextKey]);
        }

        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, [.. Permissions.All]))
        {
            EditModel edit = EditOf(scope, "ldap2.example.test");
            edit.Input.DefaultRoleIds = [administrators.Id];
            await edit.OnPostAsync();
        }

        DirectoryConnection now = await _host.ReadAsync(db => db.DirectoryConnections.IgnoreQueryFilters().SingleAsync(d => d.Id == _connectionId));
        Assert.Equal(("ldap2.example.test", administrators.Id), (now.Host, Assert.Single(now.DefaultRoleIds)));
    }

    /// <summary>A role that gives more than mail, and – as somebody who holds it has decided – what the directory gives to new people.</summary>
    private async Task<Role> OfficeAsync(bool isDefault)
    {
        Role office = await _host.CreateRoleAsync(_seed.Tenant.Id, "Office", requiresTwoFactor: false, Permissions.UsersManage);
        if (isDefault)
        {
            await _host.WriteAsync(async db => (await db.DirectoryConnections.SingleAsync(d => d.Id == _connectionId)).DefaultRoleIds = [office.Id]);
        }

        return office;
    }

    private Task<Role> BuiltInAsync(string name) => _host.ReadAsync(db => db.Roles.IgnoreQueryFilters().SingleAsync(r => r.TenantId == _seed.Tenant.Id && r.Name == name));

    [DbFact]
    public async Task A_directory_offers_the_roles_one_may_hand_out_and_those_it_gives_already()
    {
        Role administrators = await BuiltInAsync(TenantService.AdministratorRoleName), mail = await BuiltInAsync(TenantService.UserRoleName);
        Role office = await OfficeAsync(isDefault: false);
        async Task<(string[] Edit, string[] Import)> OfferedAsync(params string[] permissions)
        {
            using IServiceScope scope = _host.ScopeAs(_seed.Bob, permissions);
            EditModel edit = EditOf(scope, "ldap.example.test");
            ImportModel import = ImportOf(scope, _connectionId);
            Assert.IsType<PageResult>(await edit.OnGetAsync());
            Assert.IsType<PageResult>(await import.OnGetAsync());
            return ([.. edit.RoleItems.Select(r => r.Value).Order()], [.. import.RoleItems.Select(r => r.Value).Order()]);
        }

        async Task CheckAsync(string[] permissions, params Role[] expected)
        {
            (string[] onEdit, string[] onImport) = await OfferedAsync(permissions);
            Assert.Equal(expected.Select(r => r.Id.ToString()).Order(), onEdit);
            Assert.Equal(onEdit, onImport);
        }

        await CheckAsync([Permissions.DirectoriesManage], mail);
        await CheckAsync([Permissions.DirectoriesManage, Permissions.UsersManage], mail, office);
        await CheckAsync([.. Permissions.All], administrators, mail, office);

        await _host.WriteAsync(async db => (await db.DirectoryConnections.SingleAsync(d => d.Id == _connectionId)).DefaultRoleIds = [office.Id]);
        await CheckAsync([Permissions.DirectoriesManage], mail, office);
    }

    [DbFact]
    public async Task Whoever_imports_people_gives_them_what_the_directory_gives_and_nothing_beyond_it()
    {
        Role administrators = await BuiltInAsync(TenantService.AdministratorRoleName), office = await OfficeAsync(isDefault: true);
        _directory.AddPerson("fry", "Philip Fry");
        _directory.AddPerson("leela", "Turanga Leela");
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            foreach ((string login, long[] roles) in new[] { ("fry", new[] { office.Id }), ("leela", [office.Id, administrators.Id]) })
            {
                ImportModel import = ImportOf(scope, _connectionId);
                import.Input = new ImportModel.ImportInput { Selected = [login], RoleIds = roles, CreateMailbox = false };
                await import.OnPostAsync();
            }
        }

        User fry = (await UserAsync("fry"))!;
        Assert.Equal([office.Id], await _host.ReadAsync(db => db.UserRoles.IgnoreQueryFilters().Where(r => r.UserId == fry.Id).Select(r => r.RoleId).ToListAsync()));
        Assert.Null(await UserAsync("leela"));
    }

    /// <summary>Whoever answers for the directory says who the new people are: with a server of one's own that would be oneself.</summary>
    [DbFact]
    public async Task A_directory_that_gives_more_rights_to_new_people_is_pointed_elsewhere_only_by_somebody_who_holds_them()
    {
        Role office = await OfficeAsync(isDefault: true);
        Task<DirectoryConnection> ConnectionAsync() => _host.ReadAsync(db => db.DirectoryConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.Id == _connectionId));
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            EditModel edit = EditOf(scope, "ldap.evil.test");
            edit.Input.DefaultRoleIds = [office.Id];
            Assert.IsType<RedirectToPageResult>(await edit.OnPostAsync());
            Assert.Equal(DirectoryProvisioner.MoreRights, edit.TempData[NoticeExtensions.TextKey]);
        }

        Assert.NotEqual("ldap.evil.test", (await ConnectionAsync()).Host);
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage, Permissions.UsersManage))
        {
            EditModel edit = EditOf(scope, "ldap2.example.test");
            edit.Input.DefaultRoleIds = [office.Id];
            await edit.OnPostAsync();
        }

        Assert.Equal("ldap2.example.test", (await ConnectionAsync()).Host);
    }

    private static T Prepare<T>(T page) where T : PageModel
    {
        var http = new DefaultHttpContext();
        page.PageContext = new PageContext { HttpContext = http, ViewData = new ViewDataDictionary(new EmptyModelMetadataProvider(), new ModelStateDictionary()) };
        page.TempData = new TempDataDictionary(http, new NoTempData());
        return page;
    }

    private sealed class NoTempData : ITempDataProvider
    {
        public IDictionary<string, object> LoadTempData(HttpContext context) => new Dictionary<string, object>();

        public void SaveTempData(HttpContext context, IDictionary<string, object> values)
        {
        }
    }

    /// <summary>Whoever manages the directories but never knew the password of the account that searches must not read it by naming a server of their own.</summary>
    [DbFact]
    public async Task The_stored_password_only_goes_to_the_server_it_was_given_for()
    {
        const string account = "cn=reader,dc=example,dc=test";
        string stored;
        using (IServiceScope scope = _host.Scope())
        {
            stored = scope.ServiceProvider.GetRequiredService<SecretProtector>().Protect("reader-secret")!;
        }

        await UpdateConnectionAsync(d => (d.Security, d.BindDn, d.BindPasswordProtected) = (DirectorySecurity.StartTls, account, stored));
        Task<DirectoryConnection> SavedAsync() => _host.ReadAsync(db => db.DirectoryConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync(d => d.Id == _connectionId));

        var changes = new Action<EditModel.InputModel>[]
        {
            i => i.Host = "ldap.evil.test", i => i.Port = 1389, i => i.Security = nameof(DirectorySecurity.None), i => i.AllowInvalidCertificate = true,
        };
        foreach (Action<EditModel.InputModel> change in changes)
        {
            foreach (Func<EditModel, Task<IActionResult>> act in new Func<EditModel, Task<IActionResult>>[] { p => p.OnPostTestAsync(), p => p.OnPostAsync() })
            {
                _directory.AskedHosts.Clear();
                using IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage);
                EditModel page = EditOf(scope, "ldap.example.test");
                page.Input.BindDn = account;
                change(page.Input);
                Assert.IsType<PageResult>(await act(page));
                Assert.Equal("Enter the password again: the server or its encryption has changed.", Assert.Single(page.ModelState["Input.BindPassword"]!.Errors).ErrorMessage);
                Assert.Empty(_directory.AskedHosts);
            }
        }

        DirectoryConnection same = await SavedAsync();
        Assert.Equal(("ldap.example.test", 389, stored), (same.Host, same.Port, same.BindPasswordProtected));

        // the same server keeps it, and whoever knows it may name another one
        foreach ((string host, string? typed) in new[] { ("LDAP.example.test ", null), ("ldap2.example.test", "reader-secret") })
        {
            using IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage);
            EditModel page = EditOf(scope, host);
            (page.Input.BindDn, page.Input.BindPassword) = (account, typed);
            Assert.IsType<RedirectToPageResult>(await page.OnPostAsync());
            Assert.Equal((host.Trim(), true), ((await SavedAsync()).Host, (await SavedAsync()).BindPasswordProtected is { Length: > 0 }));
        }
    }

    private EditModel EditOf(IServiceScope scope, string host)
        => Prepare(new EditModel(
            scope.ServiceProvider.GetRequiredService<MatMailDbContext>(), scope.ServiceProvider.GetRequiredService<DirectoryService>(),
            scope.ServiceProvider.GetRequiredService<DirectoryProvisioner>(), scope.ServiceProvider.GetRequiredService<SecretProtector>(),
            scope.ServiceProvider.GetRequiredService<KeptPassword>(), scope.ServiceProvider.GetRequiredService<IStringLocalizer<SharedResource>>())
        {
            Id = _connectionId,
            Input = new EditModel.InputModel { Name = "Office directory", Host = host, BaseDn = FakeDirectory.People },
        });

    [DbFact]
    public async Task Only_a_platform_administrator_changes_a_directory_that_signs_one_in()
    {
        const string evil = "ldap.evil.test";
        _directory.AddPerson("alice", "Alice Directory");
        Assert.StartsWith("Added: 0. Switched to the directory: 1.", await ImportAsync(switchExisting: true, asPlatform: false, "alice"));
        Task<string> HostAsync() => _host.ReadAsync(db => db.DirectoryConnections.Where(d => d.Id == _connectionId).Select(d => d.Host).SingleAsync());

        // Alice is one of the company: its administrator may do everything.
        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            EditModel page = EditOf(scope, "ldap2.example.test");
            await page.OnPostAsync();
            Assert.True(page.MayChange);
            Assert.Equal("ldap2.example.test", await HostAsync());
        }

        await MakePlatformAdministratorAsync(_seed.Alice);
        _directory.AskedHosts.Clear();
        foreach (Func<EditModel, Task<IActionResult>> act in new Func<EditModel, Task<IActionResult>>[] { p => p.OnPostAsync(), p => p.OnPostTestAsync(), p => p.OnPostDeleteAsync() })
        {
            using IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage);
            EditModel page = EditOf(scope, evil);
            Assert.IsType<RedirectToPageResult>(await act(page));
            Assert.Equal(UserService.OnlyPlatform, page.TempData[NoticeExtensions.TextKey]);
            Assert.False(page.MayChange);
        }

        Assert.Equal("ldap2.example.test", await HostAsync());
        Assert.Empty(_directory.AskedHosts);   // the stored password of the directory did not go to the other server either

        using (IServiceScope scope = _host.Scope(c => c.RunAsSystemInTenant(_seed.Tenant.Id)))
        {
            await EditOf(scope, "ldap3.example.test").OnPostAsync();
            Assert.Equal("ldap3.example.test", await HostAsync());
        }

        using (IServiceScope scope = _host.Scope(c => c.RunAsSystemInTenant(_seed.Tenant.Id)))
        {
            await EditOf(scope, "ldap3.example.test").OnPostDeleteAsync();
            Assert.False(await _host.ReadAsync(db => db.DirectoryConnections.AnyAsync(d => d.Id == _connectionId)));
        }
    }

    [DbFact]
    public async Task Every_change_of_a_directory_leaves_a_line_in_the_log_of_the_company()
    {
        async Task ActAsync(long id, string name, Func<EditModel, Task<IActionResult>> act)
        {
            using IServiceScope scope = _host.ScopeAs(_seed.Bob, [.. Permissions.All]);
            EditModel page = EditOf(scope, "ldap2.example.test");
            (page.Id, page.Input.Name) = (id, name);
            Assert.Equal("Index", Assert.IsType<RedirectToPageResult>(await act(page)).PageName);
        }

        await ActAsync(0, "Branch", p => p.OnPostAsync());
        long branch = await _host.ReadAsync(db => db.DirectoryConnections.Where(d => d.Name == "Branch").Select(d => d.Id).SingleAsync());
        await ActAsync(branch, "Branch office", p => p.OnPostAsync());
        await ActAsync(branch, "Branch office", p => p.OnPostDeleteAsync());

        List<ActivityLog> lines = await _host.ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters().AsNoTracking().Where(a => a.Message.StartsWith("The directory ")).OrderBy(a => a.Id).ToListAsync());
        Assert.Equal(["The directory 'Branch' was created.", "The directory 'Branch office' was changed.", "The directory 'Branch office' was deleted."], lines.Select(a => a.Message));
        Assert.All(lines, a => Assert.Equal((_seed.Tenant.Id, _seed.Bob.Id, ActivityCategory.Admin), (a.TenantId, a.UserId, a.Category)));
    }

    [DbFact]
    public async Task After_a_move_to_a_new_directory_server_everybody_is_still_the_same_person()
    {
        DirectoryEntry old = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        User fry = (await UserAsync("fry"))!;
        _directory.Remove(old);
        _directory.AddPerson("fry", "Fry, Philip", "fry@example.test");   // another place in the tree and another id
        Assert.Equal(1, (await SyncAsync()).Blocked);

        using (IServiceScope scope = _host.ScopeAs(_seed.Bob, Permissions.DirectoriesManage))
        {
            await EditOf(scope, "ldap2.example.test").OnPostAsync();
        }

        DirectorySyncResult result = await SyncAsync();
        Assert.Equal((0, 1), (result.Blocked, result.UnblockedAgain));
        User now = (await SignInAsync("fry", "fry")).User!;
        Assert.Equal(fry.Id, now.Id);
        Assert.NotNull(now.DirectoryUid);
        Assert.NotEqual(fry.DirectoryUid, now.DirectoryUid);
    }

    // ---- working in another company -------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Somebody_of_a_directory_confirms_the_password_while_another_company_is_open()
    {
        DirectoryEntry entry = _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        long id = (await UserAsync("fry"))!.Id;
        long other = await AddCompanyAsync("Company B");
        entry = Change(entry, "fry", "Philip J. Fry", "fry@example.test", "+49 7");

        using (IServiceScope scope = _host.Scope(c => c.RunAs(id, other)))
        {
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            var signIn = scope.ServiceProvider.GetRequiredService<SignInService>();
            User fry = await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == id);

            Assert.Equal(SignInService.WrongPasswordMessage, await signIn.ConfirmPasswordAsync(fry, "wrong", "192.0.2.5"));
            Assert.Null(await signIn.ConfirmPasswordAsync(fry, "fry", "192.0.2.5"));

            // written at home, and what is open here can still be saved
            Assert.Equal(("Philip J. Fry", "+49 7"), (fry.DisplayName, fry.Phone));
            db.Domains.Add(DomainService.New(other, "example.net", confirmed: false));
            await db.SaveChangesAsync();
        }

        Assert.Equal("+49 7", (await UserAsync("fry"))!.Phone);

        // Somebody who holds the lock of the names meanwhile does not wait for themselves; the next sign-in takes it over.
        Change(entry, "fry", "Philip Fry", "fry@example.test", "+49 8");
        using (IServiceScope scope = _host.Scope(c => c.RunAs(id, other)))
        {
            User fry = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.IgnoreQueryFilters().SingleAsync(u => u.Id == id);
            await using IDbContextTransaction? own = await scope.ServiceProvider.GetRequiredService<AccountNames>().BeginAsync();
            Assert.Null(await scope.ServiceProvider.GetRequiredService<SignInService>().ConfirmPasswordAsync(fry, "fry", "192.0.2.5").WaitAsync(TimeSpan.FromSeconds(30)));
        }

        Assert.Equal("+49 7", (await UserAsync("fry"))!.Phone);
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        Assert.Equal("+49 8", (await UserAsync("fry"))!.Phone);
    }

    // ---- guessing ------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Five_wrong_passwords_for_somebody_who_is_no_user_yet_end_the_questions_to_the_directory()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        _directory.AddPerson("leela", "Turanga Leela", "leela@example.test");
        for (int i = 0; i < DirectoryAttemptLimiter.MaxWrongPasswords; i++)
        {
            Assert.False((await SignInAsync("fry", "wrong" + i)).Succeeded);
        }

        // the sixth: even the right password is not asked about (the lockout of the directory would count it)
        int binds = _directory.Binds;
        Assert.False((await SignInAsync("fry", "fry")).Succeeded);
        Assert.Equal(binds, _directory.Binds);
        Assert.Null(await UserAsync("fry"));

        // another person is not affected, and the window moves on
        Assert.True((await SignInAsync("leela", "leela")).Succeeded);
        _clock.Advance(DirectoryAttemptLimiter.Window + TimeSpan.FromSeconds(1));
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
    }

    [DbFact]
    public async Task Wrong_passwords_count_for_the_person_of_the_directory_whichever_of_their_names_is_typed()
    {
        string[] logins = Enumerable.Range(1, 8).Select(i => "fry" + i).ToArray();
        AddPersonWithLogins("Philip Fry", "fry", logins);
        foreach (string login in logins)
        {
            Assert.False((await SignInAsync(login, "wrong")).Succeeded);
        }

        Assert.Equal(DirectoryAttemptLimiter.MaxWrongPasswords, _directory.Binds);   // the lockout of the directory counts per person
        Assert.False((await SignInAsync("fry8", "fry")).Succeeded);
        _clock.Advance(DirectoryAttemptLimiter.Window + TimeSpan.FromSeconds(1));
        Assert.True((await SignInAsync("fry8", "fry")).Succeeded);
    }

    [DbTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Wrong_passwords_at_the_same_time_do_not_lock_somebody_out_of_the_directory(bool hasAccount)
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        if (hasAccount)
        {
            Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        }

        _directory.CheckTime = TimeSpan.FromMilliseconds(20);
        int before = _directory.Binds;
        SignInOutcome[] outcomes = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => SignInAsync("fry", "wrong" + i)));

        Assert.All(outcomes, outcome => Assert.False(outcome.Succeeded));
        Assert.Equal(DirectoryAttemptLimiter.MaxWrongPasswords, _directory.Binds - before);
    }

    [DbFact]
    public async Task Somebody_with_an_account_is_locked_for_as_long_as_the_directory_must_not_be_asked()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        int before = _directory.Binds;
        for (int i = 0; i < DirectoryAttemptLimiter.MaxWrongPasswords; i++)
        {
            Assert.False((await SignInAsync("fry", "wrong")).Succeeded);
        }

        // The lockout of the others is over sooner. Five more tries then would be ten within the time a directory counts.
        Assert.True((await UserAsync("fry"))!.LockedUntilDate > DateTime.UtcNow + DirectoryAttemptLimiter.Window - TimeSpan.FromMinutes(1));
        await _host.WriteAsync(async db => await db.Users.IgnoreQueryFilters().Where(u => u.Username == "fry").ExecuteUpdateAsync(set => set.SetProperty(u => u.LockedUntilDate, (DateTime?)null)));
        Assert.False((await SignInAsync("fry", "wrong")).Succeeded);
        Assert.Equal(DirectoryAttemptLimiter.MaxWrongPasswords, _directory.Binds - before);

        _clock.Advance(DirectoryAttemptLimiter.Window + TimeSpan.FromSeconds(1));
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
    }

    [DbFact]
    public async Task A_client_that_goes_through_the_names_is_kept_away_from_the_directory()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        for (int i = 0; i < DirectoryAttemptLimiter.MaxFailuresPerClient; i++)
        {
            Assert.False((await SignInAsync("nobody" + i, "x-" + i, ip: "192.0.2.99")).Succeeded);
        }

        int searches = _directory.Searches;
        Assert.False((await SignInAsync("fry", "fry", ip: "192.0.2.99")).Succeeded);
        Assert.Equal(searches, _directory.Searches);                                  // not even a search
        Assert.True((await SignInAsync("fry", "fry", ip: "192.0.2.100")).Succeeded);   // somebody else behind another address is fine
    }

    [DbFact]
    public async Task What_is_not_the_fault_of_the_client_is_not_counted()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");

        _directory.Down = true;
        for (int i = 0; i < DirectoryAttemptLimiter.MaxFailuresPerClient + 5; i++)
        {
            Assert.False((await SignInAsync("fry", "fry", ip: "192.0.2.50")).Succeeded);   // nobody can ask
        }

        for (int i = 0; i < DirectoryAttemptLimiter.MaxWrongPasswords + 5; i++)
        {
            Assert.False((await SignInAsync("fry", "", ip: "192.0.2.50")).Succeeded);   // no password at all: nothing that could lock anybody
        }

        _directory.Down = false;
        Assert.True((await SignInAsync("fry", "fry", ip: "192.0.2.50")).Succeeded);
    }

    [DbFact]
    public async Task A_person_who_signed_in_starts_with_a_clean_sheet()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        for (int i = 0; i < DirectoryAttemptLimiter.MaxWrongPasswords - 1; i++)
        {
            Assert.False((await SignInAsync("fry", "wrong" + i)).Succeeded);
        }

        Assert.True((await SignInAsync("fry", "fry")).Succeeded);   // a user now: the lockout of the users counts from here, from zero
        for (int i = 0; i < DirectoryAttemptLimiter.MaxWrongPasswords - 1; i++)
        {
            Assert.False((await SignInAsync("fry", "wrong" + i)).Succeeded);
        }

        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
    }

    // ---- the comparison in the background ------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_comparison_says_whether_it_worked()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);

        await SyncAsync();
        DirectoryConnection ok = await _host.ReadAsync(db => db.DirectoryConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync());
        Assert.True(ok.LastSyncOk);
        Assert.NotNull(ok.LastSyncDate);

        _directory.Down = true;
        await SyncAsync();
        DirectoryConnection failed = await _host.ReadAsync(db => db.DirectoryConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync());
        Assert.False(failed.LastSyncOk);
        Assert.StartsWith("Not compared", failed.LastSyncMessage);
    }

    [DbFact]
    public async Task The_service_compares_only_the_directories_that_are_due()
    {
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        Assert.True((await SignInAsync("fry", "fry")).Succeeded);
        _directory.Remove(_directory.Entries.Single(e => e.First("uid") == "fry"));
        var service = new DirectorySyncService(_host.Services.GetRequiredService<IServiceScopeFactory>(), _host.Config, NullLogger<DirectorySyncService>.Instance);

        // compared a minute ago: not due (the interval is an hour)
        await _host.WriteAsync(async db => (await db.DirectoryConnections.IgnoreQueryFilters().SingleAsync()).LastSyncDate = DateTime.UtcNow.AddMinutes(-1));
        await service.RunDueAsync(CancellationToken.None);
        Assert.Null((await UserAsync("fry"))!.DirectoryDisabledDate);

        // compared two hours ago: due, and the person who is gone is blocked
        await _host.WriteAsync(async db => (await db.DirectoryConnections.IgnoreQueryFilters().SingleAsync()).LastSyncDate = DateTime.UtcNow.AddHours(-2));
        await service.RunDueAsync(CancellationToken.None);
        Assert.NotNull((await UserAsync("fry"))!.DirectoryDisabledDate);

        // never compared: due too; one that is switched off is left alone
        await _host.WriteAsync(async db =>
        {
            DirectoryConnection dir = await db.DirectoryConnections.IgnoreQueryFilters().SingleAsync();
            dir.LastSyncDate = null;
            dir.IsActive = false;
        });
        _directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        await _host.WriteAsync(async db => (await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Username == "fry")).DirectoryDisabledDate = null);
        await service.RunDueAsync(CancellationToken.None);
        Assert.Null((await UserAsync("fry"))!.DirectoryDisabledDate);
        Assert.Null((await _host.ReadAsync(db => db.DirectoryConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync())).LastSyncDate);
    }
}

/// <summary>What the pages of the directories show to the administrator of a company (the whole app in memory, a directory in memory).</summary>
[Collection(PlatformWebCollection.Name)]
public sealed class DirectoryPagesTests(PlatformFactory site) : IClassFixture<PlatformFactory>
{
    [DbFact]
    public async Task The_pages_offer_what_the_administrator_of_the_company_may_do()
    {
        var directory = new FakeDirectory();
        using WebApplicationFactory<Program> app = site.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IDirectoryClientFactory>(directory)));
        directory.AddPerson("jdoe", "Jana Doe", "jana@example.test");
        directory.AddPerson("fry", "Philip Fry", "fry@example.test");
        directory.AddPerson("pat", "Pat Smith", "pat@example.test");
        long id;
        using (IServiceScope scope = app.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            User admin = await db.Users.SingleAsync(u => u.IsSystemAdmin);
            db.Users.Add(new User { TenantId = admin.TenantId, Username = "pat", DisplayName = "Pat Smith", PasswordHash = "x" });
            var dir = new DirectoryConnection { TenantId = admin.TenantId, Name = "Office directory", Host = "ldap.example.test", BaseDn = FakeDirectory.People, LoginAttribute = "uid", DisplayNameAttribute = "cn", EmailAttribute = "mail" };
            db.DirectoryConnections.Add(dir);
            await db.SaveChangesAsync();
            id = dir.Id;

            long role = await db.Roles.Where(r => r.TenantId == admin.TenantId && r.Name == TenantService.AdministratorRoleName).Select(r => r.Id).SingleAsync();
            (User? chef, string? error) = await scope.ServiceProvider.GetRequiredService<UserService>().CreateAsync(
                new UserInput { Username = "chef", Email = "jana@example.test", DisplayName = "Company administrator", Password = PlatformFactory.AdminPassword, RoleIds = [role], CreateMailbox = false }, admin.TenantId);
            Assert.Null(error);
            Assert.NotNull(chef);
        }

        HttpClient browser = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        HttpResponseMessage signedIn = await SignIn.PostAsync(browser, "/Account/Login", "/Account/Login", new Dictionary<string, string> { ["Input.LoginName"] = "chef", ["Input.Password"] = PlatformFactory.AdminPassword });
        Assert.Equal(HttpStatusCode.Redirect, signedIn.StatusCode);

        string import = await browser.GetStringAsync($"/Admin/Directories/Import?id={id}");
        Assert.Single(Regex.Matches(import, "There is already a person with this address"));   // Jana, not Fry

        // the name of the person here stands beside it when it is another one than in the directory
        string text = PageDriver.TextOf(import);
        Assert.Contains("Company administrator – There is already a person with this address.", text);
        Assert.Contains("Pat Smith pat@example.test pat Has a password here", text);
        Assert.Single(Regex.Matches(text, "Pat Smith"));
        Assert.Contains("same username or address", import);

        string edit = await browser.GetStringAsync($"/Admin/Directories/Edit?id={id}");
        Assert.DoesNotContain("directory-of-the-platform", edit);
        Assert.Contains("handler=Delete", edit);

        // From now on it signs in a platform administrator: comparing and importing stay, changing is over.
        using (IServiceScope scope = app.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
            await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.Where(u => u.IsSystemAdmin).ExecuteUpdateAsync(set => set.SetProperty(u => u.DirectoryId, id));
        }

        edit = await browser.GetStringAsync($"/Admin/Directories/Edit?id={id}");
        Assert.Contains("directory-of-the-platform", edit);
        Assert.Contains("handler=Compare", edit);
        Assert.DoesNotContain("handler=Delete", edit);
        Assert.DoesNotContain("handler=Test", edit);
    }

    [DbFact]
    public async Task What_a_directory_answers_is_said_in_the_language_of_the_page()
    {
        var directory = new FakeDirectory();
        using WebApplicationFactory<Program> app = site.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IDirectoryClientFactory>(directory)));
        long id;
        using (IServiceScope scope = app.Services.CreateScope())
        {
            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            Tenant company = (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Works", null)).Tenant!;
            var dir = new DirectoryConnection { TenantId = company.Id, Name = "Works", Host = "ldap.works.test", BaseDn = FakeDirectory.People, LoginAttribute = "uid", DisplayNameAttribute = "cn", EmailAttribute = "mail" };
            db.DirectoryConnections.Add(dir);
            await db.SaveChangesAsync();
            id = dir.Id;
            db.Users.Add(new User { TenantId = company.Id, Username = "gone", DisplayName = "Gone", DirectoryId = id, DirectoryDn = "uid=gone," + FakeDirectory.People });
            await db.SaveChangesAsync();

            long role = await db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == company.Id && r.Name == TenantService.AdministratorRoleName).Select(r => r.Id).SingleAsync();
            Assert.Null((await scope.ServiceProvider.GetRequiredService<UserService>().CreateAsync(
                new UserInput { Username = "clerk", DisplayName = "Clerk", Password = PlatformFactory.AdminPassword, RoleIds = [role], CreateMailbox = false }, company.Id)).Error);
        }

        HttpClient browser = app.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false, HandleCookies = true });
        browser.DefaultRequestHeaders.TryAddWithoutValidation("Accept-Language", "de-DE");
        await SignIn.PostAsync(browser, "/Account/Login", "/Account/Login", new Dictionary<string, string> { ["Input.LoginName"] = "clerk", ["Input.Password"] = PlatformFactory.AdminPassword });
        string page = $"/Admin/Directories/Edit?id={id}";
        async Task<string> CompareAsync() => WebUtility.HtmlDecode(await (await SignIn.PostAsync(browser, page, page + "&handler=Compare", [])).Content.ReadAsStringAsync());

        Assert.Contains("Abgeglichene Personen: 1. Aktualisiert: 0. Gesperrt: 1. Wieder zugelassen: 0. gone kann sich nicht mehr anmelden.", await CompareAsync());
        directory.Down = true;
        Assert.Contains("Der Abgleich hat nicht geklappt: ldap.works.test ist nicht erreichbar (Connection refused).", await CompareAsync());
        Assert.Contains("ldap.works.test ist nicht erreichbar (Connection refused).", WebUtility.HtmlDecode(await browser.GetStringAsync($"/Admin/Directories/Import?id={id}")));
        foreach (string address in new[] { page, "/Admin/Directories" })
        {
            string html = await browser.GetStringAsync(address);
            Assert.Contains("Der Abgleich hat nicht geklappt", html);
            Assert.DoesNotContain("Not compared", html);
        }

        // from the list as well, and what is gone meanwhile is said there, not on an empty page
        async Task<string> CompareInListAsync(long directory)
        {
            await SignIn.PostAsync(browser, "/Admin/Directories", "/Admin/Directories?handler=Compare", new() { ["id"] = directory.ToString() });
            return WebUtility.HtmlDecode(await browser.GetStringAsync("/Admin/Directories"));
        }

        Assert.Contains("Der Abgleich hat nicht geklappt: ldap.works.test ist nicht erreichbar (Connection refused).", await CompareInListAsync(id));
        Assert.DoesNotContain("Not compared", await CompareInListAsync(id));
        Assert.Contains("Diesen Eintrag gibt es nicht mehr.", await CompareInListAsync(id + 1000));
    }
}

/// <summary>The limits against guessing at a directory, without a database.</summary>
public class DirectoryAttemptLimiterTests
{
    private readonly TestClock _clock = new();

    [Fact]
    public void A_login_is_blocked_after_five_wrong_passwords_and_the_window_moves_on()
    {
        var limiter = new DirectoryAttemptLimiter(_clock);
        for (int i = 0; i < 4; i++)
        {
            limiter.RecordWrongPassword("Fry", "10.0.0.1");
        }

        Assert.False(limiter.IsBlocked("fry", "10.0.0.1"));
        limiter.RecordWrongPassword("FRY", "10.0.0.1");
        Assert.True(limiter.IsBlocked("fry", "10.0.0.1"));      // the name counts without regard to case
        Assert.False(limiter.IsBlocked("leela", "10.0.0.1"));   // another name is free

        _clock.Advance(DirectoryAttemptLimiter.Window - TimeSpan.FromSeconds(1));
        Assert.True(limiter.IsBlocked("fry", "10.0.0.1"));
        _clock.Advance(TimeSpan.FromSeconds(2));
        Assert.False(limiter.IsBlocked("fry", "10.0.0.1"));
    }

    [Fact]
    public void A_success_forgets_the_wrong_passwords_of_that_login_only()
    {
        var limiter = new DirectoryAttemptLimiter(_clock);
        for (int i = 0; i < 5; i++)
        {
            limiter.RecordWrongPassword("fry", null);
            limiter.RecordWrongPassword("leela", null);
        }

        limiter.Forget("fry");

        Assert.False(limiter.IsBlocked("fry", null));
        Assert.True(limiter.IsBlocked("leela", null));
    }

    [Fact]
    public void A_client_is_blocked_by_its_failures_over_all_names_and_nobody_else_is()
    {
        var limiter = new DirectoryAttemptLimiter(_clock);
        for (int i = 0; i < DirectoryAttemptLimiter.MaxFailuresPerClient - 1; i++)
        {
            limiter.RecordUnknown("10.0.0.1");
        }

        Assert.False(limiter.IsBlocked("anybody", "10.0.0.1"));
        limiter.RecordUnknown("10.0.0.1");
        Assert.True(limiter.IsBlocked("anybody", "10.0.0.1"));
        Assert.False(limiter.IsBlocked("anybody", "10.0.0.2"));
        Assert.False(limiter.IsBlocked("anybody", null));   // callers without an address (the system itself) are never limited by one
    }

    [Fact]
    public void Many_clients_and_names_do_not_pile_up()
    {
        var limiter = new DirectoryAttemptLimiter(_clock);
        for (int i = 0; i < 2000; i++)
        {
            limiter.RecordWrongPassword("name" + i, "10.1." + (i / 250) + "." + (i % 250));
        }

        _clock.Advance(DirectoryAttemptLimiter.Window + TimeSpan.FromMinutes(1));
        for (int i = 0; i < 600; i++)
        {
            limiter.RecordUnknown("10.9.9." + (i % 250));   // the pruning runs every few hundred operations
        }

        Assert.False(limiter.IsBlocked("name1", "10.1.0.1"));
    }
}
