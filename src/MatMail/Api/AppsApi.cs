using System.Globalization;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.Messaging;
using MatMail.Services;
using MatPlatform;
using Microsoft.Extensions.Localization;

namespace MatMail.Api;

/// <summary>
/// The API of MatMail for the desktop and the phone (docs/APP-API.md). An app signs in with the key it got in the browser (<see cref="MatDeviceSignIn"/>), never
/// with a cookie, so there is nothing to forge. The mail calls are those of the web client (<see cref="MailApi.MapCalls"/>); what only an app needs is the copy it keeps.
/// </summary>
public static class AppsApi
{
    public const string Root = "/api/apps/v1";
    public const string MailRoot = Root + "/mail";

    public static void MapAppsApi(this IEndpointRouteBuilder app)
    {
        RouteGroupBuilder api = app.MapGroup(Root)
            .RequireAuthorization(policy => policy.AddAuthenticationSchemes(MatDeviceSignIn.Scheme).RequireAuthenticatedUser())
            .DisableAntiforgery()
            .AddEndpointFilter(RequireCompany);
        api.MapGet("/me", Me);

        RouteGroupBuilder mail = api.MapGroup("/mail").RequireAuthorization(Permissions.MailUse).AddEndpointFilter(RequireOpenAccount);
        MailApi.MapCalls(mail);

        RouteGroupBuilder sync = api.MapGroup("/sync").RequireAuthorization(Permissions.MailUse).AddEndpointFilter(RequireOpenAccount);
        sync.MapGet("/state", State);
        sync.MapGet("/folders/{id:long}/messages", Load);
        sync.MapGet("/folders/{id:long}/changes", Changes);
        sync.MapGet("/folders/{id:long}/ids", Ids);
    }

    // ---- who may ----------------------------------------------------------------------------------------------------------------------------

    /// <summary>A company the person does not belong to (any more) is refused: their home instead would show the app the mail of another one.</summary>
    private static async ValueTask<object?> RequireCompany(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        string? wanted = context.HttpContext.Request.Headers[MailApi.CompanyHeader].FirstOrDefault();
        var current = context.HttpContext.RequestServices.GetRequiredService<CurrentUser>();
        return string.IsNullOrEmpty(wanted) || (long.TryParse(wanted, NumberStyles.None, CultureInfo.InvariantCulture, out long company) && company == current.TenantId)
            ? await next(context)
            : Refuse(context.HttpContext, StatusCodes.Status409Conflict, "company", MembershipService.CannotBeOpened);
    }

    /// <summary>What holds somebody on a page in the browser (the middlewares know the session only) holds their apps as well.</summary>
    private static async ValueTask<object?> RequireOpenAccount(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var current = context.HttpContext.RequestServices.GetRequiredService<CurrentUser>();
        return BlockOf(current) switch
        {
            "password" => Refuse(context.HttpContext, StatusCodes.Status403Forbidden, "password", Texts.TextKey("Set a new password in the browser first.")),
            "twoFactor" => Refuse(context.HttpContext, StatusCodes.Status403Forbidden, "twoFactor", Texts.TextKey("Turn on two-factor authentication in the browser first.")),
            _ => await next(context),
        };
    }

    private static string? BlockOf(CurrentUser current) => current.MustChangePassword ? "password" : current.TwoFactorSetupRequired ? "twoFactor" : null;

    private static IResult Refuse(HttpContext http, int status, string code, string text)
    {
        string message = http.RequestServices.GetRequiredService<IStringLocalizer<SharedResource>>()[text].Value;
        return Results.Json(new { code, message, error = message }, statusCode: status);
    }

    // ---- the calls --------------------------------------------------------------------------------------------------------------------------

    private static AppMeDto Me(CurrentUser current, AppConfig config) => new(
        1,
        AppInfo.Version,
        new AppUserDto(current.UserId ?? 0, current.DisplayName ?? string.Empty, current.AccountName ?? string.Empty, current.Email),
        new CompanyNameDto(current.TenantId ?? 0, current.TenantName ?? string.Empty),
        current.Companies.Select(c => new AppCompanyDto(c.Id, c.Name, c.IsHome, c.Address)).ToList(),
        current.Can(Permissions.MailUse),
        BlockOf(current),
        config.Server.MaxUploadMb);

    private static async Task<IResult> State(MailAccessService access, MailChangeService changes, CancellationToken cancel)
    {
        if (access.GetCurrentUser() is not { } user)
        {
            return Results.Unauthorized();
        }

        IReadOnlyList<AccessibleMailbox> boxes = await access.GetMailboxesAsync(user, cancel);
        long[] ids = boxes.Select(b => b.Mailbox.Id).ToArray();
        return Results.Ok(new { folders = await changes.StateAsync(ids, cancel), hasAttachmentNames = await changes.HasAttachmentNamesAsync(ids, cancel) });
    }

    private static async Task<IResult> Load(long id, string? before, DateTimeOffset? from, int? size, MailAccessService access, MailChangeService changes, CancellationToken cancel)
        => await MayReadAsync(access, id, cancel) ? Results.Ok(await changes.LoadAsync(id, before, from?.UtcDateTime, size, cancel)) : Results.NotFound();

    private static async Task<IResult> Changes(long id, string? since, DateTimeOffset? from, int? size, MailAccessService access, MailChangeService changes, CancellationToken cancel)
        => await MayReadAsync(access, id, cancel) ? Results.Ok(await changes.ChangesAsync(id, since, from?.UtcDateTime, size, cancel)) : Results.NotFound();

    private static async Task<IResult> Ids(long id, DateTimeOffset? from, MailAccessService access, MailChangeService changes, CancellationToken cancel)
        => await MayReadAsync(access, id, cancel) ? Results.Ok(new { ids = await changes.IdsAsync(id, from?.UtcDateTime, cancel) }) : Results.NotFound();

    private static async Task<bool> MayReadAsync(MailAccessService access, long folderId, CancellationToken cancel)
        => access.GetCurrentUser() is { } user && await access.GetFolderAsync(user, folderId, MailboxAccess.Read, cancel) is not null;
}

/// <summary>Who an app works for. <see cref="Blocked"/>: <c>password</c> or <c>twoFactor</c> has to be settled in the browser first, else null.</summary>
public sealed record AppMeDto(
    int Api, string Version, AppUserDto User, CompanyNameDto Company, IReadOnlyList<AppCompanyDto> Companies, bool CanUseMail, string? Blocked, int MaxUploadMb);

public sealed record AppUserDto(long Id, string DisplayName, string AccountName, string? Email);

/// <summary>A company of the person; <see cref="Address"/> is that of their mailbox there.</summary>
public sealed record AppCompanyDto(long Id, string Name, bool IsHome, string? Address);
