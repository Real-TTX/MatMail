using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>Why somebody can open a mailbox, in the words of the administration: on the page of the mailbox and on the page of the person.</summary>
public static class AccessText
{
    public static string Why(MailboxAccessRow row, IStringLocalizer l, Fmt fmt) => Why(row.Reason, row.Role, row.GivenBy, row.GivenDate, l, fmt);

    public static string Why(MailboxPerson person, IStringLocalizer l, Fmt fmt) => Why(person.Reason, person.Role, person.GivenBy, person.GivenDate, l, fmt);

    private static string Why(AccessReason reason, RoleLabel? role, string? givenBy, DateTime? givenDate, IStringLocalizer l, Fmt fmt) => reason switch
    {
        AccessReason.Own => l["Own mailbox"].Value,
        AccessReason.Given when givenBy is null => string.Format(l["Access given on {0}"].Value, fmt.DateText(givenDate)),
        AccessReason.Given => string.Format(l["By {0}, since {1}"].Value, givenBy, fmt.DateText(givenDate)),
        AccessReason.Role => string.Format(l["Through the role {0}"].Value, RoleText.Name(role!, l)),
        _ => l["As platform administrator"].Value,
    };
}
