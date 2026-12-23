using MatMail.Data;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin;

/// <summary>Whom a signature or a template is for: the words and the choices both pages share.</summary>
internal static class SenderChoices
{
    public static IReadOnlyList<SelectListItem> Scopes(IStringLocalizer l) =>
    [
        new(l["Whole company"].Value, nameof(AppliesTo.Tenant)),
        new(l["One mailbox"].Value, nameof(AppliesTo.Mailbox)),
        new(l["One person"].Value, nameof(AppliesTo.User)),
    ];

    public static Task<List<SelectListItem>> MailboxChoicesAsync(this MatMailDbContext db)
        => db.Mailboxes.AsNoTracking().Where(m => m.Type != MailboxType.Unassigned).OrderBy(m => m.Name)
            .Select(m => new SelectListItem(m.Name, m.Id.ToString())).ToListAsync();

    public static Task<List<SelectListItem>> PeopleChoicesAsync(this MatMailDbContext db)
        => db.PeopleHere().Where(u => u.IsActive).OrderBy(u => u.DisplayName)
            .Select(u => new SelectListItem(u.DisplayName + " (" + (u.Email ?? u.Username) + ")", u.Id.ToString())).ToListAsync();

    public static Task<Dictionary<long, string>> NamesOfPeopleAsync(this MatMailDbContext db)
        => db.PeopleHere().ToDictionaryAsync(u => u.Id, u => u.DisplayName);

    /// <summary>Whom one of them is for: "Mailbox: Info".</summary>
    public static string Target(AppliesTo scope, long? mailboxId, long? userId, Dictionary<long, string> mailboxes, Dictionary<long, string> people, IStringLocalizer l) => scope switch
    {
        AppliesTo.Mailbox => l["Mailbox"].Value + ": " + (mailboxId is long m && mailboxes.TryGetValue(m, out string? mailbox) ? mailbox : "?"),
        AppliesTo.User => l["Person"].Value + ": " + (userId is long u && people.TryGetValue(u, out string? person) ? person : "?"),
        _ => l["Whole company"].Value,
    };

    /// <summary>Everybody who belongs to the company that is open: those at home there and its guests, who write from its mailboxes, too.</summary>
    private static IQueryable<User> PeopleHere(this MatMailDbContext db)
    {
        long here = db.CurrentTenantId ?? 0;
        return db.Users.IgnoreQueryFilters().AsNoTracking()
            .Where(u => u.TenantId == here || db.TenantMemberships.Any(m => m.TenantId == here && m.UserId == u.Id));
    }
}
