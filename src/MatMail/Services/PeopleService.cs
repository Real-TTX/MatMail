using MatMail.Data;
using Microsoft.EntityFrameworkCore;

namespace MatMail.Services;

public enum PersonState
{
    Active,
    Inactive,

    /// <summary>Too many wrong passwords; it passes by itself.</summary>
    Locked,

    /// <summary>The directory has switched the person off.</summary>
    DirectoryDisabled,
}

/// <summary>Somebody in the list of people.</summary>
/// <param name="AccountName">What the person signs in with: the address of the account, else the username.</param>
/// <param name="Roles">Those in this tenant only.</param>
/// <param name="Mailbox">The address of the own mailbox here, else the name of one they were given access to; null: they can open none.</param>
/// <param name="LastSignIn">Null for a guest: that is the business of their home tenant, like <paramref name="State"/>.</param>
public sealed record PersonRow(
    long Id, string Name, string? AccountName, bool HasEmail, bool IsGuest, IReadOnlyList<RoleLabel> Roles, string? Mailbox, DateTime? LastSignIn, PersonState? State);

/// <summary>What the list of people is asked for.</summary>
/// <param name="Show">guests | nomailbox | noemail | nofactor | directory | inactive; anything else: everybody.</param>
/// <param name="Sort">name_desc | lastlogin_desc; anything else: by name.</param>
/// <param name="Page">Counted from 1; one behind the end is the last one.</param>
public sealed record PeopleQuery(string? Search = null, long? RoleId = null, string? Show = null, string? Sort = null, int Page = 1, int PageSize = Pager.DefaultPageSize);

/// <summary>A role to choose for a person.</summary>
/// <param name="Description">As it is stored; <see cref="RoleText.Description"/> has the words of the built-in ones.</param>
/// <param name="Grantable">Nobody hands out a role with permissions they do not hold themselves.</param>
public sealed record RoleChoice(long Id, RoleLabel Role, string? Description, bool Grantable);

/// <summary>The mailbox in this tenant that is somebody's own.</summary>
public sealed record OwnMailbox(long Id, string Name, string? Address, bool IsActive);

/// <summary>Somebody at home in this tenant, for their page.</summary>
/// <param name="User">The account, not tracked.</param>
/// <param name="EmailIsProven">The address of the account counts for invitations and MatIdentity (<see cref="AccountNames"/>).</param>
/// <param name="Directory">The name of the directory that signs the person in, or null.</param>
public sealed record PersonDetails(
    User User, PersonState State, bool EmailIsProven, bool TwoFactor, string? Directory, IReadOnlyList<long> RoleIds, IReadOnlyList<RoleLabel> Roles, OwnMailbox? Mailbox);

/// <summary>A guest, for their page: who they are and what they are here. The account belongs to another tenant, so nothing of it is told.</summary>
public sealed record GuestDetails(
    long Id, string Name, string? AccountName, DateTime GuestSince, bool TwoFactor, IReadOnlyList<long> RoleIds, IReadOnlyList<RoleLabel> Roles, OwnMailbox? Mailbox);

/// <summary>What happens with an address somebody wants to add as a person.</summary>
public enum NewPersonAnswer
{
    /// <summary>Nobody has it: a new person can be made.</summary>
    Free,

    /// <summary>The person belongs to this tenant already.</summary>
    Here,

    /// <summary>The person has to be asked. Whether there is an account or only a domain of another tenant is never told apart.</summary>
    Invite,

    Invalid,

    /// <summary>The administrator has asked about too many addresses (<see cref="PeopleService.TooManyMessage"/>).</summary>
    TooMany,
}

/// <summary>
/// The people of the open tenant for its administrators: those at home here and its guests. The list reads users of other tenants, so every part of
/// it that looks at roles, mailboxes or addresses names the tenant itself – <c>IgnoreQueryFilters()</c> counts for a whole query, and a guest would
/// show what they are at home. Search, filters and order tell nothing about a guest either that the row does not show.
/// </summary>
public sealed class PeopleService(MatMailDbContext db, CurrentUser current, AccountNames names, TryLimiter tries)
{
    public const string TooManyMessage = "You have looked up many people. Try again later.";
    private const int MaxLookUpsPerHour = 30;

    /// <summary>One page of the people, and how many there are in all.</summary>
    public async Task<(IReadOnlyList<PersonRow> Rows, int Count)> ListAsync(PeopleQuery query, CancellationToken cancel = default)
    {
        if (!Administers(out long here))
        {
            return ([], 0);
        }

        long[] guests = await db.TenantMemberships.AsNoTracking().Where(m => m.TenantId == here).Select(m => m.UserId).ToArrayAsync(cancel);
        IQueryable<User> people = db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.TenantId == here || guests.Contains(u.Id));
        people = Order(Filter(people, query, here), query.Sort, here);

