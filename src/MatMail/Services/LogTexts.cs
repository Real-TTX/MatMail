using System.Text.RegularExpressions;
using MatMail.Directories;
using Microsoft.Extensions.Localization;
using static MatMail.Services.Texts;

namespace MatMail.Services;

/// <summary>
/// What is stored in English is shown in the language of the page: the lines of the activity log and the last answers of accounts, directories,
/// deliveries and backups. The stored text never changes (it is searched, and old lines stay readable); this list says what a page shows for it.
/// A sentence that is not in the list – the answer of a foreign server, a line from long ago – is shown as it is.
/// </summary>
public static partial class LogTexts
{
    /// <summary>
    /// The stored sentence and the key of the text shown for it. A placeholder of the stored sentence is a value that is taken over; <c>{0:text}</c> is
    /// one that is looked up in this list itself, <c>{0:answer}</c> the technical reason, which the text leaves out and <see cref="Answer"/> returns.
    /// A value at the beginning can be a sentence of its own ("Given up after 48 hours. mx.example.com" before "did not answer"): it is always a text.
    /// </summary>
    private static readonly (string Stored, string Key)[] Pairs =
    [
        // Signing in
        ("'{0}' signed in.", TextKey("{0} signed in.")),
        ("'{0}' signed in through MatIdentity.", TextKey("{0} signed in through MatIdentity.")),
        ("'{0}' switched to the tenant '{1}'.", TextKey("{0} switched to {1}.")),
        ("'{0}' signs in with {1} from now on.", TextKey("{0} signs in with {1} from now on.")),
        ("Password check failed: wrong password for '{0}'.", TextKey("Wrong password for {0}.")),
        ("Sign-in failed: unknown user '{0}'.", TextKey("Sign-in failed: there is no account {0}.")),
        ("Sign-in failed: wrong password for '{0}'.", TextKey("Sign-in failed: wrong password for {0}.")),
        ("Sign-in failed: wrong second factor for '{0}'.", TextKey("Sign-in failed: wrong code for {0}.")),
        ("Sign-in refused: '{0}' is disabled.", TextKey("Sign-in refused: the account {0} is switched off.")),
        ("Sign-in refused: '{0}' is locked.", TextKey("Sign-in refused: the account {0} is locked.")),
        ("Sign-in refused: '{0}' has two-factor authentication; IMAP and SMTP accept an app password only.",
            TextKey("Sign-in refused: the mail program of {0} needs an app password.")),
        ("'{0}' created the app password '{1}'.", TextKey("{0} created the app password “{1}”.")),
        ("'{0}' connected the app on '{1}'.", TextKey("{0} connected the app on “{1}”.")),
        ("'{0}' disconnected the app on '{1}'.", TextKey("{0} disconnected the app on “{1}”.")),
        ("'{0}' revoked the app password '{1}'.", TextKey("{0} revoked the app password “{1}”.")),
        ("'{0}' turned on two-factor authentication.", TextKey("{0} turned on two-factor authentication.")),
        ("'{0}' turned off two-factor authentication.", TextKey("{0} turned off two-factor authentication.")),
        ("'{0}' changed the password.", TextKey("{0} changed the password.")),
        ("'{0}' created new recovery codes.", TextKey("{0} created new recovery codes.")),
        ("'{0}' used a recovery code ({1} left).", TextKey("{0} used a recovery code. Left: {1}.")),
        ("Two-factor authentication of '{0}' was reset by '{1}'.", TextKey("{1} reset the two-factor authentication of {0}.")),
        ("The two-factor policy of '{0}' was changed to Optional.", TextKey("Two-factor authentication in {0} is voluntary now.")),
        ("The two-factor policy of '{0}' was changed to Administrators.", TextKey("Two-factor authentication in {0} is required for administrators now.")),
        ("The two-factor policy of '{0}' was changed to Everyone.", TextKey("Two-factor authentication in {0} is required for everybody now.")),
        ("IMAP: connection from {0} closed after {1} failed logins.", TextKey("Mail programs: the connection from {0} was closed after {1} failed sign-ins.")),

        // MatIdentity
        ("Sign-in through MatIdentity refused: {0:text}.", TextKey("Sign-in through MatIdentity refused: {0}.")),
        ("MatIdentity sent no usable subject", TextKey("MatIdentity did not say who it is")),
        ("MatIdentity sent no address", TextKey("MatIdentity sent no e-mail address")),
        ("MatIdentity has not confirmed the address {0}", TextKey("MatIdentity has not confirmed the address {0}")),
        ("there is no company for {0}", TextKey("{0} belongs to no company here")),
        ("{0:text} is the contact address of an account", TextKey("{0} is the contact address of an account")),
        ("{0:text} is the contact address of '{1}'", TextKey("{0} is the contact address of {1}")),
        ("an account has the address {0}, and nobody has confirmed that it is theirs", TextKey("the address {0} of an account here is not confirmed")),
        ("the address {0} belongs to more than one user", TextKey("several accounts have the address {0}")),
        ("the user '{0}' belongs to another person of MatIdentity", TextKey("{0} is connected with another person of MatIdentity")),
        ("'{0}' is disabled", TextKey("the account {0} is switched off")),
        ("'{0}' has no password here and cannot be connected", TextKey("{0} has no password here")),
        ("'{0}' was linked with MatIdentity after its own sign-in.", TextKey("{0} is connected with MatIdentity now.")),
        ("'{0}' was not linked with MatIdentity: it or the person is linked already.", TextKey("{0} was not connected with MatIdentity: one of the two is connected already.")),
        ("'{0}' was disconnected from MatIdentity.", TextKey("{0} was disconnected from MatIdentity.")),
        ("'{0}' was created at the first sign-in through MatIdentity.", TextKey("{0} was added at the first sign-in through MatIdentity.")),
        ("A person of MatIdentity has the address {0} of '{1}': it is linked after its own sign-in.",
            TextKey("MatIdentity knows {0}. {1} has to sign in here once to connect the accounts.")),
        ("MatIdentity set the role of '{0}': {1:text}.", TextKey("MatIdentity set the role of {0}: {1}.")),
        ("Platform administrator", TextKey("Platform administrator")),
        ("Administrator", TextKey("Administrator")),
        ("Mail only", TextKey("Mail only")),
        ("User", TextKey("User")),
        ("MatIdentity: '{0}' signed out everywhere; {1} session(s) here ended.", TextKey("{0} signed out everywhere in MatIdentity. Sessions ended here: {1}.")),
        ("MatIdentity: '{0}' signed out; {1} session(s) here ended.", TextKey("{0} signed out in MatIdentity. Sessions ended here: {1}.")),
        ("Where new people of MatIdentity go was changed", TextKey("The company for new people of MatIdentity was changed.")),

        // Directories
        ("The directory '{0}' was created.", TextKey("The directory {0} was created.")),
        ("The directory '{0}' was changed.", TextKey("The directory {0} was changed.")),
        ("The directory '{0}' was deleted.", TextKey("The directory {0} was deleted.")),
        ("The directory '{0}' could not be asked for a sign-in.", TextKey("The directory {0} did not answer at a sign-in.")),
        ("The directory '{0}' could not check the sign-in of '{1}'.", TextKey("The directory {0} could not check the password of {1}.")),
        ("User '{0}' was made from the directory '{1}'.", TextKey("{0} was added from the directory {1}.")),
        ("User '{0}' signs in through the directory '{1}' from now on.", TextKey("{0} signs in through the directory {1} from now on.")),
        ("User '{0}' was blocked: the directory '{1}' has them gone, disabled or outside the group.", TextKey("{0} is locked: the directory {1} does not let them in any more.")),
        ("User '{0}' can sign in again: the directory '{1}' lets them in.", TextKey("{0} can sign in again: the directory {1} lets them in.")),
        ("Sign-in refused: the login of '{0}' belongs to somebody else in the directory '{1}' now.",
            TextKey("Sign-in refused: the username of {0} belongs to somebody else in the directory {1} now.")),
        ("Sign-in refused: too many failures for '{0}'; the directories are not asked for a while.",
            TextKey("Sign-in refused: too many wrong passwords for {0}. The directory is not asked for a while.")),
        ("Sign-in refused: '{0}' is not in the group of the directory '{1}'.", TextKey("Sign-in refused: {0} is not in the group of the directory {1}.")),
        ("Sign-in refused: '{0}' is not in the directory '{1}' any more.", TextKey("Sign-in refused: {0} is not in the directory {1} any more.")),
        ("Sign-in refused: the account of '{0}' is disabled in the directory '{1}'.", TextKey("Sign-in refused: {0} is switched off in the directory {1}.")),
        ("Sign-in refused: the directory of '{0}' is not available (deleted or switched off).", TextKey("Sign-in refused: the directory of {0} is deleted or switched off.")),
        ("Sign-in of '{0}' from the directory '{1}' failed: {2:text}", TextKey("{0} from the directory {1} could not be added: {2}")),
        ("The mailbox of '{0}' has no address: {1:text}", TextKey("The mailbox of {0} has no address yet: {1}")),
        ("'{0}' has no mailbox yet: {1:text}", TextKey("{0} has no mailbox yet: {1}")),
        (UserService.MailboxWaits, UserService.MailboxWaits),
        (UserService.MailboxWaitsForSomebody, UserService.MailboxWaitsForSomebody),
        (MailboxService.NotOurDomain, MailboxService.NotOurDomain),
        (MailboxService.NoDomainYet, MailboxService.NoDomainYet),
        (MailboxService.AddressTaken, MailboxService.AddressTaken),
        (AccountNames.AddressSignsIn, AccountNames.AddressSignsIn),
        (AccountNames.EmailTaken, AccountNames.EmailTaken),
        (AccountNames.EmailInvalid, AccountNames.EmailInvalid),
        (AccountNames.UsernameTaken, AccountNames.UsernameTaken),
        (AccountNames.UsernameInvalid, AccountNames.UsernameInvalid),
        (DirectoryProvisioner.NoUsableName, DirectoryProvisioner.NoUsableName),
        (DirectoryProvisioner.NotStorable, DirectoryProvisioner.NotStorable),
        ("{0:text} is not a domain of the tenant.", TextKey("{0} is not a domain of the company.")),
        ("What the directory '{0}' says of '{1}' could not be saved.", TextKey("The details of {1} from the directory {0} could not be saved.")),
        ("{0:text} users compared: {1} updated, {2} blocked, {3} let in again.", TextKey("People compared: {0}. Updated: {1}. Locked: {2}. Let in again: {3}.")),
        ("{0:text} cannot sign in any more.", TextKey("{0} cannot sign in any more.")),
        ("{0:text} can sign in again.", TextKey("{0} can sign in again.")),
        ("Not compared: {0:text}", TextKey("The comparison did not work: {0}")),
        ("Connected to {0}:{1} (anonymously): {2} people can sign in.", TextKey("{0} answers without an account. People who can sign in: {2}.")),
        ("Connected to {0}:{1} as {2}: {3} people can sign in.", TextKey("{0} answers. People who can sign in: {3}.")),
        ("{0:text} entries have no value in “{1}” and are left out.", TextKey("Entries without {1}, left out: {0}.")),
        ("There are at least {0} entries; the test looked at the first {1}.", TextKey("The test only looked at the first {1} entries.")),
        ("The group “{0}” was not found.", TextKey("The group “{0}” was not found.")),
        ("The group “{0}” exists.", TextKey("The group “{0}” was found.")),
        ("{0:text} accounts are disabled in the directory and cannot sign in.", TextKey("Switched off in the directory: {0}.")),
        ("No person was found: check the base, the filter and the login attribute.", TextKey("Nobody was found. Check the base, the filter and the attribute of the username.")),
        ("No person was found: check the base, the filter and the login attribute and the group.",
            TextKey("Nobody was found. Check the base, the filter, the attribute of the username and the group.")),
        ("No connection to {0}:{1}: {2:answer}", TextKey("{0} cannot be reached.")),
        ("The directory at {0}:{1} did not answer in {2} seconds.", TextKey("{0} did not answer within {2} seconds.")),
        ("The directory does not accept the account “{0}”: the name or the password is wrong.",
            TextKey("The directory does not accept the account {0}: the name or the password is wrong.")),
        ("The directory refused the sign-in of “{0}”: {1:answer}", TextKey("The directory refused the sign-in of {0}.")),
        ("The directory could not check the password: {0:answer}", TextKey("The directory could not check the password.")),
        ("“{0}” does not exist in the directory.", TextKey("“{0}” does not exist in the directory.")),
        ("The search in “{0}” failed: {1:answer}", TextKey("The search in “{0}” failed.")),

        // People, mailboxes and companies
        ("The person '{0}' was added.", TextKey("{0} was added.")),
        ("The person '{0}' was changed.", TextKey("The details of {0} were changed.")),
        ("The person '{0}' was deleted.", TextKey("{0} was deleted.")),
        ("The person '{0}' was deleted with the personal mailbox.", TextKey("{0} was deleted with the mailbox.")),
        ("The sign-in name of '{0}' was changed from {1} to {2}.", TextKey("The username of {0} was changed from {1} to {2}.")),
        ("The password of '{0}' was set.", TextKey("{0} got a new password.")),
        ("The roles of '{0}' were changed.", TextKey("The roles of {0} were changed.")),
        ("The role '{0:text}' was created.", TextKey("The role {0} was created.")),
        ("The role '{0:text}' was changed.", TextKey("The role {0} was changed.")),
        ("The role '{0:text}' was deleted.", TextKey("The role {0} was deleted.")),
        ("The account of '{0}' was switched on.", TextKey("The account of {0} was switched on.")),
        ("The account of '{0}' was switched off.", TextKey("The account of {0} was switched off.")),
        ("The roles of a member of the tenant were changed.", TextKey("The roles of a guest were changed.")),
        ("'{0}' was invited to join the tenant.", TextKey("{0} was invited to the company.")),
        ("The invitation of '{0}' was revoked.", TextKey("The invitation to {0} was withdrawn.")),
        ("'{0}' joined the tenant.", TextKey("{0} joined the company.")),
        ("'{0}' declined the invitation to join the tenant.", TextKey("{0} declined the invitation to the company.")),
        ("'{0}' was removed from the tenant.", TextKey("{0} was removed from the company.")),
        ("'{0}' left the tenant.", TextKey("{0} left the company.")),
        ("Somebody could not be told about an invitation", TextKey("The message about an invitation could not be delivered.")),
        ("The platform administrator '{0}' was added as an administrator.", TextKey("The platform administrator {0} is an administrator of the company now.")),
        ("'{0}' became a platform administrator.", TextKey("{0} is a platform administrator now.")),
        ("'{0}' is no longer a platform administrator.", TextKey("{0} is no longer a platform administrator.")),
        ("Platform administrator '{0}' in this tenant: {1} {2} ({3}).", TextKey("The platform administrator {0} changed something here: {2}")),
        ("'{0}' got access to the mailbox '{1}': {2:text}.", TextKey("{0} got access to the mailbox “{1}”: {2}.")),
        ("The access of '{0}' to the mailbox '{1}' was changed from {2:text} to {3:text}.", TextKey("The access of {0} to the mailbox “{1}” was changed from “{2}” to “{3}”.")),
        ("The access of '{0}' to the mailbox '{1}' was taken away.", TextKey("{0} no longer has access to the mailbox “{1}”.")),
        ("Read", TextKey("Read")),
        ("Read and edit", TextKey("Read and edit")),
        ("Read, edit and send", TextKey("Read, edit and send")),
        ("Full control", TextKey("Full control")),
        ("'{0}' got the mailbox '{1}', which had no owner.", TextKey("{0} got the mailbox “{1}”, which had no owner.")),
        ("The owner of the mailbox '{0}' was changed from {1} to {2}.", TextKey("The owner of the mailbox “{0}” was changed from {1} to {2}.")),
        ("The mailbox '{0}' was deleted.", TextKey("The mailbox “{0}” was deleted.")),
        ("Forwarding was switched off in {0} rule(s) of the mailbox '{1}'.", TextKey("Forwarding was switched off in the mailbox “{1}”. Rules: {0}.")),
        ("The tenant '{0}' was created.", TextKey("The company {0} was created.")),
        ("The tenant '{0}' was deleted.", TextKey("The company {0} was deleted.")),
        ("The branding of the tenant was changed.", TextKey("The branding of the company was changed.")),
        ("The domain '{0}' was confirmed.", TextKey("The domain {0} was confirmed.")),

        // The server
        ("Server settings were changed.", TextKey("The server settings were changed.")),
        ("Server settings were changed through the platform API ({0}): {1}. They apply after a restart.",
            TextKey("{0} changed server settings: {1}. They apply after a restart.")),
        ("{0:text} outgoing message(s) were tried again through the platform API ({1}).", TextKey("{1} had waiting messages sent again: {0}.")),
        ("Fetching all {0} account(s) was requested through the platform API ({1}).", TextKey("{1} had the mail of all external accounts fetched: {0}.")),
        ("The name of the server is now {0}: it was still localhost, and a platform administrator opened the web interface under this name. Change it under Server settings if that is not right.",
            TextKey("The server is called {0} now, like the address a platform administrator opened.")),
        ("A TLS certificate was installed.", TextKey("A TLS certificate was installed.")),
        ("The TLS certificate was reset to a self-signed one.", TextKey("The server uses a self-signed TLS certificate again.")),

        // The SMTP server
        ("{0:text} ({1} more like this since the last entry)", TextKey("{0} ({1} more like this)")),
        ("SMTP: sign-ins from {0} are blocked for {1} minutes after {2} failures.", TextKey("Sign-ins from {0} are blocked for {1} minutes after {2} failed attempts.")),
        ("SMTP: relay access denied for {0} ({1} to {2}).", TextKey("{0} may not send through this server ({1} to {2}).")),
        ("SMTP: a message from {0} was refused for now: too many large messages are being received at the same time.",
            TextKey("A message from {0} has to wait: too many large messages arrive at the same time.")),
        ("SMTP: refused a message from {0} with {1} or more Received headers (mail loop).", TextKey("A message from {0} was refused: it goes round in circles.")),
        ("SMTP: '{0}' sent a message with a From: address they may not use ({1}).", TextKey("{0} sent a message with an address of somebody else ({1}).")),
        ("SMTP: relay rule '{0}' used by {1} (sender {2}).", TextKey("{1} sent through the SMTP relay rule “{0}” (sender {2}).")),
        ("SMTP: '{0}' may not send as {1} ({2}).", TextKey("{0} may not send as {1} ({2}).")),
        ("SMTP: refused mail from {0} that claims the local sender {1} without signing in.", TextKey("Mail from {0} was refused: it names the sender {1} without signing in.")),
        ("SMTP {0} from {1} failed: {2:answer}", TextKey("The SMTP server could not finish a request from {1}.")),
        ("SMTP port {0} ({1}) could not be opened: {2:answer}", TextKey("The SMTP port {0} could not be opened.")),

        // Rules
        ("A rule of mailbox {0} could not forward a message.", TextKey("A rule of the mailbox “{0}” could not forward a message.")),
        ("The rules of mailbox {0} could not be applied; the message was stored without them.",
            TextKey("The rules of the mailbox “{0}” did not work. The message arrived without them.")),
        ("A rule of {0} could not forward a message to {1}.", TextKey("A rule of the mailbox “{0}” could not forward a message to {1}.")),
        ("A rule of {0} could not forward a message to {1}: no sending account fits and direct delivery is switched off.",
            TextKey("A rule of the mailbox “{0}” could not forward a message to {1}: no external account sends it.")),
        ("A rule of {0} could not forward a message to {1}: that mailbox is full.",
            TextKey("A rule of the mailbox “{0}” could not forward a message to {1}: that mailbox is full.")),
        ("The rule '{0:text}' of {1:text} forwarded nothing: whoever made it may not read mail here any more.",
            TextKey("The rule “{0}” of the mailbox “{1}” forwarded nothing: its author may not read mail here any more. Save it again.")),
        ("A rule of {0} forwarded nothing: whoever made it may not read mail here any more.",
            TextKey("A rule of the mailbox “{0}” forwarded nothing: its author may not read mail here any more.")),
        ("A message was not forwarded again by the rules of {0}: it has been forwarded {1} times already (a loop?).",
            TextKey("The mailbox “{0}” did not forward a message again: it was forwarded {1} times already.")),
        ("A rule of {0} could not forward a message: the mailbox has no address it may send as.",
            TextKey("A rule of the mailbox “{0}” could not forward a message: it has no address to send with.")),

        // Mail on its way out
        ("Sent '{0}' from {1} to {2:text} via {3:text}.", TextKey("“{0}” from {1} was sent to {2} ({3}).")),
        ("Delivery of '{0}' from {1} to {2:text} via {3:text} was deferred (attempt {4}); next attempt {5} UTC.",
            TextKey("“{0}” from {1} could not be sent to {2} yet. MatMail tries again.")),
        ("'{0}' from {1} could not be delivered to {2:text}.", TextKey("“{0}” from {1} could not be delivered to {2}.")),
        ("'{0}' from {1} could not be delivered to {2:text} within {3} hours.", TextKey("“{0}” from {1} could not be delivered to {2} within {3} hours.")),
        ("'{0}' from {1} could not be delivered to {2:text}. A bounce was delivered to the sender.",
            TextKey("“{0}” from {1} could not be delivered to {2}. The sender was told.")),
        ("'{0}' from {1} could not be delivered to {2:text} within {3} hours. A bounce was delivered to the sender.",
            TextKey("“{0}” from {1} could not be delivered to {2} within {3} hours. The sender was told.")),
        ("{0:text} and {1} more", TextKey("{0} and {1} more")),
        ("direct delivery", TextKey("directly")),
        ("account '{0}'", TextKey("via {0}")),
        ("Delivered to {0:text} via {1:text}.", TextKey("Delivered to {0} ({1}).")),
        ("Delivered to {0:text} via {1:text}. {2:text}", TextKey("Delivered to {0} ({1}). {2}")),
        ("Deferred, next attempt {0} UTC: {1:text}", TextKey("Not delivered yet, MatMail tries again: {1}")),
        ("Failed: {0:text}", TextKey("Not delivered: {0}")),
        ("Failed: {0:text} A bounce was delivered to the sender.", TextKey("Not delivered, the sender was told: {0}")),
        ("Given up after {0} hours. {1:text}", TextKey("Given up after {0} hours. {1}")),
        ("The sending account of this message does not exist any more.", TextKey("The external account that sends this message no longer exists.")),
        ("The sending account '{0}' is disabled or has no SMTP server.", TextKey("The external account {0} is switched off or has no SMTP server.")),
        ("No sending account is set for this message and direct delivery is switched off.", TextKey("No external account sends for this sender.")),
        ("No mail server of {0} could be reached.", TextKey("No mail server of {0} can be reached.")),
        ("The domain {0} is not a valid DNS name.", TextKey("{0} is not a valid domain.")),
        ("The domain {0} does not exist.", TextKey("The domain {0} does not exist.")),
        ("The domain {0} does not accept mail (null MX).", TextKey("The domain {0} takes no mail.")),
        ("The DNS lookup for {0} failed: {1:answer}", TextKey("The mail servers of {0} could not be looked up.")),
        ("The recipient address is not valid.", TextKey("The address of the recipient is not valid.")),
        ("The sender address is not valid.", TextKey("The address of the sender is not valid.")),
        ("The delivery was interrupted by a shutdown.", TextKey("MatMail was stopped while it was sending.")),
        ("The delivery took longer than {0} minutes and was stopped.", TextKey("The other server took longer than {0} minutes.")),
        ("The queued message cannot be read: {0:answer}", TextKey("The waiting message cannot be read.")),
        ("No answer for this recipient.", TextKey("No answer for this recipient.")),
        ("Restored from a backup: not sent automatically. Check whether it was delivered, then retry it.",
            TextKey("Comes from a restored backup. Check whether it was sent before.")),

        // Mail that arrived (the details of a transfer)
        ("Delivered to Unassigned (unassigned).", TextKey("No mailbox has this address. The message waits in “Unassigned”.")),
        ("Delivered to {0:text}.", TextKey("Delivered to {0}.")),
        ("Delivered to {0:text}. Unknown recipients: {1}.", TextKey("Delivered to {0}. Unknown recipients: {1}.")),
        ("Not delivered: no mailbox.", TextKey("Not delivered: there is no mailbox for it.")),
        ("Not delivered: no mailbox. Unknown recipients: {0}.", TextKey("Not delivered: there is no mailbox for {0}.")),
        ("{0:text} (deleted by a rule)", TextKey("{0} (deleted by a rule)")),
        ("{0:text} (already there)", TextKey("{0} (already there)")),
        ("Unassigned (unassigned)", TextKey("Unassigned")),
        ("{0:text}, Unassigned (unassigned)", TextKey("{0}, Unassigned")),
        ("{0:text} (unassigned)", TextKey("{0} (Unassigned)")),
        ("{0:text} ({1} rule(s) applied)", TextKey("{0} (rules applied: {1})")),

        // Fetching from external accounts
        ("No new messages", TextKey("No new messages")),
        ("1 new message", TextKey("1 new message")),
        ("{0:text} new messages", TextKey("{0} new messages")),
        ("{0:text} deleted at the provider", TextKey("{0} deleted at the provider")),
        ("{0:text} already present", TextKey("{0} already here")),
        ("{0:text} too large to download", TextKey("{0} too large")),
        ("{0:text} could not be imported (retried in the next run)", TextKey("{0} not fetched, tried again next time")),
        ("{0:text} given up after {1} failed attempts", TextKey("{0} given up after {1} attempts")),
        ("{0:text} removed (gone at the provider)", TextKey("{0} removed, gone at the provider")),
        ("1 flag change", TextKey("1 mark changed")),
        ("{0:text} flag changes", TextKey("{0} marks changed")),
        ("more follow in the next run", TextKey("more follow next time")),
        ("interrupted, continues with the next run", TextKey("interrupted, goes on next time")),
        ("flags of folder {0} could not be compared ({1:answer})", TextKey("the marks in the folder {0} could not be compared")),
        ("the fallback mailbox for unclaimed mail is missing or deactivated, such mail stays in Unassigned",
            TextKey("the mailbox for other mail is missing or switched off, this mail stays in Unassigned")),
        ("the provider renumbered folder {0} (UIDVALIDITY changed), so it was compared again", TextKey("the provider changed the folder {0}, it was compared again")),
        ("folder {0} does not exist at the provider", TextKey("the folder {0} does not exist at the provider")),
        ("folder {0}: {1:text}", TextKey("folder {0}: {1}")),
        ("{0:text}: the synchronisation works again ({1:text})", TextKey("{0}: fetching works again ({1})")),
        ("{0:text}: a message in {1} (UID {2}) could not be imported after {3} attempts and is skipped; it stays at the provider.",
            TextKey("{0}: a message in the folder {1} could not be fetched and stays at the provider.")),
        ("{0:text}: a message in {1} (UID {2}, {3}) is larger than {4} and is not downloaded; it stays at the provider.",
            TextKey("{0}: a message in the folder {1} is too large ({3}) and stays at the provider.")),
        ("{0:text}: the user name or password was refused.", TextKey("{0}: the user name or password was refused.")),
        ("{0:text}: the TLS connection failed (certificate or protocol problem): {1:answer}", TextKey("{0}: the encrypted connection failed.")),
        ("{0:text}: the server did not answer in time.", TextKey("{0}: the server did not answer in time.")),
        ("{0:text}: cannot connect ({1:answer}).", TextKey("{0} cannot be reached.")),
        ("{0:text}: the connection was closed.", TextKey("{0}: the connection was closed.")),
        ("{0:text}: the POP3 server does not support UIDL, so fetched messages cannot be recognised; use IMAP instead.", TextKey("{0} does not work with POP3. Choose IMAP.")),
        ("The {0} needs a target mailbox; choose one in the account settings.", TextKey("The account has no mailbox for the copies. Choose one.")),
        ("The account has no target mailbox.", TextKey("The account has no mailbox for the copies. Choose one.")),
        ("The target mailbox \"{0}\" of the {1} is deactivated.", TextKey("The mailbox “{0}” for the copies is switched off.")),
        ("The mailbox \"{0}\" is full: it takes no new mail until something is deleted.", TextKey("The mailbox “{0}” is full. It takes mail again when something is deleted.")),
        ("The mailboxes {0} are full: they take no new mail until something is deleted.", TextKey("The mailboxes {0} are full. They take mail again when something is deleted.")),
        ("The tenant of the account is deactivated.", TextKey("The company of this account is switched off.")),
        ("The account does not exist.", TextKey("This account no longer exists.")),
        ("The account is disabled.", TextKey("This account is switched off.")),
        ("The account only sends mail; nothing is fetched.", TextKey("This account only sends. Nothing is fetched.")),
        ("No receiving server is configured.", TextKey("No receiving server is configured.")),
        ("The synchronisation is switched off in the settings (Sync.Enabled).", TextKey("Fetching is switched off in the server settings.")),
        ("A synchronisation of this account is already running.", TextKey("The mail of this account is being fetched already.")),
        ("The account cannot be synchronised.", TextKey("The mail of this account cannot be fetched.")),

        // Backups
        ("Backup “{0}” made: {1:answer} ({2} MB) in “{3}”.", TextKey("Backup “{0}” is done: {2} MB in “{3}”.")),
        ("Backup “{0}” failed.", TextKey("Backup “{0}” failed.")),
        ("{0:text} old backups removed.", TextKey("Old backups deleted: {0}.")),
        ("Cancelled.", TextKey("Cancelled")),
        ("The plan is set to encrypt, but its passphrase is missing or cannot be read: enter it again.", TextKey("The passphrase of the schedule is missing. Enter it again.")),
        ("Old backups could not be removed: {0:text}", TextKey("Old backups could not be deleted: {0}")),
        ("The folder is missing.", TextKey("The folder is missing.")),
        ("The folder must be a full path, e.g. /backups.", TextKey("The folder must be a full path, e.g. /backups.")),
        ("The folder must not contain “..”.", TextKey("The folder must not contain “..”.")),
        ("The folder must not contain “.” or “..”.", TextKey("The folder must not contain “..”.")),
        ("Inside the data volume only {0} may be used (anywhere else the backups would end up in the next backup).", TextKey("Inside the data folder, only {0} works.")),
        ("The folder {0} can be written to.", TextKey("MatMail can write to {0}.")),
        ("The folder {0} cannot be written to: {1:answer}", TextKey("MatMail cannot write to {0}.")),
        ("Unknown kind of target: {0}.", TextKey("This kind of target is not known.")),
        ("“{0}” is not a plain file name.", TextKey("“{0}” is not a file name.")),
        ("“{0}” exists already in {1}.", TextKey("{0} exists already in {1}.")),
        ("“{0}” could not be written to {1}: {2:answer}", TextKey("The backup could not be written to {1}.")),
        ("“{0}” is not in {1}.", TextKey("{0} is no longer in {1}.")),
        ("“{0}” is not in {1} any more.", TextKey("{0} is no longer in {1}.")),
        ("“{0}” could not be deleted from {1}: {2:answer}", TextKey("{0} could not be deleted from {1}.")),
        ("Connected to {0}, share “{1}”, folder “{2}”: files can be written.", TextKey("Connected with {0}. MatMail can write to “{1}”.")),
        ("The shares of {0} cannot be listed: {1:text}.", TextKey("The shares of {0} cannot be shown: {1}.")),
        ("The share “{0}” on {1} cannot be opened: {2:text}.", TextKey("The share “{0}” on {1} cannot be opened: {2}.")),
        ("The sign-in to {0} failed: {1:text}.", TextKey("The sign-in to {0} failed: {1}.")),
        ("The share could not {0}: {1:text}.", TextKey("The share reports: {1}.")),
        ("the user name or the password is wrong", TextKey("the user name or the password is wrong")),
        ("the account is disabled", TextKey("the account is switched off")),
        ("the account is locked", TextKey("the account is locked")),
        ("the password has expired", TextKey("the password has expired")),
        ("access denied: the user may not do that there", TextKey("the account has no rights there")),
        ("there is no share of that name", TextKey("there is no share of this name")),
        ("not found", TextKey("not found")),
        ("it exists already", TextKey("it exists already")),
        ("the share is full", TextKey("the share is full")),
        ("the file is in use", TextKey("the file is in use")),
        ("the server does not support that", TextKey("the server cannot do that")),
        ("“{0}” exists already on the share.", TextKey("{0} exists already on the share.")),
        ("“{0}” is not on the share.", TextKey("{0} is no longer on the share.")),
        ("The share holds {0} bytes of “{1}”, the backup has {2}: the transfer is not complete.", TextKey("The backup did not arrive completely on the share.")),
        ("The share accepted no data.", TextKey("The share took no data.")),
        ("Only {0} of {1} bytes of “{2}” could be read.", TextKey("{2} could not be read completely.")),
        ("The share is missing.", TextKey("The share is missing.")),
        ("The server is missing.", TextKey("The server is missing.")),
        ("The server {0} is not known.", TextKey("The server {0} is not known.")),
        ("The server {0} is not known: {1:answer}", TextKey("The server {0} is not known.")),
        ("No connection to {0} (SMB, port 445): {1:answer}", TextKey("{0} cannot be reached.")),
        ("No connection to {0} (SMB, port 445): is the server on and the port open?", TextKey("{0} cannot be reached. Is the server on and port 445 open?")),
        ("{0:text} answers on port 445, but no SMB version was agreed on: MatMail speaks SMB 2.0.2 to 3.0.2, a server that only offers SMB 1 or only SMB 3.1.1 cannot be used.",
            TextKey("{0} does not offer SMB 2.0.2 to 3.0.2, which MatMail needs.")),

        // Restoring a backup
        ("{0:text} tables, {1} rows and {2} files of the backup of {3} UTC (version {4}) in {5} s", TextKey("A backup of version {4} was restored.")),
        ("No backup was chosen.", TextKey("Choose a backup.")),
        ("The target does not exist any more.", TextKey("This target no longer exists.")),
        ("The uploaded file is not there any more: upload it again.", TextKey("The uploaded file is gone. Upload it again.")),
        ("The backup is encrypted: a passphrase is needed.", TextKey("The backup is encrypted. Enter the passphrase.")),
        ("The passphrase is wrong.", TextKey("The passphrase is wrong.")),
        ("The passphrase of the backup could not be read: {0:answer}", TextKey("The passphrase of the backup could not be read.")),
        ("This is not a MatMail backup.", TextKey("This is not a backup of MatMail.")),
        ("This is not a MatMail backup (no zip archive), or it is damaged.", TextKey("This is not a backup of MatMail, or it is damaged.")),
        ("This is not an encrypted MatMail backup (or one of a newer format).", TextKey("This is not a backup of MatMail, or it is damaged.")),
        ("The archive has no manifest.json: it is not a MatMail backup, or it is cut off.", TextKey("This is not a backup of MatMail, or it is damaged.")),
        ("The manifest of the backup {0}.", TextKey("The backup is damaged.")),
        ("The header of the encrypted backup is damaged.", TextKey("The backup is damaged.")),
        ("A part of the backup cannot be read: it is damaged.", TextKey("The backup is damaged.")),
        ("“{0}” cannot be read: the backup is damaged.", TextKey("The backup is damaged.")),
        ("The backup lists a file without a name.", TextKey("The backup is damaged.")),
        ("“{0}” in the backup points outside the data volume.", TextKey("The backup is damaged.")),
        ("The encrypted backup is damaged, cut off or was changed (the chunks do not add up).", TextKey("The backup is damaged.")),
        ("The encrypted backup is damaged or was changed (a chunk does not authenticate).", TextKey("The backup is damaged.")),
        ("The backup is damaged: {0:answer}", TextKey("The backup is damaged.")),
        ("“{0}” has {1} bytes, the backup says {2}: the backup is damaged or cut off.", TextKey("The backup is damaged.")),
        ("“{0}” does not match its checksum: the backup is damaged.", TextKey("The backup is damaged.")),
        ("The encrypted backup is cut off.", TextKey("The backup is not complete.")),
        ("“{0}” is missing in the backup: it is cut off or incomplete.", TextKey("The backup is not complete.")),
        ("The table “{0}” has {1} rows after loading, the backup says {2}: the backup is incomplete.", TextKey("The backup is not complete.")),
        ("The data in the backup is inconsistent: {0:answer}", TextKey("The data in the backup does not fit together.")),
        ("The backup has no database.", TextKey("The backup has no database.")),
        ("The backup has no database (it does not say which schema version it has).", TextKey("The backup has no database.")),
        ("The backup holds a {0} database; MatMail uses PostgreSQL.", TextKey("The backup holds a {0} database. MatMail uses PostgreSQL.")),
        ("The backup holds the table “{0}”, which the database of schema version {1} does not have.", TextKey("The backup does not fit this version of MatMail.")),
        ("The backup has the format {0}; this version {1} reads up to {2}. It was made by a newer MatMail: update first.",
            TextKey("The backup is from a newer MatMail. Update MatMail first.")),
        ("The database in the backup is newer than this version {0} (migration {1} is unknown). Restore it with the version that made it, or a newer one.",
            TextKey("The backup is from a newer MatMail. Update MatMail first.")),
        ("The files in the backup have the layout {0}; this version {1} only knows up to {2}. Restore it with a newer version.",
            TextKey("The backup is from a newer MatMail. Update MatMail first.")),
    ];

