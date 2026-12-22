using MatMail.Services;

namespace MatMail.Pages.Admin.Users;

/// <summary>The roles to choose for a person, each with what it means (<c>_RoleChecks.cshtml</c>).</summary>
/// <param name="Field">The name the choice is posted under.</param>
/// <param name="One">A new person gets one role; on their page there can be several.</param>
/// <param name="ShowLegend">The heading of the group, where no card says it.</param>
/// <param name="Error">What is wrong with the choice, or null.</param>
public sealed record RoleChecks(string Field, IReadOnlyList<RoleChoice> Roles, IReadOnlyCollection<long> Chosen, bool One = false, bool ShowLegend = false, string? Error = null);
