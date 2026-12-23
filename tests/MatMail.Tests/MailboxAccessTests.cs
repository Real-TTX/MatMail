using MatMail.Data;
using MatMail.Messaging;
using MatMail.Pages.Admin.Mailboxes;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;

namespace MatMail.Tests;

/// <summary>
/// Who can open which mailbox (<see cref="MailboxAccessService"/>): what a page shows is what opens, and giving an access never crosses a company.
/// Company A is the seed (alice, bob, info@), company B has carol and a shared mailbox; carol is a guest of A.
/// </summary>
public class MailboxAccessTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private Seed _seed = null!;
    private User _adminA = null!, _adminB = null!, _carol = null!, _root = null!;
    private Mailbox _sharedB = null!;
    private long _a, _b;

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync();
        _seed = await _host.SeedAsync();
        _a = _seed.Tenant.Id;
        using (IServiceScope scope = _host.Scope())
        {
            _b = (await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Company B", null)).Tenant!.Id;
            _sharedB = await scope.ServiceProvider.GetRequiredService<MailboxService>().CreateMailboxAsync("Shared of B", MailboxType.Shared, null, _b);
        }

        _adminA = await _host.CreateUserAsync(_a, "admin-a", roleIds: await RoleAsync(_a, TenantService.AdministratorRoleName));
        _adminB = await _host.CreateUserAsync(_b, "admin-b", roleIds: await RoleAsync(_b, TenantService.AdministratorRoleName));
        _root = await _host.CreateUserAsync(_b, "root", isSystemAdmin: true);
        _carol = await _host.CreateUserAsync(_b, "carol");
        long userRole = await RoleAsync(_a, TenantService.UserRoleName);
        await _host.WriteAsync(db =>
        {
            db.TenantMemberships.Add(new TenantMembership { TenantId = _a, UserId = _carol.Id });
            db.UserRoles.Add(new UserRole { UserId = _carol.Id, RoleId = userRole });
            return Task.CompletedTask;
        });
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // ---- giving and taking -----------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Nobody_gives_access_to_a_mailbox_or_to_a_person_of_another_company()
    {
        Assert.Equal("The mailbox does not exist.", await SetAsync(_adminA, _a, _sharedB.Id, _seed.Bob.Id, MailboxAccess.Read));
        Assert.Equal("The mailbox does not exist.", await SetAsync(_adminA, _a, 999_999, _seed.Bob.Id, MailboxAccess.Read));
        Assert.Equal("The person does not belong to this company.", await SetAsync(_adminA, _a, _seed.Info.Id, _adminB.Id, MailboxAccess.Read));
        Assert.Equal("The person does not belong to this company.", await SetAsync(_adminA, _a, _seed.Info.Id, 999_999, MailboxAccess.Read));

        // nor a platform administrator who has the company open for somebody who does not belong to it
        Assert.Equal("The person does not belong to this company.", await SetAsync(_root, _a, _seed.Info.Id, _root.Id, MailboxAccess.Manage));
        Assert.Equal("The person does not belong to this company.", await SetAsync(_root, _b, _sharedB.Id, _seed.Bob.Id, MailboxAccess.Manage));
        Assert.Empty(await GivenAsync());

        // the people of the company and its guests: yes
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, MailboxAccess.Read));
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _carol.Id, MailboxAccess.Send));
        Assert.Equal([(_a, _seed.Bob.Id, MailboxAccess.Read), (_a, _carol.Id, MailboxAccess.Send)], await GivenAsync());

        // the lists to choose from hold nobody and nothing of another company, and not who has it already
        Assert.Equal(["admin-a", "Alice"], (await AsAsync(_adminA, _a, s => s.ListPeopleToPickAsync(_seed.Info.Id))).Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase));
        Assert.Equal([("Alice", $"alice@{TestHost.Domain}")], (await AsAsync(_adminA, _a, s => s.ListMailboxesToPickAsync(_seed.Bob.Id))).Select(m => (m.Name, m.Detail)));
        Assert.Empty(await AsAsync(_adminA, _a, s => s.ListPeopleToPickAsync(_sharedB.Id)));
        Assert.Empty(await AsAsync(_adminA, _a, s => s.ListMailboxesToPickAsync(_adminB.Id)));
    }

    [DbFact]
    public async Task The_owner_and_the_unassigned_mailbox_are_not_for_giving()
    {
        Assert.Equal("The owner always has full control.", await SetAsync(_adminA, _a, _seed.AliceMailbox.Id, _seed.Alice.Id, MailboxAccess.Read));
        Assert.Equal("The owner always has full control.", await SetAsync(_adminA, _a, _seed.AliceMailbox.Id, _seed.Alice.Id, null));
        Assert.Equal("Roles decide who may open this mailbox.", await SetAsync(_adminA, _a, _seed.UnassignedMailboxId, _seed.Bob.Id, MailboxAccess.Read));
        Assert.Equal("Roles decide who may open this mailbox.", await SetAsync(_adminA, _a, _seed.UnassignedMailboxId, _seed.Bob.Id, null));
        Assert.Empty(await GivenAsync());
        Assert.Empty(await AsAsync(_adminA, _a, s => s.ListPeopleToPickAsync(_seed.UnassignedMailboxId)));

        // an access from before, when the page still allowed it, opens the mailbox and can be taken away
        await _host.WriteAsync(db => Task.FromResult(db.MailboxPermissions.Add(
            new MailboxPermission { TenantId = _a, MailboxId = _seed.UnassignedMailboxId, UserId = _seed.Bob.Id, Access = MailboxAccess.Read })));
        Assert.Equal("Roles decide who may open this mailbox.", await SetAsync(_adminA, _a, _seed.UnassignedMailboxId, _seed.Bob.Id, MailboxAccess.Manage));
        Assert.Null(await SetAsync(_adminA, _a, _seed.UnassignedMailboxId, _seed.Bob.Id, null));
        Assert.Empty(await GivenAsync());
    }

    [DbFact]
    public async Task Without_the_permission_nothing_is_listed_or_changed()
    {
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, MailboxAccess.Read));
        foreach (string[] permissions in new[] { new[] { Permissions.MailUse }, [Permissions.MailUse, Permissions.UsersManage] })
        {
            Assert.Equal("You are not allowed to do this.", await SetAsync(_seed.Alice, _a, _seed.Info.Id, _seed.Alice.Id, MailboxAccess.Manage, permissions));
            Assert.Equal("You are not allowed to do this.", await SetAsync(_seed.Alice, _a, _seed.Info.Id, _seed.Bob.Id, null, permissions));
            Assert.Empty(await AsAsync(_seed.Alice, _a, s => s.ListPeopleAsync(_seed.Info.Id), permissions));
            Assert.Empty(await AsAsync(_seed.Alice, _a, s => s.ListPeopleAsync([_seed.Info.Id]), permissions));
            Assert.Empty(await AsAsync(_seed.Alice, _a, s => s.ListForPersonAsync(_seed.Bob.Id), permissions));
            Assert.Empty(await AsAsync(_seed.Alice, _a, s => s.ListPeopleToPickAsync(null), permissions));
            Assert.Empty(await AsAsync(_seed.Alice, _a, s => s.ListMailboxesToPickAsync(_seed.Bob.Id), permissions));
        }

        Assert.Equal([(_a, _seed.Bob.Id, MailboxAccess.Read)], await GivenAsync());

        // the mailboxes of a person need both permissions: who manages mailboxes alone does not look at people
        Assert.Empty(await AsAsync(_seed.Alice, _a, s => s.ListForPersonAsync(_seed.Bob.Id), [Permissions.MailboxesManage]));
        Assert.Equal(["Bob", "Info"], (await AsAsync(_adminA, _a, s => s.ListForPersonAsync(_seed.Bob.Id))).Select(m => m.Name));

        // the own list needs nothing
        Assert.Equal(["Alice"], (await AsAsync(_seed.Alice, _a, s => s.ListMineAsync(), [Permissions.MailUse])).Single().Mailboxes.Select(m => m.Name));
    }

    [DbFact]
    public async Task Every_change_of_access_is_in_the_log()
    {
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, MailboxAccess.Send));
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, MailboxAccess.Send));       // nothing changes, nothing is said
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, MailboxAccess.Manage));
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, null));
        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, null));

        List<ActivityLog> logs = await _host.ReadAsync(db => db.ActivityLogs.AsNoTracking().Where(l => l.Message.Contains("mailbox 'Info'")).OrderBy(l => l.Id).ToListAsync());
        Assert.Equal(
            [
                "'bob' got access to the mailbox 'Info': Read, edit and send.",
                "The access of 'bob' to the mailbox 'Info' was changed from Read, edit and send to Full control.",
                "The access of 'bob' to the mailbox 'Info' was taken away.",
            ],
            logs.Select(l => l.Message));
        Assert.All(logs, l => Assert.Equal((ActivityCategory.Admin, _a, _adminA.Id), (l.Category, l.TenantId, l.UserId)));
    }

    [DbFact]
    public async Task Nobody_is_given_an_access_while_they_leave()
    {
        // both at the same moment, several times: whatever comes first, nobody who has left keeps an access
        for (int round = 0; round < 5; round++)
        {
            await Task.WhenAll(
                SetAsync(_adminA, _a, _seed.Info.Id, _carol.Id, MailboxAccess.Manage),
                Task.Run(async () =>
                {
                    using IServiceScope scope = Scope(_carol, _a);
                    Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().LeaveAsync(_a));
                }));
            Assert.Empty(await GivenAsync());
            await _host.WriteAsync(db => Task.FromResult(db.TenantMemberships.Add(new TenantMembership { TenantId = _a, UserId = _carol.Id })));
        }
    }

    // ---- what is shown ---------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Who_gave_it_is_named_only_while_they_belong_to_the_company()
    {
        async Task<string?> GiverAsync() => (await AsAsync(_seed.Bob, _a, s => s.ListMineAsync(), [Permissions.MailUse])).Single().Mailboxes.Single(m => m.Reason == AccessReason.Given).GivenBy;

        Assert.Null(await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, MailboxAccess.Read));
        Assert.Equal("admin-a", await GiverAsync());
        MailboxPerson bob = (await AsAsync(_adminA, _a, s => s.ListPeopleAsync(_seed.Info.Id))).Single(p => p.UserId == _seed.Bob.Id);
        Assert.Equal(("admin-a", true), (bob.GivenBy, bob.GivenDate > DateTime.UtcNow.AddMinutes(-5)));

        // a guest of the company is named, also when they have to do with another one
        await GivenByAsync(_carol.Id);
        Assert.Equal("carol", await GiverAsync());
        await _host.WriteAsync(db => db.TenantMemberships.Where(m => m.UserId == _carol.Id).ExecuteDeleteAsync());
        Assert.Null(await GiverAsync());

        // a platform administrator who was only here to help is no name, and nobody from elsewhere is
        await GivenByAsync(_root.Id);
        Assert.Equal("Platform administrator", await GiverAsync());
        await GivenByAsync(_adminB.Id);
        Assert.Null(await GiverAsync());
        await GivenByAsync(null);
        Assert.Null(await GiverAsync());
        Assert.NotNull((await AsAsync(_seed.Bob, _a, s => s.ListMineAsync(), [Permissions.MailUse])).Single().Mailboxes.Single(m => m.Reason == AccessReason.Given).GivenDate);
    }

    [DbFact]
    public async Task What_the_pages_show_is_what_opens()
    {
        Role helper = await _host.CreateRoleAsync(_a, "Helpers", requiresTwoFactor: false, Permissions.MailUse, Permissions.UnassignedManage);
        await _host.WriteAsync(db =>
        {
            db.UserRoles.Add(new UserRole { UserId = _carol.Id, RoleId = helper.Id });
            db.TenantMemberships.Add(new TenantMembership { TenantId = _a, UserId = _root.Id });
            return Task.CompletedTask;
        });
        await SetAsync(_adminA, _a, _seed.Info.Id, _carol.Id, MailboxAccess.Send);
        await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Alice.Id, MailboxAccess.Edit);
        await SetAsync(_adminA, _a, _seed.AliceMailbox.Id, _seed.Bob.Id, MailboxAccess.Manage);
        await SetAsync(_adminA, _a, _seed.AliceMailbox.Id, _root.Id, MailboxAccess.Read);
        long off = await _host.ReadAsync(async db =>
        {
            var box = new Mailbox { TenantId = _a, Name = "Switched off", Type = MailboxType.Shared, IsActive = false };
            db.Mailboxes.Add(box);
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = _a, Mailbox = box, UserId = _seed.Bob.Id, Access = MailboxAccess.Read });
            await db.SaveChangesAsync();
            return box.Id;
        });

        long[] boxes = await _host.ReadAsync(db => db.Mailboxes.Where(m => m.TenantId == _a && m.IsActive).Select(m => m.Id).ToArrayAsync());
        Dictionary<long, IReadOnlyList<MailboxPerson>> people = await AsAsync(_adminA, _a, s => s.ListPeopleAsync(boxes));
        Assert.Equal(boxes.Order(), people.Keys.Order());
        foreach (User user in new[] { _seed.Alice, _seed.Bob, _adminA, _carol, _root })
        {
            // the rule the web client and the mail servers use
            string opens = Text(await OpensAsync(user, _a));
            IReadOnlyList<MailboxAccessRow> mine = (await AsAsync(user, _a, s => s.ListMineAsync(), [Permissions.MailUse])).Single(c => c.IsOpen).Mailboxes;
            Assert.Equal((user.Username, opens), (user.Username, Text(mine.Select(m => (m.MailboxId, m.Access)))));
            Assert.Equal((user.Username, opens), (user.Username, Text((await AsAsync(_adminA, _a, s => s.ListForPersonAsync(user.Id))).Select(m => (m.MailboxId, m.Access)))));
            Assert.Equal((user.Username, opens), (user.Username, Text(people.SelectMany(p => p.Value.Where(x => x.UserId == user.Id).Select(x => (p.Key, x.Access))))));
            Assert.DoesNotContain(mine, m => m.MailboxId == off);
        }

        // and why
        MailboxAccessRow unassigned = (await AsAsync(_carol, _a, s => s.ListMineAsync(), [Permissions.MailUse])).Single(c => c.IsOpen).Mailboxes.Single(m => m.Type == MailboxType.Unassigned);
        Assert.Equal((AccessReason.Role, new RoleLabel("Helpers", false), MailboxAccess.Edit), (unassigned.Reason, unassigned.Role, unassigned.Access));
        MailboxPerson admin = people[_seed.UnassignedMailboxId].Single(p => p.UserId == _adminA.Id);
        Assert.Equal((AccessReason.Role, new RoleLabel(TenantService.AdministratorRoleName, true)), (admin.Reason, admin.Role));
        MailboxPerson root = people[_seed.UnassignedMailboxId].Single(p => p.UserId == _root.Id);
        Assert.Equal((AccessReason.Platform, null, true), (root.Reason, root.Role, root.IsGuest));
        Assert.Equal(AccessReason.Own, people[_seed.AliceMailbox.Id][0].Reason);
        Assert.Equal(_seed.Alice.Id, people[_seed.AliceMailbox.Id][0].UserId);

        // the companies: home first, and what somebody can open there stays there
        IReadOnlyList<CompanyMailboxes> carols = await AsAsync(_carol, _a, s => s.ListMineAsync(), [Permissions.MailUse]);
        Assert.Equal([("Company B", true, false), ("Home", false, true)], carols.Select(c => (c.Company.Name, c.Company.IsHome, c.IsOpen)));
        Assert.Empty(carols[0].Mailboxes);

        // the administrators of one company are told nothing of the other
        Assert.All(await AsAsync(_adminB, _b, s => s.ListForPersonAsync(_carol.Id)), m => Assert.Equal(_sharedB.Id, m.MailboxId));
        Assert.Empty(await AsAsync(_adminB, _b, s => s.ListForPersonAsync(_seed.Bob.Id)));
        Assert.Empty(await AsAsync(_adminB, _b, s => s.ListPeopleAsync(_seed.Info.Id)));
    }

    [DbFact]
    public async Task Every_line_is_true_whatever_somebody_has_been_given()
    {
        Role helpers = await _host.CreateRoleAsync(_a, "Helpers", requiresTwoFactor: false, Permissions.MailUse, Permissions.UnassignedManage);
        long[] roles = [helpers.Id, await RoleAsync(_a, TenantService.AdministratorRoleName), await RoleAsync(_a, TenantService.UserRoleName)];
        User platform = await _host.CreateUserAsync(_a, "platform", isSystemAdmin: true), off = await _host.CreateUserAsync(_a, "off"), gone = await _host.CreateUserAsync(_b, "gone");
        long spare = 0, closed = 0;
        await _host.WriteAsync(async db =>
        {
            db.TenantMemberships.AddRange(new TenantMembership { TenantId = _a, UserId = _root.Id }, new TenantMembership { TenantId = _a, UserId = gone.Id });
            db.UserRoles.Add(new UserRole { UserId = _seed.Bob.Id, RoleId = await db.Roles.Where(r => r.TenantId == _b && r.Name == TenantService.AdministratorRoleName).Select(r => r.Id).SingleAsync() });
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = _b, MailboxId = _sharedB.Id, UserId = _carol.Id, Access = MailboxAccess.Manage });
            Mailbox one = new() { TenantId = _a, Name = "Spare", Type = MailboxType.Personal }, two = new() { TenantId = _a, Name = "Closed", Type = MailboxType.Shared, IsActive = false };
            db.Mailboxes.AddRange(one, two);
            (await db.Users.SingleAsync(u => u.Id == off.Id)).IsActive = false;
            (await db.Users.SingleAsync(u => u.Id == gone.Id)).DirectoryDisabledDate = DateTime.UtcNow;
            await db.SaveChangesAsync();
            (spare, closed) = (one.Id, two.Id);
        });
        User[] people = [_seed.Alice, _seed.Bob, _adminA, _carol, _root, platform, off, gone];
        long[] personal = [_seed.AliceMailbox.Id, _seed.BobMailbox.Id, spare], boxes = [.. personal, _seed.Info.Id, closed, _seed.UnassignedMailboxId];

        var random = new Random(20261222);
        for (int round = 0; round < 8; round++)
        {
            await DealAsync(random, people, personal, boxes, roles);
            Dictionary<long, IReadOnlyList<MailboxPerson>> lists = await AsAsync(_adminA, _a, s => s.ListPeopleAsync(boxes));
            long[] on = await _host.ReadAsync(db => db.Mailboxes.Where(m => m.TenantId == _a && m.IsActive).Select(m => m.Id).ToArrayAsync());
            foreach (User user in people)
            {
                string where = $"round {round}, {user.Username}: ";
                string opens = where + Text(await OpensAsync(user, _a));
                IReadOnlyList<MailboxAccessRow> rows = await AsAsync(_adminA, _a, s => s.ListForPersonAsync(user.Id));
                Assert.Equal(opens, where + Text(rows.Select(m => (m.MailboxId, m.Access))));
                Assert.Equal(opens, where + Text((await AsAsync(user, _a, s => s.ListMineAsync(), [Permissions.MailUse])).Single(c => c.IsOpen).Mailboxes.Select(m => (m.MailboxId, m.Access))));
                foreach (MailboxAccessRow row in rows)
                {
                    Assert.Equal(where + await ReasonAsync(user, row.MailboxId), where + row.Reason);
                    Assert.Equal(row.Reason == AccessReason.Role, row.Role is not null);
                }

                // The mailbox names everybody who can open it, for the same reason. Who may not sign in is there only with what is theirs or was given,
                // and marked; that a guest may not (at home) is told nowhere.
                bool comesIn = user.Id != off.Id;
                Assert.All(lists.Values.SelectMany(l => l).Where(p => p.UserId == user.Id), p => Assert.Equal(!comesIn, p.IsOff));
                Assert.Equal(
                    where + string.Join(" ", rows.Where(r => comesIn || r.Reason is AccessReason.Own or AccessReason.Given).OrderBy(r => r.MailboxId).Select(r => (r.MailboxId, r.Access, r.Reason, r.Role, r.GivenBy))),
                    where + string.Join(" ", lists.Where(l => on.Contains(l.Key)).OrderBy(l => l.Key).SelectMany(l => l.Value.Where(p => p.UserId == user.Id).Select(p => (l.Key, p.Access, p.Reason, p.Role, p.GivenBy)))));
            }
        }
    }

    /// <summary>Deals the mailboxes of A, accesses and roles anew.</summary>
    private Task DealAsync(Random random, User[] people, long[] personal, long[] boxes, long[] roles) => _host.WriteAsync(async db =>
    {
        await db.MailboxPermissions.Where(p => p.TenantId == _a).ExecuteDeleteAsync();
        await db.UserRoles.Where(r => roles.Contains(r.RoleId) && r.UserId != _adminA.Id).ExecuteDeleteAsync();
        long?[] owners = [.. people.Select(p => (long?)p.Id), null, null];
        random.Shuffle(owners);
        for (int i = 0; i < personal.Length; i++)
        {
            (long id, long? owner) = (personal[i], owners[i]);
            await db.Mailboxes.Where(m => m.Id == id).ExecuteUpdateAsync(s => s.SetProperty(m => m.OwnerUserId, owner).SetProperty(m => m.IsActive, random.Next(5) > 0));
        }

        foreach (User user in people)
        {
            db.MailboxPermissions.AddRange(boxes.Where(_ => random.Next(3) == 0).Select(id => new MailboxPermission { TenantId = _a, MailboxId = id, UserId = user.Id, Access = (MailboxAccess)random.Next(1, 5) }));
            db.UserRoles.AddRange(roles.Where(_ => user.Id != _adminA.Id && random.Next(3) == 0).Select(id => new UserRole { UserId = user.Id, RoleId = id }));
        }
    });

    /// <summary>Why somebody can open a mailbox of A, from the rows alone.</summary>
    private Task<AccessReason> ReasonAsync(User user, long mailboxId) => _host.ReadAsync(async db =>
        await db.Mailboxes.AnyAsync(m => m.Id == mailboxId && m.OwnerUserId == user.Id) ? AccessReason.Own
        : await db.MailboxPermissions.AnyAsync(p => p.MailboxId == mailboxId && p.UserId == user.Id) ? AccessReason.Given
        : (await db.UserRoles.Where(r => r.UserId == user.Id && r.Role!.TenantId == _a).Select(r => r.Role!.Permissions).ToListAsync()).Exists(p => p.Contains(Permissions.UnassignedManage)) ? AccessReason.Role
        : AccessReason.Platform);

    [DbFact]
    public async Task A_company_a_platform_administrator_only_looks_into_is_in_their_list_while_it_is_open()
    {
        IReadOnlyList<CompanyMailboxes> companies = await AsAsync(_root, _a, s => s.ListMineAsync());
        Assert.Equal([("Company B", false), ("Home", true)], companies.Select(c => (c.Company.Name, c.IsOpen)));
        Assert.Equal([(MailboxType.Unassigned, AccessReason.Platform)], companies[1].Mailboxes.Select(m => (m.Type, m.Reason)));

        // but the people of the company do not see them at the mailbox: they do not belong to it
        Assert.DoesNotContain(await AsAsync(_adminA, _a, s => s.ListPeopleAsync(_seed.UnassignedMailboxId)), p => p.UserId == _root.Id);
        Assert.Equal(["Company B"], (await AsAsync(_root, _b, s => s.ListMineAsync())).Select(c => c.Company.Name));
    }

    [DbFact]
    public async Task Guests_are_shown_and_an_owner_is_never_a_number()
    {
        await _host.WriteAsync(async db => (await db.Users.SingleAsync(u => u.Id == _carol.Id)).SetEmail("carol@outside.test", DateTime.UtcNow));
        Mailbox box;
        using (IServiceScope scope = _host.Scope())
        {
            box = await scope.ServiceProvider.GetRequiredService<MailboxService>().CreateMailboxAsync("Carol here", MailboxType.Personal, _carol.Id, _a);
        }

        await SetAsync(_adminA, _a, _seed.Info.Id, _carol.Id, MailboxAccess.Read);

        MailboxPerson owner = Assert.Single(await AsAsync(_adminA, _a, s => s.ListPeopleAsync(box.Id)));
        Assert.Equal((_carol.Id, "carol", "carol@outside.test", true, AccessReason.Own), (owner.UserId, owner.Name, owner.AccountName, owner.IsGuest, owner.Reason));
        MailboxPerson guest = Assert.Single(await AsAsync(_adminA, _a, s => s.ListPeopleAsync(_seed.Info.Id)));
        Assert.Equal((_carol.Id, "carol", true, AccessReason.Given), (guest.UserId, guest.Name, guest.IsGuest, guest.Reason));

        // who could own a mailbox: everybody of the company without one, guests with their mark
        Assert.Equal([("admin-a", "admin-a", false)], (await AsAsync(_adminA, _a, s => s.ListPeopleToPickAsync(null))).Select(p => (p.Name, p.Detail, p.IsGuest)));
        await _host.WriteAsync(db => db.Mailboxes.Where(m => m.Id == box.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.OwnerUserId, (long?)null)));
        Assert.Equal(
            [("admin-a", "admin-a", false), ("carol", "carol@outside.test", true)],
            (await AsAsync(_adminA, _a, s => s.ListPeopleToPickAsync(null))).Select(p => (p.Name, p.Detail, p.IsGuest)).OrderBy(p => p.Name));
        Assert.Empty(await AsAsync(_adminA, _a, s => s.ListPeopleAsync(box.Id)));

        // two people of the same name are told apart by the name of the account
        await _host.WriteAsync(db => db.Users.Where(u => u.Id == _carol.Id || u.Id == _adminA.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, "Jana Example")));
        Assert.Equal(["admin-a", "carol@outside.test"], (await AsAsync(_adminA, _a, s => s.ListPeopleToPickAsync(null))).Select(p => p.Detail).Order());
    }

    /// <summary>The list of the people shows such a guest without a word: whoever compared the two would know what happened at their home.</summary>
    [DbTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_guest_who_is_switched_off_at_home_can_be_chosen_like_every_other(bool byDirectory)
    {
        await _host.WriteAsync(async db =>
        {
            foreach (User person in await db.Users.Where(u => u.Id == _carol.Id || u.Id == _seed.Bob.Id).ToListAsync())
            {
                person.IsActive = byDirectory;
                person.DirectoryDisabledDate = byDirectory ? DateTime.UtcNow : null;
            }
        });

        // for an access, and as the owner of a mailbox; somebody of the company who cannot sign in is offered in neither
        foreach (long? mailbox in new long?[] { _seed.Info.Id, null })
        {
            long[] offered = [.. (await AsAsync(_adminA, _a, s => s.ListPeopleToPickAsync(mailbox))).Select(p => p.Id)];
            Assert.Contains(_carol.Id, offered);
            Assert.DoesNotContain(_seed.Bob.Id, offered);
        }
    }

    [DbFact]
    public async Task A_mailbox_is_found_by_the_name_of_its_people_guests_too()
    {
        long box = await _host.ReadAsync(async db =>
        {
            var created = new Mailbox { TenantId = _a, Name = "Sales", Type = MailboxType.Personal, OwnerUserId = _carol.Id };
            db.Mailboxes.AddRange(created, new Mailbox { TenantId = _b, Name = "At home", Type = MailboxType.Personal, OwnerUserId = _carol.Id });
            await db.SaveChangesAsync();
            return created.Id;
        });

        async Task<(long, string)[]> SearchAsync(string text)
        {
            using IServiceScope scope = Scope(_adminA, _a);
            var page = new IndexModel(scope.ServiceProvider.GetRequiredService<MailboxService>(), scope.ServiceProvider.GetRequiredService<MailboxAccessService>())
            {
                Search = text, PageContext = new PageContext { HttpContext = new DefaultHttpContext() },
            };
            await page.OnGetAsync();
            return page.Paged.Rows.Select(m => (m.Id, page.NamesOf(m.Id))).ToArray();
        }

        Assert.Equal([(box, "carol")], await SearchAsync("carol"));
        Assert.Equal([(_seed.AliceMailbox.Id, "Alice")], await SearchAsync("alice"));
        Assert.Empty(await SearchAsync("admin-b"));
        Assert.Empty(await SearchAsync("nobody of this name"));

        // somebody the mailbox was given to finds it too, and stands beside it
        await SetAsync(_adminA, _a, box, _adminA.Id, MailboxAccess.Read);
        Assert.Equal([(box, "carol, admin-a")], await SearchAsync("admin-a"));
    }

    [DbFact]
    public async Task The_form_says_why_somebody_cannot_get_a_mailbox()
    {
        async Task<(string? AsksFor, string[] Errors)> GiveToAsync(long personId)
        {
            using IServiceScope scope = Scope(_adminA, _a);
            IServiceProvider services = scope.ServiceProvider;
            var http = new DefaultHttpContext();
            var page = new EditModel(
                services.GetRequiredService<MailboxService>(), services.GetRequiredService<MailboxAccessService>(), services.GetRequiredService<MailboxUsageService>(),
                services.GetRequiredService<AccountNames>(), services.GetRequiredService<PeopleService>(), services.GetRequiredService<CurrentUser>(),
                services.GetRequiredService<IStringLocalizer<SharedResource>>())
            {
                Id = _seed.AliceMailbox.Id, PageContext = new PageContext { HttpContext = http },
                Input = new EditModel.InputModel { Name = "Alice", Type = nameof(MailboxType.Personal), OwnerUserId = personId, IsActive = true },
            };
            Assert.IsType<PageResult>(await page.OnPostAsync());
            return (page.AsksFor, page.ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage).ToArray());
        }

        // The form was open while Bob got a mailbox: he belongs to the company, that is not what is wrong.
        Assert.Equal([await TextAsync(MailboxService.HasMailbox)], (await GiveToAsync(_seed.Bob.Id)).Errors);
        Assert.Equal([await TextAsync(MailboxService.NotInCompany)], (await GiveToAsync(_adminB.Id)).Errors);
        (string? asksFor, string[] errors) = await GiveToAsync(_carol.Id);
        Assert.Equal(("carol", 0), (asksFor, errors.Length));
        Assert.Equal(_seed.Alice.Id, await _host.ReadAsync(db => db.Mailboxes.Where(m => m.Id == _seed.AliceMailbox.Id).Select(m => m.OwnerUserId).SingleAsync()));
    }

    // ---- the mailboxes themselves ----------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_list_of_mailboxes_filters_sorts_and_keeps_unassigned_at_the_end()
    {
        await SetAsync(_adminA, _a, _seed.Info.Id, _seed.Bob.Id, MailboxAccess.Read);
        await _host.WriteAsync(async db => await db.MailboxAliases.AddAsync(new MailboxAlias { TenantId = _a, MailboxId = _seed.Info.Id, Address = "a-first@example.test" }));

        async Task<string> NamesAsync(MailboxQuery query) => string.Join(", ", (await MailboxesAsync(_adminA, s => s.ListAsync(query))).Rows.Select(m => m.Name));

        Assert.Equal("Alice, Bob, Info, Unassigned", await NamesAsync(new MailboxQuery()));
        Assert.Equal("Info, Bob, Alice, Unassigned", await NamesAsync(new MailboxQuery(Sort: "name_desc")));
        Assert.Equal("Info", await NamesAsync(new MailboxQuery(Type: MailboxType.Shared)));
        Assert.Equal("Info", await NamesAsync(new MailboxQuery(Search: "A-FIRST@")));
        Assert.Equal("", await NamesAsync(new MailboxQuery(Search: "100%")));

        // by a person: what they own and what they were given
        Assert.Equal("Bob, Info", await NamesAsync(new MailboxQuery(Search: "robert", People: [_seed.Bob.Id])));

        // the primary address stands in the list, not the first by letters
        MailboxRow info = (await MailboxesAsync(_adminA, s => s.ListAsync(new MailboxQuery(Search: "info")))).Rows.Single();
        Assert.Equal(($"info@{TestHost.Domain}", 2, false, true), (info.Address, info.AddressCount, info.HasOwner, info.IsActive));

        Assert.Null(await MailboxesAsync(_adminA, s => s.SaveAsync(_seed.Info.Id, new MailboxInput(" Office ", " ", IsActive: false, QuotaBytes: 5000))));
        Assert.Equal("Office", await NamesAsync(new MailboxQuery(Status: "inactive")));
        Mailbox saved = (await MailboxesAsync(_adminA, s => s.GetAsync(_seed.Info.Id)))!;
        Assert.Equal(("Office", null, 5000L), (saved.Name, saved.Description, saved.QuotaBytes));
        Assert.Equal(MailboxService.NameMissing, await MailboxesAsync(_adminA, s => s.SaveAsync(_seed.Info.Id, new MailboxInput(" ", null, true, null))));
    }

    [DbFact]
    public async Task Deleting_or_switching_off_a_mailbox_reads_the_sessions_of_its_people_again()
    {
        await SetAsync(_adminA, _a, _seed.AliceMailbox.Id, _seed.Bob.Id, MailboxAccess.Read);
        var cache = _host.Services.GetRequiredService<SessionCache>();
        (long User, Guid Token)[] sessions = [(_seed.Alice.Id, Guid.NewGuid()), (_seed.Bob.Id, Guid.NewGuid()), (_adminA.Id, Guid.NewGuid())];
        void Remember() => Array.ForEach(sessions, s => cache.Set(s.Token, new SessionSnapshot(
            s.User, _a, "Home", _a, "", "", false, false, [], null, null, null, null, null, null, false, DateTime.UtcNow.AddHours(1), false, false)));
        bool[] Known() => Array.ConvertAll(sessions, s => cache.TryGet(s.Token, out _));

        Remember();
        await MailboxesAsync(_adminA, s => s.SaveAsync(_seed.AliceMailbox.Id, new MailboxInput("Alice", "Only words", IsActive: true, null)));
        Assert.Equal([true, true, true], Known());
        await MailboxesAsync(_adminA, s => s.SaveAsync(_seed.AliceMailbox.Id, new MailboxInput("Alice", null, IsActive: false, null)));
        Assert.Equal([false, false, true], Known());

        Remember();
        Assert.True(await MailboxesAsync(_adminA, s => s.DeleteAsync(_seed.AliceMailbox.Id)));
        Assert.Equal([false, false, true], Known());
        Assert.False(await _host.ReadAsync(db => db.MailboxPermissions.AnyAsync()));
        Assert.Contains(await _host.ReadAsync(db => db.ActivityLogs.Select(l => l.Message).ToListAsync()), m => m == "The mailbox 'Alice' was deleted.");
        Assert.False(await MailboxesAsync(_adminA, s => s.DeleteAsync(_seed.AliceMailbox.Id)));
    }

    [DbFact]
    public async Task Unassigned_and_the_mailboxes_of_other_companies_are_neither_changed_nor_deleted()
    {
        foreach (long id in new[] { _seed.UnassignedMailboxId, _sharedB.Id })
        {
            Assert.False(await MailboxesAsync(_adminA, s => s.DeleteAsync(id)));
            Assert.Equal(MailboxService.NoMailbox, await MailboxesAsync(_adminA, s => s.SaveAsync(id, new MailboxInput("Mine", null, false, null))));
        }

        Assert.Null(await MailboxesAsync(_adminA, s => s.GetAsync(_sharedB.Id)));
        Assert.Equal(2, await _host.ReadAsync(db => db.Mailboxes.CountAsync(m => (m.Id == _seed.UnassignedMailboxId || m.Id == _sharedB.Id) && m.IsActive && m.Name != "Mine")));
    }

    [DbFact]
    public async Task One_address_is_the_primary_one_and_a_catch_all_never_is()
    {
        (long second, long catchAll) = await _host.ReadAsync(async db =>
        {
            var more = new MailboxAlias { TenantId = _a, MailboxId = _seed.AliceMailbox.Id, Address = "also-alice@example.test" };
            var all = new MailboxAlias { TenantId = _a, MailboxId = _seed.AliceMailbox.Id, Address = "*@example.test" };
            db.MailboxAliases.AddRange(more, all);
            await db.SaveChangesAsync();
            return (more.Id, all.Id);
        });

        Task<string> PrimaryAsync() => _host.ReadAsync(async db => string.Join(", ", await db.MailboxAliases.Where(a => a.MailboxId == _seed.AliceMailbox.Id && a.IsPrimary).Select(a => a.Address).ToListAsync()));

        Assert.True(await MailboxesAsync(_adminA, s => s.MakePrimaryAsync(_seed.AliceMailbox.Id, second)));
        Assert.Equal("also-alice@example.test", await PrimaryAsync());
        Assert.False(await MailboxesAsync(_adminA, s => s.MakePrimaryAsync(_seed.AliceMailbox.Id, catchAll)));
        Assert.False(await MailboxesAsync(_adminA, s => s.MakePrimaryAsync(_seed.BobMailbox.Id, second)));   // the address of another mailbox
        Assert.False(await MailboxesAsync(_adminB, s => s.MakePrimaryAsync(_seed.AliceMailbox.Id, second)));
        Assert.Equal("also-alice@example.test", await PrimaryAsync());
    }

    private async Task<T> MailboxesAsync<T>(User user, Func<MailboxService, Task<T>> ask)
    {
        using IServiceScope scope = Scope(user, user.TenantId);
        return await ask(scope.ServiceProvider.GetRequiredService<MailboxService>());
    }

    private Task<string> TextAsync(string key)
    {
        using IServiceScope scope = _host.Scope();
        return Task.FromResult(scope.ServiceProvider.GetRequiredService<IStringLocalizer<SharedResource>>()[key].Value);
    }

    // ---- helpers ---------------------------------------------------------------------------------------------------------------------------

    private static string Text(IEnumerable<(long Mailbox, MailboxAccess Access)> rows) => string.Join(" ", rows.Order().Select(r => $"{r.Mailbox}:{r.Access}"));

    private IServiceScope Scope(User user, long tenantId, params string[] permissions)
        => _host.Scope(c => c.RunAs(user.Id, tenantId, user.IsSystemAdmin, permissions.Length > 0 ? permissions : Permissions.All, user.DisplayName));

    private async Task<T> AsAsync<T>(User user, long tenantId, Func<MailboxAccessService, Task<T>> ask, string[]? permissions = null)
    {
        using IServiceScope scope = Scope(user, tenantId, permissions ?? []);
        return await ask(scope.ServiceProvider.GetRequiredService<MailboxAccessService>());
    }

    private Task<string?> SetAsync(User user, long tenantId, long mailboxId, long personId, MailboxAccess? level, string[]? permissions = null)
        => AsAsync(user, tenantId, s => s.SetAccessAsync(mailboxId, personId, level), permissions);

    private async Task<List<(long, MailboxAccess)>> OpensAsync(User user, long tenantId)
    {
        using IServiceScope scope = _host.Scope();
        var access = scope.ServiceProvider.GetRequiredService<MailAccessService>();
        MailUser person = (await access.LoadUserAsync(user.Id, tenantId))!;
        access.Apply(person);
        return (await access.GetMailboxesAsync(person)).Select(m => (m.Mailbox.Id, m.Access)).ToList();
    }

    private Task GivenByAsync(long? userId) => _host.WriteAsync(db => db.MailboxPermissions.ExecuteUpdateAsync(s => s.SetProperty(p => p.CreateUserId, userId)));

    private Task<(long, long, MailboxAccess)[]> GivenAsync() => _host.ReadAsync(async db
        => (await db.MailboxPermissions.AsNoTracking().OrderBy(p => p.Id).ToListAsync()).Select(p => (p.TenantId, p.UserId, p.Access)).ToArray());

    private Task<long> RoleAsync(long tenantId, string name) => _host.ReadAsync(db => db.Roles.Where(r => r.TenantId == tenantId && r.Name == name).Select(r => r.Id).SingleAsync());
}
