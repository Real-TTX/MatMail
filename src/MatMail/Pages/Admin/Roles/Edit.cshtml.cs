using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Roles;

public class EditModel(MatMailDbContext db, SessionCache cache, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public bool IsEdit => Id != 0;
    public bool IsBuiltIn { get; private set; }

    /// <summary>Binding a role to two-factor authentication is a security rule: whoever manages roles but not security sees the box and cannot change it.</summary>
    public bool CanSetTwoFactor => currentUser.Can(Services.Permissions.SecurityManage);

    public class InputModel
    {
        public string Name { get; set; } = string.Empty;
        public string? Description { get; set; }
        public string[] Permissions { get; set; } = Array.Empty<string>();
        public bool RequiresTwoFactor { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        if (!IsEdit)
        {
            Input.Permissions = Services.Permissions.UserDefaults.ToArray();
            return Page();
        }

        Role? role = await db.Roles.AsNoTracking().FirstOrDefaultAsync(r => r.Id == Id);
        if (role is null)
        {
            return this.Gone(l);
        }

        IsBuiltIn = role.IsBuiltIn;
        Input = new InputModel { Name = NameOf(role), Description = AboutOf(role), Permissions = role.Permissions, RequiresTwoFactor = role.RequiresTwoFactor };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        string name = Input.Name?.Trim() ?? string.Empty;
        if (name.Length == 0)
        {
            ModelState.AddModelError("Input.Name", l["Name is required."]);
        }
        else if (await db.Roles.AnyAsync(r => r.Id != Id && r.Name.ToLower() == name.ToLower()))
        {
            ModelState.AddModelError("Input.Name", l["A role with that name already exists."]);
        }

        if (!ModelState.IsValid)
        {
            IsBuiltIn = IsEdit && await db.Roles.AnyAsync(r => r.Id == Id && r.IsBuiltIn);
            if (IsEdit && !CanSetTwoFactor)
            {
                Input.RequiresTwoFactor = await db.Roles.Where(r => r.Id == Id).Select(r => r.RequiresTwoFactor).FirstOrDefaultAsync();
            }

            return Page();
        }

        string[] permissions = (Input.Permissions ?? Array.Empty<string>()).Where(Services.Permissions.IsKnown).Distinct().ToArray();
        Role role;
        if (IsEdit)
        {
            Role? existing = await db.Roles.FirstOrDefaultAsync(r => r.Id == Id);
            if (existing is null)
            {
                return this.Gone(l);
            }

            role = existing;
        }
        else
        {
            role = new Role();
            db.Roles.Add(role);
        }

        // A built-in role is shown in the language of the reader; what they left alone stays as it is stored.
        string? about = string.IsNullOrWhiteSpace(Input.Description) ? null : Input.Description.Trim();
        (role.Name, role.Description) = (IsEdit && name == NameOf(role) ? role.Name : name, IsEdit && about == AboutOf(role) ? role.Description : about);
        role.Permissions = permissions;
        if (CanSetTwoFactor)
        {
            role.RequiresTwoFactor = Input.RequiresTwoFactor;
        }

        await db.SaveChangesAsync();
        cache.Clear();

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
        this.Notify(l["The role was deleted."].Value);
        return RedirectToPage("Index");
    }

    private string NameOf(Role role) => RoleText.Name(new RoleLabel(role.Name, role.IsBuiltIn), l);

    private string? AboutOf(Role role) => RoleText.Description(new RoleLabel(role.Name, role.IsBuiltIn), role.Description, l);
}
