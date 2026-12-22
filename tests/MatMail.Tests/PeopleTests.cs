using MatMail.Data;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace MatMail.Tests;

/// <summary>
/// The people of a company (<see cref="UserService"/>): what an administrator types proves nothing, everything is checked before anything is written,
/// and nothing that belongs to somebody else changes hands silently. Company A is the seed (alice, bob, info@, the confirmed example.test),
/// company B has the confirmed example.org.
/// </summary>
public class PeopleTests : IAsyncLifetime
{
    private const string Password = TwoFactorTestExtensions.Password;
    private static readonly string[] Everything = [.. Permissions.All];

    private TestHost _host = null!;
    private Seed _seed = null!;
    private User _admin = null!;
    private long _a, _b, _userRole, _administratorRole;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _seed = await _host.SeedAsync();
        _a = _seed.Tenant.Id;
        using (IServiceScope scope = _host.Scope())
        {
            (Tenant? tenant, string? error) = await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Company B", null);
            Assert.Null(error);
            _b = tenant!.Id;
        }

        _userRole = await RoleAsync(_a, TenantService.UserRoleName);
        _administratorRole = await RoleAsync(_a, TenantService.AdministratorRoleName);
        _admin = await _host.CreateUserAsync(_a, "admin", roleIds: _administratorRole);
        await _host.WriteAsync(db => Task.FromResult(db.Domains.Add(new Domain { TenantId = _b, Name = "example.org", VerifiedDate = DateTime.UtcNow })));
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // ---- what proves an address ------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task An_address_an_administrator_typed_is_not_confirmed_unless_it_is_the_own_mailbox()
    {
        User outside = await AddAsync(new UserInput { Email = "Jana@Outside.test", DisplayName = "Jana", CreateMailbox = false });
        Assert.Equal(("jana@outside.test", null, false), (outside.Email, outside.Username, outside.EmailConfirmedDate is not null));

        User here = await AddAsync(new UserInput { Email = "lena@example.test", DisplayName = "Lena" });
        Assert.Equal(("lena@example.test", true), (here.Email, here.EmailConfirmedDate is not null));
        Assert.Equal(["lena@example.test"], await AddressesAsync(here.Id));

        // another address of the mailbox; and without an e-mail the address of the mailbox is the one of the account
        User both = await AddAsync(new UserInput { Email = "mia@outside.test", PrimaryAddress = "mia@example.test", DisplayName = "Mia" });
        Assert.Equal(("mia@outside.test", false), (both.Email, both.EmailConfirmedDate is not null));
        User onlyMailbox = await AddAsync(new UserInput { Username = "nora", PrimaryAddress = "nora@example.test", DisplayName = "Nora" });
        Assert.Equal(("nora@example.test", "nora", true), (onlyMailbox.Email, onlyMailbox.Username, onlyMailbox.EmailConfirmedDate is not null));

        // a change goes by the same rule, in both directions
        both = await ChangeAsync(both, i => i.Email = "mia@example.test");
        Assert.True(both.EmailConfirmedDate is not null);
        both = await ChangeAsync(both, i => i.Email = "mia@elsewhere.test");
        Assert.Equal(("mia@elsewhere.test", false), (both.Email, both.EmailConfirmedDate is not null));
        here = await ChangeAsync(here, i => i.DisplayName = "Lena Two");
        Assert.True(here.EmailConfirmedDate is not null);

        // every name signs in, whether it is confirmed or not
        foreach (string name in new[] { "mia@elsewhere.test", "mia@example.test" })
        {
            Assert.Equal((name, both.Id), (name, (await _host.SignInAsync(name, Password, SignInPurpose.Web)).User?.Id));
        }

        Assert.False((await _host.SignInAsync("mia@outside.test", Password, SignInPurpose.Web)).Succeeded);
    }

