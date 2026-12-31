using MatMail.Data;
using MatPlatform;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace MatMail.Services;

/// <summary>A person MatIdentity has signed in (its claims <c>sub</c>, <c>email</c>, <c>name</c>, <c>preferred_username</c>, <c>role</c> and <c>email_verified</c>).</summary>
/// <param name="EmailVerified">MatIdentity knows that the address is theirs. Without it the address means nothing here.</param>
public sealed record ExternalPerson(string Subject, string? Email, string? Name, string? PreferredUserName, string? Role, bool EmailVerified)
{
    /// <summary>The claim <c>sid</c>: the session at MatIdentity they came from.</summary>
    public string? SessionId { get; init; }
}

/// <summary>Why a person of MatIdentity does not come in. The sign-in page has a sentence for each of them.</summary>
public enum ExternalRefusal
{
    None,

    /// <summary>MatIdentity sent no address.</summary>
    NoAddress,

    /// <summary>The address is not confirmed at MatIdentity.</summary>
    Unconfirmed,

    /// <summary>Somebody new, and no tenant for them.</summary>
    NoCompany,

    /// <summary>Somebody new who was invited, but the domain of their address belongs to another tenant.</summary>
    ElsewhereFirst,

    /// <summary>The account is switched off, or its tenant is.</summary>
    Disabled,

    /// <summary>The address proves more than one account.</summary>
    Several,

    /// <summary>The account belongs to another person of MatIdentity.</summary>
    Taken,

    /// <summary>An account here has the address, but nobody has confirmed that it is theirs.</summary>
    Exists,

    /// <summary>The account has no password, so it cannot be proven that it is theirs.</summary>
    NoPassword,

    /// <summary>MatIdentity sent something that is no person.</summary>
    NotUsable,
}

/// <summary>
/// The local user for a person of MatIdentity, or why there is none, or – <see cref="LinkTo"/> – the existing account with their address, which is
/// linked only after its own sign-in, or – <see cref="Join"/> – that they have to choose an invitation first.
/// </summary>
/// <param name="Error">For the log, in English; after <see cref="ExternalSignInService.JoinAsync"/> the key of the sentence for the person.</param>
public sealed record ExternalSignInResult(User? User, string? Error)
{
    public bool Succeeded => User is not null;

    public ExternalRefusal Refusal { get; init; }

    /// <summary>The one unlinked account that has proven the person's address: not signed in, not linked.</summary>
    public User? LinkTo { get; init; }

    /// <summary>Tenants have invited the person. Nobody is made before they have said which one.</summary>
    public bool Join { get; init; }
}

/// <summary>
/// The roles of MatMail in the Mat platform (the claim <c>role</c> of MatIdentity), the most powerful first. They are about the installation:
/// a system administrator, the administrator of their own tenant, or somebody who uses mail.
/// </summary>
public static class PlatformRoles
{
    /// <summary>A system administrator (<see cref="User.IsSystemAdmin"/>): all tenants and the server settings.</summary>
    public const string Admin = "admin";

    /// <summary>The built-in role "Administrator" of the person's own tenant.</summary>
    public const string TenantAdmin = "tenant-admin";

    /// <summary>The built-in role "User" of the person's own tenant: mail, no administration.</summary>
    public const string User = "user";

    public static readonly IReadOnlyList<string> All = [Admin, TenantAdmin, User];
}