        int count = await people.CountAsync(cancel);
        int size = Math.Clamp(query.PageSize, 1, 200);
        int page = Math.Clamp(query.Page, 1, Math.Max(1, (count + size - 1) / size));
        var rows = await people.Skip((page - 1) * size).Take(size)
            .Select(u => new
            {
                u.Id, u.DisplayName, u.Email, u.Username, IsGuest = u.TenantId != here, u.LastLoginDate, u.IsActive, u.LockedUntilDate, u.DirectoryDisabledDate,
                Roles = db.UserRoles.Where(ur => ur.UserId == u.Id && ur.Role!.TenantId == here).OrderBy(ur => ur.Role!.Name).Select(ur => new { ur.Role!.Name, ur.Role.IsBuiltIn, ur.Role.Permissions }).ToList(),
                OwnAddress = db.MailboxAliases
                    .Where(a => a.TenantId == here && a.Mailbox!.OwnerUserId == u.Id && a.Mailbox.IsActive && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
                    .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address).Select(a => a.Address).FirstOrDefault(),
                OwnMailbox = db.Mailboxes.Where(m => m.TenantId == here && m.OwnerUserId == u.Id && m.IsActive).Select(m => m.Name).FirstOrDefault(),
                GivenMailbox = db.MailboxPermissions.Where(p => p.TenantId == here && p.UserId == u.Id && p.Mailbox!.IsActive).OrderBy(p => p.Mailbox!.Name).Select(p => p.Mailbox!.Name).FirstOrDefault(),
            })
            .ToListAsync(cancel);