    [DbFact]
    public async Task The_address_of_a_mailbox_in_a_domain_nobody_confirmed_is_not_confirmed_either()
    {
        await _host.WriteAsync(db => Task.FromResult(db.Domains.Add(new Domain { TenantId = _a, Name = "waiting.example" })));

        User person = await AddAsync(new UserInput { Email = "lena@waiting.example", DisplayName = "Lena" });

        Assert.Null(person.EmailConfirmedDate);
        Assert.Equal(["lena@waiting.example"], await AddressesAsync(person.Id));
    }

    // ---- all or nothing --------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_person_that_cannot_be_made_leaves_nothing_behind()
    {
        (string? Email, string? Username, string? Address, string Name, string Password, string Error)[] tries =
        [
            (null, null, null, "Eva", Password, "Enter an e-mail address."),
            ("eva@example.test", null, null, " ", Password, "Name is required."),
            ("eva@", null, null, "Eva", Password, "The e-mail address is not valid."),
            ("eva@example.test", "eva b", null, "Eva", Password, "A username has only letters, digits, dots, dashes and underscores."),
            ("eva@example.test", "alice", null, "Eva", Password, "This username is already in use."),
            ("eva@example.test", null, null, "Eva", "short", SignInService.PasswordTooShortMessage),
            ("eva@example.org", null, null, "Eva", Password, "This e-mail address is taken or belongs to another company."),
            ($"alice@{TestHost.Domain}", null, null, "Eva", Password, "This e-mail address is taken or belongs to another company."),
            ("eva@outside.test", null, null, "Eva", Password, "The mailbox needs an address of your company."),
            ("eva@example.test", null, "eva@example.org", "Eva", Password, "This domain belongs to another company."),
            ("eva@example.test", null, $"info@{TestHost.Domain}", "Eva", Password, "This address is already in use."),
        ];
        var before = await CountAsync();
        foreach ((string? email, string? username, string? address, string name, string password, string error) in tries)
        {
            (User? user, string? told) = await TryAddAsync(new UserInput { Email = email, Username = username, PrimaryAddress = address, DisplayName = name, Password = password });
            Assert.Equal((email, error), (email, told));
            Assert.Null(user);
        }

        Assert.Equal(before, await CountAsync());
        Assert.Equal(nameof(UserInput.Email), UserService.FieldOf("Enter an e-mail address."));
        Assert.Equal(nameof(UserInput.PrimaryAddress), UserService.FieldOf("This domain belongs to another company."));
        Assert.All(tries, t => Assert.NotNull(UserService.FieldOf(t.Error)));
        Assert.Null(UserService.FieldOf(UserService.OnlyPlatform));

        // and the person can still be made
        Assert.NotNull(await AddAsync(new UserInput { Email = "eva@example.test", Username = "eva", DisplayName = "Eva" }));
        Assert.Contains(await LogsAsync(), l => l.Message == "The person 'Eva' was added." && l.TenantId == _a && l.UserId == _admin.Id);
    }

    [DbFact]
    public async Task Adding_a_person_registers_no_domain()
    {
        int before = await _host.ReadAsync(db => db.Domains.CountAsync());
        Assert.Equal("The mailbox needs an address of your company.", (await TryAddAsync(new UserInput { Email = "eva@gmail.example", DisplayName = "Eva" })).Error);

        await _host.ReadAsync(db => db.MailboxAliases.Where(a => a.TenantId == _a).ExecuteDeleteAsync());
        await _host.ReadAsync(db => db.Domains.Where(d => d.TenantId == _a).ExecuteDeleteAsync());
        Assert.Equal("Add a domain first.", (await TryAddAsync(new UserInput { Email = "eva@gmail.example", DisplayName = "Eva" })).Error);
        Assert.Equal(before - 1, await _host.ReadAsync(db => db.Domains.CountAsync()));

        // without a mailbox the address may be from anywhere
        Assert.Equal("eva@gmail.example", (await AddAsync(new UserInput { Email = "eva@gmail.example", DisplayName = "Eva", CreateMailbox = false })).Email);
        Assert.Equal(before - 1, await _host.ReadAsync(db => db.Domains.CountAsync()));
    }

