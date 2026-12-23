using System.Reflection;
using System.Security.Claims;
using System.Text.RegularExpressions;
using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Localization;
using MimeKit;

namespace MatMail.Tests;

/// <summary>
/// People who work in several tenants (docs/concept-tenant-memberships.md): the tenant boundary is the most dangerous place of the
/// program, so these tests first try to cross it without permission. Tenant "Home" (seed) is A, tenant "Other" is B; carol lives in A.
/// </summary>
public class TenantMembershipTests : IAsyncLifetime
{
    private const string Carol = $"carol@{TestHost.Domain}";
    private const string Dave = $"dave@{TestHost.Domain}";

    private TestHost _host = null!;
    private Seed _seed = null!;
    private Tenant _b = null!;
    private User _adminA = null!;
    private User _adminB = null!;
    private User _carol = null!;
    private User _dave = null!;
    private long _a;
    private Role _adminRoleA = null!;
    private Role _adminRoleB = null!;
    private Role _userRoleB = null!;

    public async Task InitializeAsync()
    {
        // with the German texts, as in the application: the notice is written in the language of the person
        _host = await TestHost.CreateAsync(configureServices: services => services.Configure<LocalizationOptions>(o => o.ResourcesPath = "Resources"));
        _seed = await _host.SeedAsync();
        _a = _seed.Tenant.Id;

        using (IServiceScope scope = _host.Scope())
        {
            (Tenant? tenant, string? error) = await scope.ServiceProvider.GetRequiredService<TenantService>().CreateAsync("Other", null);
            Assert.Null(error);
            _b = tenant!;
        }

        _adminRoleA = await RoleAsync(_a, TenantService.AdministratorRoleName);
        _adminRoleB = await RoleAsync(_b.Id, TenantService.AdministratorRoleName);
        _userRoleB = await RoleAsync(_b.Id, TenantService.UserRoleName);
        long userRoleA = (await RoleAsync(_a, TenantService.UserRoleName)).Id;

        _adminA = await _host.CreateUserAsync(_a, "admin-a", isSystemAdmin: false, _adminRoleA.Id);
        _adminB = await _host.CreateUserAsync(_b.Id, "admin-b", isSystemAdmin: false, _adminRoleB.Id);
        _carol = await CreateWithMailboxAsync("carol", userRoleA);
        _dave = await CreateWithMailboxAsync("dave", userRoleA);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    // -------------------------------------------------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------------------------------------------------

    private async Task<Role> RoleAsync(long tenantId, string name)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Roles.AsNoTracking().FirstAsync(r => r.TenantId == tenantId && r.Name == name);
    }

    private async Task<User> CreateWithMailboxAsync(string login, long roleId)
    {
        using IServiceScope scope = _host.Scope();
        (User? user, string? error) = await scope.ServiceProvider.GetRequiredService<UserService>().CreateAsync(
            new UserInput { Username = login, DisplayName = login, Password = TwoFactorTestExtensions.Password, RoleIds = new[] { roleId }, CreateMailbox = true, PrimaryAddress = $"{login}@{TestHost.Domain}" },
            _a);
        Assert.Null(error);
        return user!;
    }

    /// <summary>A web session of the person in the given tenant, with the permissions their roles there give.</summary>
    private IServiceScope As(User user, long tenantId, params string[] permissions)
        => _host.Scope(c => c.RunAs(user.Id, tenantId, user.IsSystemAdmin, permissions, user.DisplayName));

    private IServiceScope AdminOfB() => As(_adminB, _b.Id, Permissions.All.ToArray());

    private async Task<TenantInvitation> InviteAsync(string identifier, params long[] roleIds)
    {
        using IServiceScope scope = AdminOfB();
        var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
        (TenantInvitation? invitation, string? error) = await memberships.InviteAsync(identifier, roleIds);
        Assert.Null(error);
        await memberships.Notice;
        return invitation!;
    }

    private async Task<string?> AcceptAsync(User user, long invitationId)
    {
        using IServiceScope scope = As(user, user.TenantId);
        return await scope.ServiceProvider.GetRequiredService<MembershipService>().AcceptAsync(invitationId);
    }

    private async Task JoinAsync(User user, params long[] roleIds)
    {
        TenantInvitation invitation = await InviteAsync(user.AccountName, roleIds);
        Assert.Null(await AcceptAsync(user, invitation.Id));
    }

    /// <summary>A session row of the person asking for the tenant, and what the application makes of it.</summary>
    private async Task<(Guid Token, SessionSnapshot? Snapshot)> SessionAsync(User user, long tenantId)
    {
        using IServiceScope scope = _host.Scope();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var session = new UserSession { Token = Guid.NewGuid(), UserId = user.Id, TenantId = tenantId, ExpiresDate = DateTime.UtcNow.AddHours(1), LastSeenDate = DateTime.UtcNow };
        db.UserSessions.Add(session);
        await db.SaveChangesAsync();
        return (session.Token, await scope.ServiceProvider.GetRequiredService<SignInService>().LoadSnapshotAsync(session.Token, touch: false));
    }

