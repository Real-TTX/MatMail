using MatMail.Data;
using MatMail.Messaging;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>Why somebody can open a mailbox.</summary>
public enum AccessReason
{
    /// <summary>It is their own.</summary>
    Own,

    /// <summary>Somebody gave them the access.</summary>
    Given,

    /// <summary>A role opens it (only "Unassigned").</summary>
    Role,

    /// <summary>They are a platform administrator (only "Unassigned").</summary>
    Platform,
}

/// <summary>A mailbox somebody can open, how far and why.</summary>
/// <param name="Addresses">The primary one first, without a catch-all.</param>
/// <param name="Role">The role that opens it, for <see cref="AccessReason.Role"/>.</param>
/// <param name="GivenBy">Who gave the access, as far as the tenant may know (<see cref="MembershipService.NamesHereAsync"/>); null: they have left.</param>
public sealed record MailboxAccessRow(
    long MailboxId, string Name, MailboxType Type, IReadOnlyList<string> Addresses, MailboxAccess Access, AccessReason Reason, RoleLabel? Role, string? GivenBy, DateTime? GivenDate);

/// <summary>The mailboxes of one tenant that somebody can open.</summary>
/// <param name="IsOpen">It is the tenant the session works in.</param>
public sealed record CompanyMailboxes(CompanyChoice Company, bool IsOpen, IReadOnlyList<MailboxAccessRow> Mailboxes);

/// <summary>Somebody who can open a mailbox. The rest reads as in <see cref="MailboxAccessRow"/>.</summary>
/// <param name="IsOff">Cannot sign in, so the access is only kept for them. Never said of a guest: that is the business of their home tenant.</param>
public sealed record MailboxPerson(
    long UserId, string Name, string? AccountName, bool IsGuest, MailboxAccess Access, AccessReason Reason, RoleLabel? Role, string? GivenBy, DateTime? GivenDate, bool IsOff);

/// <summary>A person or a mailbox to choose from a list.</summary>
/// <param name="Detail">What tells two of the same name apart: the account name of a person, the address of a mailbox.</param>
public sealed record PickItem(long Id, string Name, string? Detail, bool IsGuest = false);