    // ---- a mailbox without an owner --------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_mailbox_without_an_owner_is_only_handed_over_when_somebody_who_may_says_yes()
    {
        long mailbox = _seed.BobMailbox.Id;
        await MessageAsync(mailbox);
        long rule = await ForwardAsync(mailbox, _seed.Bob.Id);
        Assert.Null(await AsAsync(_admin, s => s.DeleteAsync(_seed.Bob.Id, deleteMailbox: false)));
        await SetRuleAsync(rule, active: true);   // somebody switched it on again meanwhile
        await _host.WriteAsync(db => Task.FromResult(db.MailboxPermissions.Add(
            new MailboxPermission { TenantId = _a, MailboxId = mailbox, UserId = _seed.Alice.Id, Access = MailboxAccess.Read })));
        var input = new UserInput { Email = $"Bob@{TestHost.Domain}", DisplayName = "Bob the second" };

        // it is asked, with what is in it and who has access
        WaitingMailbox? waiting = await AsAsync(_admin, s => s.WaitingMailboxAsync(input.Email));
        Assert.NotNull(waiting);
        Assert.Equal((mailbox, 1), (waiting.Id, waiting.Messages));
        Assert.Equal(["Alice"], waiting.People);
        Assert.Equal("There is a mailbox without an owner with this address.", (await TryAddAsync(input)).Error);
        input.TakeMailboxId = _seed.AliceMailbox.Id;   // the yes was for another one
        Assert.Equal(UserService.MailboxWaits, (await TryAddAsync(input)).Error);

        // who manages only the people learns nothing and hands over nothing
        User manager = await _host.CreateUserAsync(_a, "manager");
        input.TakeMailboxId = mailbox;
        using (IServiceScope scope = _host.ScopeAs(manager, Permissions.UsersManage, Permissions.MailUse))
        {
            var users = scope.ServiceProvider.GetRequiredService<UserService>();
            Assert.Null(await users.WaitingMailboxAsync(input.Email));
            input.Password = Password;
            Assert.Equal("A mailbox without an owner has this address. Ask somebody who manages the mailboxes.", (await users.CreateAsync(input)).Error);
        }

        Assert.Null(await OwnerAsync(mailbox));
        Assert.Null(await _host.ReadAsync(db => db.Users.FirstOrDefaultAsync(u => u.DisplayName == "Bob the second")));

        // yes: the messages and the access of others stay, forwarding ends, and nobody made a second mailbox
        User second = await AddAsync(input);
        Assert.Equal((second.Id, true), (await OwnerAsync(mailbox), second.EmailConfirmedDate is not null));
        Assert.Equal((1, 1, 1), await _host.ReadAsync(async db => (
            await db.MailMessages.CountAsync(m => m.MailboxId == mailbox), await db.MailboxPermissions.CountAsync(p => p.MailboxId == mailbox),
            await db.Mailboxes.CountAsync(m => m.OwnerUserId == second.Id))));
        Assert.False(await IsActiveAsync(rule));
        List<ActivityLog> logs = await LogsAsync();
        Assert.Single(logs, l => l.Message == "'Bob the second' got the mailbox 'Bob', which had no owner." && l.TenantId == _a);
        Assert.Equal(2, logs.Count(l => l.Message == "Forwarding was switched off in 1 rule(s) of the mailbox 'Bob'."));
    }

