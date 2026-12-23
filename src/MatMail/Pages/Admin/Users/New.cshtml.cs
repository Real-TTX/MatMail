using MatMail.Data;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Users;

/// <summary>
/// Adds somebody to the company: a new person with their mailbox and their role, or an invitation for somebody who has an account already. The
/// administrator does not have to know which: the address decides, before anything else on the form is looked at.
/// </summary>
public class NewModel(
    UserService users, PeopleService people, MailboxService mailboxes, MembershipService memberships, KeptPassword kept, MatPlatformSettings platform, CurrentUser current,
    IStringLocalizer<SharedResource> l) : PageModel
{
    /// <summary>What the page shows. Two of the steps ask something and take along what was typed.</summary>
    public enum Step
    {
        Form,

        /// <summary>The address belongs to somebody who has to be asked, or no password was typed and MatIdentity signs people in.</summary>
        Invitation,

        /// <summary>A mailbox without an owner has the address.</summary>
        WaitingMailbox,
    }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The password that was typed before the page asked (<see cref="KeptPassword"/>).</summary>
    [BindProperty]
    public string? Kept { get; set; }

    public Step Shows { get; private set; }

    /// <summary>
    /// The address belongs to another company, or somebody has it already. Which of the two is not told; that a person without an account cannot accept is.
    /// </summary>
    public bool IsElsewhere { get; private set; }
    public WaitingMailbox? Waiting { get; private set; }

    /// <summary>The person who has the address already, for the link to their page.</summary>
    public long? KnownId { get; private set; }

    /// <summary>The roles one may hand out; the others would only be in the way here.</summary>
    public IReadOnlyList<RoleChoice> Roles { get; private set; } = [];

    /// <summary>The domains a mailbox can have an address in; none: the mailbox has to wait.</summary>
    public IReadOnlyList<string> Domains { get; private set; } = [];

    public bool WithMatIdentity => platform.IdentityEnabled;
    public bool CanAddDomain => current.Can(Permissions.DomainsManage);

    public class InputModel : PersonInput
    {
        public bool CreateMailbox { get; set; } = true;

        /// <summary>Empty: the e-mail.</summary>
        public string? PrimaryAddress { get; set; }
        public long? RoleId { get; set; }

        /// <summary>The mailbox without an owner somebody said yes to.</summary>
        public long? TakeMailboxId { get; set; }
    }

    /// <summary>Everything that was typed, for a step that shows something else (the password only as <see cref="Kept"/>).</summary>
    public IEnumerable<KeyValuePair<string, string>> Typed(params string[] except)
        => from field in Request.Form
           where field.Key.StartsWith("Input.", StringComparison.Ordinal) && field.Key != "Input.Password" && !except.Contains(field.Key)
           from value in field.Value
           select KeyValuePair.Create(field.Key, value ?? string.Empty);

    public string? ErrorOf(string field) => ModelState.TryGetValue(field, out var entry) ? entry.Errors.FirstOrDefault()?.ErrorMessage : null;

    public async Task OnGetAsync()
    {
        await LoadAsync();
        Input = new InputModel
        {
            CreateMailbox = Domains.Count > 0,
            MustChangePassword = true,
            RoleId = Roles.FirstOrDefault(r => r.Role is { IsBuiltIn: true, Name: TenantService.UserRoleName })?.Id,
        };
    }

    public async Task<IActionResult> OnPostAsync()
    {
        await LoadAsync();
        (string? password, string? unreadable) = kept.Read(Input.Password, Kept);
        Kept = kept.Keep(password);

        // The address first: somebody who is here already or has to be asked needs no password, and no error about one.
        if (!string.IsNullOrWhiteSpace(Input.Email) && await AnswerAsync(Input.Email, password is null && unreadable is null) is { } answered)
        {
            return answered;
        }

        if (unreadable is not null)
        {
            return Refuse(nameof(Input.Password), unreadable);
        }

        UserInput input = Input.ToUserInput(password, Input.RoleId is long role ? [role] : []);
        input.CreateMailbox = Input.CreateMailbox && Domains.Count > 0;
        input.PrimaryAddress = Input.PrimaryAddress;
        input.TakeMailboxId = Input.TakeMailboxId;

        // Another address for the mailbox asks a second time whether somebody has it.
        if (input.CreateMailbox && !string.IsNullOrWhiteSpace(Input.PrimaryAddress) && AccountNames.Normalize(Input.PrimaryAddress) != AccountNames.Normalize(Input.Email)
            && !await people.MayAskAboutAsync(Input.PrimaryAddress, HttpContext.RequestAborted))
        {
            return Refuse(nameof(Input.PrimaryAddress), PeopleService.TooManyMessage);
        }

        // Read before: afterwards the mailbox has its owner.
        string? address = string.IsNullOrWhiteSpace(Input.PrimaryAddress) ? Input.Email : Input.PrimaryAddress;
        WaitingMailbox? waiting = input.CreateMailbox && !string.IsNullOrWhiteSpace(address) ? await users.WaitingMailboxAsync(address, HttpContext.RequestAborted) : null;
        (User? user, string? error) = await users.CreateAsync(input);
        if (user is null)
        {
            return error == UserService.MailboxWaits && waiting is not null ? Show(Step.WaitingMailbox, waiting) : Refuse(UserService.FieldOf(error), error!);
        }

        this.Notify(waiting is null
            ? string.Format(l["{0} was added."].Value, user.DisplayName)
            : string.Format(l["{0} was added and got the mailbox {1}."].Value, user.DisplayName, waiting.Name));
        TempData[EditModel.JustAdded] = user.Id.ToString();
        return RedirectToPage("Edit", new { user.Id });
    }

    /// <summary>What the address alone decides; null: it is free, and the rest of the form counts.</summary>
    private async Task<IActionResult?> AnswerAsync(string email, bool withoutPassword)
    {
        (NewPersonAnswer answer, KnownId) = await people.CheckNewAsync(email, HttpContext.RequestAborted);
        IsElsewhere = answer == NewPersonAnswer.Invite;
        return answer switch
        {
            NewPersonAnswer.Here => Refuse(nameof(Input.Email), Texts.TextKey("This person already belongs to your company.")),
            NewPersonAnswer.Invalid => Refuse(nameof(Input.Email), AccountNames.EmailInvalid),
            NewPersonAnswer.TooMany => Refuse(nameof(Input.Email), PeopleService.TooManyMessage),
            NewPersonAnswer.Invite => Show(Step.Invitation),
            _ => withoutPassword && WithMatIdentity ? Show(Step.Invitation) : null,
        };
    }

    public async Task<IActionResult> OnPostInviteAsync()
    {
        await LoadAsync();
        (_, string? error) = await memberships.InviteAsync(Input.Email, Input.RoleId is long role ? [role] : []);
        if (error is not null)
        {
            Shows = Step.Invitation;
            return Refuse(null, error);
        }

        this.Notify(l["The invitation is ready. Ask the person to sign in."].Value);
        return RedirectToPage("Invitations");
    }

    /// <summary>From a question back to the form, with everything that was typed.</summary>
    public async Task<IActionResult> OnPostFormAsync()
    {
        await LoadAsync();
        return Show(Step.Form);
    }

    private IActionResult Show(Step step, WaitingMailbox? waiting = null)
    {
        ModelState.Clear();
        (Shows, Waiting) = (step, waiting);
        return Page();
    }

    private IActionResult Refuse(string? field, string error)
    {
        ModelState.AddModelError(field is null ? string.Empty : "Input." + field, l[error].Value);
        Kept = field == nameof(Input.Password) ? null : Kept;   // a password that will not do is not kept
        return Page();
    }

    private async Task LoadAsync()
    {
        Roles = (await people.ListRolesAsync(HttpContext.RequestAborted)).Where(r => r.Grantable).ToList();
        Domains = await mailboxes.ListDomainsAsync(HttpContext.RequestAborted);
    }
}