        return (rows.ConvertAll(u => new PersonRow(
            u.Id, u.DisplayName, u.Email ?? u.Username, u.Email is not null, u.IsGuest, u.Roles.ConvertAll(r => RoleLabel.Of(r.Name, r.IsBuiltIn, r.Permissions)), u.OwnAddress ?? u.OwnMailbox ?? u.GivenMailbox,
            u.IsGuest ? null : u.LastLoginDate, u.IsGuest ? null : StateOf(u.IsActive, u.LockedUntilDate, u.DirectoryDisabledDate))), count);
    }

    /// <summary>Whether people can come from a directory here.</summary>
    public Task<bool> HasDirectoryAsync(CancellationToken cancel = default) => db.DirectoryConnections.AnyAsync(cancel);

    private IQueryable<User> Filter(IQueryable<User> people, PeopleQuery query, long here)
    {
        if (!string.IsNullOrWhiteSpace(query.Search))
        {
            // The second name and the contact address are found only for people of this tenant: the row of a guest does not show them.
            string pattern = Pager.ContainsPattern(query.Search);
            people = people.Where(u => EF.Functions.ILike(u.DisplayName, pattern, "\\") || EF.Functions.ILike(u.Email ?? u.Username!, pattern, "\\")
                                       || (u.TenantId == here && ((u.Username != null && EF.Functions.ILike(u.Username, pattern, "\\"))
                                                                  || (u.ContactEmail != null && EF.Functions.ILike(u.ContactEmail, pattern, "\\")))));
        }

        if (query.RoleId is long roleId)
        {
            people = people.Where(u => db.UserRoles.Any(ur => ur.UserId == u.Id && ur.RoleId == roleId && ur.Role!.TenantId == here));
        }

        return query.Show switch
        {
            "guests" => people.Where(u => u.TenantId != here),

            // Those who need one: the address of a guest is given by the tenant they come from.
            "noemail" => people.Where(u => u.TenantId == here && u.Email == null && u.IsActive && u.DirectoryDisabledDate == null),
            "inactive" => people.Where(u => u.TenantId == here && (!u.IsActive || u.DirectoryDisabledDate != null)),
            "directory" => people.Where(u => u.TenantId == here && u.DirectoryId != null),

            // Whoever signs in without a second factor: people of this tenant who can sign in, and every guest, or the list would tell that they cannot.
            "nofactor" => people.Where(u => (u.TenantId != here || (u.IsActive && u.DirectoryDisabledDate == null)) && !db.UserTotps.Any(t => t.UserId == u.Id && t.ConfirmedDate != null)),

            // Those who wait for one. Whoever may not use mail here wants none, and neither does a platform administrator who only looks after things here.
            // Of the people of this tenant only those who can sign in; a guest is there in either case, or the list would tell that they cannot.
            "nomailbox" => people.Where(u => (u.TenantId != here ? !u.IsSystemAdmin : u.IsActive && u.DirectoryDisabledDate == null)
                                             && ((u.TenantId == here && u.IsSystemAdmin)
                                                 || db.UserRoles.Any(ur => ur.UserId == u.Id && ur.Role!.TenantId == here && ur.Role.Permissions.Contains(Permissions.MailUse)))
                                             && !db.Mailboxes.Any(m => m.TenantId == here && m.OwnerUserId == u.Id && m.IsActive)
                                             && !db.MailboxPermissions.Any(p => p.TenantId == here && p.UserId == u.Id && p.Mailbox!.IsActive)),
            _ => people,
        };
    }

    private static IQueryable<User> Order(IQueryable<User> people, string? sort, long here) => sort switch
    {
        "name_desc" => people.OrderByDescending(u => u.DisplayName).ThenByDescending(u => u.Email ?? u.Username),

        // Those who never signed in after those who did, guests last and by name: their place must not say when they were here.
        "lastlogin_desc" => people
            .OrderBy(u => u.TenantId != here ? 2 : u.LastLoginDate == null ? 1 : 0)
            .ThenByDescending(u => u.TenantId == here ? u.LastLoginDate : null)
            .ThenBy(u => u.DisplayName).ThenBy(u => u.Email ?? u.Username),
        _ => people.OrderBy(u => u.DisplayName).ThenBy(u => u.Email ?? u.Username),
    };

    private static PersonState StateOf(bool active, DateTime? lockedUntil, DateTime? directoryDisabled)
        => !active ? PersonState.Inactive
            : directoryDisabled is not null ? PersonState.DirectoryDisabled
            : lockedUntil > DateTime.UtcNow ? PersonState.Locked
            : PersonState.Active;

    /// <summary>Somebody at home in the open tenant; null for a guest and for anybody else.</summary>
    public async Task<PersonDetails?> GetAsync(long id, CancellationToken cancel = default)
    {
        if (!Administers(out long here) || await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == id && u.TenantId == here, cancel) is not { } user)
        {
            return null;
        }

        bool proven = user.Email is not null && (user.EmailConfirmedDate is not null || await names.IsProvenByMailboxAsync(id, user.Email, cancel));
        string? directory = user.DirectoryId is long directoryId
            ? await db.DirectoryConnections.Where(d => d.Id == directoryId).Select(d => d.Name).FirstOrDefaultAsync(cancel)
            : null;
        (long[] roleIds, List<RoleLabel> roles) = await RolesOfAsync(id, here, cancel);
        return new PersonDetails(
            user, StateOf(user.IsActive, user.LockedUntilDate, user.DirectoryDisabledDate), proven, await HasSecondFactorAsync(id, cancel), directory, roleIds, roles,
            await OwnMailboxAsync(id, here, cancel));
    }

    /// <summary>A guest of the open tenant; null for people at home here and for anybody else.</summary>
    public async Task<GuestDetails?> GetGuestAsync(long id, CancellationToken cancel = default)
    {
        if (!Administers(out long here))
        {
            return null;
        }

        DateTime? since = await db.TenantMemberships.AsNoTracking().Where(m => m.TenantId == here && m.UserId == id).Select(m => (DateTime?)m.CreateDate).FirstOrDefaultAsync(cancel);
        var person = since is null ? null
            : await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => u.Id == id).Select(u => new { u.DisplayName, AccountName = u.Email ?? u.Username }).FirstOrDefaultAsync(cancel);
        if (person is null)
        {
            return null;
        }

        (long[] roleIds, List<RoleLabel> roles) = await RolesOfAsync(id, here, cancel);
        return new GuestDetails(
            id, person.DisplayName, person.AccountName, since!.Value, await HasSecondFactorAsync(id, cancel), roleIds, roles, await OwnMailboxAsync(id, here, cancel));
    }

    private async Task<(long[] Ids, List<RoleLabel> Roles)> RolesOfAsync(long userId, long here, CancellationToken cancel)
    {
        var roles = await db.UserRoles.AsNoTracking().Where(ur => ur.UserId == userId && ur.Role!.TenantId == here)
            .OrderBy(ur => ur.Role!.Name).Select(ur => ur.Role!).ToListAsync(cancel);
        return (roles.Select(r => r.Id).ToArray(), roles.ConvertAll(RoleLabel.Of));
    }

    private Task<bool> HasSecondFactorAsync(long userId, CancellationToken cancel) => db.UserTotps.AnyAsync(t => t.UserId == userId && t.ConfirmedDate != null, cancel);

    private Task<OwnMailbox?> OwnMailboxAsync(long userId, long here, CancellationToken cancel)
        => db.Mailboxes.AsNoTracking().Where(m => m.TenantId == here && m.OwnerUserId == userId && m.Type == MailboxType.Personal)
            .Select(m => new OwnMailbox(
                m.Id, m.Name,
                db.MailboxAliases.Where(a => a.MailboxId == m.Id && !a.Address.StartsWith(MailAddresses.CatchAllPrefix)).OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address)
                    .Select(a => a.Address).FirstOrDefault(),
                m.IsActive))
            .FirstOrDefaultAsync(cancel);

    /// <summary>The roles of the open tenant: the one everybody gets, the other built-in one, then those somebody made.</summary>
    public async Task<IReadOnlyList<RoleChoice>> ListRolesAsync(CancellationToken cancel = default)
    {
        if (!Administers(out long here))
        {
            return [];
        }

        List<Role> roles = await db.Roles.AsNoTracking().Where(r => r.TenantId == here).OrderByDescending(r => r.IsBuiltIn).ThenByDescending(r => r.IsBuiltIn && r.Name == TenantService.UserRoleName).ThenBy(r => r.Name).ToListAsync(cancel);
        return roles.ConvertAll(r => new RoleChoice(r.Id, RoleLabel.Of(r), r.Description, current.IsSystemAdmin || r.Permissions.All(current.Can)));
    }

    /// <summary>
    /// Whether an address becomes a new person here or an invitation. The answer must not help anybody find out who has an account on this server, or
    /// where: elsewhere is elsewhere, and there is a limit. What somebody else has only typed into a mailbox or domain nobody has confirmed does not
    /// count: it would keep the owner of the address out.
    /// </summary>
    /// <returns>The answer, and for <see cref="NewPersonAnswer.Here"/> the person, when the list shows them with this address.</returns>
    public async Task<(NewPersonAnswer Answer, long? UserId)> CheckNewAsync(string email, CancellationToken cancel = default)
    {
        if (!Administers(out long here) || MembershipService.NormalizeIdentifier(email) is not { } address)
        {
            return (NewPersonAnswer.Invalid, null);
        }

        if (!await MayAskAboutAsync(address, cancel))
        {
            return (NewPersonAnswer.TooMany, null);
        }

        long[] guests = await db.TenantMemberships.AsNoTracking().Where(m => m.TenantId == here).Select(m => m.UserId).ToArrayAsync(cancel);
        long? known = await db.Users.IgnoreQueryFilters().AsNoTracking()
                          .Where(u => (u.TenantId == here && (u.Email == address || u.Username == address)) || (guests.Contains(u.Id) && (u.Email ?? u.Username) == address))
                          .Select(u => (long?)u.Id).FirstOrDefaultAsync(cancel)
                      ?? await db.MailboxAliases.AsNoTracking()
                          .Where(a => a.TenantId == here && a.Address == address && a.Mailbox!.Type == MailboxType.Personal)
                          .Select(a => a.Mailbox!.OwnerUserId).FirstOrDefaultAsync(cancel);
        if (known is not null)
        {
            return (NewPersonAnswer.Here, known);
        }

        IReadOnlyList<NameMatch> elsewhere = await names.FindAllByAddressAsync(address, cancel);
        if (elsewhere.Any(m => m.Proven && guests.Contains(m.UserId)))
        {
            return (NewPersonAnswer.Here, null);   // an invitation would say the same
        }

        string domain = MailAddresses.DomainOf(address);
        bool foreign = await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Name == domain && d.TenantId != here && d.VerifiedDate != null, cancel);
        return (elsewhere.Count > 0 || foreign ? NewPersonAnswer.Invite : NewPersonAnswer.Free, null);
    }

    /// <summary>
    /// Whether the administrator may try one more address: the answer for a new person, and the refusal of a new address for somebody who is here, say
    /// whether it is in use. A yes counts as a try.
    /// </summary>
    public async Task<bool> MayAskAboutAsync(string email, CancellationToken cancel = default)
    {
        // In a domain this company has confirmed there is nothing to find out about others: a whole department is added in one go.
        string domain = MailAddresses.DomainOf(AccountNames.Normalize(email));
        return await db.Domains.AnyAsync(d => d.TenantId == current.TenantId && d.Name == domain && d.VerifiedDate != null, cancel)
               || current.UserId is not long asking || tries.Allow("people-lookup", asking, MaxLookUpsPerHour, TimeSpan.FromHours(1));
    }

    private bool Administers(out long tenantId)
    {
        tenantId = current.TenantId ?? 0;
        return tenantId > 0 && current.Can(Permissions.UsersManage);
    }
}
