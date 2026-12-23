using MatMail.Services;

namespace MatMail.Pages.Admin.Users;

/// <summary>Which mailboxes a person can open, and why, for their page and for the page of a guest (<c>_PersonMailboxes.cshtml</c>).</summary>
/// <param name="CanHaveOne">Somebody who is switched off, here or in the directory, gets no mailbox.</param>
public sealed record PersonMailboxes(long UserId, string Name, OwnMailbox? Own, bool CanHaveOne, IReadOnlyList<MailboxAccessRow> Rows);