    private const int Depth = 8;   // of a text in a text in a text: far more than anything writes

    private static readonly Template[] Templates = Pairs.Select(p => new Template(p.Stored, p.Key)).OrderByDescending(t => t.Weight).ToArray();

    /// <summary>All pairs, for the test that every sentence has a text and every text a translation.</summary>
    internal static IReadOnlyList<(string Stored, string Key)> All => Pairs;

    /// <summary>The stored sentence in the language of the page.</summary>
    public static string Show(string? stored, IStringLocalizer l) => string.IsNullOrEmpty(stored) ? string.Empty : Lines(stored, l, null);

    /// <summary>The technical reason that <see cref="Show"/> leaves out ("No such host is known"), for the details below it. Null when there is none.</summary>
    public static string? Answer(string? stored)
    {
        if (string.IsNullOrEmpty(stored))
        {
            return null;
        }

        var answers = new List<string>();
        Lines(stored, null, answers);
        return answers.Count == 0 ? null : string.Join("\n", answers.Distinct());
    }

    /// <summary>Both in one line, for a notice above the page: whoever tries a connection needs the reason, too.</summary>
    public static string ShowAll(string? stored, IStringLocalizer l) => Answer(stored) is { } answer ? $"{Show(stored, l).TrimEnd('.')} ({answer.TrimEnd('.')})." : Show(stored, l);