/// <summary>
/// The web sign-in through MatIdentity (the Mat platform, on when <c>MATIDENTITY_AUTHORITY</c> is set): which local user a person of MatIdentity
/// is. Found by <see cref="User.ExternalSubject"/>, whatever their address is now. At the first visit only an address that MatIdentity has confirmed
/// counts: when it proves an account here (<see cref="AccountNames.FindAllByAddressAsync"/>), that account is still <b>not</b> linked by it but only
/// after its own sign-in (<see cref="LinkAsync"/>: password, and the code when it has a second factor; MatPlatform's <c>MatIdentityPendingLink</c>);
/// when nobody has it, <see cref="NewPeopleService"/> says which tenant the new person belongs to. They get neither a password nor a mailbox. The
/// claim <c>role</c> (<see cref="PlatformRoles"/>) is followed at every sign-in and at the link when it is there.
/// <para>
/// Only the web sign-in is touched: the password hash, the app passwords and the directory of a user stay as they are, so IMAP and SMTP sign in
/// exactly as before. Whether the user may sign in at all is <see cref="SignInService.CanSignInAsync"/>, as for every sign-in.
/// </para>
/// </summary>
/// <param name="access">What MatPlatform remembers of a person (role, permissions); not there outside the web application.</param>
public sealed class ExternalSignInService(
    MatMailDbContext db, IServiceScopeFactory scopes, CurrentUser current, SignInService signIn, EndedIdentitySessions ended, SessionCache cache, ActivityLogger log, AppDeviceRevocation devices,
    MatAccess? access = null)
{
    public const int MaxSubjectLength = 200;
    public const string TimeIsOver = "The time to connect is over. Try again.";
    public const string PasswordFirst = "Set a password first.";

    public async Task<ExternalSignInResult> SignInAsync(ExternalPerson person, string? remoteIp = null, CancellationToken cancel = default)
    {
        if (SubjectOf(person) is not { } subject)
        {
            return await RefuseAsync(ExternalRefusal.NotUsable, "MatIdentity sent no usable subject", person, remoteIp);
        }

        User? user = await FindAsync(subject, cancel);
        if (user is null)
        {
            if (await FirstVisitAsync(subject, person, remoteIp, cancel) is { } answer)
            {
                return answer;
            }

            user = await FindAsync(subject, cancel);
        }

        if (user is null || !await signIn.CanSignInAsync(user))
        {
            return await RefuseAsync(ExternalRefusal.Disabled, $"'{user?.AccountName}' is disabled", person, remoteIp, user);
        }

        if (await FollowAsync(user.Id, person, cancel))
        {
            await db.Entry(user).ReloadAsync(cancel);
        }

        cache.InvalidateUser(user.Id);
        return new ExternalSignInResult(user, null);
    }

    /// <summary>
    /// Makes the person in the tenant whose invitation they chose, with the roles of it. Everything is asked again: the choice was on a page, and in
    /// the meantime the invitation may be withdrawn or the session at MatIdentity over – at a shared computer somebody else would answer then. The
    /// other invitations stay open; later they are accepted as a guest.
    /// </summary>
    public async Task<ExternalSignInResult> JoinAsync(ExternalPerson person, long invitationId, string? remoteIp = null, CancellationToken cancel = default)
    {
        if (SubjectOf(person) is not { } subject || AddressOf(person) is not { } email || !person.EmailVerified || ended.HasEnded(person.SessionId, subject))
        {
            return new ExternalSignInResult(null, TimeIsOver);
        }

        using IServiceScope scope = SystemScope();
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        await using (IDbContextTransaction transaction = (await scope.ServiceProvider.GetRequiredService<AccountNames>().BeginAsync(cancel))!)
        {
            if (!await IsKnownAsync(inner, subject, cancel))   // else they came in by another tab
            {
                Placement place = await scope.ServiceProvider.GetRequiredService<NewPeopleService>().PlaceAsync(email, cancel);
                InvitationOffer? offer = place.Invitations?.FirstOrDefault(i => i.Id == invitationId);
                if (offer is not null && await WhoseContactAsync(inner, email, offer.TenantId, cancel) is { } maybe)
                {
                    return await RefuseAsync(ExternalRefusal.Exists, $"{email} is the contact address of '{maybe.AccountName}'", person, remoteIp, maybe);
                }

                if (offer is null || !await CreateAsync(inner, subject, email, person, offer.TenantId, offer.Id, cancel))
                {
                    return new ExternalSignInResult(null, MembershipService.NoSuchInvitation);
                }

                await transaction.CommitAsync(cancel);
                await LogCreatedAsync(inner, subject, remoteIp, cancel);
            }
        }

        return await SignInAsync(person, remoteIp, cancel);
    }

    /// <summary>
    /// Links the account <paramref name="userId"/> with the person of MatIdentity after somebody has signed in to it here (password, and the code
    /// when it has a second factor) while the person's link was pending. Refused when the account is gone or linked already, or the subject belongs
    /// to another account. The claim <c>role</c> is followed like at a sign-in through MatIdentity.
    /// </summary>
    public async Task<ExternalSignInResult> LinkAsync(long userId, ExternalPerson person, string? remoteIp = null, CancellationToken cancel = default)
    {
        if (SubjectOf(person) is not { } subject)
        {
            return new ExternalSignInResult(null, "MatIdentity sent no usable subject");
        }

        // An own scope: the account belongs to its home, and the person may be working in another tenant right now.
        using IServiceScope scope = SystemScope();
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        User? user;
        await using (IDbContextTransaction transaction = (await scope.ServiceProvider.GetRequiredService<AccountNames>().BeginAsync(cancel))!)
        {
            user = await inner.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.Id == userId, cancel);
            if (user is null)
            {
                return new ExternalSignInResult(null, "The user does not exist");
            }

            if (user.ExternalSubject is not null || await IsKnownAsync(inner, subject, cancel))
            {
                await log.WarnAsync(ActivityCategory.Auth, $"'{user.AccountName}' was not linked with MatIdentity: it or the person is linked already.", tenantId: user.TenantId, userId: user.Id, remoteIp: remoteIp);
                return new ExternalSignInResult(null, "The user or the person is linked already");
            }

            user.ExternalSubject = subject;
            await inner.SaveChangesAsync(cancel);
            await transaction.CommitAsync(cancel);
        }

        if (await FollowAsync(userId, person, cancel))
        {
            await inner.Entry(user).ReloadAsync(cancel);
        }

        cache.InvalidateUser(userId);
        await log.InfoAsync(ActivityCategory.Auth, $"'{user.AccountName}' was linked with MatIdentity after its own sign-in.", tenantId: user.TenantId, userId: userId, remoteIp: remoteIp);
        return new ExternalSignInResult(user, null);
    }

    /// <summary>
    /// Takes the connection with MatIdentity away. Sessions that came from there end at once: for an administrator all of the person's and their
    /// devices too, for the person themselves only those, and not the one they are working in. Returns what is wrong (a key) or null.
    /// </summary>
    /// <param name="byAdministrator">Somebody who manages the people of the open tenant does it, not the person.</param>
    /// <param name="keepSession">The session of the person who asks.</param>
    public async Task<string?> DisconnectAsync(long userId, bool byAdministrator, Guid? keepSession = null, string? remoteIp = null, CancellationToken cancel = default)
    {
        if (byAdministrator ? !current.Can(Permissions.UsersManage) : current.UserId != userId)
        {
            return MembershipService.NotAllowed;
        }

        // An administrator only reaches people at home in the open tenant: whether a guest is connected is the business of their own one.
        User? user = await db.Users.IgnoreQueryFilters().AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId && (!byAdministrator || u.TenantId == current.TenantId), cancel);
        if (user is null)
        {
            return UserService.NoSuchPerson;
        }

        if (byAdministrator && user.IsSystemAdmin && !current.IsSystemAdmin)
        {
            return UserService.OnlyPlatform;
        }

        if (byAdministrator && await UserService.HasMoreRightsAsync(db, current, userId, user.TenantId, cancel))
        {
            return UserService.MoreRights;
        }

        if (user.ExternalSubject is not { } subject)
        {
            return null;
        }

        if (!user.HasPassword && user.DirectoryId is null)
        {
            return PasswordFirst;   // nobody could sign in to the account any more
        }

        // In SQL: the person may have another tenant open than the one of their account, and the context refuses to write it then.
        DateTime now = DateTime.UtcNow;
        await using (IDbContextTransaction transaction = await db.Database.BeginTransactionAsync(cancel))
        {
            await db.UserSessions.Where(s => s.UserId == userId && (byAdministrator || (s.IdentityToken != null && s.Token != keepSession))).ExecuteDeleteAsync(cancel);
            if (byAdministrator)
            {
                await devices.EndAllAsync(userId, cancel);
                await db.PushSubscriptions.Where(p => p.UserId == userId).ExecuteDeleteAsync(cancel);
            }

            await db.Users.IgnoreQueryFilters().Where(u => u.Id == userId).ExecuteUpdateAsync(
                s => s.SetProperty(u => u.ExternalSubject, (string?)null).SetProperty(u => u.UpdateDate, now).SetProperty(u => u.UpdateUserId, current.UserId), cancel);
            await transaction.CommitAsync(cancel);
        }

        cache.InvalidateUser(userId);
        ended.EndUser(userId);   // what is still on its way to a session: the ticket of the code page
        await log.InfoAsync(
            byAdministrator ? ActivityCategory.Admin : ActivityCategory.Auth, $"'{user.AccountName}' was disconnected from MatIdentity.", tenantId: user.TenantId, userId: current.UserId, remoteIp: remoteIp);
        await ForgetAsync(subject);
        return null;
    }

    // ---- the first visit -------------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Nobody here is this person of MatIdentity yet. Null: they were made just now (or by their other tab at the same moment) and can be signed in.
    /// It all happens under the lock of the names, in a scope that is not bound to a tenant.
    /// </summary>
    private async Task<ExternalSignInResult?> FirstVisitAsync(string subject, ExternalPerson person, string? remoteIp, CancellationToken cancel)
    {
        if (AddressOf(person) is not { } email)
        {
            return await RefuseAsync(ExternalRefusal.NoAddress, "MatIdentity sent no address", person, remoteIp);
        }

        if (!person.EmailVerified)
        {
            return await RefuseAsync(ExternalRefusal.Unconfirmed, $"MatIdentity has not confirmed the address {email}", person, remoteIp);
        }

        using IServiceScope scope = SystemScope();
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        var names = scope.ServiceProvider.GetRequiredService<AccountNames>();
        await using IDbContextTransaction transaction = (await names.BeginAsync(cancel))!;
        if (await IsKnownAsync(inner, subject, cancel))
        {
            return null;
        }

        IReadOnlyList<NameMatch> matches = await names.FindAllByAddressAsync(email, cancel);
        if (matches.Count > 0)
        {
            return await MatchAsync(matches, email, person, remoteIp, cancel);
        }

        Placement place = await scope.ServiceProvider.GetRequiredService<NewPeopleService>().PlaceAsync(email, cancel);
        if (place.Kind != PlacementKind.Invitations && await WhoseContactAsync(inner, email, place.Kind == PlacementKind.Company ? place.TenantId : null, cancel) is { } maybe)
        {
            // Without a company in the log when they have no place: the account may be in any.
            return place.Kind == PlacementKind.Company
                ? await RefuseAsync(ExternalRefusal.Exists, $"{email} is the contact address of '{maybe.AccountName}'", person, remoteIp, maybe)
                : await RefuseAsync(ExternalRefusal.Exists, $"{email} is the contact address of an account", person, remoteIp);
        }

        switch (place.Kind)
        {
            case PlacementKind.Invitations:
                return new ExternalSignInResult(null, null) { Join = true };
            case PlacementKind.ElsewhereFirst:
                return await RefuseAsync(place.Refusal, $"{email} is invited, but the company of its domain has to add the person first", person, remoteIp);
            case PlacementKind.Nowhere:
                return await RefuseAsync(place.Refusal, $"there is no company for {email}", person, remoteIp);
        }

        await CreateAsync(inner, subject, email, person, place.TenantId, place.Invitations?.FirstOrDefault()?.Id, cancel);
        await transaction.CommitAsync(cancel);
        await LogCreatedAsync(inner, subject, remoteIp, cancel);
        return null;
    }

    /// <summary>
    /// Who has the address as their contact address and is not connected yet. Nobody has confirmed it, so it links nothing – but it is most likely the same person,
    /// and a new account would be a second one, an empty one. In the tenant they would come into, or in any when there is none (null): one whose address stands
    /// in another tenant is not kept out by it.
    /// </summary>
    private static Task<User?> WhoseContactAsync(MatMailDbContext db, string email, long? tenantId, CancellationToken cancel)
        => db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => tenantId == null || u.TenantId == tenantId)
            .Where(u => u.IsActive && u.DirectoryDisabledDate == null && u.ExternalSubject == null && u.ContactEmail != null && u.ContactEmail.Trim().ToLower() == email)
            .OrderBy(u => u.Id).FirstOrDefaultAsync(cancel);

    /// <summary>Accounts have the address: the one that has proven it is linked after its own sign-in, everything else is for an administrator to clear up.</summary>
    private async Task<ExternalSignInResult> MatchAsync(IReadOnlyList<NameMatch> matches, string email, ExternalPerson person, string? remoteIp, CancellationToken cancel)
    {
        long[] proven = matches.Where(m => m.Proven).Select(m => m.UserId).ToArray();
        if (proven.Length != 1)
        {
            // Without a company in the log: the address of a stranger is none of the business of the one whose account has it.
            return proven.Length == 0
                ? await RefuseAsync(ExternalRefusal.Exists, $"an account has the address {email}, and nobody has confirmed that it is theirs", person, remoteIp)
                : await RefuseAsync(ExternalRefusal.Several, $"the address {email} belongs to more than one user", person, remoteIp);
        }

        User user = await db.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == proven[0], cancel);
        if (user.ExternalSubject is not null)
        {
            return await RefuseAsync(ExternalRefusal.Taken, $"the user '{user.AccountName}' belongs to another person of MatIdentity", person, remoteIp, user);
        }

        if (!await signIn.CanSignInAsync(user))
        {
            return await RefuseAsync(ExternalRefusal.Disabled, $"'{user.AccountName}' is disabled", person, remoteIp, user);
        }

        if (!user.HasPassword && user.DirectoryId is null)
        {
            return await RefuseAsync(ExternalRefusal.NoPassword, $"'{user.AccountName}' has no password here and cannot be connected", person, remoteIp, user);
        }

        // The address proves nothing about who sits at the browser: the account is linked once somebody has signed in to it here (LinkAsync).
        await log.InfoAsync(ActivityCategory.Auth, $"A person of MatIdentity has the address {email} of '{user.AccountName}': it is linked after its own sign-in.", tenantId: user.TenantId, userId: user.Id, remoteIp: remoteIp);
        return new ExternalSignInResult(null, null) { LinkTo = user };
    }

    /// <summary>
    /// A new person at home in the tenant, saved but not committed: the confirmed address is their only name, there is no password and no mailbox. The
    /// roles come from the invitation, which is answered with this; without one it is the built-in role that uses mail.
    /// </summary>
    /// <returns>False: the invitation was withdrawn at this moment (the person has the plain role then).</returns>
    private static async Task<bool> CreateAsync(MatMailDbContext db, string subject, string email, ExternalPerson person, long tenantId, long? invitationId, CancellationToken cancel)
    {
        TenantInvitation? invitation = await db.TenantInvitations.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(i => i.Id == invitationId && i.TenantId == tenantId, cancel);
        if (invitation is not null && !await MembershipService.CloseAsync(db, invitation.Id, tenantId, InvitationState.Accepted, null, cancel))
        {
            invitation = null;
        }

        string displayName = new[] { person.Name, person.PreferredUserName, email }.First(n => !string.IsNullOrWhiteSpace(n))!.Trim();
        var user = new User { TenantId = tenantId, DisplayName = displayName.Length <= 200 ? displayName : displayName[..200], ExternalSubject = subject };
        user.SetEmail(email, DateTime.UtcNow);
        db.Users.Add(user);
        await db.SaveChangesAsync(cancel);

        long[] roleIds = invitation is not null ? await MembershipService.InvitedRoleIdsAsync(db, invitation, cancel)
            : await MembershipService.BuiltInRoleAsync(db, tenantId, administrator: false, cancel) is { } basic ? [basic.Id]
            : [];
        db.UserRoles.AddRange(roleIds.Select(roleId => new UserRole { UserId = user.Id, RoleId = roleId }));
        await db.SaveChangesAsync(cancel);
        if (invitation is not null)
        {
            await db.TenantInvitations.IgnoreQueryFilters().Where(i => i.Id == invitation.Id).ExecuteUpdateAsync(s => s.SetProperty(i => i.UserId, (long?)user.Id), cancel);
        }

        return invitation is not null;
    }

    private async Task LogCreatedAsync(MatMailDbContext context, string subject, string? remoteIp, CancellationToken cancel)
    {
        var user = await context.Users.IgnoreQueryFilters().Where(u => u.ExternalSubject == subject).Select(u => new { u.Id, u.TenantId, u.Email }).FirstAsync(cancel);
        await log.InfoAsync(ActivityCategory.Auth, $"'{user.Email}' was created at the first sign-in through MatIdentity.", tenantId: user.TenantId, userId: user.Id, remoteIp: remoteIp);
    }

    // ---- what MatIdentity says of a person that is connected -------------------------------------------------------------------------------

    /// <summary>
    /// Follows the claim <c>role</c> (<see cref="SetRoleAsync"/>), and confirms the address of the account when it is the one MatIdentity has confirmed
    /// itself: people who were connected before that was asked have none, and their invitations would stay hidden. Returns whether something changed.
    /// </summary>
    private async Task<bool> FollowAsync(long userId, ExternalPerson person, CancellationToken cancel)
    {
        string? role = person.Role is { } claimed && PlatformRoles.All.Contains(claimed) ? claimed : null;
        string? confirmed = person.EmailVerified ? AddressOf(person) : null;
        if (role is null && confirmed is null)
        {
            return false;
        }

        using IServiceScope scope = SystemScope();
        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        await using IDbContextTransaction transaction = (await scope.ServiceProvider.GetRequiredService<AccountNames>().BeginAsync(cancel))!;   // administrators are counted, one at a time
        User user = await inner.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == userId, cancel);
        if (role is not null)
        {
            await SetRoleAsync(inner, user, role, cancel);
        }

        bool roleChanged = inner.ChangeTracker.HasChanges();
        if (confirmed is not null && user.EmailConfirmedDate is null && user.Email == confirmed)
        {
            user.SetEmail(confirmed, DateTime.UtcNow);
        }

        if (!inner.ChangeTracker.HasChanges())
        {
            return false;
        }

        await inner.SaveChangesAsync(cancel);
        await transaction.CommitAsync(cancel);
        if (roleChanged)
        {
            string name = role switch { PlatformRoles.Admin => "Platform administrator", PlatformRoles.TenantAdmin => "Administrator", _ => "Mail only" };
            await log.InfoAsync(ActivityCategory.Auth, $"MatIdentity set the role of '{user.AccountName}': {name}.", tenantId: user.TenantId, userId: userId);
        }

        return true;
    }

    /// <summary>
    /// The claim <c>role</c>: <see cref="PlatformRoles.Admin"/> makes a system administrator, the two others take that away and set the built-in role of
    /// the user's own tenant (the other roles of the user stay). No claim, or one MatMail does not know: nothing changes. The last system administrator
    /// who can sign in is never demoted by a claim. Nothing is saved here.
    /// </summary>
    private static async Task SetRoleAsync(MatMailDbContext db, User user, string role, CancellationToken cancel)
    {
        if (role == PlatformRoles.Admin)
        {
            user.IsSystemAdmin = true;
            return;
        }

        if (user.IsSystemAdmin && await db.Users.IgnoreQueryFilters().AnyAsync(u => u.IsSystemAdmin && u.IsActive && u.DirectoryDisabledDate == null && u.Id != user.Id, cancel))
        {
            user.IsSystemAdmin = false;
        }

        Role? administrator = await MembershipService.BuiltInRoleAsync(db, user.TenantId, administrator: true, cancel);
        Role? plain = await MembershipService.BuiltInRoleAsync(db, user.TenantId, administrator: false, cancel);
        List<UserRole> held = await db.UserRoles.Where(r => r.UserId == user.Id).ToListAsync(cancel);
        Role?[] wanted = role == PlatformRoles.TenantAdmin ? [plain, administrator] : [plain];
        db.UserRoles.AddRange(wanted.OfType<Role>().Where(r => held.TrueForAll(h => h.RoleId != r.Id)).Select(r => new UserRole { UserId = user.Id, RoleId = r.Id }));
        if (role == PlatformRoles.User)
        {
            db.UserRoles.RemoveRange(held.Where(r => r.RoleId == administrator?.Id));
        }
    }

    // ---- inside ----------------------------------------------------------------------------------------------------------------------------

    private IServiceScope SystemScope()
    {
        IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        return scope;
    }

    private Task<User?> FindAsync(string subject, CancellationToken cancel) => db.Users.IgnoreQueryFilters().FirstOrDefaultAsync(u => u.ExternalSubject == subject, cancel);

    private static Task<bool> IsKnownAsync(MatMailDbContext context, string subject, CancellationToken cancel)
        => context.Users.IgnoreQueryFilters().AnyAsync(u => u.ExternalSubject == subject, cancel);

    /// <summary>The claim <c>sub</c>, or null when it is none.</summary>
    private static string? SubjectOf(ExternalPerson person) => (person.Subject ?? string.Empty).Trim() is { Length: > 0 and <= MaxSubjectLength } subject ? subject : null;

    /// <summary>The address in the form names are compared in, or null when it is none.</summary>
    private static string? AddressOf(ExternalPerson person)
        => MailAddresses.IsValid(person.Email) && MailAddresses.Normalize(person.Email) is var address && !MailAddresses.IsCatchAll(address) ? address : null;

    /// <summary>Nobody is signed in: written into the log, and what MatPlatform has remembered of the person is forgotten.</summary>
    private async Task<ExternalSignInResult> RefuseAsync(ExternalRefusal refusal, string why, ExternalPerson person, string? remoteIp, User? user = null)
    {
        await log.WarnAsync(ActivityCategory.Auth, $"Sign-in through MatIdentity refused: {why}.", tenantId: user?.TenantId, userId: user?.Id, remoteIp: remoteIp);
        await ForgetAsync(SubjectOf(person));
        return new ExternalSignInResult(null, why) { Refusal = refusal };
    }

    private Task ForgetAsync(string? subject) => access is null || subject is null ? Task.CompletedTask : access.ForgetAsync(subject);
}
