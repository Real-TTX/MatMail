using MatMail.Services;
using Microsoft.AspNetCore.Mvc.ModelBinding;

namespace MatMail.Pages;

/// <summary>
/// "Is it really you?" in a form (<c>Shared/_ConfirmIdentity.cshtml</c>): what the page has to ask for, and what was typed. The check is
/// <see cref="TwoFactorService.ConfirmIdentityAsync"/>, in the service that does what the form is for.
/// </summary>
public sealed class IdentityInput
{
    public string? Password { get; set; }
    public string? Code { get; set; }

    [BindNever]
    public IdentityQuestion Question { get; set; } = new(Password: true, Code: false, SignInAgain: false);

    /// <summary>Where a new sign-in comes back to, for a page that is not found by its path alone.</summary>
    [BindNever]
    public string? Back { get; set; }

    public Reauthentication Answer(HttpContext http) => new(Password, Code, http.User.SessionToken(), http.ClientAddress());

    /// <summary>Puts an error of the check to the field it is about; false: it is about something else.</summary>
    /// <param name="prefix">The name of this input in the form.</param>
    /// <param name="text">The error in the language of the page.</param>
    public bool TakeError(ModelStateDictionary state, string prefix, string error, string text)
    {
        string? field = error switch
        {
            TwoFactorService.SignInAgainMessage => string.Empty,   // stands in the form already, with the way to do it
            SignInService.WrongPasswordMessage => nameof(Password),
            SignInService.LockedMessage => Question.Password ? nameof(Password) : nameof(Code),
            TwoFactorService.WrongCodeMessage => nameof(Code),
            _ => null,
        };
        if (field is null)
        {
            return false;
        }

        // What was refused does not stay in the fields.
        Password = Code = null;
        state.Remove($"{prefix}.{nameof(Code)}");
        if (field.Length > 0)
        {
            state.Remove($"{prefix}.{field}");
            state.AddModelError($"{prefix}.{field}", text);
        }

        return true;
    }
}
