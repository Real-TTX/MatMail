using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// The page that answers three questions: in which companies am I, which mailboxes do I see there, and why. Here somebody also accepts an invitation and
/// leaves a company again.
/// </summary>
public class CompaniesModel(
    MailboxAccessService access, MembershipService memberships, AccountService account, CurrentUser current, Fmt fmt, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>A company on the page. <paramref name="IsForeign"/>: a platform administrator only looks into it.</summary>
    public sealed record Card(CompanyMailboxes Company, bool IsForeign)
    {
        public long Id => Company.Company.Id;
        public string Name => Company.Company.Name;
        public bool IsOpen => Company.IsOpen;
        public bool IsGuest => !IsForeign && !Company.Company.IsHome;
    }

    public IReadOnlyList<InvitationOffer> Invitations { get; private set; } = [];
    public IReadOnlyList<Card> Companies { get; private set; } = [];

    /// <summary>The company the person has just joined, while it is not the open one: the way in stands beside the news.</summary>
    public Card? Joined { get; private set; }

    /// <summary>The address of the account as long as nobody has confirmed it: invitations for it are not shown before.</summary>
    public string? UnconfirmedEmail { get; private set; }

    /// <summary>The link for that address is on its way already.</summary>
    public bool LinkIsOut { get; private set; }

    public bool IsPlatformAdministrator => current.IsSystemAdmin;
    public string? HomeName => current.HomeTenantName;

    /// <summary>"E-Mail öffnen" says nothing to somebody who has no mailbox in the open company, or no right to use mail.</summary>
    public bool CanOpenMail(Card card) => card.IsOpen && card.Company.Mailboxes.Count > 0 && current.Can(Permissions.MailUse);

    public bool HasActions(Card card) => !card.IsOpen || card.IsForeign || card.IsGuest || CanOpenMail(card);

    public string? RoleOf(Card card)
        => card.IsForeign ? l["As platform administrator"].Value
            : card.Company.Company.Roles is { Count: > 0 } roles ? string.Format(l["Role: {0}"].Value, Names(roles))
            : null;

    public string Names(IEnumerable<RoleLabel> roles) => string.Join(", ", roles.Select(r => RoleText.Name(r, l)));

    public string NameOf(MailboxAccessRow row) => row.Type == MailboxType.Unassigned ? l["Unassigned"].Value : row.Name;

    public string WhyOf(MailboxAccessRow row) => row.Reason switch
    {
        AccessReason.Own => l["Your own mailbox"].Value,
        AccessReason.Given when row.GivenBy is null => string.Format(l["Since {0}"].Value, fmt.DateText(row.GivenDate)),
        AccessReason.Given => string.Format(l["By {0}, since {1}"].Value, row.GivenBy, fmt.DateText(row.GivenDate)),
        AccessReason.Role => string.Format(l["Through the role {0}"].Value, Names([row.Role!])),
        _ => l["As platform administrator"].Value,
    };

    /// <summary>Who invites, as what and until when. The account of whoever did it may be gone.</summary>
    public string TermsOf(InvitationOffer offer)
        => string.IsNullOrEmpty(offer.InvitedBy)
            ? string.Format(l["Role: {0}"].Value, Names(offer.Roles)) + " · " + string.Format(l["valid until {0}"].Value, fmt.DateText(offer.ExpiresDate))
            : string.Format(l["By {0} · Role: {1} · valid until {2}"].Value, offer.InvitedBy, Names(offer.Roles), fmt.DateText(offer.ExpiresDate));

    public async Task OnGetAsync()
    {
        Invitations = await memberships.ListOffersAsync();

        // The order of the popup: a company that is only looked into first, then home, then the others.
        Companies = (await access.ListMineAsync()).Select(c => new Card(c, c.IsOpen && current.IsInForeignCompany)).OrderBy(c => c.IsForeign ? 0 : 1).ToList();
        Joined = TempData[nameof(Joined)] is string joined ? Companies.FirstOrDefault(c => !c.IsOpen && c.Id.ToString() == joined) : null;

        AccountView me = await account.GetAsync();
        UnconfirmedEmail = me.EmailConfirmed ? null : me.Email;
        LinkIsOut = UnconfirmedEmail is not null && me.PendingEmail == me.Email;
    }

    public async Task<IActionResult> OnPostAcceptAsync(long id)
    {
        InvitationOffer? offer = (await memberships.ListOffersAsync()).Find(o => o.Id == id);
        string? error = await memberships.AcceptAsync(id);
        if (error is null)
        {
            TempData[nameof(Joined)] = offer?.TenantId.ToString();
        }

        return Back(error, null);
    }

    public async Task<IActionResult> OnPostDeclineAsync(long id)
        => Back(await memberships.DeclineAsync(id), l["The invitation was declined."].Value);

    public async Task<IActionResult> OnPostLeaveAsync(long tenantId)
    {
        string? name = current.Companies.FirstOrDefault(c => c.Id == tenantId)?.Name;
        return Back(await memberships.LeaveAsync(tenantId), string.Format(l["You left {0}."].Value, name));
    }

    /// <summary>A platform administrator becomes an administrator of the company they have open.</summary>
    public async Task<IActionResult> OnPostAddMeAsync(long tenantId)
    {
        if (tenantId != current.TenantId)
        {
            this.Notify(string.Format(l[CompanyFormMiddleware.NothingChanged].Value, current.TenantName), NoticeKind.Warn);
            return RedirectToPage();
        }

        string joined = string.Format(l["You belong to {0} now."].Value, current.TenantName);
        return Back(await memberships.AddSelfAsync(tenantId), joined);
    }

    public async Task<IActionResult> OnPostSendLinkAsync()
    {
        // No proof is asked for: the link goes to the address the account has already, and whoever opens it has shown enough.
        AccountView me = await account.GetAsync();
        EmailRequest? request = me.Email is null ? null : await account.RequestEmailAsync(me.Email, new Reauthentication(null, null, null, null));
        return Back(request?.Error, null);
    }

    private RedirectToPageResult Back(string? error, string? done)
    {
        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
        }
        else if (done is not null)
        {
            this.Notify(done);
        }

        return RedirectToPage();
    }
}