    /// <summary>Whether the list knows the whole sentence, not only a part of it.</summary>
    internal static bool Knows(string stored) => Array.Exists(Templates, t => t.Match(stored) is not null);

    /// <summary>A failed delivery has one line for each recipient.</summary>
    private static string Lines(string stored, IStringLocalizer? l, List<string>? answers)
        => string.Join('\n', stored.Split('\n').Select(line => Line(line.TrimEnd('\r'), l, answers, Depth)));

    private static string Line(string text, IStringLocalizer? l, List<string>? answers, int depth)
    {
        if (depth == 0 || text.Length == 0)
        {
            return text;
        }

        foreach (Template template in Templates)
        {
            if (template.Match(text) is not { } values)
            {
                continue;
            }

            for (int i = 0; i < values.Length; i++)
            {
                if (template.Kinds[i] == ValueKind.Text)
                {
                    values[i] = Line(values[i], l, answers, depth - 1);
                }
                else if (template.Kinds[i] == ValueKind.Answer)
                {
                    answers?.Add(values[i]);
                }
            }

            string shown = l?[template.Key].Value ?? template.Key;
            return values.Length == 0 ? shown : string.Format(shown, values);
        }

        return Parts(text, part => Line(part, l, answers, depth - 1));
    }

    /// <summary>What a run writes one after the other: "imap.example.com: … (2 new messages; more follow in the next run)", "Info (already there), Sales".</summary>
    private static string Parts(string text, Func<string, string> line)
    {
        int open = text.EndsWith(')') ? Opening(text) : -1;
        if (open > 0)
        {
            return $"{line(text[..open])} ({line(text[(open + 2)..^1])})";
        }

        foreach (string separator in new[] { "; ", ", " })
        {
            if (text.Contains(separator, StringComparison.Ordinal))
            {
                return string.Join(separator, text.Split(separator).Select(line));
            }
        }

        // The name of an account or an address before what happened to it.
        int colon = text.IndexOf(": ", StringComparison.Ordinal);
        return colon < 0 ? text : text[..(colon + 2)] + line(text[(colon + 2)..]);
    }

