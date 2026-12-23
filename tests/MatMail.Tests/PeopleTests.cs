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
            ("eva@example.test", "alice", null, "Eva", Password, "This username is already taken."),
            ("eva@example.test", null, null, "Eva", "short", SignInService.PasswordTooShortMessage),
            ("eva@example.org", null, null, "Eva", Password, "This e-mail address is taken or belongs to another company."),
            ($"alice@{TestHost.Domain}", null, null, "Eva", Password, "This e-mail address is taken or belongs to another company."),
            ("eva@outside.test", null, null, "Eva", Password, "The mailbox needs an address of your company."),
            ("eva@example.test", null, "eva@example.org", "Eva", Password, "The mailbox needs an address of your company."),   // not whose it is
            ("eva@example.test", null, $"info@{TestHost.Domain}", "Eva", Password, "This address is already taken."),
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
        Assert.Single(await LogsAsync(), l => l.Message == "The owner of the mailbox 'Alice' was changed from alice to carol." && l.TenantId == _a && l.UserId == _admin.Id);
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
    public async Task The_log_names_other_roles_and_an_account_that_was_switched_off()
    {
        await ChangeAsync(_seed.Bob, i => i.Phone = "123");
        Assert.DoesNotContain(await LogsAsync(), l => l.Message.Contains("roles of 'Bob'") || l.Message.Contains("switched"));

        long administrator = await RoleAsync(_a, TenantService.AdministratorRoleName);
        await ChangeAsync(_seed.Bob, i => i.RoleIds = [administrator]);
        await ChangeAsync(_seed.Bob, i => i.IsActive = false);
        await ChangeAsync(_seed.Bob, i => i.IsActive = true);

        string[] about = (await LogsAsync()).OrderBy(l => l.Id).Where(l => l.UserId == _admin.Id && l.Message.Contains("'Bob'") && !l.Message.StartsWith("The person")).Select(l => l.Message).ToArray();
        Assert.Equal(["The roles of 'Bob' were changed.", "The account of 'Bob' was switched off.", "The account of 'Bob' was switched on."], about);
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

    // ---- the list of people and the guests in it (PeopleService) ---------------------------------------------------------------------------

    [DbFact]
    public async Task Guests_are_in_the_list_with_their_roles_here()
    {
        User guest = await GuestAsync();
        await _host.WriteAsync(db =>
        {
            db.UserRoles.Add(new UserRole { UserId = _seed.Bob.Id, RoleId = _administratorRole });
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = _a, MailboxId = _seed.Info.Id, UserId = guest.Id, Access = MailboxAccess.Read });
            return Task.CompletedTask;
        });
        await _host.CreateUserAsync(_b, "stranger");

        (IReadOnlyList<PersonRow> rows, int count) = await ListAsync(new PeopleQuery());

        Assert.Equal(4, count);
        Assert.Equal(["admin", "Alice", "Bob", "Gina Guest"], rows.Select(r => r.Name).Order(StringComparer.OrdinalIgnoreCase));
        PersonRow gina = rows.Single(r => r.IsGuest);
        Assert.Equal((guest.Id, "gina@example.org", true, "Info", null, null), (gina.Id, gina.AccountName, gina.HasEmail, gina.Mailbox, gina.LastSignIn, gina.State));
        Assert.Equal([new RoleLabel(TenantService.UserRoleName, true)], gina.Roles);                 // administrator at home
        PersonRow bob = rows.Single(r => r.Name == "Bob");
        Assert.Equal(($"bob@{TestHost.Domain}", false, PersonState.Active), (bob.Mailbox, bob.HasEmail, bob.State));
        Assert.Equal([TenantService.AdministratorRoleName, TenantService.UserRoleName], bob.Roles.Select(r => r.Name));

        // the administrators of the other company see her at home, with the roles there, and nobody without the permission sees anything
        using (IServiceScope scope = _host.Scope(c => c.RunAs(guest.Id, _b, false, Everything)))
        {
            PersonRow atHome = (await scope.ServiceProvider.GetRequiredService<PeopleService>().ListAsync(new PeopleQuery(Search: "gina"))).Rows.Single();
            Assert.Equal((false, PersonState.Active, "gina@example.org"), (atHome.IsGuest, atHome.State, atHome.Mailbox));
            Assert.Equal([TenantService.AdministratorRoleName], atHome.Roles.Select(r => r.Name));
        }

        using IServiceScope plain = _host.ScopeAs(_seed.Alice);
        Assert.Equal(0, (await plain.ServiceProvider.GetRequiredService<PeopleService>().ListAsync(new PeopleQuery())).Count);
        Assert.Null(await plain.ServiceProvider.GetRequiredService<PeopleService>().GetAsync(_seed.Bob.Id));
    }

    [DbFact]
    public async Task Search_filter_and_order_tell_nothing_of_a_guest()
    {
        User guest = await GuestAsync();
        long administratorInB = await RoleAsync(_b, TenantService.AdministratorRoleName);
        await _host.WriteAsync(async db =>
        {
            DateTime now = DateTime.UtcNow;
            await db.Users.Where(u => u.Id == guest.Id).ExecuteUpdateAsync(s => s
                .SetProperty(u => u.LastLoginDate, now).SetProperty(u => u.Username, "gg").SetProperty(u => u.ContactEmail, "secret@outside.test").SetProperty(u => u.IsActive, false));
            await db.Users.Where(u => u.Id == _seed.Alice.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastLoginDate, now.AddDays(-9)).SetProperty(u => u.ContactEmail, "secret@outside.test"));
            await db.Users.Where(u => u.Id == _seed.Bob.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.LastLoginDate, now.AddDays(-1)).SetProperty(u => u.IsActive, false));
        });

        // what the row does not show is not found: the second name, the contact address, the mailbox and the role at home
        Assert.Equal(["Alice"], await NamesAsync(new PeopleQuery(Search: "secret@")));
        Assert.Empty(await NamesAsync(new PeopleQuery(Search: "gg")));
        Assert.Empty(await NamesAsync(new PeopleQuery(RoleId: administratorInB)));
        Assert.Equal(["Gina Guest"], await NamesAsync(new PeopleQuery(Search: "gina@example")));
        Assert.Empty(await NamesAsync(new PeopleQuery(Search: "%")));                                 // no pattern of the database

        // that a guest is switched off, or when they were here last, is the business of their company
        Assert.Equal(["Bob"], await NamesAsync(new PeopleQuery(Show: "inactive")));
        Assert.Equal(["Bob", "Alice", "admin", "Gina Guest"], await NamesAsync(new PeopleQuery(Sort: "lastlogin_desc")));
        Assert.Equal(["Gina Guest"], await NamesAsync(new PeopleQuery(Show: "guests")));
        Assert.Contains("Gina Guest", await NamesAsync(new PeopleQuery(Show: "nomailbox")));          // her mailbox at home does not count, nor that she is switched off
        Assert.Contains("admin", await NamesAsync(new PeopleQuery(Show: "nomailbox")));
        Assert.DoesNotContain("Alice", await NamesAsync(new PeopleQuery(Show: "nomailbox")));
        Assert.DoesNotContain("Gina Guest", await NamesAsync(new PeopleQuery(Show: "noemail")));
        Assert.Equal(["Gina Guest"], (await NamesAsync(new PeopleQuery(RoleId: _userRole))).Except(["Alice", "Bob"]));

        // the pages
        Assert.Equal((2, 4), await PageAsync(1));
        Assert.Equal((2, 4), await PageAsync(99));
        async Task<(int, int)> PageAsync(int page)
        {
            (IReadOnlyList<PersonRow> rows, int count) = await ListAsync(new PeopleQuery(Page: page, PageSize: 2));
            return (rows.Count, count);
        }
    }

    [DbFact]
    public async Task The_list_finds_who_has_no_second_factor_and_who_comes_from_the_directory()
    {
        User guest = await GuestAsync(), nora = await _host.CreateUserAsync(_a, "nora"), gone = await _host.CreateUserAsync(_a, "gone");
        Assert.False(await AskAsync(s => s.HasDirectoryAsync()));
        await _host.WriteAsync(async db =>
        {
            DirectoryConnection office = new() { TenantId = _a, Name = "Office", Host = "ldap.example.test" }, theirs = new() { TenantId = _b, Name = "Theirs", Host = "ldap.example.org" };
            db.DirectoryConnections.AddRange(office, theirs);
            await db.SaveChangesAsync();
            await db.Users.Where(u => u.Id == nora.Id || u.Id == gone.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DirectoryId, office.Id));
            await db.Users.Where(u => u.Id == gone.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DirectoryDisabledDate, DateTime.UtcNow));
            await db.Users.Where(u => u.Id == guest.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DirectoryId, theirs.Id).SetProperty(u => u.IsActive, false));
            db.UserTotps.AddRange(
                new UserTotp { UserId = _seed.Alice.Id, Secret = "secret", ConfirmedDate = DateTime.UtcNow },
                new UserTotp { UserId = _seed.Bob.Id, Secret = "secret" });   // begun and never finished
        });

        // whoever cannot sign in needs none; that a guest cannot is the business of their company, and so is their directory
        Assert.True(await AskAsync(s => s.HasDirectoryAsync()));
        Assert.Equal(["admin", "Bob", "Gina Guest", "nora"], (await NamesAsync(new PeopleQuery(Show: "nofactor"))).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal(["gone", "nora"], await NamesAsync(new PeopleQuery(Show: "directory")));
    }

    [DbFact]
    public async Task The_page_of_a_guest_tells_nothing_of_home()
    {
        User guest = await GuestAsync();
        User stranger = await _host.CreateUserAsync(_b, "stranger");

        GuestDetails page = (await AskAsync(s => s.GetGuestAsync(guest.Id)))!;
        Assert.Equal(("Gina Guest", "gina@example.org", false, null), (page.Name, page.AccountName, page.TwoFactor, page.Mailbox));
        Assert.Equal([_userRole], page.RoleIds);
        Assert.Equal([new RoleLabel(TenantService.UserRoleName, true)], page.Roles);
        Assert.Equal(
            ["AccountName", "GuestSince", "Id", "Mailbox", "Name", "RoleIds", "Roles", "TwoFactor"],
            typeof(GuestDetails).GetProperties().Select(p => p.Name).Where(n => n != "EqualityContract").Order(StringComparer.Ordinal));

        // the page of a person is for those at home here, the one of a guest for guests, and neither for anybody else
        Assert.Null(await AskAsync(s => s.GetAsync(guest.Id)));
        Assert.Null(await AskAsync(s => s.GetAsync(stranger.Id)));
        Assert.Null(await AskAsync(s => s.GetGuestAsync(stranger.Id)));
        Assert.Null(await AskAsync(s => s.GetGuestAsync(_seed.Bob.Id)));

        PersonDetails bob = (await AskAsync(s => s.GetAsync(_seed.Bob.Id)))!;
        Assert.Equal(("bob", PersonState.Active, false, false, null, $"bob@{TestHost.Domain}"), (bob.User.Username, bob.State, bob.EmailIsProven, bob.TwoFactor, bob.Directory, bob.Mailbox!.Address));
        Assert.Equal([_userRole], bob.RoleIds);
        User typed = await AddAsync(new UserInput { Email = "jana@outside.test", DisplayName = "Jana", CreateMailbox = false });
        User own = await AddAsync(new UserInput { Email = "lena@example.test", DisplayName = "Lena" });
        Assert.Equal((false, true), ((await AskAsync(s => s.GetAsync(typed.Id)))!.EmailIsProven, (await AskAsync(s => s.GetAsync(own.Id)))!.EmailIsProven));
    }

    [DbFact]
    public async Task Nobody_edits_locks_resets_or_deletes_a_guest()
    {
        User guest = await GuestAsync();
        string? hash = guest.PasswordHash;

        foreach (Action<UserInput> change in new Action<UserInput>[]
                 {
                     i => i.DisplayName = "Somebody", i => i.IsActive = false, i => i.Password = "Taken-Over-Passw0rd!", i => i.Email = "taken@example.test", i => i.RoleIds = [_administratorRole],
                 })
        {
            Assert.Equal("The person does not exist.", await TryChangeAsync(guest, change));
        }

        Assert.Equal("The person does not exist.", await AsAsync(_admin, s => s.DeleteAsync(guest.Id, deleteMailbox: true)));

        User now = await _host.ReloadAsync(guest);
        Assert.Equal((hash, "gina@example.org", "Gina Guest", true, _b), (now.PasswordHash, now.Email, now.DisplayName, now.IsActive, now.TenantId));
        Assert.Equal(1, await _host.ReadAsync(db => db.Mailboxes.CountAsync(m => m.OwnerUserId == guest.Id)));

        // what the company decides: what the guest is here
        using IServiceScope scope = _host.ScopeAs(_admin, Everything);
        Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().SetMemberRolesAsync(guest.Id, [_administratorRole]));
        Assert.Equal([_administratorRole], (await AskAsync(s => s.GetGuestAsync(guest.Id)))!.RoleIds);
    }

    [DbFact]
    public async Task An_account_elsewhere_and_a_domain_elsewhere_get_the_same_answer()
    {
        User guest = await GuestAsync();
        await _host.CreateUserAsync(_b, "stranger");
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Username == "stranger")).SetEmail("stranger@outside.test", null));

        // an account of another company, confirmed or not, and a domain of another company where nobody has the address
        Assert.Equal((NewPersonAnswer.Invite, null), await CheckAsync("stranger@outside.test"));
        Assert.Equal((NewPersonAnswer.Invite, null), await CheckAsync("nobody@example.org"));

        // the people of this company and its guests are named: they are in the list
        Assert.Equal((NewPersonAnswer.Here, _seed.Bob.Id), await CheckAsync(" Bob@Example.test"));
        Assert.Equal((NewPersonAnswer.Here, guest.Id), await CheckAsync("gina@example.org"));

        // everybody else can be made, also when another company has only typed the domain
        await _host.WriteAsync(db => Task.FromResult(db.Domains.Add(new Domain { TenantId = _b, Name = "typed.example" })));
        Assert.Equal((NewPersonAnswer.Free, null), await CheckAsync("jana@typed.example"));
        Assert.Equal((NewPersonAnswer.Free, null), await CheckAsync("jana@example.test"));
        foreach (string none in new[] { "", "bob", "jana@", "*@example.test", "a b@example.test" })
        {
            Assert.Equal((NewPersonAnswer.Invalid, null), await CheckAsync(none));
        }

        Assert.DoesNotContain(await LogsAsync(), l => l.Message.Contains("stranger@") || l.Message.Contains("nobody@"));
    }

    [DbFact]
    public async Task Looking_up_people_is_limited()
    {
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(NewPersonAnswer.Free, (await CheckAsync($"person{i}@outside.test")).Answer);
        }

        Assert.Equal((NewPersonAnswer.TooMany, null), await CheckAsync("one-too-many@outside.test"));
        Assert.Equal((NewPersonAnswer.TooMany, null), await CheckAsync("nobody@example.org"));

        // for each administrator
        User other = await _host.CreateUserAsync(_a, "other", roleIds: _administratorRole);
        using IServiceScope scope = _host.ScopeAs(other, Everything);
        Assert.Equal(NewPersonAnswer.Free, (await scope.ServiceProvider.GetRequiredService<PeopleService>().CheckNewAsync("jana@outside.test")).Answer);
    }

    [DbFact]
    public async Task A_whole_department_is_added_in_the_confirmed_domain_of_the_company()
    {
        await _host.WriteAsync(db => Task.FromResult(db.Domains.Add(new Domain { TenantId = _a, Name = "waiting.example" })));
        for (int i = 0; i < 40; i++)
        {
            Assert.Equal(NewPersonAnswer.Free, (await CheckAsync($"person{i}@example.test")).Answer);
        }

        // none of these was counted; a domain nobody has confirmed is a domain like any other
        for (int i = 0; i < 30; i++)
        {
            Assert.Equal(NewPersonAnswer.Free, (await CheckAsync($"person{i}@waiting.example")).Answer);
        }

        Assert.Equal(NewPersonAnswer.TooMany, (await CheckAsync("one-too-many@waiting.example")).Answer);
        Assert.Equal(NewPersonAnswer.Free, (await CheckAsync("one-more@example.test")).Answer);
    }

    [DbFact]
    public async Task A_kept_password_is_only_for_the_administrator_who_typed_it()
    {
        User other = await _host.CreateUserAsync(_a, "other", roleIds: _administratorRole);
        using IServiceScope mine = _host.ScopeAs(_admin, Everything), theirs = _host.ScopeAs(other, Everything);
        KeptPassword kept = mine.ServiceProvider.GetRequiredService<KeptPassword>();

        string held = kept.Keep(Password)!;
        Assert.DoesNotContain(Password, held);
        Assert.Equal((Password, null), kept.Read(null, held));
        Assert.Equal(("Another-Passw0rd!", null), kept.Read("Another-Passw0rd!", held));   // what is typed now counts
        Assert.Equal((null, KeptPassword.Expired), kept.Read(null, "changed on the way"));
        Assert.Equal((null, KeptPassword.Expired), theirs.ServiceProvider.GetRequiredService<KeptPassword>().Read(null, held));

        // nothing typed, nothing kept
        Assert.Null(kept.Keep(""));
        Assert.Equal((null, null), kept.Read(null, null));
    }

    [DbFact]
    public async Task A_role_with_more_than_somebody_may_do_is_shown_and_not_theirs_to_give()
    {
        await _host.CreateRoleAsync(_a, "Archive", requiresTwoFactor: false, Permissions.MailUse);
        await _host.CreateRoleAsync(_b, "Of B", requiresTwoFactor: false, Permissions.MailUse);

        using IServiceScope scope = _host.ScopeAs(_seed.Alice, Permissions.MailUse, Permissions.UsersManage);
        IReadOnlyList<RoleChoice> roles = await scope.ServiceProvider.GetRequiredService<PeopleService>().ListRolesAsync();

        Assert.Equal([("User", true), ("Administrator", false), ("Archive", true)], roles.Select(r => (r.Role.Name, r.Grantable)));
        Assert.All(await AskAsync(s => s.ListRolesAsync()), r => Assert.True(r.Grantable));
    }

    /// <summary>Gina is an administrator of company B with a mailbox there, and a plain guest of A.</summary>
    private async Task<User> GuestAsync()
    {
        User gina;
        long administratorInB = await RoleAsync(_b, TenantService.AdministratorRoleName);
        using (IServiceScope scope = _host.Scope())
        {
            (User? user, string? error) = await scope.ServiceProvider.GetRequiredService<UserService>().CreateAsync(
                new UserInput { Email = "gina@example.org", DisplayName = "Gina Guest", Password = Password, RoleIds = [administratorInB] }, _b);
            Assert.Null(error);
            gina = user!;
        }

        await _host.WriteAsync(db =>
        {
            db.TenantMemberships.Add(new TenantMembership { TenantId = _a, UserId = gina.Id });
            db.UserRoles.Add(new UserRole { UserId = gina.Id, RoleId = _userRole });
            return Task.CompletedTask;
        });
        return await _host.ReloadAsync(gina);
    }

    private async Task<T> AskAsync<T>(Func<PeopleService, Task<T>> ask)
    {
        using IServiceScope scope = _host.ScopeAs(_admin, Everything);
        return await ask(scope.ServiceProvider.GetRequiredService<PeopleService>());
    }

    private Task<(IReadOnlyList<PersonRow> Rows, int Count)> ListAsync(PeopleQuery query) => AskAsync(s => s.ListAsync(query));

    private async Task<string[]> NamesAsync(PeopleQuery query) => (await ListAsync(query)).Rows.Select(r => r.Name).ToArray();

    private Task<(NewPersonAnswer Answer, long? UserId)> CheckAsync(string email) => AskAsync(s => s.CheckNewAsync(email));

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
