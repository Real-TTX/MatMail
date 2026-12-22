using MatMail.Configuration;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Account;

public class AppearanceModel(AccountService account, CurrentUser currentUser, ThemeService themes, BrandingService branding, AppConfig config, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty]
    public AppearanceInput Input { get; set; } = new();

    /// <summary>The time zones of this server, west to east, with their offset right now.</summary>
    public IReadOnlyList<SelectListItem> TimeZones { get; } = TimeZoneInfo.GetSystemTimeZones()
        .Select(zone => (zone, offset: zone.GetUtcOffset(DateTime.UtcNow)))
        .OrderBy(entry => entry.offset).ThenBy(entry => entry.zone.Id, StringComparer.Ordinal)
        .Select(entry => new SelectListItem($"{entry.zone.Id} (UTC{OffsetText(entry.offset)})", entry.zone.Id))
        .ToList();

    private static string OffsetText(TimeSpan offset)
        => (offset < TimeSpan.Zero ? "-" : "+") + Math.Abs(offset.Hours).ToString("00") + ":" + Math.Abs(offset.Minutes).ToString("00");

    public IReadOnlyList<(string Key, string Label)> AccentChoices => ThemeService.AccentChoices(l);

    public IReadOnlyList<SelectListItem> Cultures => new[]
    {
        new SelectListItem(l["Browser setting / default"].Value, string.Empty),
        new SelectListItem("Deutsch", "de-DE"),
        new SelectListItem("English", "en-US"),
    };

    /// <summary>The colour of the tenant (#rrggbb), or null: what the choice "Default" looks like.</summary>
    public string? TenantColour { get; private set; }

    /// <summary>The preset the administrator made the default of the installation, or null for the colour of the app.</summary>
    public string? DefaultPreset => ThemeService.NormalizeAccent(config.Display.ThemeAccent) is { } preset && preset != "default" ? preset : null;

    public async Task OnGetAsync()
    {
        TenantColour = (await branding.GetAsync(currentUser.TenantId)).AccentColor;
        ThemeChoice theme = themes.Resolve();
        Input = new AppearanceInput
        {
            Mode = theme.Mode,
            Accent = theme.Accent,
            Culture = User.FindFirst(AppClaims.Culture)?.Value ?? string.Empty,
            TextSize = theme.TextSize,
            Density = theme.Density,
            TimeZone = theme.UserTimeZone,
            ShowPreviews = theme.ShowPreviews,
            ReadingPane = theme.ReadingPane,
            ConversationView = theme.ConversationView,
        };
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await account.SaveAppearanceAsync(Input);

        this.Notify(l["Your appearance settings were saved."].Value);
        return RedirectToPage();
    }

    /// <summary>The theme button of the menu (the toolkit posts <c>theme</c> and the token with fetch) saves here, without a redirect.</summary>
    public async Task<IActionResult> OnPostModeAsync(string theme)
    {
        if (!ThemeService.Modes.Contains(theme))
        {
            return BadRequest();
        }

        await account.SaveThemeModeAsync(theme);
        return new OkResult();
    }
}