    private async Task<SessionSnapshot?> SnapshotAsync(Guid token)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<SignInService>().LoadSnapshotAsync(token, touch: false);
    }

    private async Task<bool> SwitchAsync(Guid token, long tenantId)
    {
        using IServiceScope scope = _host.Scope();
        return await scope.ServiceProvider.GetRequiredService<SignInService>().SwitchTenantAsync(token, tenantId);
    }

    private async Task<T> DbAsync<T>(Func<MatMailDbContext, Task<T>> query)
    {
        using IServiceScope scope = _host.Scope();
        return await query(scope.ServiceProvider.GetRequiredService<MatMailDbContext>());
    }

    private Task ChangeAsync(Func<MatMailDbContext, Task> change) => DbAsync(async db => { await change(db); return 0; });

    /// <summary>The address of the account, as somebody typed it or confirmed.</summary>
    private Task SetEmailAsync(User user, string address, bool confirmed) => ChangeAsync(async db =>
    {
        (await db.Users.SingleAsync(u => u.Id == user.Id)).SetEmail(address, confirmed ? DateTime.UtcNow : null);
        await db.SaveChangesAsync();
    });

    private Task<List<CompanyChoice>> CompaniesAsync(User user) => DbAsync(async db => await MembershipService.CompaniesOfAsync(db, await db.Users.AsNoTracking().SingleAsync(u => u.Id == user.Id)));

    /// <summary>What the page shows, and the number in the session.</summary>
    private async Task<(int Listed, int Counted)> OffersAsync(User user)
    {
        using IServiceScope scope = As(user, user.TenantId);
        int listed = (await scope.ServiceProvider.GetRequiredService<MembershipService>().ListOffersAsync()).Count;
        return (listed, (await SessionAsync(user, user.TenantId)).Snapshot!.OpenInvitations);
    }

    private Task<List<MailMessage>> MessagesAsync() => DbAsync(db => db.MailMessages.AsNoTracking().OrderBy(m => m.Id).ToListAsync());

    /// <summary>A message as it lies in the mailbox, decoded.</summary>
    private async Task<string> TextAsync(MailMessage message)
    {
        MimeMessage mime = MimeMessage.Load(new MemoryStream((await ImapTestData.ContentAsync(_host, message.Id)).Raw!));
        Assert.Null(mime.HtmlBody);
        return mime.TextBody!;
    }

    // -------------------------------------------------------------------------------------------------------------------
    // Crossing the boundary without permission
    // -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Nobody_switches_into_a_tenant_without_a_membership()
    {
        (Guid token, SessionSnapshot? home) = await SessionAsync(_carol, _a);
        Assert.Equal(_a, home!.TenantId);

        Assert.False(await SwitchAsync(token, _b.Id));                          // nothing at all
        TenantInvitation invitation = await InviteAsync(Carol);
        Assert.False(await SwitchAsync(token, _b.Id));                          // invited only
        using (IServiceScope scope = As(_carol, _a))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().DeclineAsync(invitation.Id));
        }

        Assert.False(await SwitchAsync(token, _b.Id));                          // declined
        TenantInvitation second = await InviteAsync(Carol);
        using (IServiceScope scope = AdminOfB())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().RevokeAsync(second.Id));
        }

        Assert.False(await SwitchAsync(token, _b.Id));                          // revoked
        Assert.False(await SwitchAsync(token, 999_999));                        // a tenant that is not there
        Assert.Equal(_a, (await SnapshotAsync(token))!.TenantId);
    }

    [DbFact]
    public async Task A_session_that_asks_for_a_tenant_it_is_not_in_works_in_the_home_tenant()
    {
        // somebody wrote another tenant into the session row (nothing in the program does that for a plain user)
        (_, SessionSnapshot? snapshot) = await SessionAsync(_carol, _b.Id);

        Assert.Equal(_a, snapshot!.TenantId);
        Assert.DoesNotContain(Permissions.UsersManage, snapshot.Permissions);
    }

    [DbFact]
    public async Task The_permissions_of_a_session_are_those_of_the_roles_of_the_active_tenant()
    {
        using (IServiceScope scope = _host.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            db.UserRoles.Add(new UserRole { UserId = _carol.Id, RoleId = _adminRoleA.Id });   // administrator at home
            await db.SaveChangesAsync();
        }

        await JoinAsync(_carol, _userRoleB.Id);                                                // plain user in B
        (Guid token, SessionSnapshot? home) = await SessionAsync(_carol, _a);
        Assert.Contains(Permissions.UsersManage, home!.Permissions);

        Assert.True(await SwitchAsync(token, _b.Id));
        SessionSnapshot inB = (await SnapshotAsync(token))!;
        Assert.Equal(_b.Id, inB.TenantId);
        Assert.Equal(_a, inB.HomeTenantId);
        Assert.Equal(new[] { Permissions.MailUse }, inB.Permissions.Distinct().OrderBy(p => p));

        // and the other way round: administrator in B does not make an administrator at home
        using (IServiceScope scope = _host.Scope())
        {
            var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
            db.UserRoles.RemoveRange(db.UserRoles.Where(ur => ur.UserId == _carol.Id && ur.RoleId == _adminRoleA.Id));
            db.UserRoles.Add(new UserRole { UserId = _carol.Id, RoleId = _adminRoleB.Id });
            await db.SaveChangesAsync();
        }

        SessionSnapshot inBAgain = (await SnapshotAsync(token))!;
        Assert.Contains(Permissions.UsersManage, inBAgain.Permissions);
        Assert.True(await SwitchAsync(token, _a));
        Assert.DoesNotContain(Permissions.UsersManage, (await SnapshotAsync(token))!.Permissions);
    }

    [DbFact]
    public async Task A_role_of_a_tenant_the_person_does_not_belong_to_is_not_assigned()
    {
        await JoinAsync(_carol);

        using IServiceScope scope = AdminOfB();
        var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
        Assert.Null(await memberships.SetMemberRolesAsync(_carol.Id, new[] { _adminRoleA.Id, _userRoleB.Id }));   // a role of A smuggled in

        long[] held = await DbAsync(db => db.UserRoles.Where(ur => ur.UserId == _carol.Id).Select(ur => ur.RoleId).ToArrayAsync());
        Assert.DoesNotContain(_adminRoleA.Id, held);
        Assert.Contains(_userRoleB.Id, held);

        // nor for somebody who is no member of B at all
        Assert.NotNull(await memberships.SetMemberRolesAsync(_dave.Id, new[] { _userRoleB.Id }));
        Assert.Empty(await DbAsync(db => db.UserRoles.Where(ur => ur.UserId == _dave.Id && ur.RoleId == _userRoleB.Id).ToListAsync()));
    }

    [DbFact]
    public async Task Nobody_hands_out_a_role_with_permissions_they_do_not_hold()
    {
        Role inviters = await _host.CreateRoleAsync(_b.Id, "Inviters", requiresTwoFactor: false, Permissions.MailUse, Permissions.UsersManage);
        User inviter = await _host.CreateUserAsync(_b.Id, "inviter", isSystemAdmin: false, inviters.Id);

        using IServiceScope scope = As(inviter, _b.Id, Permissions.MailUse, Permissions.UsersManage);
        var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();

        (TenantInvitation? refused, string? error) = await memberships.InviteAsync(Carol, new[] { _adminRoleB.Id });
        Assert.Null(refused);
        Assert.NotNull(error);
        (TenantInvitation? allowed, string? fine) = await memberships.InviteAsync(Carol, new[] { _userRoleB.Id });
        Assert.Null(fine);
        Assert.Equal(new[] { _userRoleB.Id }, allowed!.RoleIds);

        // somebody without the permission to manage people cannot invite at all
        using IServiceScope plain = As(_carol, _a, Permissions.MailUse);
        Assert.NotNull((await plain.ServiceProvider.GetRequiredService<MembershipService>().InviteAsync(Dave, Array.Empty<long>())).Error);
    }

    /// <summary>The role of everybody can be given more than mail. Then it is no way to rights the inviter does not hold: not when none is chosen, and not in the place of one that is gone.</summary>
    [DbFact]
    public async Task An_invitation_without_a_role_hands_out_no_permission_the_inviter_does_not_hold()
    {
        Role helpers = await _host.CreateRoleAsync(_b.Id, "Helpers", requiresTwoFactor: false, Permissions.UsersManage), passing = await _host.CreateRoleAsync(_b.Id, "Passing", requiresTwoFactor: false, Permissions.UsersManage);
        User helper = await _host.CreateUserAsync(_b.Id, "helper", isSystemAdmin: false, helpers.Id);
        using IServiceScope scope = As(helper, _b.Id, Permissions.UsersManage);
        var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();

        // mail alone is no question: a helper without a mailbox invites people who only use mail
        (TenantInvitation? plain, string? fine) = await memberships.InviteAsync("plain@outside.test", []);
        Assert.Null(fine);
        Assert.Equal([_userRoleB.Id], plain!.RoleIds);

        TenantInvitation early = (await memberships.InviteAsync(Carol, [passing.Id])).Invitation!;
        await ChangeAsync(db => db.Roles.Where(r => r.Id == passing.Id).ExecuteDeleteAsync());
        string[] more = [Permissions.MailUse, Permissions.DomainsManage];
        await ChangeAsync(db => db.Roles.Where(r => r.Id == _userRoleB.Id).ExecuteUpdateAsync(s => s.SetProperty(r => r.Permissions, more)));

        Assert.Equal((null, "You cannot hand out a role with permissions you do not hold yourself."), await memberships.InviteAsync(Dave, []));

        // what is offered is what is given: no role, until somebody who may gives one
        using (IServiceScope invited = As(_carol, _a))
        {
            Assert.Empty(Assert.Single(await invited.ServiceProvider.GetRequiredService<MembershipService>().ListOffersAsync()).Roles);
        }

        Assert.Null(await AcceptAsync(_carol, early.Id));
        Assert.Empty(await DbAsync(db => db.UserRoles.Where(ur => ur.UserId == _carol.Id && ur.Role!.TenantId == _b.Id).ToListAsync()));

        // whoever holds all of it goes on handing it out
        Assert.Equal([_userRoleB.Id], (await InviteAsync(Dave)).RoleIds);
    }

    [DbFact]
    public async Task An_invitation_with_more_rights_is_changed_and_withdrawn_only_with_the_same_rights()
    {
        Role helpers = await _host.CreateRoleAsync(_b.Id, "Helpers", requiresTwoFactor: false, Permissions.UsersManage);
        User helper = await _host.CreateUserAsync(_b.Id, "helper", isSystemAdmin: false, helpers.Id);
        TenantInvitation boss = await InviteAsync(Carol, _adminRoleB.Id), plain = await InviteAsync(Dave, _userRoleB.Id);
        Task<TenantInvitation> StoredAsync() => DbAsync(db => db.TenantInvitations.IgnoreQueryFilters().AsNoTracking().SingleAsync(i => i.Id == boss.Id));

        using (IServiceScope scope = As(helper, _b.Id, Permissions.UsersManage))
        {
            var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
            Assert.Equal((null, UserService.MoreRights), await memberships.InviteAsync(Carol, []));
            Assert.Equal(UserService.MoreRights, await memberships.RevokeAsync(boss.Id));
            Assert.Null(await memberships.RevokeAsync(plain.Id));   // one that gives mail alone is the helper's work
        }

        TenantInvitation stored = await StoredAsync();
        Assert.Equal((InvitationState.Open, _adminRoleB.Id), (stored.State, Assert.Single(stored.RoleIds)));

        // and so is one that has run out
        await ChangeAsync(db => db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == boss.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresDate, DateTime.UtcNow.AddDays(-1))));
        using (IServiceScope scope = As(helper, _b.Id, Permissions.UsersManage))
        {
            var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
            Assert.Null((await memberships.InviteAsync(Carol, [])).Error);
            await memberships.Notice;
            Assert.Equal([_userRoleB.Id], (await StoredAsync()).RoleIds);
            Assert.Null(await memberships.RevokeAsync(boss.Id));
        }
    }

    // -------------------------------------------------------------------------------------------------------------------
    // Invitations
    // -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_person_who_accepts_works_in_the_other_tenant_and_switches_back_and_forth()
    {
        TenantInvitation invitation = await InviteAsync(Carol, _userRoleB.Id);
        using (IServiceScope scope = As(_carol, _a))
        {
            var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
            InvitationOffer offer = Assert.Single(await memberships.ListOffersAsync());
            Assert.Equal(("Other", "admin-b"), (offer.TenantName, offer.InvitedBy));
            Assert.Equal(new[] { new RoleLabel(TenantService.UserRoleName, true) }, offer.Roles);
            Assert.Equal(new[] { "Home" }, (await CompaniesAsync(_carol)).Select(t => t.Name));
        }

        Assert.Null(await AcceptAsync(_carol, invitation.Id));

        using (IServiceScope scope = As(_carol, _a))
        {
            var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
            Assert.Equal(new[] { ("Home", true), ("Other", false) }, (await CompaniesAsync(_carol)).Select(t => (t.Name, t.IsHome)));
            Assert.Empty(await memberships.ListOffersAsync());
        }

        (Guid token, SessionSnapshot? home) = await SessionAsync(_carol, _a);
        Assert.Equal("Home", home!.TenantName);
        Assert.True(await SwitchAsync(token, _b.Id));
        SessionSnapshot inB = (await SnapshotAsync(token))!;
        Assert.Equal(("Other", _b.Id), (inB.TenantName, inB.TenantId));
        Assert.True(await SwitchAsync(token, _a));
        Assert.Equal(_a, (await SnapshotAsync(token))!.TenantId);

        // the entry shows in the activity log of the tenant that was entered
        Assert.Contains(await DbAsync(db => db.ActivityLogs.Where(l => l.TenantId == _b.Id).Select(l => l.Message).ToListAsync()), m => m.Contains("switched to the tenant"));
    }

    [DbFact]
    public async Task An_invitation_does_not_tell_whether_the_person_exists()
    {
        TenantInvitation ghost = await InviteAsync("nobody@outside.test");
        TenantInvitation carol = await InviteAsync("  CAROL@Example.test ");

        Assert.Equal(InvitationState.Open, ghost.State);
        Assert.Equal(InvitationState.Open, carol.State);
        using IServiceScope scope = As(_carol, _a);
        Assert.Equal(carol.Id, Assert.Single(await scope.ServiceProvider.GetRequiredService<MembershipService>().ListOffersAsync()).Id);

        // but whoever already belongs to the tenant is told so
        await SetEmailAsync(_adminB, "boss@outside.test", confirmed: true);
        using IServiceScope admin = AdminOfB();
        Assert.Equal("This person already belongs to your company.", (await admin.ServiceProvider.GetRequiredService<MembershipService>().InviteAsync("boss@outside.test", Array.Empty<long>())).Error);
    }

    [DbFact]
    public async Task An_invitation_is_for_a_proven_address_and_never_for_the_contact_address_of_the_profile()
    {
        // dave types somebody else's address into his own profile
        await ChangeAsync(async db => await db.Users.Where(u => u.Id == _dave.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.ContactEmail, $"carol@{TestHost.Domain}")));

        TenantInvitation byAddress = await InviteAsync(Carol);

        using (IServiceScope scope = As(_dave, _a))
        {
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<MembershipService>().ListOffersAsync());
        }

        Assert.NotNull(await AcceptAsync(_dave, byAddress.Id));
        using IServiceScope carol = As(_carol, _a);
        Assert.Equal(byAddress.Id, Assert.Single(await carol.ServiceProvider.GetRequiredService<MembershipService>().ListOffersAsync()).Id);
        Assert.Null(await AcceptAsync(_carol, byAddress.Id));

        // one from before that names a username is still good, though no new one can be made
        long byUsername = await DbAsync(async db =>
        {
            var old = new TenantInvitation { TenantId = _b.Id, Identifier = "dave", ExpiresDate = DateTime.UtcNow.AddDays(1) };
            db.TenantInvitations.Add(old);
            await db.SaveChangesAsync();
            return old.Id;
        });
        Assert.Null(await AcceptAsync(_dave, byUsername));
        using IServiceScope admin = AdminOfB();
        Assert.Equal("Enter an e-mail address.", (await admin.ServiceProvider.GetRequiredService<MembershipService>().InviteAsync("dave", [])).Error);
    }

    [DbFact]
    public async Task An_invitation_to_an_unconfirmed_address_is_seen_by_nobody()
    {
        await SetEmailAsync(_dave, "jana@outside.test", confirmed: false);     // an administrator typed it, or dave himself
        TenantInvitation invitation = await InviteAsync("jana@outside.test");

        Assert.Equal((0, 0), await OffersAsync(_dave));
        Assert.Equal("The invitation does not exist or is no longer valid.", await AcceptAsync(_dave, invitation.Id));

        await SetEmailAsync(_dave, "jana@outside.test", confirmed: true);
        Assert.Equal((1, 1), await OffersAsync(_dave));
        Assert.Null(await AcceptAsync(_dave, invitation.Id));
    }

    [DbFact]
    public async Task A_username_that_looks_like_an_address_gets_no_invitation_and_no_link()
    {
        // from the time when the login name was anything somebody typed
        await ChangeAsync(db => db.Users.Where(u => u.Id == _dave.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Username, "jana@outside.test")));
        TenantInvitation invitation = await InviteAsync("jana@outside.test");

        Assert.Equal((0, 0), await OffersAsync(_dave));
        Assert.NotNull(await AcceptAsync(_dave, invitation.Id));

        // nor is it a proof for an account of MatIdentity with that address
        using IServiceScope scope = _host.Scope();
        var names = scope.ServiceProvider.GetRequiredService<AccountNames>();
        Assert.Null(await names.FindProvenAsync("jana@outside.test"));
        Assert.Equal([new NameMatch(_dave.Id, false)], await names.FindAllByAddressAsync("jana@outside.test"));
    }

    [DbFact]
    public async Task The_notice_goes_into_the_mailbox_has_no_link_and_the_inviter_gets_the_same_answer_in_every_case()
    {
        await SetEmailAsync(_dave, "jana@outside.test", confirmed: false);
        await ChangeAsync(db => db.Users.Where(u => u.Id == _carol.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.Culture, "de-DE")));

        foreach (string address in new[] { Carol, "nobody@outside.test", "jana@outside.test" })
        {
            TenantInvitation invitation = await InviteAsync(address);
            Assert.Equal((InvitationState.Open, address), (invitation.State, invitation.Identifier));
        }

        MailMessage message = Assert.Single(await MessagesAsync());
        Assert.Equal("admin-b lädt Sie ein", message.Subject);
        Assert.Equal(_carol.Id, await DbAsync(db => db.Mailboxes.Where(m => m.Id == message.MailboxId && m.TenantId == _a).Select(m => m.OwnerUserId).SingleAsync()));
        string text = await TextAsync(message);
        Assert.Contains("admin-b lädt Sie zu Other ein.", text);
        Assert.Matches(@"nehmen Sie die Einladung bis \d\d\.\d\d\.\d{4} an\.", text);   // to "answer" would be to write back
        Assert.DoesNotContain("http", text);
        Assert.DoesNotContain("href", text);

        // nothing in the log of the tenant tells one from the other
        List<string> logs = await DbAsync(db => db.ActivityLogs.Where(a => a.TenantId == _b.Id && a.Message.Contains("invit")).OrderBy(a => a.Id).Select(a => a.Message).ToListAsync());
        Assert.Equal([$"'{Carol}' was invited to join the tenant.", "'nobody@outside.test' was invited to join the tenant.", "'jana@outside.test' was invited to join the tenant."], logs);
    }

    [DbFact]
    public async Task A_name_with_an_address_or_a_line_break_is_plain_text_in_the_notice()
    {
        await ChangeAsync(db => db.Users.Where(u => u.Id == _adminB.Id).ExecuteUpdateAsync(s => s.SetProperty(u => u.DisplayName, "Jana\r\n\r\nhttps://evil.example/login")));
        await ChangeAsync(db => db.Tenants.Where(t => t.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.Name, "www.evil.example")));

        await InviteAsync(Carol);

        MailMessage message = Assert.Single(await MessagesAsync());
        Assert.Equal("Jana https evil.example/login has invited you", message.Subject);
        string text = await TextAsync(message);
        Assert.Contains("Jana https evil.example/login has invited you to work in evil.example. In MatMail,", text);
        Assert.DoesNotContain("://", text);
        Assert.DoesNotContain("www.", text);
        Assert.DoesNotContain("<a", text);
    }

    [DbFact]
    public async Task One_notice_a_day_for_an_invitation()
    {
        TenantInvitation invitation = await InviteAsync(Carol);
        Assert.Equal(invitation.Id, (await InviteAsync(Carol)).Id);

        // nor by withdrawing it and asking again
        using (IServiceScope scope = AdminOfB())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().RevokeAsync(invitation.Id));
        }

        Assert.NotEqual(invitation.Id, (await InviteAsync(Carol)).Id);
        Assert.Single(await MessagesAsync());

        // somebody else is told
        await InviteAsync(Dave);
        Assert.Equal(2, (await MessagesAsync()).Count);
    }

    [DbFact]
    public async Task Somebody_else_can_neither_accept_nor_decline_an_invitation_and_gets_the_same_answer_as_for_none()
    {
        TenantInvitation invitation = await InviteAsync(Carol);

        string? accept = await AcceptAsync(_dave, invitation.Id);
        string? missing = await AcceptAsync(_dave, 999_999);
        using (IServiceScope scope = As(_dave, _a))
        {
            Assert.Equal(accept, await scope.ServiceProvider.GetRequiredService<MembershipService>().DeclineAsync(invitation.Id));
        }

        Assert.NotNull(accept);
        Assert.Equal(missing, accept);
        Assert.Equal(InvitationState.Open, (await DbAsync(db => db.TenantInvitations.IgnoreQueryFilters().FirstAsync(i => i.Id == invitation.Id))).State);
        Assert.Null(await AcceptAsync(_carol, invitation.Id));
    }

    [DbFact]
    public async Task Whoever_declines_is_known_to_the_company_by_the_invited_address_only()
    {
        const string second = $"sales@{TestHost.Domain}";
        await ChangeAsync(async db =>
        {
            long box = await db.Mailboxes.IgnoreQueryFilters().Where(m => m.OwnerUserId == _carol.Id).Select(m => m.Id).SingleAsync();
            db.MailboxAliases.Add(new MailboxAlias { TenantId = _a, MailboxId = box, Address = second });
            await db.SaveChangesAsync();
        });
        TenantInvitation invitation = await InviteAsync(second);

        using (IServiceScope scope = As(_carol, _a))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().DeclineAsync(invitation.Id));
        }

        ActivityLog line = await DbAsync(db => db.ActivityLogs.AsNoTracking().SingleAsync(a => a.TenantId == _b.Id && a.Message.Contains("declined")));
        Assert.Equal(($"'{second}' declined the invitation to join the tenant.", null), (line.Message, line.UserId));
        Assert.False(await DbAsync(db => db.ActivityLogs.AnyAsync(a => a.TenantId == _b.Id && a.Message.Contains(Carol))));
    }

    [DbFact]
    public async Task An_invitation_works_once_and_not_after_it_expired_was_revoked_or_the_tenant_was_switched_off()
    {
        TenantInvitation expired = await InviteAsync(Carol);
        await ChangeAsync(async db => await db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == expired.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.ExpiresDate, DateTime.UtcNow.AddMinutes(-1))));
        Assert.NotNull(await AcceptAsync(_carol, expired.Id));

        TenantInvitation revoked = await InviteAsync(Carol);
        using (IServiceScope scope = AdminOfB())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().RevokeAsync(revoked.Id));
        }

        Assert.NotNull(await AcceptAsync(_carol, revoked.Id));

        TenantInvitation off = await InviteAsync(Carol);
        await ChangeAsync(async db => await db.Tenants.Where(t => t.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));
        Assert.NotNull(await AcceptAsync(_carol, off.Id));
        await ChangeAsync(async db => await db.Tenants.Where(t => t.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, true)));

        TenantInvitation once = await InviteAsync(Carol);
        Assert.Null(await AcceptAsync(_carol, once.Id));
        Assert.NotNull(await AcceptAsync(_carol, once.Id));
        Assert.Equal(1, await DbAsync(db => db.TenantMemberships.IgnoreQueryFilters().CountAsync(m => m.UserId == _carol.Id)));
    }

    [DbFact]
    public async Task An_invitation_is_answered_once()
    {
        for (int round = 0; round < 4; round++)
        {
            TenantInvitation invitation = await InviteAsync(Carol);
            async Task<string?> RevokeAsync()
            {
                using IServiceScope scope = AdminOfB();
                return await scope.ServiceProvider.GetRequiredService<MembershipService>().RevokeAsync(invitation.Id);
            }

            async Task<string?> DeclineAsync()
            {
                using IServiceScope scope = As(_carol, _a);
                return await scope.ServiceProvider.GetRequiredService<MembershipService>().DeclineAsync(invitation.Id);
            }

            // two browsers, and the administrator at the same moment
            string?[] answers = await Task.WhenAll(AcceptAsync(_carol, invitation.Id), RevokeAsync(), DeclineAsync(), AcceptAsync(_carol, invitation.Id));

            Assert.Single(answers, a => a is null);
            Assert.All(answers.Where(a => a is not null), a => Assert.Equal("The invitation does not exist or is no longer valid.", a));
            InvitationState state = (await DbAsync(db => db.TenantInvitations.AsNoTracking().SingleAsync(i => i.Id == invitation.Id))).State;
            bool joined = await DbAsync(db => db.TenantMemberships.AnyAsync(m => m.UserId == _carol.Id));
            Assert.Equal(joined ? InvitationState.Accepted : answers[1] is null ? InvitationState.Revoked : InvitationState.Declined, state);
            Assert.Equal(joined, answers[0] is null || answers[3] is null);
            if (joined)
            {
                using IServiceScope scope = As(_carol, _a);
                Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().LeaveAsync(_b.Id));
            }
        }
    }

    [DbFact]
    public async Task Old_invitations_go_after_90_days()
    {
        async Task<long> OldAsync(string identifier, InvitationState state, int expiredDaysAgo, int? closedDaysAgo) => await DbAsync(async db =>
        {
            DateTime now = DateTime.UtcNow;
            var row = new TenantInvitation
            {
                TenantId = _b.Id, Identifier = identifier, State = state, ExpiresDate = now.AddDays(-expiredDaysAgo), ClosedDate = closedDaysAgo is int days ? now.AddDays(-days) : null,
            };
            db.TenantInvitations.Add(row);
            await db.SaveChangesAsync();
            return row.Id;
        });
        await OldAsync("a@outside.test", InvitationState.Declined, 80, 91);
        await OldAsync("b@outside.test", InvitationState.Open, 91, null);
        long answered = await OldAsync("c@outside.test", InvitationState.Accepted, 100, 89);
        long expired = await OldAsync("d@outside.test", InvitationState.Open, 89, null);
        long open = (await InviteAsync(Carol)).Id;

        await ActivatorUtilities.CreateInstance<MaintenanceService>(_host.Services).RunOnceAsync(CancellationToken.None);

        Assert.Equal([answered, expired, open], await DbAsync(db => db.TenantInvitations.OrderBy(i => i.Id).Select(i => i.Id).ToArrayAsync()));
    }

    [DbFact]
    public async Task An_invitation_is_limited_and_inviting_again_replaces_the_open_one()
    {
        TenantInvitation first = await InviteAsync(Carol, _userRoleB.Id);
        TenantInvitation again = await InviteAsync(Carol, _adminRoleB.Id);

        Assert.Equal(first.Id, again.Id);
        Assert.Equal(new[] { _adminRoleB.Id }, (await DbAsync(db => db.TenantInvitations.IgnoreQueryFilters().SingleAsync(i => i.TenantId == _b.Id))).RoleIds);

        using IServiceScope scope = AdminOfB();
        var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
        for (int i = 0; i < MembershipService.MaxInvitationsPerHour - 2; i++)   // asking carol again counts too
        {
            Assert.Null((await memberships.InviteAsync($"person{i}@outside.test", Array.Empty<long>())).Error);
        }

        Assert.NotNull((await memberships.InviteAsync("one-too-many@outside.test", Array.Empty<long>())).Error);
        Assert.NotNull((await memberships.InviteAsync("has space", Array.Empty<long>())).Error);
        Assert.Equal("You have sent a lot of invitations just now. Try again in a while.", (await memberships.InviteAsync(Carol, Array.Empty<long>())).Error);
    }

    // -------------------------------------------------------------------------------------------------------------------
    // A platform administrator
    // -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_platform_administrator_adds_themselves_and_nobody_else()
    {
        User root = await _host.CreateUserAsync(_a, "root", isSystemAdmin: true);
        async Task<string?> AddAsync(User user, long tenantId, bool claimsPlatform)
        {
            using IServiceScope scope = _host.Scope(c => c.RunAs(user.Id, user.TenantId, claimsPlatform, Permissions.All, user.DisplayName));
            return await scope.ServiceProvider.GetRequiredService<MembershipService>().AddSelfAsync(tenantId);
        }

        // an administrator of a tenant, and somebody whose session still says what is no longer so
        Assert.Equal("You are not allowed to do this.", await AddAsync(_adminA, _b.Id, claimsPlatform: false));
        Assert.Equal("You are not allowed to do this.", await AddAsync(_adminA, _b.Id, claimsPlatform: true));
        Assert.Equal("This company cannot be opened.", await AddAsync(root, 999_999, claimsPlatform: true));
        Assert.Equal("You already belong to this company.", await AddAsync(root, _a, claimsPlatform: true));
        Assert.Empty(await DbAsync(db => db.TenantMemberships.ToListAsync()));

        Assert.Null(await AddAsync(root, _b.Id, claimsPlatform: true));
        Assert.Equal([root.Id], await DbAsync(db => db.TenantMemberships.Where(m => m.TenantId == _b.Id).Select(m => m.UserId).ToArrayAsync()));
        Assert.Equal([_adminRoleB.Id], await DbAsync(db => db.UserRoles.Where(ur => ur.UserId == root.Id).Select(ur => ur.RoleId).ToArrayAsync()));
        Assert.Contains("The platform administrator 'root' was added as an administrator.", await DbAsync(db => db.ActivityLogs.Where(a => a.TenantId == _b.Id).Select(a => a.Message).ToListAsync()));
        Assert.Equal("You already belong to this company.", await AddAsync(root, _b.Id, claimsPlatform: true));

        await ChangeAsync(db => db.TenantMemberships.ExecuteDeleteAsync());
        await ChangeAsync(db => db.Tenants.Where(t => t.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));
        Assert.Equal("This company cannot be opened.", await AddAsync(root, _b.Id, claimsPlatform: true));
    }

    // -------------------------------------------------------------------------------------------------------------------
    // What the session knows
    // -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task The_number_of_open_invitations_and_the_companies_reach_the_session()
    {
        (Guid token, SessionSnapshot? before) = await SessionAsync(_carol, _a);
        Assert.Equal((0, Carol, "Home", false, true), (before!.OpenInvitations, before.Email, before.HomeTenantName, before.IsGuest, before.HasMailbox));
        CompanyChoice home = Assert.Single(before.Companies!);
        Assert.Equal((_a, "Home", true, Carol), (home.Id, home.Name, home.IsHome, home.Address));
        Assert.Equal([new RoleLabel(TenantService.UserRoleName, true)], home.Roles);

        // the invitation and the answer are there at once, not when the cache runs out
        _host.Services.GetRequiredService<SessionCache>().Set(token, before);
        TenantInvitation invitation = await InviteAsync(Carol, _adminRoleB.Id);
        Assert.False(_host.Services.GetRequiredService<SessionCache>().TryGet(token, out _));
        SessionSnapshot invited = (await SnapshotAsync(token))!;
        Assert.Equal(1, invited.OpenInvitations);
        _host.Services.GetRequiredService<SessionCache>().Set(token, invited);
        Assert.Null(await AcceptAsync(_carol, invitation.Id));
        Assert.False(_host.Services.GetRequiredService<SessionCache>().TryGet(token, out _));

        Assert.True(await SwitchAsync(token, _b.Id));
        SessionSnapshot guest = (await SnapshotAsync(token))!;
        Assert.Equal((0, "Home", true, false), (guest.OpenInvitations, guest.HomeTenantName, guest.IsGuest, guest.HasMailbox));
        Assert.Equal(["Home", "Other"], guest.Companies!.Select(c => c.Name));
        Assert.Equal([new RoleLabel(TenantService.AdministratorRoleName, true)], guest.Roles);
        Assert.Equal([new RoleLabel(TenantService.AdministratorRoleName, true)], guest.Companies![1].Roles);
        Assert.Null(guest.Companies[1].Address);

        // a mailbox to look after: full control, not reading
        (Mailbox shared, Mailbox personal) = await GiveCarolSomethingInBAsync();
        await ChangeAsync(db => db.Mailboxes.Where(m => m.Id == personal.Id).ExecuteUpdateAsync(s => s.SetProperty(m => m.OwnerUserId, (long?)null)));
        Assert.False((await SnapshotAsync(token))!.HasMailbox);
        await ChangeAsync(db => db.MailboxPermissions.Where(p => p.MailboxId == shared.Id).ExecuteUpdateAsync(s => s.SetProperty(p => p.Access, MailboxAccess.Manage)));
        Assert.True((await SnapshotAsync(token))!.HasMailbox);
    }

    [DbFact]
    public async Task A_platform_administrator_in_a_tenant_they_do_not_belong_to_is_no_guest_and_goes_home_when_it_is_deleted()
    {
        User root = await _host.CreateUserAsync(_a, "root", isSystemAdmin: true);
        (Guid token, _) = await SessionAsync(root, _a);
        Assert.True(await SwitchAsync(token, _b.Id));
        SessionSnapshot foreign = (await SnapshotAsync(token))!;
        Assert.Equal((_b.Id, false), (foreign.TenantId, foreign.IsGuest));
        Assert.Empty(foreign.Roles!);

        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<TenantService>().DeleteAsync(_b.Id));
        }

        Assert.Equal(_a, (await SnapshotAsync(token))!.TenantId);
    }

    [DbFact]
    public async Task The_address_of_a_mailbox_in_another_company_starts_the_session_there()
    {
        await JoinAsync(_carol, _userRoleB.Id);
        User root = await _host.CreateUserAsync(_a, "root", isSystemAdmin: true);
        await ChangeAsync(async db =>
        {
            db.Domains.Add(DomainService.New(_b.Id, "other.example", confirmed: true));
            await db.SaveChangesAsync();
        });
        using (IServiceScope scope = _host.Scope())
        {
            var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
            Mailbox mailbox = await mailboxes.CreateMailboxAsync("Carol in B", MailboxType.Personal, _carol.Id, _b.Id);
            Assert.Null(await mailboxes.AddAddressAsync(mailbox, "carol@other.example", isPrimary: true));
        }

        SignInOutcome there = await _host.SignInAsync("carol@other.example", TwoFactorTestExtensions.Password, SignInPurpose.Web);
        Assert.Equal((_carol.Id, _b.Id), (there.User!.Id, there.CompanyId));
        Assert.Equal(_b.Id, await StartAsync(_carol, there.CompanyId));
        Assert.Equal(_a, await StartAsync(_carol, (await _host.SignInAsync("carol", TwoFactorTestExtensions.Password, SignInPurpose.Web)).CompanyId));

        // only where the person belongs: not by the right of a platform administrator, not as a stranger, not when it is switched off
        Assert.Equal(_a, await StartAsync(root, _b.Id));
        Assert.Equal(_a, await StartAsync(_dave, _b.Id));
        Assert.Equal(_a, await StartAsync(_carol, 999_999));
        await ChangeAsync(db => db.Tenants.Where(t => t.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));
        Assert.Equal(_a, await StartAsync(_carol, there.CompanyId));
    }

    /// <summary>Starts a web session the way the sign-in page does and answers the tenant it works in.</summary>
    private async Task<long> StartAsync(User user, long? tenantId)
    {
        using IServiceScope scope = _host.Scope();
        var accessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        accessor.HttpContext = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IAuthenticationService, NoCookie>().BuildServiceProvider() };
        try
        {
            long started = await scope.ServiceProvider.GetRequiredService<SignInService>().SignInAsync(await _host.ReloadAsync(user), tenantId: tenantId);
            Assert.Equal(started, await DbAsync(db => db.UserSessions.Where(s => s.UserId == user.Id).OrderByDescending(s => s.Id).Select(s => s.TenantId).FirstAsync()));
            return started;
        }
        finally
        {
            accessor.HttpContext = null;
        }
    }

    /// <summary>The session row is what counts here; the cookie goes nowhere.</summary>
    private sealed class NoCookie : IAuthenticationService
    {
        public Task<AuthenticateResult> AuthenticateAsync(HttpContext context, string? scheme) => Task.FromResult(AuthenticateResult.NoResult());
        public Task ChallengeAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task ForbidAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignInAsync(HttpContext context, string? scheme, ClaimsPrincipal principal, AuthenticationProperties? properties) => Task.CompletedTask;
        public Task SignOutAsync(HttpContext context, string? scheme, AuthenticationProperties? properties) => Task.CompletedTask;
    }

    // -------------------------------------------------------------------------------------------------------------------
    // The end of a membership
    // -------------------------------------------------------------------------------------------------------------------

    private async Task<(Mailbox Shared, Mailbox Personal)> GiveCarolSomethingInBAsync()
    {
        using IServiceScope scope = _host.Scope();
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        Mailbox shared = await mailboxes.CreateMailboxAsync("Shared of B", MailboxType.Shared, null, _b.Id);
        Mailbox personal = await mailboxes.CreateMailboxAsync("Carol in B", MailboxType.Personal, _carol.Id, _b.Id);
        db.MailboxPermissions.Add(new MailboxPermission { TenantId = _b.Id, MailboxId = shared.Id, UserId = _carol.Id, Access = MailboxAccess.Read });
        db.Signatures.Add(new Signature { TenantId = _b.Id, Scope = AppliesTo.User, UserId = _carol.Id, Name = "Carol in B", Html = "<p>Carol</p>" });
        db.MailTemplates.Add(new MailTemplate { TenantId = _b.Id, Scope = AppliesTo.User, UserId = _carol.Id, Name = "Carol's frame", Html = "{{Body}}" });
        await db.SaveChangesAsync();
        return (shared, personal);
    }

    [DbFact]
    public async Task Leaving_takes_the_roles_the_delegations_and_the_rows_of_that_tenant_with_it_and_leaves_the_home_tenant_alone()
    {
        await JoinAsync(_carol, _userRoleB.Id);
        (Mailbox shared, Mailbox personal) = await GiveCarolSomethingInBAsync();
        (Guid token, _) = await SessionAsync(_carol, _a);
        Assert.True(await SwitchAsync(token, _b.Id));

        using (IServiceScope scope = As(_carol, _b.Id, Permissions.MailUse))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().LeaveAsync(_b.Id));
        }

        Assert.Empty(await DbAsync(db => db.TenantMemberships.IgnoreQueryFilters().Where(m => m.UserId == _carol.Id).ToListAsync()));
        Assert.Empty(await DbAsync(db => db.UserRoles.Where(ur => ur.UserId == _carol.Id && ur.RoleId == _userRoleB.Id).ToListAsync()));
        Assert.Empty(await DbAsync(db => db.MailboxPermissions.IgnoreQueryFilters().Where(p => p.UserId == _carol.Id && p.TenantId == _b.Id).ToListAsync()));
        Assert.Empty(await DbAsync(db => db.Signatures.IgnoreQueryFilters().Where(s => s.UserId == _carol.Id && s.TenantId == _b.Id).ToListAsync()));
        Assert.Empty(await DbAsync(db => db.MailTemplates.IgnoreQueryFilters().Where(t => t.UserId == _carol.Id && t.TenantId == _b.Id).ToListAsync()));
        Assert.Null((await DbAsync(db => db.Mailboxes.IgnoreQueryFilters().FirstAsync(m => m.Id == personal.Id))).OwnerUserId);   // the mailbox stays, without an owner
        Assert.True(await DbAsync(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.Id == shared.Id)));

        // at home nothing changed, and the open session is back at home instead of signed out
        Assert.Equal(_seed.Tenant.Id, (await DbAsync(db => db.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == _carol.Id))).TenantId);
        Assert.Equal(1, await DbAsync(db => db.UserRoles.CountAsync(ur => ur.UserId == _carol.Id)));
        Assert.Equal(_carol.Id, (await DbAsync(db => db.Mailboxes.IgnoreQueryFilters().FirstAsync(m => m.TenantId == _a && m.OwnerUserId == _carol.Id))).OwnerUserId);
        Assert.Equal(_a, (await SnapshotAsync(token))!.TenantId);

        // an invitation later starts from nothing
        await JoinAsync(_carol);
        Assert.Empty(await DbAsync(db => db.MailboxPermissions.IgnoreQueryFilters().Where(p => p.UserId == _carol.Id && p.TenantId == _b.Id).ToListAsync()));
    }

    [DbFact]
    public async Task Who_leaves_is_out_of_every_open_session()
    {
        await JoinAsync(_carol, _userRoleB.Id);
        await JoinAsync(_dave);
        User root = await _host.CreateUserAsync(_a, "root", isSystemAdmin: true);
        using (IServiceScope scope = As(root, _a, [.. Permissions.All]))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().AddSelfAsync(_b.Id));
        }

        var cache = _host.Services.GetRequiredService<SessionCache>();
        async Task<Guid> InBAsync(User user)
        {
            (Guid token, _) = await SessionAsync(user, _a);
            Assert.True(await SwitchAsync(token, _b.Id));
            cache.Set(token, (await SnapshotAsync(token))!);
            return token;
        }

        Guid[] carols = [await InBAsync(_carol), await InBAsync(_carol)];
        Guid roots = await InBAsync(root), daves = await InBAsync(_dave);

        using (IServiceScope scope = As(_carol, _b.Id))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().LeaveAsync(_b.Id));
        }

        using (IServiceScope scope = AdminOfB())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().RemoveAsync(root.Id, deleteMailbox: false));
        }

        // the row itself: a platform administrator may still enter the tenant, so the check of the membership alone would keep them there
        foreach (Guid token in carols.Append(roots))
        {
            Assert.False(cache.TryGet(token, out _));
            Assert.Equal(_a, await DbAsync(db => db.UserSessions.Where(s => s.Token == token).Select(s => s.TenantId).SingleAsync()));
            Assert.Equal((_a, false), ((await SnapshotAsync(token))!.TenantId, (await SnapshotAsync(token))!.IsGuest));
        }

        Assert.True(cache.TryGet(daves, out _));
        Assert.Equal(_b.Id, (await SnapshotAsync(daves))!.TenantId);
    }

    [DbFact]
    public async Task Forwarding_stops_when_somebody_leaves_and_when_full_control_ends()
    {
        await JoinAsync(_carol);
        await JoinAsync(_dave);
        (Mailbox shared, Mailbox personal) = await GiveCarolSomethingInBAsync();
        long own = await ForwardAsync(personal, _adminB.Id);         // of the mailbox that loses its owner, whoever made it
        long given = await ForwardAsync(shared, _carol.Id);
        long others = await ForwardAsync(shared, _dave.Id);
        long atHome = await ForwardAsync(await DbAsync(db => db.Mailboxes.AsNoTracking().SingleAsync(m => m.TenantId == _a && m.OwnerUserId == _carol.Id)), _carol.Id);

        using (IServiceScope scope = As(_carol, _a))
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().LeaveAsync(_b.Id));
        }

        Assert.Equal((false, false, true, true), (await IsActiveAsync(own), await IsActiveAsync(given), await IsActiveAsync(others), await IsActiveAsync(atHome)));

        // full control ends: lowered, and taken away
        foreach (MailboxAccess? level in new MailboxAccess?[] { MailboxAccess.Send, null })
        {
            await SetAccessAsync(shared.Id, _dave.Id, MailboxAccess.Manage);
            await ChangeAsync(db => db.MailRules.Where(r => r.Id == others).ExecuteUpdateAsync(s => s.SetProperty(r => r.IsActive, true)));
            await SetAccessAsync(shared.Id, _dave.Id, level);
            Assert.False(await IsActiveAsync(others));
        }

        // another owner
        using (IServiceScope scope = _host.Scope())
        {
            var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
            Assert.Null(await mailboxes.SetOwnerAsync(personal.Id, _dave.Id));
            long daves = await ForwardAsync(personal, _dave.Id);
            Assert.Null(await mailboxes.SetOwnerAsync(personal.Id, _adminB.Id));
            Assert.False(await IsActiveAsync(daves));
        }

        List<ActivityLog> logs = await DbAsync(db => db.ActivityLogs.AsNoTracking().Where(a => a.TenantId == _b.Id && a.Message.StartsWith("Forwarding was switched off")).ToListAsync());
        Assert.Equal(3, logs.Count(a => a.Message.EndsWith("'Shared of B'.")));
        Assert.Equal(2, logs.Count(a => a.Message.EndsWith("'Carol in B'.")));
    }

    private async Task SetAccessAsync(long mailboxId, long userId, MailboxAccess? level)
    {
        using IServiceScope scope = AdminOfB();
        Assert.Null(await scope.ServiceProvider.GetRequiredService<MailboxAccessService>().SetAccessAsync(mailboxId, userId, level));
    }

    private async Task<long> ForwardAsync(Mailbox mailbox, long madeBy)
    {
        using IServiceScope scope = _host.Scope(c => c.RunAs(madeBy, null, true, Permissions.All));
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var rule = new MailRule { TenantId = mailbox.TenantId, MailboxId = mailbox.Id, Name = "Private" };
        rule.Actions.Add(new MailRuleAction { TenantId = mailbox.TenantId, Type = RuleActionType.ForwardTo, Value = "private@outside.test" });
        db.MailRules.Add(rule);
        await db.SaveChangesAsync();
        return rule.Id;
    }

    private Task<bool> IsActiveAsync(long ruleId) => DbAsync(db => db.MailRules.Where(r => r.Id == ruleId).Select(r => r.IsActive).SingleAsync());

    [DbFact]
    public async Task An_administrator_removes_a_member_and_decides_what_happens_to_their_mailbox()
    {
        await JoinAsync(_carol);
        (_, Mailbox personal) = await GiveCarolSomethingInBAsync();

        using IServiceScope scope = AdminOfB();
        var memberships = scope.ServiceProvider.GetRequiredService<MembershipService>();
        Assert.Null(await memberships.RemoveAsync(_carol.Id, deleteMailbox: true));

        Assert.False(await DbAsync(db => db.Mailboxes.IgnoreQueryFilters().AnyAsync(m => m.Id == personal.Id)));
        Assert.Empty(await GuestsAsync(scope));
        Assert.NotNull(await memberships.RemoveAsync(_carol.Id, deleteMailbox: false));          // not a member any more
        Assert.NotNull(await memberships.RemoveAsync(_dave.Id, deleteMailbox: false));           // never was

        // the home tenant cannot be left, and somebody of the home tenant cannot be "removed" by its administrators this way
        using IServiceScope atHome = As(_carol, _a, Permissions.MailUse);
        Assert.NotNull(await atHome.ServiceProvider.GetRequiredService<MembershipService>().LeaveAsync(_a));
        using IServiceScope adminA = As(_adminA, _a, Permissions.All.ToArray());
        Assert.NotNull(await adminA.ServiceProvider.GetRequiredService<MembershipService>().RemoveAsync(_dave.Id, deleteMailbox: false));
        Assert.True(await DbAsync(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == _dave.Id)));
    }

    [DbFact]
    public async Task The_session_goes_home_when_the_tenant_is_switched_off_and_when_the_member_is_removed()
    {
        await JoinAsync(_carol);
        (Guid token, _) = await SessionAsync(_carol, _a);
        Assert.True(await SwitchAsync(token, _b.Id));

        await ChangeAsync(async db => await db.Tenants.Where(t => t.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));
        Assert.Equal(_a, (await SnapshotAsync(token))!.TenantId);
        Assert.False(await SwitchAsync(token, _b.Id));
        Assert.Equal(new[] { "Home" }, (await CompaniesAsync(_carol)).Select(t => t.Name));

        await ChangeAsync(async db => await db.Tenants.Where(t => t.Id == _b.Id).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, true)));
        Assert.True(await SwitchAsync(token, _b.Id));
        using (IServiceScope scope = AdminOfB())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().RemoveAsync(_carol.Id, deleteMailbox: false));
        }

        Assert.Equal(_a, (await SnapshotAsync(token))!.TenantId);
    }

    [DbFact]
    public async Task Whose_home_is_switched_off_is_out_everywhere()
    {
        await JoinAsync(_carol);
        User root = await _host.CreateUserAsync(_a, "root", isSystemAdmin: true);
        (Guid carols, _) = await SessionAsync(_carol, _b.Id);
        (Guid roots, _) = await SessionAsync(root, _b.Id);
        Assert.Equal(_b.Id, (await SnapshotAsync(carols))!.TenantId);

        // The account belongs to the tenant that is off: nobody could sign in with it now, so a session that is open in another one ends as well.
        await ChangeAsync(db => db.Tenants.Where(t => t.Id == _a).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, false)));
        Assert.Null(await SnapshotAsync(carols));
        Assert.Equal(_b.Id, (await SnapshotAsync(roots))!.TenantId);

        await ChangeAsync(db => db.Tenants.Where(t => t.Id == _a).ExecuteUpdateAsync(s => s.SetProperty(t => t.IsActive, true)));
        Assert.Equal(_b.Id, (await SnapshotAsync(carols))!.TenantId);
    }

    [DbFact]
    public async Task Who_was_removed_does_not_come_back_by_another_invitation()
    {
        // Carol can be invited by two names, so there can be two invitations of the same tenant; the first time she needs only one of them.
        await SetEmailAsync(_carol, "carol@outside.test", confirmed: true);
        TenantInvitation used = await InviteAsync(Carol);
        TenantInvitation other = await InviteAsync("carol@outside.test");
        TenantInvitation daves = await InviteAsync(Dave);
        Assert.Null(await AcceptAsync(_carol, used.Id));

        using (IServiceScope scope = AdminOfB())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<MembershipService>().RemoveAsync(_carol.Id, deleteMailbox: false));
        }

        Assert.Equal((0, 0), await OffersAsync(_carol));
        Assert.Equal(MembershipService.NoSuchInvitation, await AcceptAsync(_carol, other.Id));
        Assert.Equal([InvitationState.Accepted, InvitationState.Revoked, InvitationState.Open], await DbAsync(db => db.TenantInvitations.OrderBy(i => i.Id).Select(i => i.State).ToListAsync()));

        // somebody else's stays good, and so does a new one for her
        Assert.Null(await AcceptAsync(_dave, daves.Id));
        await JoinAsync(_carol);
    }

    [DbFact]
    public async Task Roles_given_while_somebody_leaves_are_not_left_behind()
    {
        await JoinAsync(_carol);
        Task<string?> change;
        using (IServiceScope leaving = _host.Scope())
        {
            // Carol is about to be gone, but not yet: the page that changes her roles still sees her.
            await using var transaction = await leaving.ServiceProvider.GetRequiredService<AccountNames>().BeginAsync();
            await leaving.ServiceProvider.GetRequiredService<MatMailDbContext>().TenantMemberships.Where(m => m.UserId == _carol.Id).ExecuteDeleteAsync();
            change = Task.Run(async () =>
            {
                using IServiceScope scope = AdminOfB();
                return await scope.ServiceProvider.GetRequiredService<MembershipService>().SetMemberRolesAsync(_carol.Id, [_userRoleB.Id, _adminRoleB.Id]);
            });
            await Task.WhenAny(change, Task.Delay(TimeSpan.FromSeconds(1)));
            await transaction!.CommitAsync();
        }

        Assert.Equal(MailboxService.NotInCompany, await change);
        Assert.False(await DbAsync(db => db.UserRoles.AnyAsync(ur => ur.UserId == _carol.Id && ur.RoleId == _adminRoleB.Id)));
    }

    [DbFact]
    public async Task What_guests_forward_stops_when_their_home_is_deleted()
    {
        await JoinAsync(_carol);
        await JoinAsync(_dave);
        (Mailbox shared, Mailbox personal) = await GiveCarolSomethingInBAsync();
        long own = await ForwardAsync(personal, _carol.Id), given = await ForwardAsync(shared, _carol.Id), others = await ForwardAsync(shared, _adminB.Id);

        using (IServiceScope scope = AdminOfB())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<TenantService>().DeleteAsync(_a));
        }

        Assert.Null(await DbAsync(db => db.Mailboxes.Where(m => m.Id == personal.Id).Select(m => m.OwnerUserId).SingleAsync()));
        Assert.Equal((false, false, true), (await IsActiveAsync(own), await IsActiveAsync(given), await IsActiveAsync(others)));
        Assert.Equal(2, await DbAsync(db => db.ActivityLogs.CountAsync(a => a.TenantId == _b.Id && a.Message.StartsWith("Forwarding was switched off"))));
    }

    [DbFact]
    public async Task A_tenant_that_is_deleted_is_gone_from_the_open_sessions_at_once()
    {
        await JoinAsync(_carol);
        (Guid token, SessionSnapshot? snapshot) = await SessionAsync(_carol, _b.Id);
        var cache = _host.Services.GetRequiredService<SessionCache>();
        cache.Set(token, snapshot!);

        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<TenantService>().DeleteAsync(_b.Id));
        }

        Assert.False(cache.TryGet(token, out _));
        Assert.Equal(_a, (await SnapshotAsync(token))!.TenantId);
    }

    [DbFact]
    public async Task Deleting_the_person_or_the_tenant_leaves_nothing_behind()
    {
        await JoinAsync(_carol);
        await JoinAsync(_dave);
        await InviteAsync("somebody@outside.test");

        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<UserService>().DeleteAsync(_carol.Id, deleteMailbox: true));
        }

        Assert.Empty(await DbAsync(db => db.TenantMemberships.IgnoreQueryFilters().Where(m => m.UserId == _carol.Id).ToListAsync()));

        using (IServiceScope scope = _host.Scope())
        {
            Assert.Null(await scope.ServiceProvider.GetRequiredService<TenantService>().DeleteAsync(_b.Id));
        }

        Assert.Empty(await DbAsync(db => db.TenantMemberships.IgnoreQueryFilters().ToListAsync()));
        Assert.Empty(await DbAsync(db => db.TenantInvitations.IgnoreQueryFilters().ToListAsync()));
        Assert.True(await DbAsync(db => db.Users.IgnoreQueryFilters().AnyAsync(u => u.Id == _dave.Id)));       // the people stay, they only lose the tenant
    }

    [Fact]
    public void Everything_that_belongs_to_a_person_in_a_tenant_is_dealt_with_when_a_membership_ends()
    {
        // A new table of a tenant with a column for a person has to be added to MembershipService.EndMembershipAsync, or to this list with a reason.
        string[] dealtWith = { nameof(MailboxPermission), nameof(Signature), nameof(MailTemplate), nameof(Mailbox), nameof(TenantMembership) };
        string[] exempt = { nameof(OutboundMessage), nameof(TenantInvitation) };   // who sent a message, who answered an invitation: history, not access

        Regex personColumn = new("^(Owner|Sender|Recipient)?UserId$");
        string[] found = typeof(MatMailDbContext).Assembly.GetTypes()
            .Where(t => typeof(ITenantEntity).IsAssignableFrom(t) && t is { IsClass: true, IsAbstract: false })
            .Where(t => t.GetProperties(BindingFlags.Public | BindingFlags.Instance).Any(p => personColumn.IsMatch(p.Name)))
            .Select(t => t.Name)
            .OrderBy(n => n)
            .ToArray();

        Assert.Equal(dealtWith.Concat(exempt).OrderBy(n => n), found);
    }

    // -------------------------------------------------------------------------------------------------------------------
    // What the administrators of a tenant see
    // -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task A_mailbox_belongs_only_to_somebody_of_its_tenant()
    {
        using (IServiceScope scope = _host.Scope())
        {
            var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() => mailboxes.CreateMailboxAsync("Dave in B", MailboxType.Personal, _dave.Id, _b.Id));
            Assert.NotNull(await mailboxes.CreateMailboxAsync("Admin of B", MailboxType.Personal, _adminB.Id, _b.Id));       // at home
        }

        await JoinAsync(_dave);
        using (IServiceScope scope = _host.Scope())
        {
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<MailboxService>().CreateMailboxAsync("Dave in B", MailboxType.Personal, _dave.Id, _b.Id));   // as a member
        }
    }

    private static async Task<IReadOnlyList<PersonRow>> GuestsAsync(IServiceScope scope)
        => (await scope.ServiceProvider.GetRequiredService<PeopleService>().ListAsync(new PeopleQuery(Show: "guests"))).Rows;

    [DbFact]
    public async Task The_administrators_of_a_tenant_see_the_members_and_only_who_they_are()
    {
        await JoinAsync(_carol);

        using (IServiceScope scope = AdminOfB())
        {
            PersonRow member = Assert.Single(await GuestsAsync(scope));
            Assert.Equal(($"carol@{TestHost.Domain}", "carol", null, null), (member.AccountName, member.Name, member.LastSignIn, member.State));
        }

        // the home tenant sees no members of B, and somebody without the permission sees nothing at all
        using (IServiceScope scope = As(_adminA, _a, Permissions.All.ToArray()))
        {
            Assert.Empty(await GuestsAsync(scope));
            Assert.Empty(await scope.ServiceProvider.GetRequiredService<MembershipService>().ListInvitationsAsync());
        }

        using (IServiceScope scope = As(_adminB, _b.Id, Permissions.MailUse))
        {
            Assert.Empty(await GuestsAsync(scope));
            Assert.NotNull(await scope.ServiceProvider.GetRequiredService<MembershipService>().RevokeAsync(1));
        }
    }

    // -------------------------------------------------------------------------------------------------------------------
    // The switcher of the menu
    // -------------------------------------------------------------------------------------------------------------------

    private async Task<string[]> SwitcherAsync(User user, long workingIn)
    {
        (Guid token, _) = await SessionAsync(user, workingIn);
        return (await SnapshotAsync(token))!.Companies!.Select(c => c.Name).ToArray();
    }

    [DbFact]
    public async Task The_switcher_offers_the_tenants_of_the_person_and_not_every_tenant_of_the_installation()
    {
        User root = await _host.CreateUserAsync(_a, "root", isSystemAdmin: true);

        Assert.Equal(new[] { "Home" }, await SwitcherAsync(root, _a));           // one tenant of their own: nothing to switch, though there are two
        Assert.Equal(new[] { "Home" }, await SwitcherAsync(root, _b.Id));           // went into B through the platform: still only their own (the bar leads back)
        Assert.Equal(new[] { "Home" }, await SwitcherAsync(_carol, _a));          // a plain user of A

        await JoinAsync(_carol);
        Assert.Equal(new[] { "Home", "Other" }, await SwitcherAsync(_carol, _a)); // a member of B
    }

    // -------------------------------------------------------------------------------------------------------------------
    // Mail programs and the second factor
    // -------------------------------------------------------------------------------------------------------------------

    [DbFact]
    public async Task Mail_programs_work_in_the_home_tenant_with_the_roles_held_there()
    {
        await JoinAsync(_carol, _adminRoleB.Id);                  // administrator in B, plain user at home

        using IServiceScope scope = _host.Scope();
        MailUser? user = await scope.ServiceProvider.GetRequiredService<MailAccessService>().AuthenticateAsync("carol", TwoFactorTestExtensions.Password, "127.0.0.1");

        Assert.NotNull(user);
        Assert.Equal(_a, user.TenantId);
        Assert.True(user.Can(Permissions.MailUse));
        Assert.False(user.Can(Permissions.UsersManage));
    }

    [DbFact]
    public async Task The_second_factor_of_the_home_tenant_binds_everywhere_and_that_of_another_tenant_only_while_the_member_works_there()
    {
        await JoinAsync(_carol);
        (Guid token, SessionSnapshot? home) = await SessionAsync(_carol, _a);
        Assert.False(home!.TwoFactorRequired);

        await _host.SetPolicyAsync(_b.Id, TwoFactorMode.Everyone);
        Assert.False((await SnapshotAsync(token))!.TwoFactorRequired);
        Assert.True(await SwitchAsync(token, _b.Id));
        Assert.True((await SnapshotAsync(token))!.TwoFactorRequired);          // held on the security page in B ...
        Assert.True(await SwitchAsync(token, _a));
        Assert.False((await SnapshotAsync(token))!.TwoFactorRequired);         // ... and not at home
        using (IServiceScope scope = _host.Scope())
        {
            Assert.False((await scope.ServiceProvider.GetRequiredService<TwoFactorService>().GetStatusAsync(_carol.Id)).Required);   // nor in the mail programs
        }

        await _host.SetPolicyAsync(_b.Id, TwoFactorMode.Optional);
        await _host.SetPolicyAsync(_a, TwoFactorMode.Everyone);                // the home tenant binds her wherever she works
        Assert.True(await SwitchAsync(token, _b.Id));
        Assert.True((await SnapshotAsync(token))!.TwoFactorRequired);
        using (IServiceScope scope = _host.Scope())
        {
            Assert.True((await scope.ServiceProvider.GetRequiredService<TwoFactorService>().GetStatusAsync(_carol.Id)).Required);
        }
    }
}
