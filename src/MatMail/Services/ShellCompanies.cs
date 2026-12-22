using MatMail.Controls;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>A company in the popup under the logo.</summary>
/// <param name="Line">What tells it apart: the own address there, else the role; "as platform administrator" where the person does not belong.</param>
public sealed record ShellCompany(long Id, string Name, string? Line, bool IsOpen);

/// <summary>
/// What the shell says about the person and their companies: who they are (the address they sign in with), where they work, what they are there, and where
/// else they may go. All of it comes from the session (<see cref="CurrentUser"/>), so no page has to pass anything. The button of the person, the line under
/// the logo, the popup, the top bar and the bar in a foreign company read it here.
/// </summary>
public sealed class ShellCompanies(CurrentUser user, IHttpContextAccessor http, IStringLocalizer<SharedResource> l)
{
    private PathString Path => http.HttpContext?.Request.Path ?? default;

    /// <summary>A page of the platform is about all companies, whichever one the session has open.</summary>
    public bool IsPlatform => user.IsSystemAdmin && Path.StartsWithSegments("/Platform");

    /// <summary>The bar that says so stands on every page of a company the person only looks into as a platform administrator.</summary>
    public bool ShowsBar => user.IsInForeignCompany && !IsPlatform;

    public string Name => IsPlatform ? l["All companies"].Value : user.TenantName ?? string.Empty;

    /// <summary>
    /// The line below the name of the open company, only when it says something the rest of the shell does not: that the person merely looks in, the address
    /// they have there instead of the one of their account, or that they may do more there than mail.
    /// </summary>
    public string? Line => IsPlatform ? null
        : user.IsInForeignCompany ? AsPlatformAdministrator
        : AddressHere ?? (user.CanAdminister ? Role : null);

    public string AsPlatformAdministrator => l["As platform administrator"].Value;

    /// <summary>Who is signed in: the address of the account, or the username of somebody without one.</summary>
    public string Account => user.Email ?? user.AccountName ?? string.Empty;

    /// <summary>What the person is in the open company; null: they have no role there.</summary>
    public string? Role => user.IsSystemAdmin ? l["Platform administrator"].Value : NullIfEmpty(Names(user.Roles));

    /// <summary>With several companies the title of the browser tab says which one it is.</summary>
    public string TitleOf(string page)
        => page + " · " + (!IsPlatform && (user.Companies.Count > 1 || user.IsInForeignCompany) ? user.TenantName : Ui.App.Name);

    /// <summary>The companies to choose from: one that is only looked into stands first, then home, then the others by name. On the platform none is open.</summary>
    public IReadOnlyList<ShellCompany> Choices()
    {
        var choices = user.Companies.Select(c => new ShellCompany(c.Id, c.Name, LineOf(c), c.Id == user.TenantId && !IsPlatform)).ToList();
        if (user.IsInForeignCompany && user.TenantId is long open)
        {
            choices.Insert(0, new ShellCompany(open, user.TenantName ?? string.Empty, AsPlatformAdministrator, !IsPlatform));
        }

        return choices;
    }

    /// <summary>How many invitations wait for an answer; null: none.</summary>
    public NavBadge? Invitations => user.OpenInvitations > 0
        ? NavBadge.Count(user.OpenInvitations, label: string.Format(l["Open invitations: {0}"].Value, user.OpenInvitations))
        : null;

    /// <summary>What a screen reader says for the button in the top bar, which has room for little more than the beginning of the name.</summary>
    public string Label => string.Format(l["Company: {0}"].Value, Name) + (Invitations is { Label: { } invitations } ? ", " + invitations : string.Empty);

    public string Names(IEnumerable<RoleLabel> roles) => string.Join(", ", roles.Select(r => RoleText.Name(r, l)));

    /// <summary>Where a change of the company leads from this page: a page about something in the company that is left is not one of them.</summary>
    public string ReturnUrl => ReturnUrlFrom(Path);

    public static string ReturnUrlFrom(PathString path)
        => path.StartsWithSegments("/Account/Rules") ? "/Account/Rules"
            : path.StartsWithSegments("/Account") ? path.Value!
            : path.StartsWithSegments("/Admin") ? "/Admin"
            : "/Mail";

    private string? AddressHere => user.Companies.FirstOrDefault(c => c.Id == user.TenantId)?.Address is { } address && !address.Equals(Account, StringComparison.OrdinalIgnoreCase) ? address : null;

    /// <summary>In the popup every company has a line: there they are told apart.</summary>
    private string? LineOf(CompanyChoice company) => company.Address ?? NullIfEmpty(Names(company.Roles));

    private static string? NullIfEmpty(string text) => text.Length > 0 ? text : null;
}
