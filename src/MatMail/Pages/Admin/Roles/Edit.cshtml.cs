using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Roles;

public class EditModel(MatMailDbContext db, SessionCache cache, CurrentUser currentUser, ActivityLogger log, IStringLocalizer<SharedResource> l) : PageModel
{
    public const int NameLength = 100;

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;
    public bool IsBuiltIn { get; private set; }

    /// <summary>The two built-in roles are found by their name: for a new person, for an invitation and by MatIdentity. It stays as it is.</summary>
    public bool HasFixedName { get; private set; }

    /// <summary>
    /// The permissions that stay as they are. Nobody puts one into a role that they do not hold themselves, it could be their own role; and the
    /// administrators of a tenant keep the people and the roles, or nobody there could give anything back.
    /// </summary>
    public IReadOnlyList<string> Locked { get; private set; } = [];

    /// <summary>Why a box cannot be changed: the first of the two reasons for all of them, the second at the box itself.</summary>
    public bool LacksSome => Locked.Any(p => !currentUser.Can(p));
    public bool IsKept(string permission) => Locked.Contains(permission) && currentUser.Can(permission);

    /// <summary>Binding a role to two-factor authentication is a security rule: whoever manages roles but not security sees the box and cannot change it.</summary>
    public bool CanSetTwoFactor => currentUser.Can(Services.Permissions.SecurityManage);

    public class InputModel
    {
        /// <summary>Not posted for a role with a fixed name, like the description.</summary>
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string[] Permissions { get; set; } = Array.Empty<string>();
        public bool RequiresTwoFactor { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!IsEdit)
        {
            Locked = LockedIn(new Role());
            Input.Permissions = Services.Permissions.UserDefaults.Except(Locked).ToArray();
            return Page();
        }

        Role? role = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == Id);
        if (role is null)
        {
            return this.Gone(l);
        }

        (IsBuiltIn, HasFixedName, Locked) = (role.IsBuiltIn, IsFixed(role), LockedIn(role));
        Input = new InputModel { Name = NameOf(role), Description = AboutOf(role), Permissions = role.Permissions, RequiresTwoFactor = role.RequiresTwoFactor };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        Role? role = IsEdit ? await db.Roles.FirstOrDefaultAsync(r => r.Id == Id) : new Role();
        if (role is null)
        {
            return this.Gone(l);
        }

        (IsBuiltIn, HasFixedName, Locked) = (role.IsBuiltIn, IsFixed(role), LockedIn(role));
        Input.Permissions = Services.Permissions.All.Where(p => (Locked.Contains(p) ? role.Permissions : Input.Permissions ?? []).Contains(p)).ToArray();
        if (HasFixedName)
        {
            (Input.Name, Input.Description) = (NameOf(role), AboutOf(role));
        }

        string name = Input.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            ModelState.AddModelError("Input.Name", l["Name is required."]);
        }
        else if (name.Length > NameLength)
        {
            ModelState.AddModelError("Input.Name", l[UserService.NameTooLong]);
        }
        else if ((await db.Roles.AsNoTracking().Where(r => r.Id != Id).ToListAsync()).Exists(r => IsCalled(r, name)))
        {
            ModelState.AddModelError("Input.Name", l["A role with this name already exists."]);
        }

        if (!ModelState.IsValid)
        {
            Input.RequiresTwoFactor = CanSetTwoFactor ? Input.RequiresTwoFactor : role.RequiresTwoFactor;
            return Page();
        }

        if (!HasFixedName)
        {
            (role.Name, role.Description) = (name, string.IsNullOrWhiteSpace(Input.Description) ? null : Input.Description.Trim());
        }

        if (!IsEdit)
        {
            db.Roles.Add(role);
        }

        role.Permissions = Input.Permissions;
        if (CanSetTwoFactor)
        {
            role.RequiresTwoFactor = Input.RequiresTwoFactor;
        }

        await db.SaveChangesAsync();
        cache.Clear();
        await LogAsync(IsEdit ? $"The role '{role.Name}' was changed." : $"The role '{role.Name}' was created.");

        this.Notify(l[IsEdit ? "The role was saved." : "The role was created."].Value);
        return RedirectToPage("Index");
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        Role? role = await db.Roles.FirstOrDefaultAsync(r => r.Id == Id);
        if (role is null)
        {
            return this.Gone(l);
        }

        if (role.IsBuiltIn)
        {
            this.Notify(l["Built-in roles cannot be deleted."].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        if (await db.UserRoles.AnyAsync(ur => ur.RoleId == Id))
        {
            this.Notify(l["Some people still have this role."].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        db.Roles.Remove(role);
        await db.SaveChangesAsync();
        cache.Clear();
        await LogAsync($"The role '{role.Name}' was deleted.");
        this.Notify(l["The role was deleted."].Value);
        return RedirectToPage("Index");
    }

    /// <summary>Everybody who has the role gets or loses what it gives: the log of the company says who has changed it.</summary>
    private Task LogAsync(string what) => log.InfoAsync(ActivityCategory.Admin, what, tenantId: currentUser.TenantId, userId: currentUser.UserId);

    private string[] LockedIn(Role role)
        => currentUser.IsSystemAdmin ? []
            : Services.Permissions.All.Where(p => !currentUser.Can(p)
                || (role is { IsBuiltIn: true, Name: TenantService.AdministratorRoleName } && p is Services.Permissions.UsersManage or Services.Permissions.RolesManage)).ToArray();

    private static bool IsFixed(Role role) => role is { IsBuiltIn: true, Name: TenantService.AdministratorRoleName or TenantService.UserRoleName };

    /// <summary>As it is stored, or as it is shown with whatever permissions: two roles with one name in the list are no help.</summary>
    private bool IsCalled(Role role, string name)
        => new[] { false, true }.Select(more => RoleText.Name(new RoleLabel(role.Name, role.IsBuiltIn, more), l)).Append(role.Name).Contains(name, StringComparer.CurrentCultureIgnoreCase);

    private string NameOf(Role role) => RoleText.Name(RoleLabel.Of(role), l);

    private string? AboutOf(Role role) => RoleText.Description(RoleLabel.Of(role), role.Description, l);
}
