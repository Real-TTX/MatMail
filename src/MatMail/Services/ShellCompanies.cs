using MatMail.Controls;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>A company in the popup of the switcher.</summary>
/// <param name="Line">What tells it apart: the own address there, else the role; "as platform administrator" where the person does not belong.</param>
/// <param name="ReturnUrl">Where the change leads.</param>
public sealed record ShellCompany(long Id, string Name, string? Line, bool IsOpen, string ReturnUrl);

/// <summary>
/// What the shell says about the person and their companies: who they are (the address they sign in with), where they work, what they are there, and where
/// else they may go. All of it comes from the session (<see cref="CurrentUser"/>), so no page has to pass anything. The button of the person, the switcher at
/// the foot of the menu with its popup, the top bar and the bar in a foreign company read it here.
/// </summary>
public sealed class ShellCompanies(CurrentUser user, IHttpContextAccessor http, IStringLocalizer<SharedResource> l)
{
    /// <summary>So many companies stand open in the popup; with more the entry "Company" opens them.</summary>
    public const int ShownAtOnce = 5;

    private PathString Path => http.HttpContext?.Request.Path ?? default;

    /// <summary>A page of the platform is about all companies, whichever one the session has open.</summary>
    public bool IsPlatform => user.IsSystemAdmin && Path.StartsWithSegments("/Platform");

    /// <summary>The bar that says so stands on every page of a company the person only looks into as a platform administrator.</summary>
    public bool ShowsBar => user.IsInForeignCompany && !IsPlatform;

    public string Name => IsPlatform ? l["All companies"].Value : user.TenantName ?? string.Empty;

    /// <summary>There is something about the companies to choose or to answer: the popup offers it, and where the menu is a drawer the top bar opens it.</summary>
    public bool HasSwitch => user.HasSeveralCompanies || Invitations is not null;

    public string AsPlatformAdministrator => l["As platform administrator"].Value;

    /// <summary>Who is signed in: the address of the account, or the username of somebody without one.</summary>
    public string Account => user.Email ?? user.AccountName ?? string.Empty;

    /// <summary>What the person is in the open company; null: they have no role there.</summary>
    public string? Role => user.IsSystemAdmin ? l["Platform administrator"].Value : NullIfEmpty(Names(user.Roles));

    /// <summary>With several companies the title of the browser tab says which one it is.</summary>
    public string TitleOf(string page)
        => page + " · " + (!IsPlatform && (user.Companies.Count > 1 || user.IsInForeignCompany) ? user.TenantName : Ui.App.Name);

    /// <summary>
    /// The companies to choose from: home, then the others the person belongs to, then those a platform administrator may open as such. The last are listed
    /// while the popup has room for all of them; else only the one that is open, and the list of the platform has the rest (<see cref="HasMore"/>). Whoever
    /// opens one of these comes to administer it. On the platform none is open.
    /// </summary>
    public IReadOnlyList<ShellCompany> Choices()
    {
        var others = (HasMore ? [] : user.OtherCompanies).Select(c => (c.Id, c.Name)).ToList();
        if (user.IsInForeignCompany && user.TenantId is long open && others.All(o => o.Id != open))
        {
            others.Add((open, user.TenantName ?? string.Empty));
        }

        return
        [
            .. user.Companies.Select(c => new ShellCompany(c.Id, c.Name, LineOf(c), IsOpen(c.Id), ReturnUrl)),
            .. others.Select(o => new ShellCompany(o.Id, o.Name, AsPlatformAdministrator, IsOpen(o.Id), "/Admin")),
        ];
    }

    /// <summary>There are more companies than the popup shows at once.</summary>
    public bool HasMore => user.OtherCompanies.Count > 0 && user.Companies.Count + user.OtherCompanies.Count > ShownAtOnce;

    /// <summary>How many invitations wait for an answer; null: none.</summary>
    public NavBadge? Invitations => user.OpenInvitations > 0
        ? NavBadge.Count(user.OpenInvitations, label: string.Format(l["Open invitations: {0}"].Value, user.OpenInvitations))
        : null;

    /// <summary>What a screen reader says for the button in the top bar, which has room for little more than the beginning of the name.</summary>
    public string Label => string.Format(l["Company: {0}"].Value, Name) + (Invitations is { Label: { } invitations } ? ", " + invitations : string.Empty);

    public string Names(IEnumerable<RoleLabel> roles) => RoleText.Names(roles, l);

    private bool IsOpen(long company) => company == user.TenantId && !IsPlatform;

    /// <summary>Where a change of the company leads from this page: a page about something in the company that is left is not one of them.</summary>
    private string ReturnUrl => ReturnUrlFrom(Path);

    public static string ReturnUrlFrom(PathString path)
        => path.StartsWithSegments("/Account/Rules") ? "/Account/Rules"
            : path.StartsWithSegments("/Account") ? path.Value!
            : path.StartsWithSegments("/Admin") ? "/Admin"
            : "/Mail";

    /// <summary>In the popup every company has a line: there they are told apart.</summary>
    private string? LineOf(CompanyChoice company) => company.Address ?? NullIfEmpty(Names(company.Roles));

    private static string? NullIfEmpty(string text) => text.Length > 0 ? text : null;
}
