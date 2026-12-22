using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>A role as a person reads it. The name of a built-in role is stored in English: <see cref="RoleText"/> has the words.</summary>
public sealed record RoleLabel(string Name, bool IsBuiltIn);

/// <summary>
/// The words for roles. Those of the two built-in roles come from here, never from the database (they are stored once, in English); a role somebody
/// made, or a built-in one somebody has renamed, is called what they called it.
/// </summary>
public static class RoleText
{
    public static string Name(RoleLabel role, IStringLocalizer l) => role switch
    {
        { IsBuiltIn: true, Name: TenantService.AdministratorRoleName } => l["Administrator"].Value,
        { IsBuiltIn: true, Name: TenantService.UserRoleName } => l["Mail only"].Value,
        _ => role.Name,
    };

    /// <summary>What somebody becomes here when MatIdentity decides their role; null: it does not, or MatMail does not know the word.</summary>
    public static string? OfPlatform(string? claim, IStringLocalizer l) => claim switch
    {
        PlatformRoles.Admin => l["Platform administrator"].Value,
        PlatformRoles.TenantAdmin => l["Administrator"].Value,
        PlatformRoles.User => l["Mail only"].Value,
        _ => null,
    };

    /// <param name="stored">The description in the database, for the roles somebody made.</param>
    public static string? Description(RoleLabel role, string? stored, IStringLocalizer l) => role switch
    {
        { IsBuiltIn: true, Name: TenantService.AdministratorRoleName } => l["Manages this company."].Value,
        { IsBuiltIn: true, Name: TenantService.UserRoleName } => l["Uses mail, manages nothing."].Value,
        _ => string.IsNullOrWhiteSpace(stored) ? null : stored,
    };
}
