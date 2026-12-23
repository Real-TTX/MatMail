using MatMail.Services;
using Microsoft.Extensions.Localization;

namespace MatMail.Pages.Admin.Mailboxes;

/// <summary>Why a mailbox cannot have an address, in the words of a page.</summary>
/// <param name="Error">What the service said (a key).</param>
/// <param name="Holder">Somebody of the open company signs in with it. About anybody else is only told that somebody does.</param>
public sealed record AddressRefusal(string Address, string Error, PersonName? Holder)
{
    /// <summary>The address is somebody else's, or nobody could look: mail for it is theirs, too.</summary>
    public bool IsSomebodyElses => Error is AccountNames.AddressSignsIn or MailboxService.AddressTaken or PeopleService.TooManyMessage;

    public static async Task<AddressRefusal> OfAsync(AccountNames names, string error, string? address, CancellationToken cancel = default)
        => new(address ?? string.Empty, error, error == AccountNames.AddressSignsIn && address is not null ? await names.HolderHereAsync(address, cancel) : null);

    /// <summary>At the field with the address.</summary>
    public string Text(IStringLocalizer l)
        => Holder is null ? l[Error].Value : string.Format(l["{0} signs in with {1}. Enter another e-mail there first."].Value, Holder.Name, Address);

    /// <summary>Where the address does not stand next to it.</summary>
    public string TextWithAddress(IStringLocalizer l) => Holder is null ? $"{Address}: {l[Error].Value}" : Text(l);
}