    [DbFact]
    public async Task A_mailbox_of_somebody_a_shared_one_and_one_of_another_company_are_never_waiting()
    {
        await _host.WriteAsync(async db =>
        {
            var there = new Mailbox { TenantId = _b, Name = "Left", Type = MailboxType.Personal };
            db.Mailboxes.Add(there);
            await db.SaveChangesAsync();
            db.MailboxAliases.Add(new MailboxAlias { TenantId = _b, MailboxId = there.Id, Address = "left@example.org" });
        });

        foreach (string address in new[] { $"alice@{TestHost.Domain}", $"info@{TestHost.Domain}", "left@example.org", "nobody@example.test" })
        {
            Assert.Null(await AsAsync(_admin, s => s.WaitingMailboxAsync(address)));
        }

        Assert.Equal(AccountNames.EmailTaken, (await TryAddAsync(new UserInput { Email = "left@example.org", DisplayName = "Thief" })).Error);
    }

    // ---- the owner of a mailbox ------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_mailbox_goes_only_to_somebody_of_the_company_without_one()
    {
        User carol = await _host.CreateUserAsync(_a, "carol");
        User stranger = await _host.CreateUserAsync(_b, "stranger");
        long mailbox = _seed.AliceMailbox.Id;
        long rule = await ForwardAsync(mailbox, _seed.Alice.Id);
        using IServiceScope scope = _host.ScopeAs(_admin, Everything);
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();

        Assert.Equal("The person does not belong to this company.", await mailboxes.SetOwnerAsync(mailbox, stranger.Id));
        Assert.Equal("This person already has a mailbox of their own.", await mailboxes.SetOwnerAsync(mailbox, _seed.Bob.Id));
        Assert.Equal("The mailbox does not exist.", await mailboxes.SetOwnerAsync(_seed.Info.Id, carol.Id));   // a shared one has no owner
        Assert.Null(await mailboxes.SetOwnerAsync(mailbox, _seed.Alice.Id));                                    // no change
        Assert.True(await IsActiveAsync(rule));

        Assert.Null(await mailboxes.SetOwnerAsync(mailbox, carol.Id));
        Assert.Equal((carol.Id, false), (await OwnerAsync(mailbox), await IsActiveAsync(rule)));
        Assert.Equal(carol.Id, (await _host.SignInAsync($"alice@{TestHost.Domain}", Password, SignInPurpose.Web)).User?.Id);

        // the person who has none any more can have a new one, once
        Assert.NotNull((await mailboxes.CreatePersonalAsync("Alice", _seed.Alice.Id, "alice.new@example.test")).Id);
        Assert.Equal("This person already has a mailbox of their own.", (await mailboxes.CreatePersonalAsync("Alice", _seed.Alice.Id, "alice.two@example.test")).Error);
        Assert.Equal("The person does not belong to this company.", (await mailboxes.CreatePersonalAsync("Stranger", stranger.Id, null)).Error);
    }

    [DbFact]
    public async Task Forwarding_ends_with_the_person_and_other_rules_stay()
    {
        long own = await ForwardAsync(_seed.BobMailbox.Id, _seed.Alice.Id);                 // in the mailbox that loses its owner, whoever made it
        long given = await ForwardAsync(_seed.Info.Id, _seed.Bob.Id);                       // made in a mailbox they had access to
        long former = await ForwardAsync(_seed.AliceMailbox.Id, _seed.Bob.Id);              // made in a mailbox they have no access to any more
        long others = await ForwardAsync(_seed.Info.Id, _seed.Alice.Id);
        long moves = await RuleAsync(_seed.BobMailbox.Id, _seed.Bob.Id, RuleActionType.MarkAsRead);
        await _host.WriteAsync(db => Task.FromResult(db.MailboxPermissions.Add(
            new MailboxPermission { TenantId = _a, MailboxId = _seed.Info.Id, UserId = _seed.Bob.Id, Access = MailboxAccess.Manage })));

        Assert.Null(await AsAsync(_admin, s => s.DeleteAsync(_seed.Bob.Id, deleteMailbox: false)));

        Assert.Equal((false, false, true, true), (await IsActiveAsync(own), await IsActiveAsync(given), await IsActiveAsync(others), await IsActiveAsync(moves)));
        Assert.False(await IsActiveAsync(former));
        Assert.Null(await OwnerAsync(_seed.BobMailbox.Id));
        List<ActivityLog> logs = await LogsAsync();
        Assert.Single(logs, l => l.Message == "The person 'Bob' was deleted.");
        Assert.Single(logs, l => l.Message == "Forwarding was switched off in 1 rule(s) of the mailbox 'Info'.");
    }

