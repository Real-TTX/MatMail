using MatMail.Services;

namespace MatMail.Pages.Admin.Users;

/// <summary>What an administrator types about a person: on the page that adds one and on the page of the person.</summary>
public class PersonInput : IPersonFields
{
    public string? DisplayName { get; set; }
    public string? Email { get; set; }
    public string? Username { get; set; }

    /// <summary>The contact address from before the account address; shown only while there is one.</summary>
    public string? ContactEmail { get; set; }
    public string? JobTitle { get; set; }
    public string? Salutation { get; set; }
    public string? Title { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Department { get; set; }
    public string? Phone { get; set; }
    public string? Mobile { get; set; }
    public string? Fax { get; set; }
    public string? Password { get; set; }
    public bool MustChangePassword { get; set; }

    /// <summary>For <see cref="UserService"/>, which checks everything.</summary>
    public UserInput ToUserInput(string? password, IEnumerable<long> roleIds) => new()
    {
        DisplayName = DisplayName ?? string.Empty,
        Email = Email,
        Username = Username,
        ContactEmail = ContactEmail,
        JobTitle = JobTitle,
        Salutation = Salutation,
        Title = Title,
        FirstName = FirstName,
        LastName = LastName,
        Department = Department,
        Phone = Phone,
        Mobile = Mobile,
        Fax = Fax,
        Password = password,
        MustChangePassword = MustChangePassword,
        RoleIds = roleIds.ToArray(),
    };
}