/// <summary>
/// Who can open which mailbox, and why: for the person themselves and for the administrators of a tenant. The rule itself is
/// <see cref="MailAccessService.GetMailboxesAsync"/>, which is asked here too, so what a page shows is what opens. This is also the only place that
/// gives somebody an access or takes it away.
/// </summary>
public sealed class MailboxAccessService(
    IServiceScopeFactory scopes, MatMailDbContext db, CurrentUser current, AccountNames names, MailboxService mailboxes, SessionCache cache,
    IStringLocalizer<SharedResource> l, ActivityLogger log)
{
    public const string RolesDecide = "Roles decide who may open this mailbox.";
    public const string OwnerHasAll = "The owner always has full control.";
    private const string NotAllowed = "You are not allowed to do this.";

    /// <summary>The key of the text for a level of access.</summary>
    public static string LevelText(MailboxAccess level) => level switch
    {
        MailboxAccess.Read => Texts.TextKey("Read"),
        MailboxAccess.Edit => Texts.TextKey("Read and edit"),
        MailboxAccess.Send => Texts.TextKey("Read, edit and send"),
        _ => Texts.TextKey("Full control"),
    };

    // ---- the mailboxes of a person ---------------------------------------------------------------------------------------------------------

    /// <summary>What the signed-in person can open: in every tenant they belong to (home first), and in the one a platform administrator has open without belonging to it.</summary>
    public async Task<IReadOnlyList<CompanyMailboxes>> ListMineAsync(CancellationToken cancel = default)
    {
        User? user = current.UserId is long id ? await db.Users.IgnoreQueryFilters().AsNoTracking().FirstOrDefaultAsync(u => u.Id == id, cancel) : null;
        if (user is null)
        {
            return [];
        }

        List<CompanyChoice> companies = await MembershipService.CompaniesOfAsync(db, user, cancel);
        if (current.IsSystemAdmin && current.TenantId is long open && companies.All(c => c.Id != open)
            && await db.Tenants.Where(t => t.Id == open).Select(t => t.Name).FirstOrDefaultAsync(cancel) is { } name)
        {
            companies.Add(new CompanyChoice(open, name, open == user.TenantId, null, []));
        }

        var result = new List<CompanyMailboxes>();
        foreach (CompanyChoice company in companies)
        {
            result.Add(new CompanyMailboxes(company, company.Id == current.TenantId, await ListAsync(user.Id, company.Id, cancel)));
        }

        return result;
    }

    /// <summary>What somebody of the open tenant can open in it. Nothing about their other tenants, not even that there are any.</summary>
    public async Task<IReadOnlyList<MailboxAccessRow>> ListForPersonAsync(long userId, CancellationToken cancel = default)
        => Manages(out long here) && current.Can(Permissions.UsersManage) && await PeopleOf(here).AnyAsync(u => u.Id == userId, cancel)
            ? await ListAsync(userId, here, cancel)
            : [];

    /// <summary>In a scope that acts as the person in that tenant: the answer is the one they get themselves.</summary>
    private async Task<IReadOnlyList<MailboxAccessRow>> ListAsync(long userId, long tenantId, CancellationToken cancel)
    {
        using IServiceScope scope = scopes.CreateScope();
        var access = scope.ServiceProvider.GetRequiredService<MailAccessService>();
        MailUser? user = await access.LoadUserAsync(userId, tenantId, cancel);
        if (user is null)
        {
            return [];
        }

        access.Apply(user);
        IReadOnlyList<AccessibleMailbox> open = await access.GetMailboxesAsync(user, cancel);
        long[] ids = open.Select(o => o.Mailbox.Id).ToArray();

        var inner = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        ILookup<long, string> addresses = (await inner.MailboxAliases.AsNoTracking()
                .Where(a => ids.Contains(a.MailboxId) && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
                .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address)
                .Select(a => new { a.MailboxId, a.Address }).ToListAsync(cancel))
            .ToLookup(a => a.MailboxId, a => a.Address);
        var given = await inner.MailboxPermissions.AsNoTracking().Where(p => p.UserId == userId && ids.Contains(p.MailboxId))
            .Select(p => new { p.MailboxId, p.CreateUserId, p.CreateDate }).ToDictionaryAsync(p => p.MailboxId, cancel);
        Dictionary<long, string> givers = await MembershipService.NamesHereAsync(inner, tenantId, given.Values.Select(p => p.CreateUserId), l, cancel);
        RoleLabel? role = (await RolesThatOpenUnassignedAsync(inner, tenantId, cancel)).Where(r => r.UserId == userId).Select(r => r.Role).FirstOrDefault();

        return open.Select(o =>
        {
            var gift = o.IsOwn ? null : given.GetValueOrDefault(o.Mailbox.Id);
            AccessReason reason = o.IsOwn ? AccessReason.Own : gift is not null ? AccessReason.Given : role is not null ? AccessReason.Role : AccessReason.Platform;
            return new MailboxAccessRow(
                o.Mailbox.Id, o.Mailbox.Name, o.Mailbox.Type, addresses[o.Mailbox.Id].ToList(), o.Access, reason, reason == AccessReason.Role ? role : null,
                NameOf(gift?.CreateUserId, givers), gift?.CreateDate);
        }).ToList();
    }

    // ---- the people of a mailbox -----------------------------------------------------------------------------------------------------------

    /// <summary>Who can open a mailbox of the open tenant: its owner, those somebody gave an access, and for "Unassigned" everybody whose role opens it.</summary>
    public async Task<IReadOnlyList<MailboxPerson>> ListPeopleAsync(long mailboxId, CancellationToken cancel = default)
        => (await ListPeopleAsync([mailboxId], cancel)).GetValueOrDefault(mailboxId) ?? [];

    /// <summary>The same for a page of the mailbox list, without asking for each one. A mailbox nobody can open is there with an empty list, one of another tenant is not.</summary>
    public async Task<Dictionary<long, IReadOnlyList<MailboxPerson>>> ListPeopleAsync(IReadOnlyCollection<long> mailboxIds, CancellationToken cancel = default)
    {
        if (!Manages(out long here))
        {
            return [];
        }

        var boxes = await db.Mailboxes.AsNoTracking().Where(m => m.TenantId == here && mailboxIds.Contains(m.Id))
            .Select(m => new { m.Id, m.Type, m.OwnerUserId }).ToListAsync(cancel);
        var given = await db.MailboxPermissions.AsNoTracking().Where(p => p.TenantId == here && mailboxIds.Contains(p.MailboxId))
            .Select(p => new { p.MailboxId, p.UserId, p.Access, p.CreateUserId, p.CreateDate }).ToListAsync(cancel);

        bool unassigned = boxes.Exists(b => b.Type == MailboxType.Unassigned);
        List<(long UserId, RoleLabel Role, bool ComesIn)> byRole = unassigned ? (await RolesThatOpenUnassignedAsync(db, here, cancel)).FindAll(r => r.ComesIn) : [];
        long[] platform = unassigned
            ? await PeopleOf(here).Where(u => u.IsSystemAdmin && (u.TenantId != here || (u.IsActive && u.DirectoryDisabledDate == null))).Select(u => u.Id).ToArrayAsync(cancel)
            : [];

        // Without the filter: a guest is a row of another tenant, and today's owner may be one.
        long[] ids = [.. boxes.Select(b => b.OwnerUserId).OfType<long>(), .. given.Select(p => p.UserId), .. byRole.Select(r => r.UserId), .. platform];
        var people = await db.Users.IgnoreQueryFilters().AsNoTracking().Where(u => ids.Contains(u.Id))
            .Select(u => new
            {
                u.Id, u.DisplayName, AccountName = u.Email ?? u.Username, IsGuest = u.TenantId != here,
                IsOff = u.TenantId == here && (!u.IsActive || u.DirectoryDisabledDate != null),
            })
            .ToDictionaryAsync(u => u.Id, cancel);
        Dictionary<long, string> givers = await MembershipService.NamesHereAsync(db, here, given.Select(p => p.CreateUserId), l, cancel);

        MailboxPerson Person(long userId, MailboxAccess access, AccessReason reason, RoleLabel? role = null, string? givenBy = null, DateTime? date = null)
        {
            var person = people[userId];
            string name = string.IsNullOrWhiteSpace(person.DisplayName) ? person.AccountName ?? string.Empty : person.DisplayName;
            return new MailboxPerson(userId, name, person.AccountName, person.IsGuest, access, reason, role, givenBy, date, person.IsOff);
        }

        var result = new Dictionary<long, IReadOnlyList<MailboxPerson>>();
        foreach (var box in boxes)
        {
            var rows = new List<MailboxPerson>();
            if (box.OwnerUserId is long owner)
            {
                rows.Add(Person(owner, MailboxAccess.Manage, AccessReason.Own));
            }

            rows.AddRange(given.Where(p => p.MailboxId == box.Id && p.UserId != box.OwnerUserId)
                .Select(p => Person(p.UserId, p.Access, AccessReason.Given, null, NameOf(p.CreateUserId, givers), p.CreateDate)));
            if (box.Type == MailboxType.Unassigned)
            {
                rows.AddRange(byRole.Select(r => Person(r.UserId, MailboxAccess.Edit, AccessReason.Role, r.Role)));
                rows.AddRange(platform.Select(userId => Person(userId, MailboxAccess.Edit, AccessReason.Platform)));
            }

            // Several reasons: the one that comes first above decides, as in the rule itself.
            result[box.Id] = rows.DistinctBy(r => r.UserId)
                .OrderBy(r => r.Reason == AccessReason.Own ? 0 : 1).ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase).ThenBy(r => r.AccountName, StringComparer.Ordinal)
                .ToList();
        }

        return result;
    }

    /// <summary>
    /// The people of the open tenant whose name fits a pattern. Asked on its own for a search in the mailboxes: a guest is a row of another tenant, so
    /// the way from the mailbox to its owner does not find them.
    /// </summary>
    public async Task<IReadOnlyList<long>> FindPeopleAsync(string pattern, CancellationToken cancel = default)
        => Manages(out long here) ? await PeopleOf(here).Where(u => EF.Functions.ILike(u.DisplayName, pattern, "\\")).Select(u => u.Id).ToListAsync(cancel) : [];

    /// <summary>The people of the open tenant, guests too, who have no access to this mailbox yet; without a mailbox: who could own one, because they have none here.</summary>
    public async Task<IReadOnlyList<PickItem>> ListPeopleToPickAsync(long? mailboxId, CancellationToken cancel = default)
    {
        if (!Manages(out long here))
        {
            return [];
        }

        long[] taken;
        if (mailboxId is long id)
        {
            var mailbox = await db.Mailboxes.AsNoTracking().Where(m => m.Id == id && m.TenantId == here && m.Type != MailboxType.Unassigned).Select(m => new { m.OwnerUserId }).FirstOrDefaultAsync(cancel);
            if (mailbox is null)
            {
                return [];
            }

            List<long> given = await db.MailboxPermissions.Where(p => p.MailboxId == id).Select(p => p.UserId).ToListAsync(cancel);
            taken = [.. given, mailbox.OwnerUserId ?? 0];
        }
        else
        {
            taken = await db.Mailboxes.Where(m => m.TenantId == here && m.Type == MailboxType.Personal && m.OwnerUserId != null).Select(m => m.OwnerUserId!.Value).ToArrayAsync(cancel);
        }

        // Whether a guest may still sign in is the business of their home (PeopleService says nothing of it either): they are offered like every other.
        return await PeopleOf(here).Where(u => (u.TenantId != here || (u.IsActive && u.DirectoryDisabledDate == null)) && !taken.Contains(u.Id))
            .OrderBy(u => u.DisplayName).ThenBy(u => u.Email ?? u.Username)
            .Select(u => new PickItem(u.Id, u.DisplayName, u.Email ?? u.Username, u.TenantId != here))
            .ToListAsync(cancel);
    }

    /// <summary>The mailboxes of the open tenant this person has no access to yet: shared ones and those of other people.</summary>
    public async Task<IReadOnlyList<PickItem>> ListMailboxesToPickAsync(long userId, CancellationToken cancel = default)
        => !Manages(out long here) || !await PeopleOf(here).AnyAsync(u => u.Id == userId, cancel)
            ? []
            : await db.Mailboxes.AsNoTracking()
                .Where(m => m.TenantId == here && m.Type != MailboxType.Unassigned && m.IsActive && (m.OwnerUserId == null || m.OwnerUserId != userId))
                .Where(m => !db.MailboxPermissions.Any(p => p.MailboxId == m.Id && p.UserId == userId))
                .OrderBy(m => m.Name)
                .Select(m => new PickItem(
                    m.Id, m.Name,
                    db.MailboxAliases.Where(a => a.MailboxId == m.Id && !a.Address.StartsWith(MailAddresses.CatchAllPrefix)).OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address)
                        .Select(a => a.Address).FirstOrDefault(),
                    false))
                .ToListAsync(cancel);

    // ---- giving and taking an access -------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Gives somebody of the open tenant access to a mailbox, changes how far it goes, or takes it away (<paramref name="level"/> null). Returns what is
    /// wrong (a key) or null. When somebody no longer has full control, the rules they made there forward nothing any more.
    /// </summary>
    public async Task<string?> SetAccessAsync(long mailboxId, long userId, MailboxAccess? level, CancellationToken cancel = default)
    {
        if (!Manages(out long here))
        {
            return NotAllowed;
        }

        // The lock of the names: whoever leaves the tenant at the same moment must not be left with an access.
        await using IDbContextTransaction? own = await names.BeginAsync(cancel);
        var mailbox = await db.Mailboxes.Where(m => m.Id == mailboxId && m.TenantId == here).Select(m => new { m.Name, m.Type, m.OwnerUserId }).FirstOrDefaultAsync(cancel);
        string? person = await PeopleOf(here).Where(u => u.Id == userId).Select(u => u.Email ?? u.Username).FirstOrDefaultAsync(cancel);
        MailboxAccess? before = await db.MailboxPermissions.Where(p => p.MailboxId == mailboxId && p.UserId == userId && p.TenantId == here)
            .Select(p => (MailboxAccess?)p.Access).FirstOrDefaultAsync(cancel);

        // An access to "Unassigned" from before can still be taken away: it would open the mailbox for ever otherwise.
        string? error = mailbox is null ? MailboxService.NoMailbox
            : person is null ? MailboxService.NotInCompany
            : mailbox.Type == MailboxType.Unassigned && (level is not null || before is null) ? RolesDecide
            : mailbox.OwnerUserId == userId ? OwnerHasAll
            : null;
        if (error is not null || before == level)
        {
            return error;
        }

        await WriteAsync(here, mailboxId, userId, before, level, cancel);
        int rules = before == MailboxAccess.Manage ? await MailboxService.StopForwardingAsync(db, [mailboxId], userId, cancel) : 0;
        if (own is not null)
        {
            await own.CommitAsync(cancel);
        }

        cache.InvalidateUser(userId);   // the session knows whether there is a mailbox to look after
        string message = (before, level) switch
        {
            (null, { } now) => $"'{person}' got access to the mailbox '{mailbox!.Name}': {LevelText(now)}.",
            ({ } old, { } now) => $"The access of '{person}' to the mailbox '{mailbox!.Name}' was changed from {LevelText(old)} to {LevelText(now)}.",
            _ => $"The access of '{person}' to the mailbox '{mailbox!.Name}' was taken away.",
        };
        await log.InfoAsync(ActivityCategory.Admin, message, tenantId: here, userId: current.UserId);
        await mailboxes.TellAsync(new StoppedForwarding(here, mailbox.Name, rules));
        return null;
    }

    private async Task WriteAsync(long tenantId, long mailboxId, long userId, MailboxAccess? before, MailboxAccess? level, CancellationToken cancel)
    {
        IQueryable<MailboxPermission> row = db.MailboxPermissions.Where(p => p.TenantId == tenantId && p.MailboxId == mailboxId && p.UserId == userId);
        if (level is not { } wanted)
        {
            await row.ExecuteDeleteAsync(cancel);
        }
        else if (before is null)
        {
            db.MailboxPermissions.Add(new MailboxPermission { TenantId = tenantId, MailboxId = mailboxId, UserId = userId, Access = wanted });
            await db.SaveChangesAsync(cancel);
        }
        else
        {
            (DateTime now, long? by) = (DateTime.UtcNow, current.UserId);
            await row.ExecuteUpdateAsync(set => set.SetProperty(p => p.Access, wanted).SetProperty(p => p.UpdateDate, now).SetProperty(p => p.UpdateUserId, by), cancel);
        }
    }

    // ---- inside ----------------------------------------------------------------------------------------------------------------------------

    private bool Manages(out long tenantId)
    {
        tenantId = current.TenantId ?? 0;
        return tenantId > 0 && current.Can(Permissions.MailboxesManage);
    }

    /// <summary>Everybody who belongs to a tenant: those at home there and its guests.</summary>
    private IQueryable<User> PeopleOf(long tenantId)
        => db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.TenantId == tenantId || db.TenantMemberships.Any(m => m.TenantId == tenantId && m.UserId == u.Id));

    /// <summary>Who holds a role of the tenant that opens "Unassigned", with that role, and whether they may sign in (a guest always: nothing is told of their home).</summary>
    private static async Task<List<(long UserId, RoleLabel Role, bool ComesIn)>> RolesThatOpenUnassignedAsync(MatMailDbContext context, long tenantId, CancellationToken cancel)
    {
        List<Role> roles = (await context.Roles.IgnoreQueryFilters().AsNoTracking().Where(r => r.TenantId == tenantId).OrderBy(r => r.Name).ToListAsync(cancel))
            .FindAll(r => r.Permissions.Contains(Permissions.UnassignedManage));
        long[] roleIds = roles.Select(r => r.Id).ToArray();
        var held = await context.UserRoles.IgnoreQueryFilters().AsNoTracking()
            .Where(ur => roleIds.Contains(ur.RoleId))
            .Select(ur => new { ur.UserId, ur.RoleId, ComesIn = ur.User!.TenantId != tenantId || (ur.User.IsActive && ur.User.DirectoryDisabledDate == null) }).ToListAsync(cancel);
        return held.Select(h => (h.UserId, Role: roles.Find(r => r.Id == h.RoleId)!, h.ComesIn))
            .OrderBy(h => h.Role.Name, StringComparer.Ordinal)
            .Select(h => (h.UserId, RoleLabel.Of(h.Role), h.ComesIn))
            .ToList();
    }

    private static string? NameOf(long? userId, Dictionary<long, string> people) => userId is long id ? people.GetValueOrDefault(id) : null;
}
