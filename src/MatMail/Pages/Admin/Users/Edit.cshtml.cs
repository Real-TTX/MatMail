using System.Security.Claims;
using MatMail.Data;
using MatMail.Services;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Users;

public class EditModel(
    MatMailDbContext db, UserService users, MailboxService mailboxes, TwoFactorService twoFactor, CurrentUser currentUser, IStringLocalizer<SharedResource> l) : PageModel
{
    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    public IReadOnlyList<SelectListItem> RoleItems { get; private set; } = Array.Empty<SelectListItem>();
    public Mailbox? Mailbox { get; private set; }
    public IReadOnlyList<string> MailboxAddresses { get; private set; } = Array.Empty<string>();

    /// <summary>Where the user stands with two-factor authentication (shown on the Access tab).</summary>
    public TwoFactorStatus TwoFactor { get; private set; } = TwoFactorStatus.Off;

    /// <summary>Set for somebody a directory (Active Directory, LDAP) signs in: their password is the directory's, not one of this server.</summary>
    public DirectorySignIn? DirectoryUser { get; private set; }

    public sealed record DirectorySignIn(string Name, string? Dn, DateTime? BlockedSince);

    /// <summary>The mailbox without an owner the new person would get: the page asks first.</summary>
    public WaitingMailbox? Waiting { get; private set; }

    /// <summary>The person works in other companies as well: deleting them ends that, too.</summary>
    public bool WorksElsewhere { get; private set; }

    public bool IsEdit => Id != 0;
    public bool IsSelf => Id == currentUser.UserId;

    /// <summary>For a lost phone: not for oneself (that needs the password and a code, on the account page).</summary>
    public bool CanResetTwoFactor => IsEdit && !IsSelf && TwoFactor.Enabled;

    public class InputModel : IPersonFields
    {
        public string? Email { get; set; }
        public string? Username { get; set; }
        public string DisplayName { get; set; } = string.Empty;
        public string? ContactEmail { get; set; }
        public string? Phone { get; set; }
        public string? JobTitle { get; set; }
        public string? Salutation { get; set; }
        public string? Title { get; set; }
        public string? FirstName { get; set; }
        public string? LastName { get; set; }
        public string? Department { get; set; }
        public string? Mobile { get; set; }
        public string? Fax { get; set; }
        public string? Password { get; set; }
        public bool MustChangePassword { get; set; }
        public bool IsActive { get; set; } = true;
        public long[] RoleIds { get; set; } = Array.Empty<long>();
        public bool CreateMailbox { get; set; } = true;
        public string? PrimaryAddress { get; set; }

        /// <summary>The mailbox without an owner somebody said yes to.</summary>
        public long? TakeMailboxId { get; set; }
    }

    public async Task<IActionResult> OnGetAsync()
    {
        await LoadListsAsync();
        if (!IsEdit)
        {
            long userRoleId = RoleItems.Where(r => r.Text == TenantService.UserRoleName).Select(r => long.Parse(r.Value)).FirstOrDefault();
            Input.RoleIds = userRoleId == 0 ? Array.Empty<long>() : new[] { userRoleId };
            return Page();
        }

        User? user = await db.Users.AsNoTracking().FirstOrDefaultAsync(u => u.Id == Id);
        if (user is null)
        {
            return NotFound();
        }

        Input = new InputModel
        {
            Email = user.Email,
            Username = user.Username,
            DisplayName = user.DisplayName,
            ContactEmail = user.ContactEmail,
            Phone = user.Phone,
            JobTitle = user.JobTitle,
            Salutation = user.Salutation,
            Title = user.Title,
            FirstName = user.FirstName,
            LastName = user.LastName,
            Department = user.Department,
            Mobile = user.Mobile,
            Fax = user.Fax,
            MustChangePassword = user.MustChangePassword,
            IsActive = user.IsActive,
            RoleIds = await db.UserRoles.Where(ur => ur.UserId == Id).Select(ur => ur.RoleId).ToArrayAsync(),
            CreateMailbox = false,
        };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadListsAsync();

        var userInput = new UserInput
        {
            Email = Input.Email,
            Username = Input.Username,
            DisplayName = Input.DisplayName,
            ContactEmail = Input.ContactEmail,
            Phone = Input.Phone,
            JobTitle = Input.JobTitle,
            Salutation = Input.Salutation,
            Title = Input.Title,
            FirstName = Input.FirstName,
            LastName = Input.LastName,
            Department = Input.Department,
            Mobile = Input.Mobile,
            Fax = Input.Fax,
            Password = Input.Password,
            MustChangePassword = Input.MustChangePassword,
            IsActive = Input.IsActive,
            IsSystemAdmin = false,   // who administers the platform is decided on the platform (Administrators), never here
            RoleIds = Input.RoleIds ?? Array.Empty<long>(),
            CreateMailbox = !IsEdit && Input.CreateMailbox,
            PrimaryAddress = Input.PrimaryAddress,
            TakeMailboxId = Input.TakeMailboxId,
        };

        if (IsEdit)
        {
            // The platform flag is not part of this page: a user keeps what the platform decided.
            userInput.IsSystemAdmin = await db.Users.Where(u => u.Id == Id).Select(u => u.IsSystemAdmin).FirstOrDefaultAsync();

            Guid.TryParse(User.FindFirstValue(AppClaims.SessionToken), out Guid ownSession);
            string? error = await users.UpdateAsync(Id, userInput, ownSession == Guid.Empty ? null : ownSession);
            if (error is not null)
            {
                return Refuse(error);
            }

            if (Input.CreateMailbox && Mailbox is null)
            {
                string? address = string.IsNullOrWhiteSpace(Input.PrimaryAddress) ? Input.Email : Input.PrimaryAddress;
                (_, string? mailboxError) = await mailboxes.CreatePersonalAsync(Input.DisplayName, Id, string.IsNullOrWhiteSpace(address) ? null : address);
                if (mailboxError is not null)
                {
                    ModelState.AddModelError("Input.PrimaryAddress", l[mailboxError]);
                    return Page();
                }
            }

            this.Notify(l["The user was saved."].Value);
            return RedirectToPage("Index");
        }

        // Read before: afterwards the mailbox has its owner.
        WaitingMailbox? waiting = await WaitingMailboxAsync();
        (User? user, string? createError) = await users.CreateAsync(userInput);
        if (user is null)
        {
            Waiting = createError == UserService.MailboxWaits || Input.TakeMailboxId is not null ? waiting : null;
            return createError == UserService.MailboxWaits ? Page() : Refuse(createError!);
        }

        this.Notify(waiting is null
            ? string.Format(l["{0} was added."].Value, user.DisplayName)
            : string.Format(l["{0} was added and got the mailbox {1}."].Value, user.DisplayName, waiting.Name));
        return RedirectToPage("Index");
    }

    private IActionResult Refuse(string error)
    {
        ModelState.AddModelError(UserService.FieldOf(error) is { } field ? "Input." + field : string.Empty, l[error]);
        return Page();
    }

    private async Task<WaitingMailbox?> WaitingMailboxAsync()
    {
        string? address = string.IsNullOrWhiteSpace(Input.PrimaryAddress) ? Input.Email : Input.PrimaryAddress;
        return Input.CreateMailbox && !string.IsNullOrWhiteSpace(address) ? await users.WaitingMailboxAsync(address) : null;
    }

    /// <summary>An administrator takes two-factor authentication away from a user who lost their phone.</summary>
    public async Task<IActionResult> OnPostResetTwoFactorAsync()
    {
        string? error = await twoFactor.ResetAsync(Id);
        this.Notify(
            error is null ? l["Two-factor authentication of the user was reset. They sign in with the password again."].Value : l[error].Value,
            error is null ? NoticeKind.Ok : NoticeKind.Danger);
        return RedirectToPage(new { Id });
    }

    public Task<IActionResult> OnPostDeleteAsync() => DeleteAsync(deleteMailbox: false);

    public Task<IActionResult> OnPostDeleteWithMailboxAsync() => DeleteAsync(deleteMailbox: true);

    private async Task<IActionResult> DeleteAsync(bool deleteMailbox)
    {
        string? error = await users.DeleteAsync(Id, deleteMailbox);
        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        this.Notify(l["The user was deleted."].Value);
        return RedirectToPage("Index");
    }

    private async Task LoadListsAsync()
    {
        RoleItems = await db.Roles.AsNoTracking().OrderBy(r => r.Name).Select(r => new SelectListItem(r.Name, r.Id.ToString())).ToListAsync();
        if (!IsEdit)
        {
            return;
        }

        TwoFactor = await twoFactor.GetStatusAsync(Id);
        WorksElsewhere = await users.HasOtherCompaniesAsync(Id);
        DirectoryUser = await db.Users.AsNoTracking().Where(u => u.Id == Id && u.DirectoryId != null)
            .Select(u => new DirectorySignIn(u.DirectoryConnection!.Name, u.DirectoryDn, u.DirectoryDisabledDate)).FirstOrDefaultAsync();
        Mailbox = await db.Mailboxes.AsNoTracking().FirstOrDefaultAsync(m => m.OwnerUserId == Id && m.Type == MailboxType.Personal);
        if (Mailbox is not null)
        {
            MailboxAddresses = await db.MailboxAliases.AsNoTracking().Where(a => a.MailboxId == Mailbox.Id)
                .OrderByDescending(a => a.IsPrimary).ThenBy(a => a.Address).Select(a => a.Address).ToListAsync();
        }
    }
}
