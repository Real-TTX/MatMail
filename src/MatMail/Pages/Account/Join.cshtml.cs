using MatMail.Platform;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

/// <summary>
/// MatIdentity knows the person, MatMail does not, and companies have invited them. They choose here which one manages their account; nothing is made before.
/// The page opens with the pending link of that sign-in only (<see cref="MailIdentityUsers.JoinKey"/>).
/// </summary>
public class JoinModel(
    NewPeopleService newPeople, ExternalSignInService external, MailIdentityUsers identityUsers, CurrentUser current, IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>The address the invitations are for.</summary>
    public string Email { get; private set; } = string.Empty;

    public IReadOnlyList<InvitationOffer> Offers { get; private set; } = [];

    /// <summary>The role MatIdentity has for the person: they get this one, whatever the invitation says. Null: it has none.</summary>
    private string? _platformRole;

    public string RoleOf(InvitationOffer offer) => _platformRole ?? RoleText.Names(offer.Roles, l);

    public async Task<IActionResult> OnGetAsync()
        => User.Identity?.IsAuthenticated == true ? StillSignedIn()
            : Person() is not { } link ? Redirect(SignInPage.Address())
            : await LoadAsync(link) ?? Page();

    public async Task<IActionResult> OnPostAcceptAsync(long invitation)
    {
        if (Person() is not { } link)
        {
            this.Notify(l[ExternalSignInService.TimeIsOver].Value, NoticeKind.Warn);
            return Redirect(SignInPage.Address(SignInPage.SignedOut));
        }

        ExternalSignInResult result = await external.JoinAsync(MailIdentityUsers.PersonOf(link), invitation, HttpContext.ClientAddress(), HttpContext.RequestAborted);
        if (result.User is { } user)
        {
            MatIdentityPendingLink.Clear(HttpContext);
            return Redirect(await identityUsers.EnterAsync(HttpContext, user, link.IdToken, link.SessionId, HttpContext.RequestAborted) ?? "/");
        }

        if (result.Refusal != ExternalRefusal.None)
        {
            return TurnedAway(result.Refusal);
        }

        if (result.Error != MembershipService.NoSuchInvitation)
        {
            MatIdentityPendingLink.Clear(HttpContext);
            this.Notify(l[result.Error!].Value, NoticeKind.Warn);
            return Redirect(SignInPage.Address(SignInPage.SignedOut));
        }

        // The company has taken it back meanwhile: the others, if there are any, are still to choose from.
        IActionResult? away = await LoadAsync(link);
        this.NotifyNow(l[result.Error].Value, NoticeKind.Warn);
        return away ?? Page();
    }

    /// <summary>Nothing is made. The page stays at the sign-in: going on to MatIdentity would lead straight back here.</summary>
    public IActionResult OnPostCancel()
    {
        MatIdentityPendingLink.Clear(HttpContext);
        return Redirect(SignInPage.Address(SignInPage.SignedOut));
    }

    /// <summary>Whoever is signed in accepts an invitation in their account, not here. Had they chosen somebody new at MatIdentity, they are told who they still are.</summary>
    private LocalRedirectResult StillSignedIn()
    {
        if (Person() is not null)
        {
            MatIdentityPendingLink.Clear(HttpContext);
            this.Notify(string.Format(l[SignInPage.StillSignedIn].Value, current.AccountName), NoticeKind.Warn);
        }

        return LocalRedirect("/");
    }

    private MatIdentityPendingLink? Person() => MatIdentityPendingLink.Peek(HttpContext) is { Account: MailIdentityUsers.JoinKey, Email: not null } link ? link : null;

    /// <summary>What there is to choose from; else where the person goes instead.</summary>
    private async Task<IActionResult?> LoadAsync(MatIdentityPendingLink link)
    {
        Email = link.Email!;
        _platformRole = RoleText.OfPlatform(link.Role, l);
        Placement place = await newPeople.PlaceAsync(Email, HttpContext.RequestAborted);
        Offers = place.Invitations ?? [];
        return place.Kind switch
        {
            PlacementKind.Invitations => null,
            PlacementKind.Company => Redirect(SignInPage.Address()),   // meanwhile a company takes them without being asked
            _ => TurnedAway(ExternalRefusal.NoCompany),
        };
    }

    private RedirectResult TurnedAway(ExternalRefusal why)
    {
        MatIdentityPendingLink.Clear(HttpContext);
        return Redirect(SignInPage.Address("refused=" + MailIdentityUsers.CodeOf(why)));
    }
}
