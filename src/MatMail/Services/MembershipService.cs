using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>A member of a tenant whose home is another tenant, as the administrators of this tenant may see them: nothing but who they are.</summary>
public sealed record TenantMember(long UserId, string AccountName, string DisplayName, DateTime JoinedDate);

/// <summary>An invitation for the person who is signed in.</summary>
public sealed record InvitationOffer(long Id, long TenantId, string TenantName, string InvitedBy, IReadOnlyList<RoleLabel> Roles, DateTime ExpiresDate);

/// <summary>An invitation in the list of the tenant that sent it.</summary>
/// <param name="InvitedBy">Who sent it, as far as this tenant may know (<see cref="MembershipService.NamesHereAsync"/>).</param>
/// <param name="Expired">Nobody has answered and the time is over; the state is still "open" then.</param>
public sealed record InvitationRow(
    long Id, string Identifier, IReadOnlyList<RoleLabel> Roles, string InvitedBy, DateTime CreateDate, DateTime ExpiresDate, InvitationState State, bool Expired);

/// <summary>A tenant a person can work in: their home tenant or one they are a member of.</summary>
/// <param name="Address">The address of the person's own mailbox there, or null.</param>
/// <param name="Roles">What the person is there.</param>
public sealed record CompanyChoice(long Id, string Name, bool IsHome, string? Address, IReadOnlyList<RoleLabel> Roles);

