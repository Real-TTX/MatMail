using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Users;

/// <summary>Who was asked to work in the company, and what they said.</summary>
public class InvitationsModel(MembershipService memberships, IStringLocalizer<SharedResource> l) : PageModel
{
    public IReadOnlyList<InvitationRow> Invitations { get; private set; } = [];

    /// <summary>The ones somebody still has to answer.</summary>
    public static int CountOpen(IEnumerable<InvitationRow> invitations) => invitations.Count(IsOpen);

    public static bool IsOpen(InvitationRow invitation) => invitation is { State: InvitationState.Open, Expired: false };

    public string StatusOf(InvitationRow invitation) => invitation switch
    {
        { Expired: true } => l["Expired"].Value,
        { State: InvitationState.Accepted } => l["Accepted"].Value,
        { State: InvitationState.Declined } => l["Declined"].Value,
        { State: InvitationState.Revoked } => l["Withdrawn"].Value,
        _ => l["Waiting"].Value,
    };

    public static string KindOf(InvitationRow invitation) => invitation switch
    {
        { State: InvitationState.Accepted } => "ok",
        { Expired: false, State: InvitationState.Open } => "info",
        _ => "muted",
    };

    public async Task OnGetAsync() => Invitations = await memberships.ListInvitationsAsync();

    public async Task<IActionResult> OnPostWithdrawAsync(long id)
    {
        string? error = await memberships.RevokeAsync(id);
        this.Notify(l[error ?? "The invitation was withdrawn."].Value, error is null ? NoticeKind.Ok : NoticeKind.Warn);
        return RedirectToPage();
    }
}
