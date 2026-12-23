using MatMail.Data;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>A role as a person reads it. The name of a built-in role is stored in English: <see cref="RoleText"/> has the words.</summary>
/// <param name="GivesMore">The built-in role of everybody was given more than mail: then nothing may say that it is only that.</param>
public sealed record RoleLabel(string Name, bool IsBuiltIn, bool GivesMore = false)
{
    public static RoleLabel Of(Role role) => Of(role.Name, role.IsBuiltIn, role.Permissions);

    public static RoleLabel Of(string name, bool isBuiltIn, string[] permissions)
        => new(name, isBuiltIn, isBuiltIn && name == TenantService.UserRoleName && permissions.Except(Permissions.UserDefaults).Any());
}

/// <summary>
/// The words for roles. Those of the two built-in roles come from here, never from the database (they are stored once, in English); a role somebody
/// made, or a built-in one somebody has renamed, is called what they called it.
/// </summary>
public static class RoleText
{
    public static string Name(RoleLabel role, IStringLocalizer l) => role switch
    {
        { IsBuiltIn: true, Name: TenantService.AdministratorRoleName } => l["Administrator"].Value,
        { IsBuiltIn: true, Name: TenantService.UserRoleName, GivesMore: true } => l["User"].Value,
        { IsBuiltIn: true, Name: TenantService.UserRoleName } => l["Mail only"].Value,
        _ => role.Name,
    };

    /// <summary>All roles of a person in one line. "Mail only" is said only when it is true: beside another role it would contradict it.</summary>
    public static string Names(IEnumerable<RoleLabel> roles, IStringLocalizer l)
    {
        List<RoleLabel> all = roles.ToList();
        IEnumerable<RoleLabel> said = all.Count == 1 ? all : all.Where(r => r is not { IsBuiltIn: true, Name: TenantService.UserRoleName, GivesMore: false });
        return string.Join(", ", said.Select(r => Name(r, l)));
    }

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
        { IsBuiltIn: true, Name: TenantService.UserRoleName, GivesMore: true } => null,   // the stored one says that it administers nothing
        { IsBuiltIn: true, Name: TenantService.UserRoleName } => l["Uses mail, manages nothing."].Value,
        _ => string.IsNullOrWhiteSpace(stored) ? null : stored,
    };
}