    // ---- changing somebody -----------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Saving_a_person_keeps_their_roles_in_other_companies()
    {
        long roleInB = await RoleAsync(_b, TenantService.UserRoleName);
        await _host.WriteAsync(db =>
        {
            db.TenantMemberships.Add(new TenantMembership { TenantId = _b, UserId = _seed.Bob.Id });
            db.UserRoles.Add(new UserRole { UserId = _seed.Bob.Id, RoleId = roleInB });
            return Task.CompletedTask;
        });

        await ChangeAsync(_seed.Bob, i => i.RoleIds = [_administratorRole]);
        Assert.Equal(new[] { roleInB, _administratorRole }.Order(), await RolesAsync(_seed.Bob.Id));

        // nor can a role of another company be given or taken from here
        await ChangeAsync(_seed.Bob, i => i.RoleIds = []);
        Assert.Equal([roleInB], await RolesAsync(_seed.Bob.Id));
        await ChangeAsync(_seed.Alice, i => i.RoleIds = [_userRole, roleInB]);
        Assert.Equal([_userRole], await RolesAsync(_seed.Alice.Id));
    }

    [DbFact]
    public async Task Before_deleting_it_is_known_that_the_person_works_elsewhere()
    {
        User guest = await _host.CreateUserAsync(_b, "guest");
        await _host.WriteAsync(db =>
        {
            db.TenantMemberships.Add(new TenantMembership { TenantId = _b, UserId = _seed.Bob.Id });
            db.TenantMemberships.Add(new TenantMembership { TenantId = _a, UserId = guest.Id });
            return Task.CompletedTask;
        });

        Assert.True(await AsAsync(_admin, s => s.HasOtherCompaniesAsync(_seed.Bob.Id)));
        Assert.False(await AsAsync(_admin, s => s.HasOtherCompaniesAsync(_seed.Alice.Id)));
        Assert.False(await AsAsync(_admin, s => s.HasOtherCompaniesAsync(guest.Id)));   // nobody of here: nothing is said, and nothing deleted
        Assert.Equal("The person does not exist.", await AsAsync(_admin, s => s.DeleteAsync(guest.Id, deleteMailbox: false)));

        Assert.Null(await AsAsync(_admin, s => s.DeleteAsync(_seed.Bob.Id, deleteMailbox: true)));
        Assert.Equal((0, 0), await _host.ReadAsync(async db => (
            await db.TenantMemberships.IgnoreQueryFilters().CountAsync(m => m.UserId == _seed.Bob.Id), await db.Mailboxes.CountAsync(m => m.Id == _seed.BobMailbox.Id))));
        Assert.Contains(await LogsAsync(), l => l.Message == "The person 'Bob' was deleted with the personal mailbox.");
    }

    [DbFact]
    public async Task A_person_can_be_changed_although_another_company_registered_the_domain_later()
    {
        User person = await AddAsync(new UserInput { Email = "pia@later.example", DisplayName = "Pia", CreateMailbox = false });
        await _host.WriteAsync(db => Task.FromResult(db.Domains.Add(new Domain { TenantId = _b, Name = "later.example", VerifiedDate = DateTime.UtcNow })));

        person = await ChangeAsync(person, i => (i.Phone, i.DisplayName) = ("+49 30 1234", "Pia Two"));
        Assert.Equal(("pia@later.example", "+49 30 1234", "Pia Two"), (person.Email, person.Phone, person.DisplayName));

        // another address of that domain is a new name and is asked again
        Assert.Equal(AccountNames.EmailTaken, await TryChangeAsync(person, i => i.Email = "pia.two@later.example"));
        Assert.Equal("Enter an e-mail address.", await TryChangeAsync(person, i => i.Email = ""));
        person = await ChangeAsync(person, i => (i.Email, i.Username) = ("", "pia"));
        Assert.Equal((null, "pia"), (person.Email, person.Username));

        List<ActivityLog> logs = await LogsAsync();
        Assert.Contains(logs, l => l.Message == "The sign-in name of 'Pia Two' was changed from pia@later.example to –.");
        Assert.Contains(logs, l => l.Message == "The sign-in name of 'Pia Two' was changed from – to pia.");
    }