/// <summary>
/// People who work in several tenants (docs/concept-tenant-memberships.md). A person has one home tenant (<see cref="User.TenantId"/>) and
/// any number of memberships (<see cref="TenantMembership"/>), each of which exists because the person accepted an invitation of an
/// administrator of that tenant. The global tenant filter and the guard of the database context stay as they are; what crosses the
/// boundary does so here and nowhere else: the tenants and invitations of the signed-in person, accept / decline / leave (own scope,
/// a fixed set of rows, one transaction) and the projection of a member for the administrators of a tenant.
/// </summary>
public sealed class MembershipService(
    IServiceScopeFactory scopes, CurrentUser current, MatMailDbContext db, AccountNames names, SessionCache cache, TryLimiter tries, InvitationNotice notice,
    IStringLocalizer<SharedResource> l, ActivityLogger log)
{
    public const int MaxOpenInvitations = 50;
    public const int MaxInvitationsPerHour = 10;
    public static readonly TimeSpan InvitationLifetime = TimeSpan.FromDays(14);

    /// <summary>The tenant is not there, is switched off, or the person has no business in it: one sentence for all of it.</summary>
    public const string CannotBeOpened = "This company cannot be opened.";

    internal const string NotAllowed = "You are not allowed to do this.";
    internal const string NoSuchInvitation = "The invitation does not exist or is no longer valid.";
    internal const string WasRemoved = "was removed from the tenant";   // the end of the line in the log
    private const string AlreadyHere = "You already belong to this company.";
    private const string TooManyAtOnce = "You have sent a lot of invitations just now. Try again in a while.";

    /// <summary>The message to the person who was invited last, which is on its way after the answer (tests wait for it; nobody else may).</summary>
    internal Task Notice { get; private set; } = Task.CompletedTask;

    /// <summary>
    /// The address as it is stored (trimmed, lower case), or null when it is none. A username is no longer enough: whoever invites cannot know whose
    /// it is on this server. An invitation from before that names one stays good.
    /// </summary>
    public static string? NormalizeIdentifier(string? raw)
    {
        string value = AccountNames.Normalize(raw);
        return value.Length <= 320 && value == MailAddresses.Normalize(value) && MailAddresses.IsValid(value) && !MailAddresses.IsCatchAll(value) ? value : null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The administrators of a tenant
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Asks somebody to join the tenant the administrator works in. Whether the person exists is not told: the invitation is stored by the
    /// address and shows up for whoever it matches (<see cref="AccountNames.ProvenNamesAsync"/>). Asking again renews it.
    /// </summary>
    public async Task<(TenantInvitation? Invitation, string? Error)> InviteAsync(string? identifier, IEnumerable<long> roleIds)
    {
        if (!Administers(out long tenantId))
        {
            return (null, NotAllowed);
        }

        string? normalized = NormalizeIdentifier(identifier);
        if (normalized is null)
        {
            return (null, UserService.EmailMissing);
        }

        if (await BelongsToAsync(normalized, tenantId))
        {
            return (null, "This person already belongs to your company.");
        }

        (long[]? roles, string? roleError) = await InvitableRolesAsync(roleIds);
        if (roles is null)
        {
            return (null, roleError);
        }

        DateTime now = DateTime.UtcNow;
        TenantInvitation? invitation = await db.TenantInvitations.FirstOrDefaultAsync(i => i.Identifier == normalized && i.State == InvitationState.Open);
        if (invitation is not null && await GivesMoreAsync(invitation))
        {
            return (null, UserService.MoreRights);
        }

        if (invitation is null)
        {
            if (await db.TenantInvitations.CountAsync(i => i.State == InvitationState.Open && i.ExpiresDate > now) >= MaxOpenInvitations)
            {
                return (null, "There are too many open invitations. Withdraw some.");
            }

            if (await db.TenantInvitations.CountAsync(i => i.CreateUserId == current.UserId && i.CreateDate > now.AddHours(-1)) >= MaxInvitationsPerHour)
            {
                return (null, TooManyAtOnce);
            }
        }

        // Asking again writes no new row, so the rows alone do not say how often somebody has asked.
        if (current.UserId is long inviter && !tries.Allow("invitation", inviter, MaxInvitationsPerHour, TimeSpan.FromHours(1)))
        {
            return (null, TooManyAtOnce);
        }

        if (invitation is null)
        {
            invitation = new TenantInvitation { TenantId = tenantId, Identifier = normalized };
            db.TenantInvitations.Add(invitation);
        }

        invitation.RoleIds = roles;
        invitation.ExpiresDate = now + InvitationLifetime;
        await db.SaveChangesAsync();

        await log.InfoAsync(ActivityCategory.Admin, $"'{normalized}' was invited to join the tenant.", tenantId: tenantId, userId: current.UserId);
        await InvalidateMatchAsync(normalized);

        // Not awaited: whoever invites would tell by the time it takes whether there is an account.
        (long id, long? by) = (invitation.Id, current.UserId);
        Notice = Task.Run(() => notice.SendAsync(id, by));
        return (invitation, null);
    }

    /// <summary>Takes an open invitation back.</summary>
    public async Task<string?> RevokeAsync(long invitationId)
    {
        if (!Administers(out long tenantId))
        {
            return NotAllowed;
        }

        TenantInvitation? invitation = await db.TenantInvitations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invitationId);
        if (invitation is not null && await GivesMoreAsync(invitation))
        {
            return UserService.MoreRights;
        }

        if (invitation is null || !await CloseAsync(db, invitationId, tenantId, InvitationState.Revoked, null))
        {
            return NoSuchInvitation;
        }

        await InvalidateMatchAsync(invitation.Identifier);
        await log.InfoAsync(ActivityCategory.Admin, $"The invitation of '{invitation.Identifier}' was revoked.", tenantId: tenantId, userId: current.UserId);
        return null;
    }

    /// <summary>
    /// Whether an invitation still gives more rights than the acting person holds: it is not theirs to change or to withdraw then, like the person it
    /// is for (<see cref="UserService.HasMoreRightsAsync(MatMailDbContext, CurrentUser, long, long, CancellationToken)"/>).
    /// </summary>
    private async Task<bool> GivesMoreAsync(TenantInvitation invitation)
        => !current.IsSystemAdmin && invitation.State == InvitationState.Open && invitation.ExpiresDate > DateTime.UtcNow
            && (await db.Roles.Where(r => invitation.RoleIds.Contains(r.Id)).Select(r => r.Permissions).ToListAsync())
                .Exists(given => !given.All(p => p == Permissions.MailUse || current.Can(p)));

    /// <summary>The invitations of the tenant the administrator works in, newest first.</summary>
    public async Task<List<InvitationRow>> ListInvitationsAsync()
    {
        if (!Administers(out long tenantId))
        {
            return [];
        }

        List<TenantInvitation> invitations = await db.TenantInvitations.AsNoTracking().OrderByDescending(i => i.CreateDate).ToListAsync();
        List<Role> roles = await db.Roles.AsNoTracking().OrderBy(r => r.Name).ToListAsync();
        Dictionary<long, string> inviters = await NamesHereAsync(db, tenantId, invitations.Select(i => i.CreateUserId), l);
        DateTime now = DateTime.UtcNow;
        return invitations
            .Select(i => new InvitationRow(
                i.Id, i.Identifier, GivenRoles(i, roles), NameOf(i.CreateUserId, inviters), i.CreateDate, i.ExpiresDate, i.State, i.State == InvitationState.Open && i.ExpiresDate <= now))
            .ToList();
    }

    /// <summary>The people of other tenants who are members of this one. Only who they are, nothing of their home tenant.</summary>
    public async Task<List<TenantMember>> ListMembersAsync()
    {
        if (!Administers(out _))
        {
            return new List<TenantMember>();
        }

        // Two queries on purpose: IgnoreQueryFilters() applies to the whole query, so a join with the users would also switch off the
        // tenant filter of the memberships and show the members of every tenant.
        var memberships = await db.TenantMemberships.AsNoTracking().Select(m => new { m.UserId, m.CreateDate }).ToListAsync();
        long[] userIds = memberships.Select(m => m.UserId).ToArray();
        Dictionary<long, (string AccountName, string DisplayName)> people = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => userIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => (u.AccountName, u.DisplayName));
        return memberships
            .Where(m => people.ContainsKey(m.UserId))
            .Select(m => new TenantMember(m.UserId, people[m.UserId].AccountName, people[m.UserId].DisplayName, m.CreateDate))
            .OrderBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase).ThenBy(m => m.AccountName, StringComparer.Ordinal)
            .ToList();
    }

    /// <summary>Whether a member administers more here than the person at the page, who then neither changes their roles nor takes them out.</summary>
    public async Task<bool> HasMoreRightsAsync(long userId, CancellationToken cancel = default)
        => Administers(out long tenantId) && await UserService.HasMoreRightsAsync(db, current, userId, tenantId, cancel);

    /// <summary>The roles of a member in this tenant: the roles of this tenant, under the rule that nobody hands out what they do not hold.</summary>
    public async Task<string?> SetMemberRolesAsync(long userId, IEnumerable<long> roleIds)
    {
        if (!Administers(out long tenantId))
        {
            return NotAllowed;
        }

        // The lock: a role written while the person leaves would stay behind, and stand in the way when they are taken in again.
        await using IDbContextTransaction? own = await names.BeginAsync();
        if (!await db.TenantMemberships.AnyAsync(m => m.UserId == userId))
        {
            return MailboxService.NotInCompany;
        }

        if (await UserService.HasMoreRightsAsync(db, current, userId, tenantId))
        {
            return UserService.MoreRights;   // as at home: without the administrator's rights nobody takes mail away from the administrator either
        }

        List<Role> tenantRoles = await db.Roles.AsNoTracking().ToListAsync();
        bool Manageable(Role role) => current.IsSystemAdmin || role.Permissions.All(current.Can);
        long[] wanted = roleIds.ToArray();
        HashSet<long> allowed = tenantRoles.Where(r => wanted.Contains(r.Id) && Manageable(r)).Select(r => r.Id).ToHashSet();
        HashSet<long> untouchable = tenantRoles.Where(r => !Manageable(r)).Select(r => r.Id).ToHashSet();
        HashSet<long> ofTenant = tenantRoles.Select(r => r.Id).ToHashSet();

        List<UserRole> held = await db.UserRoles.Where(ur => ur.UserId == userId && ofTenant.Contains(ur.RoleId)).ToListAsync();
        List<UserRole> lost = held.FindAll(ur => !allowed.Contains(ur.RoleId) && !untouchable.Contains(ur.RoleId));
        long[] after = [.. allowed, .. held.Except(lost).Select(ur => ur.RoleId)];
        if (userId == current.UserId && !current.IsSystemAdmin && !tenantRoles.Exists(r => after.Contains(r.Id) && r.Permissions.Contains(Permissions.UsersManage)))
        {
            return UserService.OwnRole;
        }

        db.UserRoles.RemoveRange(lost);
        HashSet<long> have = held.Select(ur => ur.RoleId).ToHashSet();
        foreach (long roleId in allowed.Where(id => !have.Contains(id)))
        {
            db.UserRoles.Add(new UserRole { UserId = userId, RoleId = roleId });
        }

        await db.SaveChangesAsync();
        if (own is not null)
        {
            await own.CommitAsync();
        }

        cache.InvalidateUser(userId);
        string? person = await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.Email ?? u.Username).FirstOrDefaultAsync();
        await log.InfoAsync(ActivityCategory.Admin, $"The roles of '{person}' were changed.", tenantId: tenantId, userId: current.UserId);
        return null;
    }

    /// <summary>An administrator takes a member out of the tenant, with everything the membership carried; their personal mailbox here stays without an owner or is deleted.</summary>
    public async Task<string?> RemoveAsync(long userId, bool deleteMailbox)
    {
        if (!Administers(out long tenantId))
        {
            return NotAllowed;
        }

        return await UserService.HasMoreRightsAsync(db, current, userId, tenantId)
            ? UserService.MoreRights
            : await EndMembershipAsync(userId, tenantId, deleteMailbox, WasRemoved);
    }

    // -----------------------------------------------------------------------------------------------------------------
    // The person
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// The tenants a person belongs to (home first, then by name; tenants that are switched off are left out): what the session knows and the switcher
    /// offers. Only their own, also for a platform administrator: the others are not theirs (<see cref="OthersOfAsync"/>).
    /// </summary>
    public static async Task<List<CompanyChoice>> CompaniesOfAsync(MatMailDbContext db, User user, CancellationToken cancel = default)
    {
        long[] ids = [user.TenantId, .. await db.TenantMemberships.IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == user.Id).Select(m => m.TenantId).ToListAsync(cancel)];
        var tenants = await db.Tenants.AsNoTracking().Where(t => ids.Contains(t.Id) && t.IsActive).Select(t => new { t.Id, t.Name }).ToListAsync(cancel);
        var roles = await db.UserRoles.IgnoreQueryFilters().AsNoTracking()
            .Where(ur => ur.UserId == user.Id && ids.Contains(ur.Role!.TenantId))
            .OrderBy(ur => ur.Role!.Name)
            .Select(ur => new { ur.Role!.TenantId, ur.Role.Name, ur.Role.IsBuiltIn, ur.Role.Permissions })
            .ToListAsync(cancel);
        var addresses = await db.MailboxAliases.IgnoreQueryFilters().AsNoTracking()
            .Where(a => ids.Contains(a.TenantId) && a.Mailbox!.OwnerUserId == user.Id && a.Mailbox.Type == MailboxType.Personal && a.Mailbox.IsActive)
            .Where(a => !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
            .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address)
            .Select(a => new { a.TenantId, a.Address })
            .ToListAsync(cancel);
        return tenants
            .OrderBy(t => t.Id == user.TenantId ? 0 : 1).ThenBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(t => new CompanyChoice(
                t.Id, t.Name, t.Id == user.TenantId, addresses.FirstOrDefault(a => a.TenantId == t.Id)?.Address,
                roles.Where(r => r.TenantId == t.Id).Select(r => RoleLabel.Of(r.Name, r.IsBuiltIn, r.Permissions)).ToList()))
            .ToList();
    }

    /// <summary>
    /// The tenants of the installation that are switched on beside the person's own: a platform administrator may open them as such, and finds them in the
    /// switcher while they are few (at most <paramref name="most"/> are read). Nobody else learns that there are others.
    /// </summary>
    public static async Task<List<CompanyChoice>> OthersOfAsync(MatMailDbContext db, User user, IReadOnlyList<CompanyChoice> own, int most, CancellationToken cancel = default)
    {
        if (!user.IsSystemAdmin)
        {
            return [];
        }

        long[] ids = own.Select(c => c.Id).ToArray();
        var others = await db.Tenants.AsNoTracking().Where(t => t.IsActive && !ids.Contains(t.Id)).OrderBy(t => t.Id).Take(most).Select(t => new { t.Id, t.Name }).ToListAsync(cancel);
        return others.OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).Select(t => new CompanyChoice(t.Id, t.Name, false, null, [])).ToList();
    }

    /// <summary>How many open invitations a person has.</summary>
    public static async Task<int> CountOffersAsync(MatMailDbContext db, User user, CancellationToken cancel = default)
        => (await OffersOfAsync(db, user, cancel)).Count;

    /// <summary>The open invitations that are meant for the signed-in person, newest first.</summary>
    public async Task<List<InvitationOffer>> ListOffersAsync()
        => await FindCurrentUserAsync(db) is { } user ? await DescribeAsync(db, await OffersOfAsync(db, user)) : [];

    private static async Task<List<TenantInvitation>> OffersOfAsync(MatMailDbContext db, User user, CancellationToken cancel = default)
    {
        long[] belongsTo = [user.TenantId, .. await db.TenantMemberships.IgnoreQueryFilters().AsNoTracking().Where(m => m.UserId == user.Id).Select(m => m.TenantId).ToListAsync(cancel)];
        return await OpenInvitationsAsync(db, await new AccountNames(db).ProvenNamesAsync(user, cancel), belongsTo, cancel);
    }

    /// <summary>
    /// The invitations of tenants that are switched on for somebody with these names, newest first. The names must prove who the person is: with the
    /// contact address of the profile or an address nobody has confirmed anybody could read (and take) the invitations of other people.
    /// </summary>
    internal static Task<List<TenantInvitation>> OpenInvitationsAsync(
        MatMailDbContext db, IReadOnlyCollection<string> provenNames, IReadOnlyCollection<long> notOf, CancellationToken cancel = default)
    {
        DateTime now = DateTime.UtcNow;
        return db.TenantInvitations.IgnoreQueryFilters().AsNoTracking()
            .Where(i => i.State == InvitationState.Open && i.ExpiresDate > now && provenNames.Contains(i.Identifier) && !notOf.Contains(i.TenantId))
            .Where(i => db.Tenants.Any(t => t.Id == i.TenantId && t.IsActive))
            .OrderByDescending(i => i.CreateDate).ThenByDescending(i => i.Id)
            .ToListAsync(cancel);
    }

    /// <summary>Invitations as the person they are for reads them: which tenant, who invites, with which roles.</summary>
    internal static async Task<List<InvitationOffer>> DescribeAsync(MatMailDbContext db, List<TenantInvitation> invitations, CancellationToken cancel = default)
    {
        long[] tenantIds = invitations.Select(i => i.TenantId).Distinct().ToArray();
        Dictionary<long, string> tenants = await db.Tenants.AsNoTracking().Where(t => tenantIds.Contains(t.Id)).ToDictionaryAsync(t => t.Id, t => t.Name, cancel);
        long[] inviterIds = invitations.Select(i => i.CreateUserId).OfType<long>().Distinct().ToArray();
        Dictionary<long, string> inviters = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => inviterIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, cancel);
        List<Role> roles = await db.Roles.IgnoreQueryFilters().AsNoTracking().Where(r => tenantIds.Contains(r.TenantId)).OrderBy(r => r.Name).ToListAsync(cancel);
        return invitations
            .Where(i => tenants.ContainsKey(i.TenantId))
            .Select(i => new InvitationOffer(i.Id, i.TenantId, tenants[i.TenantId], NameOf(i.CreateUserId, inviters), GivenRoles(i, roles), i.ExpiresDate))
            .ToList();
    }

    /// <summary>
    /// The person accepts an invitation: in one transaction and an own, unrestricted scope (the guard of the database context refuses
    /// to write a row of a tenant the person does not work in) the membership and the roles are made and the invitation is closed.
    /// Everything that is wrong with the invitation gets the same answer, so it tells nothing about other people's invitations.
    /// </summary>
    public async Task<string?> AcceptAsync(long invitationId)
    {
        if (current.UserId is not long userId)
        {
            return NotAllowed;
        }

        using IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(userId, null, true, Permissions.All);
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();

        User? user = await inner.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId);
        TenantInvitation? invitation = await FindOfferAsync(inner, user, invitationId);
        if (user is null || invitation is null)
        {
            return NoSuchInvitation;
        }

        await using var transaction = await inner.Database.BeginTransactionAsync();
        if (!await CloseAsync(inner, invitationId, invitation.TenantId, InvitationState.Accepted, userId))
        {
            return NoSuchInvitation;
        }

        AddMember(inner, invitation.TenantId, userId, await InvitedRoleIdsAsync(inner, invitation));
        if (!await SaveMemberAsync(inner))
        {
            return AlreadyHere;
        }

        await transaction.CommitAsync();

        cache.InvalidateUser(userId);
        await log.InfoAsync(ActivityCategory.Auth, $"'{user.AccountName}' joined the tenant.", tenantId: invitation.TenantId, userId: userId);
        return null;
    }

    /// <summary>The person turns an invitation down.</summary>
    public async Task<string?> DeclineAsync(long invitationId)
    {
        if (current.UserId is not long userId)
        {
            return NotAllowed;
        }

        using IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(userId, null, true, Permissions.All);
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();

        User? user = await inner.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId);
        TenantInvitation? invitation = await FindOfferAsync(inner, user, invitationId);
        if (user is null || invitation is null)
        {
            return NoSuchInvitation;
        }

        if (!await CloseAsync(inner, invitationId, invitation.TenantId, InvitationState.Declined, userId))
        {
            return NoSuchInvitation;
        }

        cache.InvalidateUser(userId);
        // By the name they were invited by: the tenant is not told who has it, and which other address is theirs, when they do not want to come.
        await log.InfoAsync(ActivityCategory.Auth, $"'{invitation.Identifier}' declined the invitation to join the tenant.", tenantId: invitation.TenantId);
        return null;
    }

    /// <summary>The person leaves a tenant they are a member of (not their home tenant). What the membership carried goes with it; a personal mailbox there stays without an owner.</summary>
    public async Task<string?> LeaveAsync(long tenantId)
        => current.UserId is long userId ? await EndMembershipAsync(userId, tenantId, deleteMailbox: false, "left the tenant") : NotAllowed;

    /// <summary>
    /// A platform administrator becomes a member and administrator of a tenant without an invitation: they may enter it anyway. Only they themselves:
    /// everybody else is asked, so there is no way to add another person here.
    /// </summary>
    public async Task<string?> AddSelfAsync(long tenantId)
    {
        if (!current.IsSystemAdmin || current.UserId is not long userId)
        {
            return NotAllowed;
        }

        using IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(userId, null, true, Permissions.All);
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();

        User? user = await inner.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && u.IsActive && u.IsSystemAdmin);   // as it is now, not as the session has it
        if (user is null)
        {
            return NotAllowed;
        }

        if (!await inner.Tenants.AnyAsync(t => t.Id == tenantId && t.IsActive))
        {
            return CannotBeOpened;
        }

        if (user.TenantId == tenantId || await inner.TenantMemberships.AnyAsync(m => m.TenantId == tenantId && m.UserId == userId))
        {
            return AlreadyHere;
        }

        AddMember(inner, tenantId, userId, await BuiltInRoleAsync(inner, tenantId, administrator: true) is { } role ? [role.Id] : []);
        if (!await SaveMemberAsync(inner))
        {
            return AlreadyHere;
        }

        cache.InvalidateUser(userId);
        await log.InfoAsync(ActivityCategory.Admin, $"The platform administrator '{user.AccountName}' was added as an administrator.", tenantId: tenantId, userId: userId);
        return null;
    }

    // -----------------------------------------------------------------------------------------------------------------
    // Inside
    // -----------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Ends a membership and takes with it everything it carried: the roles of that tenant, the delegations on its mailboxes and the rows
    /// that belong to the person in that tenant, so that an invitation later starts from nothing. A personal mailbox of the person in
    /// that tenant belongs to the tenant: it stays without an owner, or is deleted when an administrator says so. What forwards mail out of it, and
    /// what they made in other mailboxes there, is switched off, every session that has the tenant open goes home, and coming back takes a new
    /// invitation: another one that is still open for one of their names is withdrawn.
    /// </summary>
    internal async Task<string?> EndMembershipAsync(long userId, long tenantId, bool deleteMailbox, string what)
    {
        using IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(current.UserId, null, true, Permissions.All);
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var mailboxes = scope.ServiceProvider.GetRequiredService<MailboxService>();

        // The lock: the mailbox there may lose its owner, and nobody gives the person an access or a mailbox while they go.
        var accounts = scope.ServiceProvider.GetRequiredService<AccountNames>();
        await using IDbContextTransaction? transaction = await accounts.BeginAsync();
        User? person = await inner.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId);
        if (person is null || !await inner.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => m.TenantId == tenantId && m.UserId == userId))
        {
            return MailboxService.NotInCompany;
        }

        long[] roleIds = await inner.Roles.IgnoreQueryFilters().Where(r => r.TenantId == tenantId).Select(r => r.Id).ToArrayAsync();
        await inner.UserRoles.Where(ur => ur.UserId == userId && roleIds.Contains(ur.RoleId)).ExecuteDeleteAsync();
        await inner.MailboxPermissions.IgnoreQueryFilters().Where(p => p.TenantId == tenantId && p.UserId == userId).ExecuteDeleteAsync();
        await inner.Signatures.IgnoreQueryFilters().Where(s => s.TenantId == tenantId && s.UserId == userId).ExecuteDeleteAsync();
        await inner.MailTemplates.IgnoreQueryFilters().Where(t => t.TenantId == tenantId && t.UserId == userId).ExecuteDeleteAsync();

        IQueryable<Mailbox> owned = inner.Mailboxes.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.OwnerUserId == userId && m.Type == MailboxType.Personal);
        if (deleteMailbox)
        {
            await owned.ExecuteDeleteAsync();
        }

        // While the mailbox still has its owner: every rule of it stops, elsewhere those the person made.
        IReadOnlyList<StoppedForwarding> stopped = await mailboxes.StopForwardingOfAsync(userId, tenantId);
        await owned.ExecuteUpdateAsync(s => s.SetProperty(m => m.OwnerUserId, (long?)null));

        await inner.TenantMemberships.IgnoreQueryFilters().Where(m => m.TenantId == tenantId && m.UserId == userId).ExecuteDeleteAsync();
        IReadOnlyCollection<string> proven = await accounts.ProvenNamesAsync(person);
        DateTime now = DateTime.UtcNow;
        await inner.TenantInvitations.IgnoreQueryFilters().Where(i => i.TenantId == tenantId && i.State == InvitationState.Open && proven.Contains(i.Identifier))
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.State, InvitationState.Revoked).SetProperty(i => i.ClosedDate, now).SetProperty(i => i.UpdateDate, now));

        // Also those of a platform administrator, who may still enter the tenant: whoever leaves is out, everywhere.
        await inner.UserSessions.Where(s => s.UserId == userId && s.TenantId == tenantId).ExecuteUpdateAsync(set => set.SetProperty(s => s.TenantId, person.TenantId));
        await transaction!.CommitAsync();

        cache.InvalidateUser(userId);
        await log.InfoAsync(ActivityCategory.Auth, $"'{person.AccountName}' {what}.", tenantId: tenantId, userId: current.UserId);
        foreach (StoppedForwarding forwarding in stopped)
        {
            await mailboxes.TellAsync(forwarding);
        }

        return null;
    }

    /// <summary>
    /// The membership and its roles, not saved yet. The caller works in a scope that is not bound to a tenant, and inside its own transaction: a
    /// tenant that is only being made is seen by nobody else.
    /// </summary>
    internal static void AddMember(MatMailDbContext db, long tenantId, long userId, IEnumerable<long> roleIds)
    {
        db.TenantMemberships.Add(new TenantMembership { TenantId = tenantId, UserId = userId });
        db.UserRoles.AddRange(roleIds.Select(roleId => new UserRole { UserId = userId, RoleId = roleId }));
    }

    /// <summary>False: the person got in another way in the meantime.</summary>
    private static async Task<bool> SaveMemberAsync(MatMailDbContext context)
    {
        try
        {
            await context.SaveChangesAsync();
            return true;
        }
        catch (DbUpdateException)
        {
            return false;
        }
    }

    /// <summary>
    /// Closes an invitation if it is still open. The condition is in the update itself: accepting and withdrawing at the same moment must not both
    /// succeed. Returns whether this call closed it.
    /// </summary>
    internal static async Task<bool> CloseAsync(MatMailDbContext db, long invitationId, long tenantId, InvitationState state, long? userId, CancellationToken cancel = default)
    {
        DateTime now = DateTime.UtcNow;
        return await db.TenantInvitations.IgnoreQueryFilters()
            .Where(i => i.Id == invitationId && i.TenantId == tenantId && i.State == InvitationState.Open)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.State, state).SetProperty(i => i.ClosedDate, now).SetProperty(i => i.UserId, userId).SetProperty(i => i.UpdateDate, now), cancel) == 1;
    }

    /// <summary>
    /// The roles an invitation gives: those that still exist, else the built-in one that uses mail. When that one was given more, nobody has decided that
    /// the person gets it: they have no role then, until an administrator gives them one.
    /// </summary>
    internal static async Task<long[]> InvitedRoleIdsAsync(MatMailDbContext db, TenantInvitation invitation, CancellationToken cancel = default)
    {
        long[] existing = await db.Roles.IgnoreQueryFilters().Where(r => r.TenantId == invitation.TenantId && invitation.RoleIds.Contains(r.Id)).Select(r => r.Id).ToArrayAsync(cancel);
        return existing.Length > 0 ? existing
            : await BuiltInRoleAsync(db, invitation.TenantId, administrator: false, cancel) is { } basic && IsMailOnly(basic) ? [basic.Id]
            : [];
    }

    private static bool IsMailOnly(Role role) => !role.Permissions.Except(Permissions.UserDefaults).Any();

    /// <summary>The same as names, out of the roles of the tenants in question: what is announced is what is given.</summary>
    private static List<RoleLabel> GivenRoles(TenantInvitation invitation, List<Role> roles)
    {
        List<Role> ofTenant = roles.Where(r => r.TenantId == invitation.TenantId).ToList();
        List<Role> given = ofTenant.Where(r => invitation.RoleIds.Contains(r.Id)).ToList();
        return (given.Count > 0 ? given : BuiltInRole(ofTenant, administrator: false) is { } basic && IsMailOnly(basic) ? [basic] : []).ConvertAll(RoleLabel.Of);
    }

    /// <summary>The built-in role "Administrator" or "User" of a tenant.</summary>
    internal static async Task<Role?> BuiltInRoleAsync(MatMailDbContext db, long tenantId, bool administrator, CancellationToken cancel = default)
        => BuiltInRole(await db.Roles.IgnoreQueryFilters().AsNoTracking().Where(r => r.TenantId == tenantId && r.IsBuiltIn).OrderBy(r => r.Id).ToListAsync(cancel), administrator);

    /// <summary>By its name; somebody may have given it another one, then by what it may do.</summary>
    private static Role? BuiltInRole(List<Role> roles, bool administrator)
        => roles.Find(r => r.IsBuiltIn && r.Name == (administrator ? TenantService.AdministratorRoleName : TenantService.UserRoleName))
           ?? roles.Find(r => r.IsBuiltIn && TwoFactorPolicy.IsAdministrator(false, r.Permissions) == administrator);

    /// <summary>
    /// The names of people as the administrators of a tenant may read them (who invited, who gave an access): somebody who belongs to the tenant by
    /// name, a platform administrator who was only here to help as one. Whoever is missing has left; nothing ever says where people come from.
    /// </summary>
    internal static async Task<Dictionary<long, string>> NamesHereAsync(
        MatMailDbContext db, long tenantId, IEnumerable<long?> userIds, IStringLocalizer l, CancellationToken cancel = default)
    {
        long[] ids = userIds.OfType<long>().Distinct().ToArray();
        var people = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => ids.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.IsSystemAdmin, IsHere = u.TenantId == tenantId || db.TenantMemberships.Any(m => m.TenantId == tenantId && m.UserId == u.Id) })
            .Where(u => u.IsHere || u.IsSystemAdmin)
            .ToListAsync(cancel);
        return people.ToDictionary(u => u.Id, u => u.IsHere ? u.DisplayName : l["Platform administrator"].Value);
    }

    private static string NameOf(long? userId, Dictionary<long, string> people) => userId is long id && people.TryGetValue(id, out string? name) ? name : string.Empty;

    /// <summary>The number of open invitations at the switcher of the person it is for (if there is one) is read again.</summary>
    private async Task InvalidateMatchAsync(string identifier)
    {
        if (await names.FindProvenAsync(identifier) is long userId)
        {
            cache.InvalidateUser(userId);
        }
    }

    /// <summary>The invitation, if it is open, not expired, meant for this person and for a tenant that is on and that they do not belong to yet.</summary>
    private static async Task<TenantInvitation?> FindOfferAsync(MatMailDbContext context, User? user, long invitationId)
    {
        if (user is null || !user.IsActive || user.DirectoryDisabledDate is not null)
        {
            return null;
        }

        return (await OffersOfAsync(context, user)).Find(i => i.Id == invitationId);
    }

    private Task<User?> FindCurrentUserAsync(MatMailDbContext context)
        => current.UserId is long userId
            ? context.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == userId && u.IsActive && u.DirectoryDisabledDate == null)
            : Task.FromResult<User?>(null);

    /// <summary>
    /// Whether the person this address proves already belongs to the tenant, at home or as a member. An address somebody only typed does not count:
    /// it must not keep its owner out.
    /// </summary>
    private async Task<bool> BelongsToAsync(string address, long tenantId)
    {
        long[] proven = (await names.FindAllByAddressAsync(address)).Where(m => m.Proven).Select(m => m.UserId).ToArray();
        return await db.Users.IgnoreQueryFilters().AnyAsync(u => proven.Contains(u.Id) && u.TenantId == tenantId)
               || await db.TenantMemberships.IgnoreQueryFilters().AnyAsync(m => proven.Contains(m.UserId) && m.TenantId == tenantId);
    }

    /// <summary>The roles the invitation grants: roles of this tenant that the inviter may hand out; none chosen means the built-in User role.</summary>
    private async Task<(long[]? Roles, string? Error)> InvitableRolesAsync(IEnumerable<long> requested)
    {
        List<Role> roles = await db.Roles.AsNoTracking().ToListAsync();
        bool Manageable(Role role) => current.IsSystemAdmin || role.Permissions.All(current.Can);
        long[] wanted = requested.Distinct().ToArray();
        Role? basic = wanted.Length == 0 ? BuiltInRole(roles, administrator: false) : null;
        if (wanted.Any(id => roles.FirstOrDefault(r => r.Id == id) is not { } role || !Manageable(role)) || (basic is not null && !IsMailOnly(basic) && !Manageable(basic)))
        {
            return (null, "You cannot hand out a role with permissions you do not hold yourself.");
        }

        return (basic is null ? wanted : [basic.Id], null);
    }

    /// <summary>Whether the signed-in person may manage the people of the tenant they work in.</summary>
    private bool Administers(out long tenantId)
    {
        tenantId = current.TenantId ?? 0;
        return tenantId > 0 && current.Can(Permissions.UsersManage);
    }
}