    /// <summary>Where the last part in round brackets starts (at the space before it); -1 when the text does not end with one.</summary>
    private static int Opening(string text)
    {
        int open = 0;
        for (int i = text.Length - 1; i > 0; i--)
        {
            open += text[i] switch { ')' => 1, '(' => -1, _ => 0 };
            if (open == 0)
            {
                return text[i - 1] == ' ' ? i - 1 : -1;
            }
        }

        return -1;
    }

    private enum ValueKind
    {
        Value,
        Text,
        Answer,
    }

    [GeneratedRegex(@"\{(\d)(?::(text|answer))?\}")]
    private static partial Regex Placeholder();

    /// <summary>One stored sentence as a pattern: anchored on both sides, so that quotes and brackets in a value stay part of the value.</summary>
    private sealed class Template
    {
        private readonly string _start;
        private readonly string _end;
        private readonly string[] _literals;
        private Regex? _pattern;   // made when a sentence begins and ends like this one: most of the list is never asked

        public Template(string stored, string key)
        {
            Key = key;
            _literals = Literals(stored);
            _start = _literals[0];
            _end = _literals[^1];
            Weight = _literals.Sum(p => p.Length);
            Kinds = Placeholder().Matches(stored).Select(m => m.Groups[2].Value switch { "text" => ValueKind.Text, "answer" => ValueKind.Answer, _ => ValueKind.Value }).ToArray();
        }