    [DbFact]
    public async Task A_refused_change_changes_nothing()
    {
        Assert.Equal(AccountNames.UsernameTaken, await TryChangeAsync(_seed.Bob, i => (i.Username, i.DisplayName, i.RoleIds) = ("alice", "Robert", [_administratorRole])));
        Assert.Equal("The contact address is not valid.", await TryChangeAsync(_seed.Bob, i => (i.ContactEmail, i.DisplayName) = ("nonsense", "Robert")));

        User bob = await _host.ReloadAsync(_seed.Bob);
        Assert.Equal(("bob", "Bob"), (bob.Username, bob.DisplayName));
        Assert.Equal([_userRole], await RolesAsync(bob.Id));
        Assert.DoesNotContain(await LogsAsync(), l => l.Message.Contains("was changed"));
    }

    [DbFact]
    public async Task When_all_sessions_end_the_devices_are_told_nothing_any_more()
    {
        Guid kept = Guid.NewGuid();
        await DeviceAsync(kept);

        // the own new password: this browser goes on
        using (IServiceScope scope = _host.ScopeAs(_seed.Alice))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<UserService>().ChangePasswordAsync(_seed.Alice.Id, "Another-Passw0rd!", kept));
        }

        Assert.Equal((1, 1), await SessionsAndDevicesAsync());

        // a new password from an administrator, or an account that is switched off
        await ChangeAsync(_seed.Alice, i => i.Password = "Third-Passw0rd!");
        Assert.Equal((0, 0), await SessionsAndDevicesAsync());
        Assert.Contains(await LogsAsync(), l => l.Message == "The password of 'Alice' was set.");
        await DeviceAsync(kept);
        await ChangeAsync(_seed.Alice, i => i.IsActive = false);
        Assert.Equal((0, 0), await SessionsAndDevicesAsync());
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    private async Task<T> AsAsync<T>(User user, Func<UserService, Task<T>> act)
    {
        using IServiceScope scope = _host.ScopeAs(user, Everything);
        return await act(scope.ServiceProvider.GetRequiredService<UserService>());
    }

    private Task<(User? User, string? Error)> TryAddAsync(UserInput input)
    {
        input.Password ??= Password;
        return AsAsync(_admin, s => s.CreateAsync(input));
    }

    private async Task<User> AddAsync(UserInput input)
    {
        (User? user, string? error) = await TryAddAsync(input);
        Assert.Null(error);
        return await _host.ReloadAsync(user!);
    }

    private async Task<string?> TryChangeAsync(User user, Action<UserInput> change)
    {
        User now = await _host.ReloadAsync(user);
        var input = new UserInput
        {
            Email = now.Email, Username = now.Username, DisplayName = now.DisplayName, ContactEmail = now.ContactEmail, Phone = now.Phone, IsActive = now.IsActive,
            RoleIds = await RolesAsync(user.Id),
        };
        change(input);
        return await AsAsync(_admin, s => s.UpdateAsync(user.Id, input));
    }

    private async Task<User> ChangeAsync(User user, Action<UserInput> change)
    {
        Assert.Null(await TryChangeAsync(user, change));
        return await _host.ReloadAsync(user);
    }

    private Task<long> RoleAsync(long tenantId, string name) => _host.ReadAsync(db => db.Roles.Where(r => r.TenantId == tenantId && r.Name == name).Select(r => r.Id).SingleAsync());

    private Task<long[]> RolesAsync(long userId) => _host.ReadAsync(db => db.UserRoles.Where(r => r.UserId == userId).OrderBy(r => r.RoleId).Select(r => r.RoleId).ToArrayAsync());

    private Task<List<string>> AddressesAsync(long userId)
        => _host.ReadAsync(db => db.MailboxAliases.Where(a => a.Mailbox!.OwnerUserId == userId).OrderBy(a => a.Address).Select(a => a.Address).ToListAsync());

    private Task<long?> OwnerAsync(long mailboxId) => _host.ReadAsync(db => db.Mailboxes.Where(m => m.Id == mailboxId).Select(m => m.OwnerUserId).SingleAsync());

    private Task<List<ActivityLog>> LogsAsync() => _host.ReadAsync(db => db.ActivityLogs.AsNoTracking().ToListAsync());

    private Task<(int, int, int, int, int)> CountAsync() => _host.ReadAsync(async db => (
        await db.Users.CountAsync(), await db.UserRoles.CountAsync(), await db.Mailboxes.CountAsync(), await db.MailboxAliases.CountAsync(), await db.Domains.CountAsync()));

    private Task MessageAsync(long mailboxId) => _host.WriteAsync(async db =>
    {
        long inbox = await db.MailFolders.Where(f => f.MailboxId == mailboxId && f.Kind == FolderKind.Inbox).Select(f => f.Id).SingleAsync();
        db.MailMessages.Add(new MailMessage { TenantId = _a, MailboxId = mailboxId, FolderId = inbox, Uid = 1, Subject = "Hello", FromAddress = "x@outside.test" });
    });

    private Task<long> ForwardAsync(long mailboxId, long madeBy) => RuleAsync(mailboxId, madeBy, RuleActionType.ForwardTo);

    private async Task<long> RuleAsync(long mailboxId, long madeBy, RuleActionType type)
    {
        using IServiceScope scope = _host.Scope(c => c.RunAs(madeBy, null, true, Everything));
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var rule = new MailRule { TenantId = _a, MailboxId = mailboxId, Name = type.ToString() };
        rule.Actions.Add(new MailRuleAction { TenantId = _a, Type = type, Value = type == RuleActionType.ForwardTo ? "private@outside.test" : null });
        db.MailRules.Add(rule);
        await db.SaveChangesAsync();
        return rule.Id;
    }

    private Task SetRuleAsync(long id, bool active) => _host.WriteAsync(async db => (await db.MailRules.SingleAsync(r => r.Id == id)).IsActive = active);

    private Task<bool> IsActiveAsync(long ruleId) => _host.ReadAsync(db => db.MailRules.Where(r => r.Id == ruleId).Select(r => r.IsActive).SingleAsync());

    /// <summary>Alice has two sessions and one device that gets notifications.</summary>
    private Task DeviceAsync(Guid session) => _host.WriteAsync(async db =>
    {
        await db.UserSessions.Where(s => s.UserId == _seed.Alice.Id).ExecuteDeleteAsync();
        foreach (Guid token in new[] { session, Guid.NewGuid() })
        {
            db.UserSessions.Add(new UserSession { Token = token, UserId = _seed.Alice.Id, TenantId = _a, ExpiresDate = DateTime.UtcNow.AddDays(1), LastSeenDate = DateTime.UtcNow });
        }

        db.PushSubscriptions.Add(new PushSubscription { UserId = _seed.Alice.Id, Endpoint = "https://push.example.test/" + Guid.NewGuid(), P256dh = "key", Auth = "secret", DeviceName = "Phone" });
    });

    private Task<(int Sessions, int Devices)> SessionsAndDevicesAsync() => _host.ReadAsync(async db => (
        await db.UserSessions.CountAsync(s => s.UserId == _seed.Alice.Id), await db.PushSubscriptions.CountAsync(p => p.UserId == _seed.Alice.Id)));
}
