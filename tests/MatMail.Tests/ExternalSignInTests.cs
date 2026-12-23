using System.Security.Claims;
using MatMail.Data;
using MatMail.Messaging;
using MatMail.Platform;
using MatMail.Services;
using MatMail.Tests.Support;
using MatMail.Versioning;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// How a person signed in by MatIdentity becomes a local user (<see cref="ExternalSignInService"/>): by <c>sub</c>, else – when one user has the
/// address – that account only after its own sign-in (<see cref="ExternalSignInService.LinkAsync"/>), else a new one; the claim <c>role</c>; and
/// that IMAP and SMTP keep signing the user in exactly as before. The pages around the link: <c>PendingLinkTests</c>.
/// </summary>
public sealed class ExternalSignInTests : IAsyncLifetime
{
    private const string Password = "Test-Passw0rd!";

    private TestHost _host = null!;
    private Seed _seed = null!;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync(configureServices: services => services.AddSingleton(new MatAccess(new MatPlatformOptions(MailPlatform.Describe))));
        _seed = await _host.SeedAsync();
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    private async Task<ExternalSignInResult> SignInAsync(string subject, string? email, string? name = null, string? preferred = null, string? role = null, bool confirmed = true)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<ExternalSignInService>()
            .SignInAsync(new ExternalPerson(subject, email, name, preferred, role, confirmed));
    }

    private async Task<ExternalSignInResult> LinkAsync(long userId, string subject, string? role = null, string? email = null, bool confirmed = true, IServiceScope? scope = null)
    {
        using IServiceScope own = scope ?? _host.Scope();
        return await own.ServiceProvider.GetRequiredService<ExternalSignInService>()
            .LinkAsync(userId, new ExternalPerson(subject, email, null, null, role, confirmed));
    }

    private async Task<int> CountUsersAsync()
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.IgnoreQueryFilters().CountAsync();
    }

    private async Task<User> LoadAsync(long userId)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.IgnoreQueryFilters().AsNoTracking().SingleAsync(u => u.Id == userId);
    }

    private async Task<string[]> RoleNamesAsync(long userId)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().UserRoles
            .Where(r => r.UserId == userId)
            .Select(r => r.Role!.Name)
            .OrderBy(n => n)
            .ToArrayAsync();
    }

    private async Task<MailUser?> ProtocolLoginAsync(string login, string secret)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<MailAccessService>().AuthenticateAsync(login, secret, "127.0.0.1");
    }

    [DbFact]
    public async Task A_new_person_becomes_a_user_of_the_only_company_and_is_found_again_by_sub()
    {
        ExternalSignInResult first = await SignInAsync("sub-1", "Nora@Elsewhere.Example", "Nora Neu", "nora");

        Assert.True(first.Succeeded, first.Error);
        User nora = await LoadAsync(first.User!.Id);
        Assert.Equal("sub-1", nora.ExternalSubject);
        Assert.Equal("nora@elsewhere.example", nora.Email);
        Assert.NotNull(nora.EmailConfirmedDate);
        Assert.Null(nora.Username);
        Assert.Null(nora.ContactEmail);
        Assert.Equal("Nora Neu", nora.DisplayName);
        Assert.Equal(_seed.Tenant.Id, nora.TenantId);
        Assert.False(nora.IsSystemAdmin);
        Assert.Equal([TenantService.UserRoleName], await RoleNamesAsync(nora.Id));
        Assert.Equal(string.Empty, nora.PasswordHash);
        Assert.False(await _host.ReadAsync(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.OwnerUserId == nora.Id)));

        // There is no password to guess, not even an empty one: neither the page nor the mail protocols let anybody in.
        Assert.Null(await ProtocolLoginAsync("nora@elsewhere.example", Password));
        Assert.Null(await ProtocolLoginAsync("nora@elsewhere.example", string.Empty));
        Assert.False((await _host.SignInAsync("nora@elsewhere.example", string.Empty, SignInPurpose.Web)).Succeeded);

        ExternalSignInResult again = await SignInAsync("sub-1", "changed@elsewhere.example", "Nora");
        Assert.Equal(nora.Id, again.User!.Id);
    }

    [DbFact]
    public async Task Without_a_confirmed_address_nobody_new_comes_in()
    {
        int before = await CountUsersAsync();

        // The preferred user name is a word somebody has chosen: it neither finds alice nor names somebody new.
        Assert.Equal(ExternalRefusal.NoAddress, (await SignInAsync("sub-a", null, null, "alice")).Refusal);
        Assert.Equal(ExternalRefusal.NoAddress, (await SignInAsync("sub-a", "no address", null, "alice")).Refusal);
        Assert.Equal(ExternalRefusal.NoAddress, (await SignInAsync("sub-a", "*@elsewhere.example", null, "alice")).Refusal);
        Assert.Equal(ExternalRefusal.Unconfirmed, (await SignInAsync("sub-a", "ada@elsewhere.example", null, "ada", confirmed: false)).Refusal);
        Assert.Equal(before, await CountUsersAsync());

        // Once it is confirmed they do; from then on they are known, whatever their address is.
        ExternalSignInResult ada = await SignInAsync("sub-a", "ada@elsewhere.example", null, "ada");
        Assert.Equal("ada", (await LoadAsync(ada.User!.Id)).DisplayName);
        Assert.Equal(ada.User.Id, (await SignInAsync("sub-a", null, confirmed: false)).User!.Id);
    }

    [DbFact]
    public async Task The_owner_of_the_address_is_not_entered_by_it_but_linked_after_its_own_sign_in_and_keeps_its_mail_programs()
    {
        string hashBefore = (await LoadAsync(_seed.Alice.Id)).PasswordHash;
        int usersBefore = await CountUsersAsync();

        // The address proves nothing (anybody may have typed it into their own profile): no user, no link, no new user, no error.
        ExternalSignInResult result = await SignInAsync("sub-alice", $"ALICE@{TestHost.Domain}", "Alice Example", null, "tenant-admin");
        Assert.False(result.Succeeded);
        Assert.Null(result.Error);
        Assert.Equal(_seed.Alice.Id, result.LinkTo!.Id);
        Assert.Null((await LoadAsync(_seed.Alice.Id)).ExternalSubject);
        Assert.Equal(usersBefore, await CountUsersAsync());

        // After the account's own sign-in (the pages call this): linked, the role claim followed, nothing else changed.
        ExternalSignInResult linked = await LinkAsync(_seed.Alice.Id, "sub-alice", "tenant-admin");
        Assert.True(linked.Succeeded, linked.Error);
        User alice = await LoadAsync(_seed.Alice.Id);
        Assert.Equal("sub-alice", alice.ExternalSubject);
        Assert.Equal("alice", alice.Username);
        Assert.Equal("Alice", alice.DisplayName);
        Assert.Equal(hashBefore, alice.PasswordHash);
        Assert.Contains(TenantService.AdministratorRoleName, await RoleNamesAsync(alice.Id));

        // From now on MatIdentity signs the person in to it.
        ExternalSignInResult again = await SignInAsync("sub-alice", $"alice@{TestHost.Domain}");
        Assert.True(again.Succeeded, again.Error);
        Assert.Equal(_seed.Alice.Id, again.User!.Id);

        // A linked account is not linked again, and a subject belongs to one account only.
        Assert.False((await LinkAsync(_seed.Alice.Id, "sub-someone-else")).Succeeded);
        Assert.False((await LinkAsync(_seed.Bob.Id, "sub-alice")).Succeeded);
        Assert.Null((await LoadAsync(_seed.Bob.Id)).ExternalSubject);

        // IMAP and SMTP: the login name and the address with the password, as before.
        Assert.NotNull(await ProtocolLoginAsync("alice", Password));
        Assert.NotNull(await ProtocolLoginAsync($"alice@{TestHost.Domain}", Password));
    }

    [DbFact]
    public async Task An_address_of_two_users_or_of_another_person_is_refused()
    {
        // The confirmed e-mail of one and the mailbox of the other. MatMail does not let that happen; a database from before may have it.
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).SetEmail($"alice@{TestHost.Domain}", DateTime.UtcNow));

        ExternalSignInResult twoUsers = await SignInAsync("sub-x", $"alice@{TestHost.Domain}");
        Assert.False(twoUsers.Succeeded);
        Assert.Equal(ExternalRefusal.Several, twoUsers.Refusal);
        Assert.NotNull(twoUsers.Error);
        Assert.Null(twoUsers.LinkTo);
        Assert.Null((await LoadAsync(_seed.Alice.Id)).ExternalSubject);
        Assert.Null((await LoadAsync(_seed.Bob.Id)).ExternalSubject);

        Assert.Equal(_seed.Bob.Id, (await SignInAsync("sub-bob", $"bob@{TestHost.Domain}")).LinkTo!.Id);
        Assert.True((await LinkAsync(_seed.Bob.Id, "sub-bob")).Succeeded);
        ExternalSignInResult taken = await SignInAsync("sub-other", $"bob@{TestHost.Domain}");
        Assert.False(taken.Succeeded);
        Assert.Equal(ExternalRefusal.Taken, taken.Refusal);
        Assert.NotNull(taken.Error);
        Assert.Null(taken.LinkTo);
        Assert.Equal("sub-bob", (await LoadAsync(_seed.Bob.Id)).ExternalSubject);
    }

    [DbFact]
    public async Task Somebody_whose_address_is_only_the_contact_address_of_their_account_gets_no_second_one()
    {
        const string address = "jana@mail.example";
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).ContactEmail = " Jana@Mail.example");
        int before = await CountUsersAsync();

        // anybody may write any address into their contact address: it links nothing, and it is no reason for a second account either
        ExternalSignInResult refused = await SignInAsync("sub-jana", address, "Jana");
        Assert.Equal(ExternalRefusal.Exists, refused.Refusal);
        Assert.Null(refused.LinkTo);
        Assert.Equal(before, await CountUsersAsync());

        // the administrator of the company reads whose profile it stands in, and can take it away
        ActivityLog line = await _host.ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters().AsNoTracking().SingleAsync(a => a.Message.Contains(address)));
        Assert.Equal(_seed.Tenant.Id, line.TenantId);
        Assert.Contains("'alice'", line.Message);

        // after their own sign-in they connect it in the profile, and it is the one account from then on
        Assert.True((await LinkAsync(_seed.Alice.Id, "sub-jana", email: address)).Succeeded);
        Assert.Equal(_seed.Alice.Id, (await SignInAsync("sub-jana", address)).User!.Id);

        // the account is connected with somebody: whoever else has the address now is somebody else
        Assert.NotEqual(_seed.Alice.Id, (await SignInAsync("sub-other", address)).User!.Id);
    }

    [DbFact]
    public async Task A_contact_address_in_another_company_keeps_nobody_out()
    {
        Tenant other = await CreateCompanyAsync("Other");
        Task SendNewPeopleAsync(string to) => _host.WriteAsync(db => SystemSettings.SetAsync(db, SystemSettings.NewPeopleTenant, to));
        await _host.WriteAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).ContactEmail = "nora@mail.example";
            (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).ContactEmail = "bert@mail.example";
        });

        await SendNewPeopleAsync(other.Id.ToString());
        ExternalSignInResult nora = await SignInAsync("sub-nora", "nora@mail.example", "Nora");
        Assert.Equal(other.Id, nora.User!.TenantId);

        // nobody new comes in: they are told what is true, and nothing that is not
        await SendNewPeopleAsync("0");
        Assert.Equal(ExternalRefusal.Exists, (await SignInAsync("sub-bert", "bert@mail.example")).Refusal);
        Assert.Equal(ExternalRefusal.NoCompany, (await SignInAsync("sub-new", "new@mail.example")).Refusal);
    }

    /// <summary>People of the time before: connected, with an address nobody had asked about.</summary>
    [DbFact]
    public async Task Every_sign_in_through_MatIdentity_confirms_the_same_address_and_no_other_one()
    {
        const string address = "alice@elsewhere.example";
        Tenant other = await CreateCompanyAsync("Other");
        await _host.WriteAsync(async db =>
        {
            User alice = await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id);
            alice.ExternalSubject = "sub-alice";
            alice.SetEmail(address, null);
            db.TenantInvitations.Add(new TenantInvitation { TenantId = other.Id, Identifier = address, ExpiresDate = DateTime.UtcNow.AddDays(7) });
        });
        Task<int> OffersAsync() => _host.ReadAsync(async db => await MembershipService.CountOffersAsync(db, await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == _seed.Alice.Id)));

        await SignInAsync("sub-alice", address, confirmed: false);
        await SignInAsync("sub-alice", "somebody@elsewhere.example");
        await SignInAsync("sub-alice", null);
        Assert.Null((await LoadAsync(_seed.Alice.Id)).EmailConfirmedDate);
        Assert.Equal(0, await OffersAsync());

        ExternalSignInResult result = await SignInAsync("sub-alice", " Alice@Elsewhere.example");
        Assert.NotNull(result.User!.EmailConfirmedDate);
        DateTime? confirmed = (await LoadAsync(_seed.Alice.Id)).EmailConfirmedDate;
        Assert.NotNull(confirmed);
        Assert.Equal(1, await OffersAsync());

        await SignInAsync("sub-alice", address);
        Assert.Equal(confirmed, (await LoadAsync(_seed.Alice.Id)).EmailConfirmedDate);
    }

    [DbFact]
    public async Task An_account_without_a_password_of_its_own_cannot_be_linked_by_anybody()
    {
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).PasswordHash = string.Empty);

        ExternalSignInResult result = await SignInAsync("sub-bob", $"bob@{TestHost.Domain}");

        Assert.Equal(ExternalRefusal.NoPassword, result.Refusal);
        Assert.Null(result.LinkTo);
        Assert.Null((await LoadAsync(_seed.Bob.Id)).ExternalSubject);
    }

    [DbFact]
    public async Task Linking_works_from_another_company_and_confirms_the_same_address_only()
    {
        Tenant other = await CreateCompanyAsync("Other");
        await _host.WriteAsync(async db =>
        {
            (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).SetEmail("alice@elsewhere.example", null);
            (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).SetEmail("bob@elsewhere.example", null);
        });

        // Both are signed in with the other company open: the account is written all the same.
        IServiceScope InOther(User user) => _host.Scope(c => c.RunAs(user.Id, other.Id, false, [Permissions.MailUse]));
        Assert.True((await LinkAsync(_seed.Alice.Id, "sub-alice", "tenant-admin", "Alice@Elsewhere.example", scope: InOther(_seed.Alice))).Succeeded);
        Assert.True((await LinkAsync(_seed.Bob.Id, "sub-bob", null, "robert@elsewhere.example", scope: InOther(_seed.Bob))).Succeeded);

        User alice = await LoadAsync(_seed.Alice.Id), bob = await LoadAsync(_seed.Bob.Id);
        Assert.Equal(("sub-alice", "sub-bob"), (alice.ExternalSubject, bob.ExternalSubject));
        Assert.NotNull(alice.EmailConfirmedDate);
        Assert.Contains(TenantService.AdministratorRoleName, await RoleNamesAsync(alice.Id));
        Assert.Equal("bob@elsewhere.example", bob.Email);
        Assert.Null(bob.EmailConfirmedDate);
    }

    [DbFact]
    public async Task The_role_claim_is_followed_at_every_sign_in_and_without_it_nothing_changes()
    {
        long id = (await SignInAsync("sub-r", "r@elsewhere.example", "R", null, "tenant-admin")).User!.Id;
        Assert.Equal([TenantService.AdministratorRoleName, TenantService.UserRoleName], await RoleNamesAsync(id));
        Assert.False((await LoadAsync(id)).IsSystemAdmin);

        await SignInAsync("sub-r", null, "R", null, "admin");
        Assert.True((await LoadAsync(id)).IsSystemAdmin);
        int lines = await RoleLinesAsync(id);
        Assert.Equal(2, lines);   // whoever runs the company can read what MatIdentity has done to its people

        await SignInAsync("sub-r", null, "R", null, null);
        await SignInAsync("sub-r", null, "R", null, "something-else");
        await SignInAsync("sub-r", null, "R", null, "admin");
        Assert.True((await LoadAsync(id)).IsSystemAdmin);
        Assert.Equal(lines, await RoleLinesAsync(id));

        // Demoted: the seed has no other system administrator, so the first "user" keeps it, a second administrator lets it go.
        await SignInAsync("sub-r", null, "R", null, "user");
        Assert.True((await LoadAsync(id)).IsSystemAdmin);
        Assert.Equal([TenantService.UserRoleName], await RoleNamesAsync(id));

        await SignInAsync("sub-second", "second@elsewhere.example", "Second", null, "admin");
        await SignInAsync("sub-r", null, "R", null, "user");
        Assert.False((await LoadAsync(id)).IsSystemAdmin);
        Assert.Equal([TenantService.UserRoleName], await RoleNamesAsync(id));
    }

    /// <summary>MatIdentity may have changed the role of both, and they come in at the same moment: each would still find the other one.</summary>
    [DbFact]
    public async Task Of_two_administrators_who_lose_the_platform_at_once_one_keeps_it()
    {
        long[] both = [(await SignInAsync("sub-1", "one@elsewhere.example", "One", null, "admin")).User!.Id, (await SignInAsync("sub-2", "two@elsewhere.example", "Two", null, "admin")).User!.Id];
        for (int round = 0; round < 5; round++)
        {
            await Task.WhenAll(SignInAsync("sub-1", null, "One", null, "user"), SignInAsync("sub-2", null, "Two", null, "user"));
            Assert.Equal(1, await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(u => both.Contains(u.Id) && u.IsSystemAdmin)));
            await _host.WriteAsync(db => db.Users.IgnoreQueryFilters().Where(u => both.Contains(u.Id)).ExecuteUpdateAsync(set => set.SetProperty(u => u.IsSystemAdmin, true)));
        }

        // one whom a directory has locked out cannot come in: they are not the other one
        await _host.WriteAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Id == both[1]).ExecuteUpdateAsync(set => set.SetProperty(u => u.DirectoryDisabledDate, DateTime.UtcNow)));
        await SignInAsync("sub-1", null, "One", null, "user");
        Assert.True((await LoadAsync(both[0])).IsSystemAdmin);
    }

    [DbFact]
    public async Task A_disabled_user_stays_out()
    {
        using (IServiceScope scope = _host.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            (await db.Users.SingleAsync(u => u.Id == _seed.Bob.Id)).IsActive = false;
            await db.SaveChangesAsync();
        }

        ExternalSignInResult result = await SignInAsync("sub-bob", $"bob@{TestHost.Domain}");
        Assert.False(result.Succeeded);
        Assert.Equal(ExternalRefusal.Disabled, result.Refusal);
        Assert.Null(result.LinkTo);
    }

    [DbFact]
    public async Task No_subject_is_refused()
    {
        Assert.Equal(ExternalRefusal.NotUsable, (await SignInAsync("  ", "x@elsewhere.example")).Refusal);
        Assert.Equal(ExternalRefusal.NotUsable, (await SignInAsync(new string('x', ExternalSignInService.MaxSubjectLength + 1), "x@elsewhere.example")).Refusal);
    }

    [DbFact]
    public async Task What_the_platform_remembers_of_somebody_goes_when_they_are_refused_or_deleted()
    {
        MatAccess access = _host.Services.GetRequiredService<MatAccess>();
        Task RememberAsync(string subject) => access.RememberAsync(new MatIdentityPerson(subject, null, null, null, "user", null, new ClaimsPrincipal()));

        await RememberAsync("sub-stranger");
        Assert.Equal(ExternalRefusal.Unconfirmed, (await SignInAsync("sub-stranger", "x@elsewhere.example", confirmed: false)).Refusal);
        Assert.Null(await access.GetAsync("sub-stranger"));

        await RememberAsync("sub-n");
        User nora = (await SignInAsync("sub-n", "nora@elsewhere.example")).User!;
        Assert.NotNull(await access.GetAsync("sub-n"));
        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<UserService>().DeleteAsync(nora.Id, deleteMailbox: false));
        }

        Assert.Null(await access.GetAsync("sub-n"));
    }

    [DbFact]
    public async Task The_log_says_what_happened_also_when_the_file_of_the_platform_cannot_be_read()
    {
        User nora = (await SignInAsync("sub-n", "nora@elsewhere.example", "Nora")).User!;
        Assert.True((await LinkAsync(_seed.Alice.Id, "sub-alice")).Succeeded);
        string folder = Path.Combine(Path.GetTempPath(), "matmail-people-" + Guid.NewGuid().ToString("N"));
        string file = Path.Combine(folder, MatBindingStore.Folder, "people.json");
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        await File.WriteAllTextAsync(file, "no list");
        try
        {
            var broken = new MatAccess(new MatPlatformOptions(MailPlatform.Describe) { DataDirectory = folder });
            using IServiceScope scope = _host.ScopeAs(_seed.Alice);
            await Assert.ThrowsAnyAsync<Exception>(() => ActivatorUtilities.CreateInstance<ExternalSignInService>(scope.ServiceProvider, broken).DisconnectAsync(_seed.Alice.Id, byAdministrator: false));
            await Assert.ThrowsAnyAsync<Exception>(() => ActivatorUtilities.CreateInstance<UserService>(scope.ServiceProvider, broken).DeleteAsync(nora.Id, deleteMailbox: false));
        }
        finally
        {
            Directory.Delete(folder, recursive: true);
        }

        Assert.Null((await LoadAsync(_seed.Alice.Id)).ExternalSubject);
        Assert.False(await _host.ReadAsync(db => db.Users.AnyAsync(u => u.Id == nora.Id)));
        Assert.Equal(1, await _host.ReadAsync(db => db.ActivityLogs.CountAsync(a => a.Message == "'alice' was disconnected from MatIdentity.")));
        Assert.Equal(1, await _host.ReadAsync(db => db.ActivityLogs.CountAsync(a => a.Message == "The person 'Nora' was deleted.")));
    }

    private Task<int> RoleLinesAsync(long userId)
        => _host.ReadAsync(db => db.ActivityLogs.IgnoreQueryFilters().CountAsync(a => a.UserId == userId && a.TenantId == _seed.Tenant.Id && a.Message.StartsWith("MatIdentity set the role of")));

    private async Task<Tenant> CreateCompanyAsync(string name)
    {
        using IServiceScope scope = _host.Scope();
        (Tenant? tenant, string? error) = await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync(name, null);
        Assert.Null(error);
        return tenant!;
    }
}