        public string Key { get; }

        /// <summary>How much of the sentence is fixed: the more, the earlier it is tried.</summary>
        public int Weight { get; }

        public ValueKind[] Kinds { get; }

        /// <summary>The values of the placeholders, in the order of their numbers; null when it is another sentence.</summary>
        public string[]? Match(string text)
        {
            if (Kinds.Length == 0)
            {
                return string.Equals(text, _start, StringComparison.Ordinal) ? [] : null;
            }

            // Nearly every sentence is another one: this costs nothing.
            if (text.Length < Weight || !text.StartsWith(_start, StringComparison.Ordinal) || !text.EndsWith(_end, StringComparison.Ordinal))
            {
                return null;
            }

            _pattern ??= Pattern();
            Match match = _pattern.Match(text);
            return match.Success ? match.Groups.Values.Skip(1).Select(g => g.Value).ToArray() : null;
        }

        /// <summary>A value ends at the next fixed part; only one at the beginning takes as much as it can, because it may have brackets of its own.</summary>
        private Regex Pattern()
        {
            string values = string.Join("(.*?)", _literals.Skip(1).Select(Regex.Escape));
            return new Regex("^" + Regex.Escape(_start) + (_start.Length == 0 ? "(.*)" : "(.*?)") + values + "$", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);
        }

        private static string[] Literals(string stored)
        {
            var literals = new List<string>();
            int from = 0;
            foreach (Match hole in Placeholder().Matches(stored))
            {
                literals.Add(stored[from..hole.Index]);
                from = hole.Index + hole.Length;
            }

            literals.Add(stored[from..]);
            return literals.ToArray();
        }
    }
}
