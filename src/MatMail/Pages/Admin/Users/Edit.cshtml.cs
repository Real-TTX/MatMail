using System.Security.Claims;
using MatMail.Data;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Users;

/// <summary>Somebody at home in the company: who they are, how they sign in, what they may do and which mailboxes they have.</summary>
public class EditModel(
    UserService users, PeopleService people, MailboxAccessService access, AccountNames names, TwoFactorService twoFactor, ExternalSignInService external, KeptPassword kept,
    AppPasswordService appPasswords, WebAddress web, MatPlatformSettings platform, CurrentUser current, IStringLocalizer<SharedResource> l, MatAccess? identity = null) : PageModel
{
    /// <summary>The person <see cref="NewModel"/> has just added: their page shows once what to pass on to them.</summary>
    public const string JustAdded = "JustAddedPerson";

    [BindProperty(SupportsGet = true)]
    public long Id { get; set; }

    /// <summary>The tab that is open first: signin | mailboxes.</summary>
    [BindProperty(SupportsGet = true)]
    public string? Tab { get; set; }

    [BindProperty]
    public InputModel Input { get; set; } = new();

    /// <summary>The names somebody said yes to: old ones stop working with them, so the page asks first.</summary>
    [BindProperty]
    public string? NamesAgreed { get; set; }

    /// <summary>The password that was typed before the page asked (<see cref="KeptPassword"/>).</summary>
    [BindProperty]
    public string? Kept { get; set; }

    /// <summary>"Is it really you?", before somebody changes their own way in.</summary>
    [BindProperty]
    public IdentityInput Proof { get; set; } = new();

    public bool AsksWhoItIs { get; private set; }

    [BindProperty]
    public bool DeleteMailbox { get; set; }

    public PersonDetails Person { get; private set; } = null!;
    public User Account => Person.User;
    public IReadOnlyList<RoleChoice> Roles { get; private set; } = [];
    public TwoFactorStatus TwoFactor { get; private set; } = TwoFactorStatus.Off;

    /// <summary>The mailboxes and why; null: whoever asks does not manage mailboxes.</summary>
    public PersonMailboxes? Mailboxes { get; private set; }

    /// <summary>The person works in other companies as well: deleting them ends that, too.</summary>
    public bool WorksElsewhere { get; private set; }

    /// <summary>MatIdentity sets the role at every sign-in: a change here would not last.</summary>
    public bool RoleIsDecided { get; private set; }

    /// <summary>The names that would stop working, while the page asks.</summary>
    public string? NamesLost { get; private set; }

    /// <summary>Where a person who was just added signs in; null: nobody was.</summary>
    public string? SignInAddress { get; private set; }

    public bool IsSelf => Id == current.UserId;

    /// <summary>Why nothing on this page can be saved: a platform administrator is the business of the platform, and nobody changes somebody with more rights.</summary>
    public string? FixedBecause { get; private set; }

    public bool IsFixed => FixedBecause is not null;
    public bool InDirectory => Account.DirectoryId is not null;
    public bool Connected => Account.ExternalSubject is not null;
    public bool ShowsMatIdentity => Connected || (platform.IdentityEnabled && !InDirectory);

    /// <summary>For a lost phone: not for oneself (that needs the password and a code, on the account page).</summary>
    public bool CanResetTwoFactor => !IsSelf && !IsFixed && TwoFactor.Enabled;

    public class InputModel : PersonInput
    {
        public bool IsActive { get; set; } = true;
        public long[] RoleIds { get; set; } = [];
    }

    public string SignInText => InDirectory ? string.Format(l["Through the directory {0}"].Value, Person.Directory)
        : !Connected ? l["With a password"].Value
        : Account.HasPassword ? l["Through MatIdentity or with a password"].Value
        : l["Through MatIdentity"].Value;

    public async Task<IActionResult> OnGetAsync()
    {
        if (Id == 0)
        {
            return RedirectToPage("New");
        }

        if (!await LoadAsync())
        {
            return await people.GetGuestAsync(Id, HttpContext.RequestAborted) is null ? this.Gone(l) : RedirectToPage("Guest", new { Id, Tab });
        }

        Input = new InputModel
        {
            DisplayName = Account.DisplayName,
            Email = Account.Email ?? Person.Mailbox?.Address,   // no address yet: the one of the mailbox is proposed
            Username = Account.Username,
            ContactEmail = Account.ContactEmail,
            JobTitle = Account.JobTitle,
            Salutation = Account.Salutation,
            Title = Account.Title,
            FirstName = Account.FirstName,
            LastName = Account.LastName,
            Department = Account.Department,
            Phone = Account.Phone,
            Mobile = Account.Mobile,
            Fax = Account.Fax,
            MustChangePassword = Account is { MustChangePassword: true, HasPassword: true },
            IsActive = Account.IsActive,
            RoleIds = Person.RoleIds.ToArray(),
        };
        SignInAddress = TempData[JustAdded] as string == Id.ToString() ? await web.ForLinksAsync(HttpContext.RequestAborted) : null;
        return Page();
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        (string? password, string? unreadable) = kept.Read(Input.Password, Kept);
        Kept = null;
        if (FixedBecause is { } reason)
        {
            return Refuse(null, reason);
        }

        if (unreadable is not null)
        {
            return Refuse(nameof(Input.Password), unreadable);
        }

        string typed = AccountNames.Normalize(Input.Email);
        if (typed.Length > 0 && typed != Account.Email && !await people.MayAskAboutAsync(typed, HttpContext.RequestAborted))
        {
            Kept = kept.Keep(password);
            return Refuse(nameof(Input.Email), PeopleService.TooManyMessage);
        }

        UserInput input = Input.ToUserInput(password, Input.RoleIds);
        input.IsActive = IsSelf || Input.IsActive;
        input.IsSystemAdmin = Account.IsSystemAdmin;   // decided on the platform, never here

        string wanted = $"{AccountNames.Normalize(input.Email)} {AccountNames.Normalize(input.Username)}";
        NamesLost = NamesAgreed == wanted ? null : await LostNamesAsync(input);
        AsksWhoItIs = IsSelf && (!string.IsNullOrEmpty(password) || typed != (Account.Email ?? string.Empty)) && await AsksForProofAsync();
        if (NamesLost is not null)
        {
            (NamesAgreed, Kept, Tab) = (wanted, kept.Keep(password), "person");   // the question stands there
            return Page();
        }

        if (AsksWhoItIs && !await IsReallyThemAsync())
        {
            Kept = kept.Keep(password);
            return Page();
        }

        string? error = await users.UpdateAsync(Id, input, OwnSession());
        if (error is not null)
        {
            Kept = UserService.FieldOf(error) == nameof(Input.Password) ? null : kept.Keep(password);
            return Refuse(UserService.FieldOf(error), error);
        }

        string? before = Account.Email ?? Account.Username;
        Person = (await people.GetAsync(Id, HttpContext.RequestAborted))!;
        string? now = Account.Email ?? Account.Username;
        string? still = string.IsNullOrEmpty(password) ? null : await appPasswords.StillWorkingAsync(Id, l, HttpContext.RequestAborted);
        this.Notify(string.Format((before == now ? l["{0} was saved."] : l["{0} signs in with {1} now."]).Value, Account.DisplayName, now) + (still is null ? null : " " + still));
        return RedirectToPage("Index");
    }

    /// <summary>
    /// Whoever sits at the open browser of an administrator must not make the account their own with a new password or address: the account page asks
    /// before that, so this page does, too. False: somebody without a password has just signed in through MatIdentity, there is nothing left to ask.
    /// </summary>
    private async Task<bool> AsksForProofAsync()
    {
        Proof.Question = await twoFactor.AskIdentityAsync(Id, OwnSession(), HttpContext.RequestAborted);
        Proof.Back = Url.Page("Edit", new { Id });
        return Proof.Question.Password || Proof.Question.Code || Proof.Question.SignInAgain;
    }

    /// <summary>False: the page has not asked yet, or the answer was wrong and the page says so.</summary>
    private async Task<bool> IsReallyThemAsync()
    {
        if (Proof is { Password: null, Code: null })
        {
            return false;
        }

        string? error = await twoFactor.ConfirmIdentityAsync(Id, Proof.Answer(HttpContext), HttpContext.RequestAborted);
        if (error is not null && !Proof.TakeError(ModelState, nameof(Proof), error, l[error]))
        {
            ModelState.AddModelError(string.Empty, l[error]);
        }

        return error is null;
    }

    /// <summary>
    /// The names of today that nobody could sign in with any more. The address of the own mailbox goes on working whatever stands here, and a name that
    /// would be refused anyway is no question yet.
    /// </summary>
    private async Task<string?> LostNamesAsync(UserInput input)
    {
        (string email, string username) = (AccountNames.Normalize(input.Email), AccountNames.Normalize(input.Username));
        if (email.Length > 0 && email != Account.Email && await names.CheckEmailAsync(email, Id, Account.TenantId, HttpContext.RequestAborted) is not null)
        {
            return null;
        }

        List<string> lost = [];
        if (Account.Email is { } address && address != email && !await names.IsOwnMailboxAddressAsync(Id, Account.TenantId, address, HttpContext.RequestAborted))
        {
            lost.Add(address);
        }

        if (Account.Username is { } name && name != username && !InDirectory)
        {
            lost.Add(name);
        }

        return lost.Count == 0 ? null : string.Join(", ", lost);
    }

    /// <summary>An administrator takes two-factor authentication away from somebody who lost their phone.</summary>
    public async Task<IActionResult> OnPostResetTwoFactorAsync()
        => Tell(await twoFactor.ResetAsync(Id), Texts.TextKey("Two-factor authentication was reset. The person is signed out everywhere."));

    /// <summary>Oneself is disconnected on the account page, which asks who it is.</summary>
    public async Task<IActionResult> OnPostDisconnectAsync()
        => IsSelf ? RedirectToPage("/Account/Connect") : Tell(
            await external.DisconnectAsync(Id, byAdministrator: true, OwnSession(), HttpContext.Connection.RemoteIpAddress?.ToString(), HttpContext.RequestAborted),
            Texts.TextKey("The person is disconnected from MatIdentity."));

    private IActionResult Tell(string? error, string done)
    {
        this.Notify(l[error ?? done].Value, error is null ? NoticeKind.Ok : NoticeKind.Danger);
        return RedirectToPage(new { Id, Tab = "signin" });
    }

    public async Task<IActionResult> OnPostDeleteAsync()
    {
        if (!await LoadAsync())
        {
            return this.Gone(l);
        }

        string? error = await users.DeleteAsync(Id, DeleteMailbox);
        if (error is not null)
        {
            this.Notify(l[error].Value, NoticeKind.Danger);
            return RedirectToPage(new { Id });
        }

        this.Notify(string.Format(l["{0} was deleted."].Value, Account.DisplayName));
        return RedirectToPage("Index");
    }

    private IActionResult Refuse(string? field, string error)
    {
        ModelState.AddModelError(field is null ? string.Empty : "Input." + field, l[error].Value);
        return Page();
    }

    private Guid? OwnSession() => Guid.TryParse(User.FindFirstValue(AppClaims.SessionToken), out Guid token) ? token : null;

    private async Task<bool> LoadAsync()
    {
        if (await people.GetAsync(Id, HttpContext.RequestAborted) is not { } person)
        {
            return false;
        }

        Person = person;
        FixedBecause = Account.IsSystemAdmin && !current.IsSystemAdmin ? Texts.TextKey("Only platform administrators can change this person.")
            : await users.HasMoreRightsAsync(Account, HttpContext.RequestAborted) ? UserService.MoreRights
            : null;
        Roles = await people.ListRolesAsync(HttpContext.RequestAborted);
        TwoFactor = await twoFactor.GetStatusAsync(Id);
        WorksElsewhere = await users.HasOtherCompaniesAsync(Id, HttpContext.RequestAborted);
        RoleIsDecided = identity is not null && Account.ExternalSubject is { } subject && await identity.IsDecidedAsync(subject, HttpContext.RequestAborted);
        Mailboxes = !current.Can(Permissions.MailboxesManage) ? null
            : new PersonMailboxes(
                Id, person.User.DisplayName, person.Mailbox, person.State is not (PersonState.Inactive or PersonState.DirectoryDisabled),
                await access.ListForPersonAsync(Id, HttpContext.RequestAborted));
        return true;
    }
}
