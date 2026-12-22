using MatMail.Data;
using MatMail.Directories;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace MatMail.Tests;

/// <summary>
/// Which name belongs to whom (<see cref="AccountNames"/>) and how a person is found and checked by it at the sign-in. Company A (the seed:
/// alice, bob, info@) has the confirmed domain example.test, company B the confirmed example.org and unconfirmed.test, which nobody has confirmed.
/// </summary>
public class AccountNamesTests : IAsyncLifetime
{
    private const string Password = TwoFactorTestExtensions.Password;

    private readonly FakeDirectory _directory = new();
    private readonly TestClock _clock = new();
    private readonly CountingHasher _hasher = new();
    private TestHost _host = null!;
    private Seed _seed = null!;
    private long _a, _b;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync(configureServices: s =>
        {
            s.AddSingleton<IDirectoryClientFactory>(_directory);
            s.AddSingleton<TimeProvider>(_clock);
            s.AddSingleton<PasswordHasher<User>>(_hasher);
        });
        _seed = await _host.SeedAsync();
        _a = _seed.Tenant.Id;

        using IServiceScope scope = _host.Scope();
        (Tenant? tenant, string? error) = await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Company B", null);
        Assert.Null(error);
        _b = tenant!.Id;
        await _host.WriteAsync(async db =>
        {
            db.Domains.Add(new Domain { TenantId = _b, Name = "example.org", VerifiedDate = DateTime.UtcNow });
            db.Domains.Add(new Domain { TenantId = _b, Name = "unconfirmed.test" });
        });
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // ---- the sign-in -----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_name_is_looked_up_as_e_mail_username_own_mailbox_and_then_in_the_directory()
    {
        // Four people one name could mean. Nobody can get it like this; old data and a mistake of a writer could.
        const string name = "one@example.test";
        User eva = await PersonAsync(_a, "Eva", email: name, password: "Password-of-Eva");
        User uwe = await PersonAsync(_a, "Uwe", username: name, password: "Password-of-Uwe");
        User mia = await PersonAsync(_a, "Mia", username: "mia", password: "Password-of-Mia");
        await MailboxAsync(_a, mia.Id, name);
        await DirectoryAsync(_a);
        _directory.AddPerson(name, "Dora Directory", password: "Password-of-Dora");

        await SignsInAsync(name, "Password-of-Eva", eva.Id);
        await SignsInAsync(" ONE@Example.test ", "Password-of-Eva", eva.Id);
        Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync(name, "Password-of-Uwe", SignInPurpose.Web)).Status);

        await ChangeAsync(eva, u => { u.Username = "eva"; u.SetEmail(null, null); });
        await SignsInAsync(name, "Password-of-Uwe", uwe.Id);
        Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync(name, "Password-of-Mia", SignInPurpose.Web)).Status);

        await ChangeAsync(uwe, u => u.Username = "uwe");
        await SignsInAsync(name, "Password-of-Mia", mia.Id);
        Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync(name, "Password-of-Dora", SignInPurpose.Web)).Status);

        await _host.ReadAsync(db => db.MailboxAliases.IgnoreQueryFilters().Where(a => a.Address == name).ExecuteDeleteAsync());
        SignInOutcome dora = await _host.SignInAsync(name, "Password-of-Dora", SignInPurpose.Web);
        Assert.True(dora.Succeeded);
        Assert.Equal(("Dora Directory", (long?)null), (dora.User!.DisplayName, dora.CompanyId));
        await SignsInAsync(name, "Password-of-Dora", dora.User.Id);

        // everybody still has the name of their own
        await SignsInAsync("eva", "Password-of-Eva", eva.Id);
        await SignsInAsync("uwe", "Password-of-Uwe", uwe.Id);
        await SignsInAsync("mia", "Password-of-Mia", mia.Id);
        Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync("", Password, SignInPurpose.Web)).Status);
    }

    [DbFact]
    public async Task A_catch_all_signs_nobody_in()
    {
        User mia = await PersonAsync(_a, "Mia", username: "mia");
        await MailboxAsync(_a, mia.Id, "*@example.test", "mia@example.test");

        foreach (string name in new[] { "*@example.test", "anybody@example.test" })
        {
            Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync(name, Password, SignInPurpose.Web)).Status);
            Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync(name, Password, SignInPurpose.Protocol)).Status);
        }

        await SignsInAsync("mia@example.test", Password, mia.Id);
        using IServiceScope scope = _host.Scope();
        Assert.Equal(["mia", "mia@example.test"], (await Names(scope).ProvenNamesAsync(mia)).Order());
    }

    [DbFact]
    public async Task The_address_of_an_own_mailbox_says_which_company_it_is_in()
    {
        User jana = await PersonAsync(_a, "Jana", email: "jana@example.test", username: "jana");
        await MailboxAsync(_a, jana.Id, "jana@example.test");
        await MailboxAsync(_b, jana.Id, "jana@example.org");
        User lena = await PersonAsync(_a, "Lena", username: "lena@example.org");
        User boss = await PersonAsync(_b, "Boss", username: "boss");
        await MailboxAsync(_b, boss.Id, "lena@example.org");

        Assert.Equal(_b, (await SignsInAsync("jana@example.org", Password, jana.Id)).CompanyId);
        Assert.Equal(_a, (await SignsInAsync("jana@example.test", Password, jana.Id)).CompanyId);
        Assert.Null((await SignsInAsync("jana", Password, jana.Id)).CompanyId);
        Assert.Null((await SignsInAsync("lena@example.org", Password, lena.Id)).CompanyId);   // the mailbox is somebody else's
    }

    [DbFact]
    public async Task Somebody_without_a_password_here_signs_in_with_none()
    {
        User nora = await PersonAsync(_a, "Nora", email: "nora@example.test", password: null);
        Assert.False(nora.HasPassword);

        foreach (SignInPurpose purpose in Enum.GetValues<SignInPurpose>())
        {
            foreach (string? typed in new[] { "", null, "timing-only-password", Password })
            {
                await ChangeAsync(nora, u => (u.FailedLoginCount, u.LockedUntilDate) = (0, null));
                SignInOutcome refused = await _host.SignInAsync("nora@example.test", typed, purpose);
                Assert.Equal((SignInStatus.InvalidCredentials, (User?)null), (refused.Status, refused.User));
                Assert.Equal(1, (await _host.ReloadAsync(nora)).FailedLoginCount);
            }
        }

        using IServiceScope scope = _host.Scope();
        Assert.Equal(SignInService.WrongPasswordMessage, await scope.ServiceProvider.GetRequiredService<SignInService>().ConfirmPasswordAsync(nora, "", null));

        // an app password is one of its own, and a password an administrator gives counts from then on
        (string? error, string? appPassword) = await scope.ServiceProvider.GetRequiredService<AppPasswordService>().CreateAsync(nora, "Phone");
        Assert.Null(error);
        Assert.True((await _host.SignInAsync("nora@example.test", appPassword, SignInPurpose.Protocol)).Succeeded);
        Assert.False((await _host.SignInAsync("nora@example.test", appPassword, SignInPurpose.Web)).Succeeded);
        Assert.Null(await scope.ServiceProvider.GetRequiredService<UserService>().ChangePasswordAsync(nora.Id, Password));
        await SignsInAsync("nora@example.test", Password, nora.Id);
    }

    [DbFact]
    public async Task A_refused_sign_in_costs_the_same_password_checks_whether_somebody_has_the_name_or_not()
    {
        User nora = await PersonAsync(_a, "Nora", email: "nora@example.test", password: null);
        const string likeAnAppPassword = "abcd-efgh-jkmn-pqrs-tuvw-xyz2";

        foreach ((string password, SignInPurpose purpose, int checks) in new[]
                 {
                     ("Wrong-Passw0rd", SignInPurpose.Web, 1), (likeAnAppPassword, SignInPurpose.Web, 1),
                     ("Wrong-Passw0rd", SignInPurpose.Protocol, 1), (likeAnAppPassword, SignInPurpose.Protocol, 2),
                 })
        {
            foreach (string name in new[] { "alice", $"bob@{TestHost.Domain}", nora.Email!, "nobody", "nobody@example.test" })
            {
                int before = _hasher.Checks;
                Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync(name, password, purpose)).Status);
                Assert.Equal((name, password, purpose, checks), (name, password, purpose, _hasher.Checks - before));
            }
        }
    }

    [DbFact]
    public async Task A_right_password_is_written_down_while_another_company_is_open()
    {
        // the password was hashed the way it was done years ago
        string old = new PasswordHasher<User>(Options.Create(new PasswordHasherOptions { IterationCount = 1000 })).HashPassword(_seed.Alice, Password);
        await ChangeAsync(_seed.Alice, u => (u.PasswordHash, u.LastLoginDate) = (old, null));
        Assert.False((await _host.SignInAsync("alice", "Wrong-Passw0rd", SignInPurpose.Web)).Succeeded);
        Assert.Equal(1, (await _host.ReloadAsync(_seed.Alice)).FailedLoginCount);

        using (IServiceScope elsewhere = _host.Scope(c => c.RunAs(_seed.Alice.Id, _b, false, [Permissions.MailUse], "Alice")))
        {
            Assert.True((await elsewhere.ServiceProvider.GetRequiredService<SignInService>().ValidateCredentialsAsync("alice", Password)).Succeeded);
            await elsewhere.ServiceProvider.GetRequiredService<MatMailDbContext>().SaveChangesAsync();   // nothing of another company is waiting to be written
        }

        User alice = await _host.ReloadAsync(_seed.Alice);
        Assert.Equal(0, alice.FailedLoginCount);
        Assert.NotNull(alice.LastLoginDate);
        Assert.NotEqual(old, alice.PasswordHash);
        await SignsInAsync("alice", Password, alice.Id);
        Assert.Equal(alice.PasswordHash, (await _host.ReloadAsync(alice)).PasswordHash);   // it is of today now and stays
    }

    [DbFact]
    public async Task With_a_code_to_come_an_old_hash_is_renewed_and_the_failures_stay()
    {
        await _host.EnrolAsync(_clock, _seed.Alice);
        string old = new PasswordHasher<User>(Options.Create(new PasswordHasherOptions { IterationCount = 1000 })).HashPassword(_seed.Alice, Password);
        await ChangeAsync(_seed.Alice, u => (u.PasswordHash, u.FailedLoginCount, u.LastLoginDate) = (old, 3, null));

        Assert.True((await _host.SignInAsync("alice", Password, SignInPurpose.Web)).SecondFactorPending);

        User alice = await _host.ReloadAsync(_seed.Alice);
        Assert.NotEqual(old, alice.PasswordHash);
        Assert.Equal((3, (DateTime?)null), (alice.FailedLoginCount, alice.LastLoginDate));
    }

    [DbFact]
    public async Task That_an_account_is_not_active_is_said_only_after_the_right_password()
    {
        await ChangeAsync(_seed.Alice, u => u.IsActive = false);

        foreach (SignInPurpose purpose in Enum.GetValues<SignInPurpose>())
        {
            Assert.Equal(SignInStatus.InvalidCredentials, (await _host.SignInAsync("alice", "Wrong-Passw0rd", purpose)).Status);
            SignInOutcome refused = await _host.SignInAsync("alice", Password, purpose);
            Assert.Equal((SignInStatus.Disabled, (User?)null), (refused.Status, refused.User));
        }

        Assert.Null((await _host.ReloadAsync(_seed.Alice)).LastLoginDate);
        await ChangeAsync(_seed.Alice, u => u.IsActive = true);
        await SignsInAsync("alice", Password, _seed.Alice.Id);
    }

    // ---- who may have a name ---------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_address_of_a_mailbox_or_of_a_confirmed_domain_of_another_company_is_refused_with_the_same_sentence()
    {
        await PersonAsync(_a, "Eva", email: "eva@outside.test", confirmed: false);
        await PersonAsync(_b, "Uwe", username: "uwe@outside.test");
        User boss = await PersonAsync(_b, "Boss", username: "boss");
        await MailboxAsync(_b, boss.Id, "boss@example.org");
        await MailboxAsync(_a, null, "waiting@example.test");
        await MailboxAsync(_b, null, "waiting@example.org");
        using IServiceScope scope = _host.Scope();
        AccountNames names = Names(scope);

        string[] taken =
        [
            "eva@outside.test", " UWE@outside.test ", $"bob@{TestHost.Domain}", $"info@{TestHost.Domain}",
            "boss@example.org", "waiting@example.org", "nobody@example.org",
        ];
        foreach (string address in taken)
        {
            Assert.Equal((address, "This e-mail address is taken or belongs to another company."), (address, await names.CheckEmailAsync(address, _seed.Alice.Id, _a)));
            Assert.Equal((address, "This e-mail address is taken or belongs to another company."), (address, await names.CheckEmailAsync(address, null, _a)));
        }

        // the own mailbox, one without an owner at home, a free address of the own domain and one of outside
        foreach (string address in new[] { $"Alice@{TestHost.Domain}", "waiting@example.test", "free@example.test", "alice@elsewhere.test" })
        {
            Assert.Equal((address, null), (address, await names.CheckEmailAsync(address, _seed.Alice.Id, _a)));
        }

        Assert.Equal(AccountNames.EmailTaken, await names.CheckEmailAsync($"alice@{TestHost.Domain}", null, _a));   // her mailbox is not that of a new person
        Assert.Null(await names.CheckEmailAsync("nobody@example.org", boss.Id, _b));                               // the other company has its domain

        foreach (string address in new[] { "", "  ", "alice", "alice@", "a b@example.test", "*@example.test", "<free@example.test>", "mailto:free@example.test" })
        {
            Assert.Equal((address, "The e-mail address is not valid."), (address, await names.CheckEmailAsync(address, _seed.Alice.Id, _a)));
        }
    }

    [DbFact]
    public async Task A_domain_nobody_confirmed_proves_no_address_and_blocks_nobody()
    {
        // company B has registered a domain that is not its own, and somebody there took an address in it
        const string address = "victim@unconfirmed.test";
        User mallory = await PersonAsync(_b, "Mallory", username: "mallory");
        await MailboxAsync(_b, mallory.Id, address);
        using IServiceScope scope = _host.Scope();
        AccountNames names = Names(scope);

        Assert.Null(await names.CheckEmailAsync(address, _seed.Alice.Id, _a));
        Assert.Empty(await names.FindAllByAddressAsync(address));
        Assert.Equal(["mallory"], await names.ProvenNamesAsync(mallory));
        Assert.True(await names.IsOwnMailboxAddressAsync(mallory.Id, _b, address));

        await _host.WriteAsync(async db => (await db.Domains.SingleAsync(d => d.Name == "unconfirmed.test")).VerifiedDate = DateTime.UtcNow);

        Assert.Equal(AccountNames.EmailTaken, await names.CheckEmailAsync(address, _seed.Alice.Id, _a));
        Assert.Equal([new NameMatch(mallory.Id, true)], await names.FindAllByAddressAsync(address));
        Assert.Equal(["mallory", address], (await names.ProvenNamesAsync(mallory)).Order());
    }

    [DbFact]
    public async Task A_username_has_no_at_sign_unless_a_directory_gives_it_or_it_was_there_before()
    {
        await PersonAsync(_a, "Eva", email: "eva@corp.test", confirmed: false);
        User boss = await PersonAsync(_b, "Boss", username: "boss");
        await MailboxAsync(_b, boss.Id, "boss@example.org");
        User max = await PersonAsync(_a, "Max", username: "max");
        await MailboxAsync(_a, max.Id, "max@example.test");
        using IServiceScope scope = _host.Scope();
        AccountNames names = Names(scope);

        foreach (string name in new[] { "", " ", "anna@example.test", "anna b", "müller", "anna;", "*", new string('a', 321) })
        {
            Assert.Equal((name, "A username has only letters, digits, dots, dashes and underscores."), (name, await names.CheckUsernameAsync(name, null)));
        }

        Assert.Null(await names.CheckUsernameAsync(" Anna.B-c_1 ", null));
        Assert.Null(await names.CheckUsernameAsync(new string('a', 320), null));
        Assert.Equal("This username is already in use.", await names.CheckUsernameAsync("ALICE", null));
        Assert.Equal(AccountNames.UsernameTaken, await names.CheckUsernameAsync("alice", _seed.Bob.Id));
        Assert.Null(await names.CheckUsernameAsync("alice", _seed.Alice.Id));   // the own name

        // a directory: any form, but nobody else's name and not the address of somebody's mailbox or of a domain of another company
        Assert.Null(await names.CheckUsernameAsync("max@corp.test", null, directoryTenantId: _a));
        Assert.Null(await names.CheckUsernameAsync(@"corp\max müller", null, directoryTenantId: _a));
        Assert.Null(await names.CheckUsernameAsync("max@example.test", max.Id, directoryTenantId: _a));
        foreach (string login in new[] { "alice", "eva@corp.test", "max@example.test", "boss@example.org", "nobody@example.org", $"info@{TestHost.Domain}" })
        {
            Assert.Equal((login, AccountNames.UsernameTaken), (login, await names.CheckUsernameAsync(login, null, directoryTenantId: _a)));
        }

        Assert.Equal(AccountNames.UsernameInvalid, await names.CheckUsernameAsync(new string('a', 321), null, directoryTenantId: _a));
    }

    [DbFact]
    public async Task A_mailbox_gets_no_address_somebody_else_signs_in_with_and_only_a_person_from_here_is_named()
    {
        User eva = await PersonAsync(_a, "Eva", email: "eva@example.test");
        User uwe = await PersonAsync(_b, "Uwe", username: "uwe@example.test");
        using IServiceScope here = _host.Scope(c => c.RunAs(_seed.Alice.Id, _a, false, [Permissions.MailboxesManage], "Alice"));
        using IServiceScope there = _host.Scope(c => c.RunAs(uwe.Id, _b, false, [Permissions.MailboxesManage], "Uwe"));
        using IServiceScope system = _host.Scope();

        Assert.Equal("Somebody signs in with this address.", await Names(here).CheckMailboxAddressAsync(" Eva@example.test", null));
        Assert.Equal(AccountNames.AddressSignsIn, await Names(here).CheckMailboxAddressAsync("eva@example.test", _seed.Alice.Id));
        Assert.Equal(AccountNames.AddressSignsIn, await Names(here).CheckMailboxAddressAsync("uwe@example.test", null));
        Assert.Null(await Names(here).CheckMailboxAddressAsync("eva@example.test", eva.Id));
        Assert.Null(await Names(here).CheckMailboxAddressAsync("free@example.test", null));

        Assert.Equal(new PersonName(eva.Id, "Eva"), await Names(here).HolderHereAsync("eva@example.test"));
        Assert.Null(await Names(here).HolderHereAsync("uwe@example.test"));
        Assert.Null(await Names(there).HolderHereAsync("eva@example.test"));
        Assert.Null(await Names(system).HolderHereAsync("eva@example.test"));   // no company is open
    }

    [DbFact]
    public async Task Every_account_an_address_could_mean_is_found_and_only_what_is_proven_counts_as_proven()
    {
        const string address = "who@example.test";
        User confirmed = await PersonAsync(_b, "Confirmed", email: address);
        User old = await PersonAsync(_b, "Old name", username: address);
        await MailboxAsync(_a, _seed.Alice.Id, address);
        User unconfirmed = await PersonAsync(_a, "Unconfirmed", email: "typed@example.test", confirmed: false);
        User guest = await PersonAsync(_a, "Guest", username: "guest", email: "guest@outside.test");
        await MailboxAsync(_b, guest.Id, "guest@example.org");
        await ChangeAsync(_seed.Bob, u => u.ContactEmail = "contact@outside.test");
        using IServiceScope scope = _host.Scope();
        AccountNames names = Names(scope);

        Assert.Equal(
            new[] { new NameMatch(confirmed.Id, true), new NameMatch(old.Id, false), new NameMatch(_seed.Alice.Id, true) }.OrderBy(m => m.UserId),
            (await names.FindAllByAddressAsync(" WHO@example.test")).OrderBy(m => m.UserId));
        Assert.Equal([new NameMatch(unconfirmed.Id, false)], await names.FindAllByAddressAsync("typed@example.test"));
        Assert.Empty(await names.FindAllByAddressAsync("guest@example.org"));      // a mailbox in another company was given there, not at home
        Assert.Empty(await names.FindAllByAddressAsync("contact@outside.test"));   // a contact address is only what somebody typed
        Assert.Empty(await names.FindAllByAddressAsync("alice"));

        Assert.Equal([address], await names.ProvenNamesAsync(confirmed));
        Assert.Empty(await names.ProvenNamesAsync(old));
        Assert.Empty(await names.ProvenNamesAsync(unconfirmed));
        Assert.Equal(["guest", "guest@outside.test"], (await names.ProvenNamesAsync(guest)).Order());
        Assert.Equal(["alice", $"alice@{TestHost.Domain}", address], (await names.ProvenNamesAsync(_seed.Alice)).Order());

        // the mailbox of the person proves the address they typed: together it is one proven match
        await MailboxAsync(_a, unconfirmed.Id, "typed@example.test");
        Assert.Equal([new NameMatch(unconfirmed.Id, true)], await names.FindAllByAddressAsync("typed@example.test"));
    }

    [DbFact]
    public async Task Usernames_are_in_use_while_somebody_active_has_no_address_or_a_directory_is_on()
    {
        using IServiceScope scope = _host.Scope();
        AccountNames names = Names(scope);
        Assert.True(await names.UsernamesInUseAsync());

        await ChangeAsync(_seed.Alice, u => u.SetEmail("alice@example.test", null));
        await ChangeAsync(_seed.Bob, u => u.IsActive = false);
        Assert.False(await names.UsernamesInUseAsync());

        long directory = await DirectoryAsync(_b);
        Assert.True(await names.UsernamesInUseAsync());
        await _host.WriteAsync(async db => (await db.DirectoryConnections.SingleAsync(d => d.Id == directory)).IsActive = false);
        Assert.False(await names.UsernamesInUseAsync());
    }

    public enum Way { NewPerson, NewUsername, ChangedPerson, ChangedUsername, MailboxAddress, ChangedAddress, NewOwner, Setup, OwnEmail }

    /// <summary>
    /// Eva signs in with an address and a username, and Bob with the address of his mailbox. Whichever way somebody else tries to get one of these
    /// names: it is refused, and the free name next to it works.
    /// </summary>
    [DbTheory]
    [InlineData(Way.NewPerson)]
    [InlineData(Way.NewUsername)]
    [InlineData(Way.ChangedPerson)]
    [InlineData(Way.ChangedUsername)]
    [InlineData(Way.MailboxAddress)]
    [InlineData(Way.ChangedAddress)]
    [InlineData(Way.NewOwner)]
    [InlineData(Way.Setup)]
    [InlineData(Way.OwnEmail)]
    public async Task Nobody_takes_the_address_or_the_username_of_somebody_else(Way way)
    {
        const string address = "eva@example.test";
        User eva = await PersonAsync(_a, "Eva", email: address, username: "eva");
        User thief = await PersonAsync(_a, "Thief", username: "thief");
        using IServiceScope scope = _host.Scope(c => c.RunAs(thief.Id, _a, false, [.. Permissions.All], "Thief"));
        var users = scope.ServiceProvider.GetRequiredService<UserService>();
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();

        async Task<string?> AddAsync(string? email, string? username)
            => (await users.CreateAsync(new UserInput { Email = email, Username = username, DisplayName = "New", Password = Password, CreateMailbox = false })).Error;

        Task<string?> ChangeAsync(string? email, string? username) => users.UpdateAsync(thief.Id, new UserInput { Email = email, Username = username, DisplayName = "Thief" });

        switch (way)
        {
            case Way.NewPerson:
                Assert.Equal(AccountNames.EmailTaken, await AddAsync(" EVA@example.test", null));
                Assert.Equal(AccountNames.EmailTaken, await AddAsync($"bob@{TestHost.Domain}", null));
                Assert.Null(await AddAsync("free@example.test", null));
                break;
            case Way.NewUsername:
                Assert.Equal(AccountNames.UsernameTaken, await AddAsync(null, "Eva"));
                Assert.Equal(AccountNames.UsernameInvalid, await AddAsync(null, address));
                Assert.Null(await AddAsync(null, "free"));
                break;
            case Way.ChangedPerson:
                Assert.Equal(AccountNames.EmailTaken, await ChangeAsync(address, "thief"));
                Assert.Equal(AccountNames.EmailTaken, await ChangeAsync($"info@{TestHost.Domain}", "thief"));
                Assert.Null(await ChangeAsync("free@example.test", "thief"));
                break;
            case Way.ChangedUsername:
                Assert.Equal(AccountNames.UsernameTaken, await ChangeAsync(null, "eva"));
                Assert.Equal(AccountNames.UsernameInvalid, await ChangeAsync(null, address));
                Assert.Null(await ChangeAsync(null, "free"));
                break;
            case Way.MailboxAddress:
                Assert.Equal(AccountNames.AddressSignsIn, (await mailboxes.CreatePersonalAsync("Thief", thief.Id, address)).Error);
                Assert.Equal(AccountNames.AddressSignsIn, (await mailboxes.CreateSharedAsync("Shared", address)).Error);
                Assert.Equal(MailboxService.AddressTaken, (await mailboxes.CreateSharedAsync("Shared", $"bob@{TestHost.Domain}")).Error);
                Assert.Null((await mailboxes.CreatePersonalAsync("Thief", thief.Id, "free@example.test")).Error);
                Assert.Null((await mailboxes.CreatePersonalAsync("Eva", eva.Id, address)).Error);   // Eva herself may have it
                break;
            case Way.ChangedAddress:
                await MailboxAsync(_a, thief.Id, "thief@example.test");
                (long box, long id) = await _host.ReadAsync(async db =>
                {
                    MailboxAlias alias = await db.MailboxAliases.SingleAsync(a => a.Address == "thief@example.test");
                    return (alias.MailboxId, alias.Id);
                });
                Assert.Equal(AccountNames.AddressSignsIn, await mailboxes.ChangeAddressAsync(box, id, new AddressInput(address, true)));
                Assert.Null(await mailboxes.ChangeAddressAsync(box, id, new AddressInput("free@example.test", true)));
                break;
            case Way.NewOwner:
                await MailboxAsync(_a, eva.Id, address);
                await MailboxAsync(_a, null, "left@example.test");
                long hers = await MailboxOfAsync(address), left = await MailboxOfAsync("left@example.test");
                Assert.Equal(AccountNames.AddressSignsIn, await mailboxes.SetOwnerAsync(hers, thief.Id));
                Assert.Equal(AccountNames.AddressSignsIn, await mailboxes.SetOwnerAsync(hers, null));
                Assert.Null(await mailboxes.SetOwnerAsync(left, thief.Id));
                break;
            case Way.Setup:
                using (IServiceScope nobody = _host.Services.CreateScope())
                {
                    (long? userId, string? error) = await nobody.ServiceProvider.GetRequiredService<SetupService>()
                        .CreateFirstAdministratorAsync("Thieves", "Thief", address, createMailbox: false, Password);
                    Assert.Equal((null, "The installation is already set up."), (userId, error));
                }

                // the first administrator of a further company goes the same way
                using (IServiceScope platform = _host.Scope())
                {
                    var tenants = platform.ServiceProvider.GetRequiredService<TenantService>();
                    Assert.Equal((null, AccountNames.EmailInvalid), await tenants.CreateAsync("Thieves", null, new FirstAdministrator(false, "eva", "Thief", Password)));
                    (Tenant? tenant, string? error) = await tenants.CreateAsync("Thieves", null, new FirstAdministrator(false, address, "Thief", Password));
                    Assert.Null(error);   // Eva is asked whether she wants to: no second person gets her address
                    Assert.False(await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.TenantId == tenant!.Id)));
                    Assert.Null((await tenants.CreateAsync("More thieves", null, new FirstAdministrator(false, "free@thieves.example", "Free", Password))).Error);
                    Assert.Equal(1, await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync(u => u.Email == "free@thieves.example")));
                }

                break;
            case Way.OwnEmail:
                var account = scope.ServiceProvider.GetRequiredService<AccountService>();
                Task<EmailRequest> WantAsync(string wanted) => account.RequestEmailAsync(wanted, new Reauthentication(Password, null, null, null));
                await MailboxAsync(_a, thief.Id, "free@example.test");
                Assert.Equal(new EmailRequest(EmailRequestStatus.Refused, AccountNames.EmailTaken), await WantAsync(" EVA@example.test"));
                Assert.Equal(new EmailRequest(EmailRequestStatus.Refused, AccountNames.EmailTaken), await WantAsync($"bob@{TestHost.Domain}"));
                Assert.Equal(new EmailRequest(EmailRequestStatus.Changed), await WantAsync("free@example.test"));
                break;
        }

        // Eva and Bob are who they were
        foreach (string name in new[] { address, "eva" })
        {
            Assert.Equal((name, eva.Id), (name, (await _host.SignInAsync(name, Password, SignInPurpose.Web)).User?.Id));
        }

        await SignsInAsync($"bob@{TestHost.Domain}", Password, _seed.Bob.Id);
        Assert.False((await _host.SignInAsync("nobody", Password, SignInPurpose.Web)).Succeeded);
    }

    [Fact]
    public void Only_the_named_files_write_an_e_mail()
    {
        // Every other file has to go through UserService: the address signs somebody in, and a date that says "confirmed" proves who they are. A directory and
        // MatIdentity write it as well, for the people they bring, and AccountService for the own account; each of them asks AccountNames.
        string[] writers =
        [
            Path.Combine("Data", "Entities", "Identity.cs"),
            Path.Combine("Directories", "DirectoryProvisioner.cs"),
            Path.Combine("Services", "AccountService.cs"),
            Path.Combine("Services", "ExternalSignInService.cs"),
            Path.Combine("Services", "UserService.cs"),
        ];

        string source = Path.Combine(RepositoryRoot(), "src", "MatMail");
        string[] found = Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
            .Select(file => Path.GetRelativePath(source, file))
            .Where(file => !file.StartsWith("obj" + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !file.StartsWith("bin" + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .Where(file => File.ReadAllText(Path.Combine(source, file)).Contains("SetEmail(", StringComparison.Ordinal))
            .Order(StringComparer.Ordinal).ToArray();

        Assert.Equal(writers.Order(StringComparer.Ordinal), found);
        Assert.False(typeof(User).GetProperty(nameof(User.Email))!.SetMethod!.IsPublic);
        Assert.False(typeof(User).GetProperty(nameof(User.EmailConfirmedDate))!.SetMethod!.IsPublic);
    }

    // ---- two at once -----------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Two_writers_of_names_wait_for_each_other_and_the_second_one_sees_what_the_first_one_wrote()
    {
        const string address = "new@example.test";
        using IServiceScope first = _host.Scope(), second = _host.Scope();
        await Assert.ThrowsAsync<InvalidOperationException>(() => Names(first).LockAsync());   // without a transaction the lock would be gone at once

        await using IDbContextTransaction? one = await Names(first).BeginAsync();
        Assert.NotNull(one);
        Assert.Null(await Names(first).BeginAsync());   // the open transaction is joined
        Assert.Null(await Names(first).CheckEmailAsync(address, _seed.Alice.Id, _a));

        Task<IDbContextTransaction?> waiting = Names(second).BeginAsync();
        Assert.NotSame(waiting, await Task.WhenAny(waiting, Task.Delay(TimeSpan.FromMilliseconds(500))));

        (await first.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.SingleAsync(u => u.Id == _seed.Alice.Id)).SetEmail(address, null);
        Assert.Null(await Names(first).SaveAsync());
        await one.CommitAsync();

        await using IDbContextTransaction? two = await waiting.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.Equal(AccountNames.AddressSignsIn, await Names(second).CheckMailboxAddressAsync(address, _seed.Bob.Id));
        Assert.Equal(AccountNames.EmailTaken, await Names(second).CheckEmailAsync(address, _seed.Bob.Id, _a));
    }

    [DbFact]
    public async Task Two_people_who_save_the_same_address_at_once_end_with_one_and_a_sentence()
    {
        User eva = await PersonAsync(_a, "Eva", username: "eva");
        User uwe = await PersonAsync(_a, "Uwe", username: "uwe");

        async Task<string?> EmailAsync(User user, string address)
        {
            using IServiceScope scope = _host.Scope();
            return await scope.ServiceProvider.GetRequiredService<UserService>().UpdateAsync(
                user.Id, new UserInput { Email = address, Username = user.Username, DisplayName = user.DisplayName });
        }

        async Task<string?> MailboxAddressAsync(string address)
        {
            using IServiceScope scope = _host.Scope(c => c.RunAs(uwe.Id, _a, false, [Permissions.MailboxesManage], "Uwe"));
            return (await scope.ServiceProvider.GetRequiredService<MailboxService>().CreateSharedAsync(address, address)).Error;
        }

        for (int round = 1; round <= 5; round++)
        {
            string both = $"both{round}@example.test";
            string?[] emails = await Task.WhenAll(EmailAsync(eva, both), EmailAsync(uwe, both));
            Assert.Equal([null, AccountNames.EmailTaken], emails.Order());
            Assert.Equal(1, await _host.ReadAsync(db => db.Users.CountAsync(u => u.Email == both)));

            string either = $"either{round}@example.test";
            string?[] mixed = await Task.WhenAll(EmailAsync(eva, either), MailboxAddressAsync(either));
            Assert.Contains((mixed[0], mixed[1]), new (string?, string?)[] { (null, AccountNames.AddressSignsIn), (AccountNames.EmailTaken, null) });
            Assert.Equal(1, await _host.ReadAsync(async db => await db.Users.CountAsync(u => u.Email == either) + await db.MailboxAliases.CountAsync(a => a.Address == either)));
        }
    }

    [DbFact]
    public async Task An_address_is_checked_for_whoever_owns_the_mailbox_when_it_is_written()
    {
        User eva = await PersonAsync(_a, "Eva", email: "eva@example.test");
        User uwe = await PersonAsync(_a, "Uwe", username: "uwe");
        await MailboxAsync(_a, eva.Id, "office@example.test");
        long box = await MailboxOfAsync("office@example.test");
        long address = await _host.ReadAsync(db => db.MailboxAliases.Where(a => a.MailboxId == box).Select(a => a.Id).SingleAsync());
        using IServiceScope page = _host.Scope(c => c.RunAs(_seed.Alice.Id, _a, false, [Permissions.MailboxesManage], "Alice"));
        var mailboxes = page.ServiceProvider.GetRequiredService<MailboxService>();

        // the page has read the mailbox, and before it writes somebody else gives the mailbox to Uwe
        Mailbox read = await page.ServiceProvider.GetRequiredService<MatMailDbContext>().Mailboxes.SingleAsync(m => m.Id == box);
        using (IServiceScope other = _host.Scope(c => c.RunAs(_seed.Bob.Id, _a, false, [Permissions.MailboxesManage], "Bob")))
        {
            Assert.Null(await other.ServiceProvider.GetRequiredService<MailboxService>().SetOwnerAsync(box, uwe.Id));
        }

        Assert.Equal(AccountNames.AddressSignsIn, await mailboxes.AddAddressAsync(read, "eva@example.test", isPrimary: false));
        Assert.Equal(AccountNames.AddressSignsIn, await mailboxes.ChangeAddressAsync(box, address, new AddressInput("eva@example.test", true)));

        // giving it back to Eva is a change, although the page has read her as the owner
        Assert.Null(await mailboxes.SetOwnerAsync(box, eva.Id));
        Assert.Equal(eva.Id, await _host.ReadAsync(db => db.Mailboxes.Where(m => m.Id == box).Select(m => m.OwnerUserId).SingleAsync()));
        Assert.Null(await mailboxes.AddAddressAsync(read, "eva@example.test", isPrimary: false));
    }

    [DbFact]
    public async Task Whoever_gives_up_waiting_for_the_lock_leaves_no_transaction_open()
    {
        using IServiceScope first = _host.Scope(), second = _host.Scope();
        await using (await Names(first).BeginAsync())
        {
            using var impatient = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Names(second).BeginAsync(impatient.Token));
        }

        // the next writer would join an open transaction, and nobody would commit it
        Assert.Null(second.ServiceProvider.GetRequiredService<MatMailDbContext>().Database.CurrentTransaction);
        Assert.Null(await second.ServiceProvider.GetRequiredService<UserService>().UpdateAsync(
            _seed.Alice.Id, new UserInput { Email = "alice@elsewhere.test", Username = "alice", DisplayName = "Alice" }));
        Assert.Equal("alice@elsewhere.test", (await _host.ReloadAsync(_seed.Alice)).Email);
    }

    [DbFact]
    public async Task A_name_somebody_else_got_without_the_lock_is_a_refusal_and_not_an_error()
    {
        await ChangeAsync(_seed.Bob, u => u.SetEmail("bob@example.test", null));
        using IServiceScope scope = _host.Scope();
        AccountNames names = Names(scope);
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        await using IDbContextTransaction? transaction = await names.BeginAsync();

        (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).SetEmail("bob@example.test", null);
        Assert.Equal(AccountNames.EmailTaken, await names.SaveAsync());
        Assert.Empty(db.ChangeTracker.Entries());

        (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).Username = "bob";
        Assert.Equal(AccountNames.UsernameTaken, await names.SaveAsync());

        // the transaction goes on, and what is no name stays an error
        (await db.Users.SingleAsync(u => u.Id == _seed.Alice.Id)).SetEmail("alice@example.test", DateTime.UtcNow);
        Assert.Null(await names.SaveAsync());
        await transaction!.CommitAsync();
        db.Tenants.Add(new Tenant { Name = "Company B" });
        await Assert.ThrowsAsync<DbUpdateException>(() => names.SaveAsync());

        User alice = await _host.ReloadAsync(_seed.Alice);
        Assert.Equal(("alice@example.test", "alice"), (alice.Email, alice.Username));
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    /// <summary>Counts the checks: one takes so long that a stranger can measure whether there was one more.</summary>
    private sealed class CountingHasher : PasswordHasher<User>
    {
        public int Checks { get; private set; }

        public override PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
        {
            Checks++;
            return base.VerifyHashedPassword(user, hashedPassword, providedPassword);
        }
    }

    private static AccountNames Names(IServiceScope scope) => scope.ServiceProvider.GetRequiredService<AccountNames>();

    /// <summary>The name and the password sign this person in, on the web and in a mail program.</summary>
    private async Task<SignInOutcome> SignsInAsync(string name, string password, long person)
    {
        SignInOutcome protocol = await _host.SignInAsync(name, password, SignInPurpose.Protocol);
        SignInOutcome web = await _host.SignInAsync(name, password, SignInPurpose.Web);
        Assert.Equal((SignInStatus.Success, person), (protocol.Status, protocol.User?.Id));
        Assert.Equal((SignInStatus.Success, person), (web.Status, web.User?.Id));
        Assert.Equal(web.CompanyId, protocol.CompanyId);
        return web;
    }

    /// <summary>Somebody as the database could hold them: written past all checks. Without <paramref name="password"/> they have none here.</summary>
    private async Task<User> PersonAsync(long tenantId, string name, string? email = null, bool confirmed = true, string? username = null, string? password = Password)
    {
        using IServiceScope scope = _host.Scope();
        var user = new User { TenantId = tenantId, DisplayName = name, Username = username };
        user.SetEmail(email, confirmed ? DateTime.UtcNow : null);
        user.PasswordHash = password is null ? string.Empty : scope.ServiceProvider.GetRequiredService<SignInService>().HashPassword(user, password);
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        db.Users.Add(user);
        await db.SaveChangesAsync();
        return user;
    }

    private Task ChangeAsync(User user, Action<User> change)
        => _host.WriteAsync(async db => change(await db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == user.Id)));

    private async Task MailboxAsync(long tenantId, long? ownerId, params string[] addresses)
    {
        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var mailbox = new Mailbox { TenantId = tenantId, Name = addresses[0], Type = MailboxType.Personal, OwnerUserId = ownerId };
        db.Mailboxes.Add(mailbox);
        await db.SaveChangesAsync();
        db.MailboxAliases.AddRange(addresses.Select(a => new MailboxAlias { TenantId = tenantId, MailboxId = mailbox.Id, Address = a, CanSend = !MailAddresses.IsCatchAll(a) }));
        await db.SaveChangesAsync();
    }

    private Task<long> MailboxOfAsync(string address) => _host.ReadAsync(db => db.MailboxAliases.Where(a => a.Address == address).Select(a => a.MailboxId).SingleAsync());

    private static string RepositoryRoot()
    {
        string? folder = AppContext.BaseDirectory;
        while (folder is not null && !File.Exists(Path.Combine(folder, "MatMail.slnx")))
        {
            folder = Path.GetDirectoryName(folder);
        }

        return folder ?? throw new InvalidOperationException("The source is not next to the tests.");
    }

    private async Task<long> DirectoryAsync(long tenantId)
    {
        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var directory = new DirectoryConnection
        {
            TenantId = tenantId, Name = "Office directory", Host = "ldap.example.test", Port = 389, BaseDn = FakeDirectory.People,
            UserFilter = "(objectClass=inetOrgPerson)", LoginAttribute = "uid", DisplayNameAttribute = "cn",
        };
        db.DirectoryConnections.Add(directory);
        await db.SaveChangesAsync();
        return directory.Id;
    }
}
