# Several companies per person

Backlog item 13. Decided 2026-10-15, **built** (`MembershipService`, `SignInService`, `ShellCompanies`). This page says how it works and why; the traps for whoever changes it are in [CLAUDE.md](../CLAUDE.md).

> *Ein User ist einfach in mehreren Mandanten und hat ein Umschalter!*

A person keeps **one account** (one e-mail address, one password, one second factor, one profile) and can work in several companies. The web interface shows **one company at a time**; the switcher at the foot of the menu lists the ones a person belongs to. Mail programs (IMAP/SMTP) keep to the home company.

The code says *tenant*, the pages say *company*.

## The model

Two tables next to `User.TenantId`.

| Table | Meaning | Columns beyond the audit columns |
|---|---|---|
| `TenantMembership` (`ITenantEntity`) | The person belongs to this tenant **in addition** to their home tenant, as a *guest*. A row *is* an active membership; there is no state. | `TenantId` (the tenant that is joined), `UserId` (cascade); unique on (`TenantId`, `UserId`) |
| `TenantInvitation` (`ITenantEntity`) | An administrator of a tenant asks somebody to join. | `TenantId` (the inviting tenant), `Identifier` (the address, lower case), `RoleIds` (`long[]`, roles of that tenant to grant), `ExpiresDate`, `State` (`Open`, `Accepted`, `Declined`, `Revoked`), `ClosedDate`, `UserId` (who accepted; empty before). The inviter is `CreateUserId`. |

- **The home tenant stays `User.TenantId` and gets no row.** It is the tenant that manages the account: its names, its directory link, its password and its profile live there.
- **Roles of a membership are ordinary `UserRole` rows** of roles of that tenant.
- A **platform administrator** may enter every tenant without a membership (they are *foreign* there, a bar on every page says so) and may add **themselves** to one (`AddSelfAsync`). They then belong to it like everybody else. Their switcher lists the foreign ones below their own ("As platform administrator") while there are at most five in all (`ShellCompanies.ShownAtOnce`); with more it names the open one and leads to the list of the platform.

Rules that always hold (each has a test):

1. A user holds roles only of tenants they belong to (home or guest).
2. **The permissions of a session are the roles of the open tenant**, nothing else (platform administrators: everything). Admin in A and plain user in B means plain user in B.
3. **Mail programs are home only**: the roles, the mailboxes and the sending identities of IMAP and SMTP are those of the home tenant. App passwords belong to the user and open the home tenant only.
4. **There is no membership without the person's own doing.** It is made by accepting an invitation, or by a platform administrator for themselves.
5. **Ending a membership takes everything with it that the membership carried:** the roles of that tenant, the access to its mailboxes, the per-user rows of that tenant (personal signatures and templates, …), what forwards mail out of it, and other invitations to it that are still open. A new invitation starts from nothing; old access must not come back silently. The person's **personal mailbox in that tenant** stays (it belongs to the tenant, the mail is the tenant's) without an owner; whoever removes the guest may delete it instead.
6. **The open tenant of a session is checked every time the session is loaded** and is never trusted: a membership that is gone, a tenant that is switched off or deleted sends the session back to the home tenant (it is not signed out).

## The flows

### Invite (administrator of the tenant, permission `users.manage`)

*People and roles → People → Add person*: the e-mail address decides. A free one becomes a new account of this tenant; one that belongs to somebody already gets an invitation, with the roles to grant. The tab *Invitations* lists what was sent (open, accepted, declined, withdrawn, expired) and withdraws it.

- Only roles of the inviting tenant, and only roles whose permissions the inviter holds themselves. The built-in role for mail is preselected.
- **Nothing says whose address it is.** "Somebody has it" and "it is in a domain of another tenant" are the same answer, and how many addresses one person may look up is limited (`TryLimiter`). The one exception: a person who is already in this tenant, which the administrator can see anyway.
- The invitation is stored by the **address**, not by user id. Limits: 50 open invitations per tenant, 10 new ones per administrator and hour; inviting again renews the open one (roles, expiry). Validity 14 days. An invitation from before the e-mail accounts that names a username stays good.
- Somebody with an own mailbox at home gets a short **notice in it** (`InvitationNotice`, delivered inside the server, in their language): the name of the tenant and where to look, **without a link**, so that nobody learns to click one. The switcher and the account menu carry the number of open invitations.

### Which invitation is for whom

An invitation is for the person who has **proven** its address: a confirmed account address, or an own mailbox at home in a confirmed domain (`AccountNames.ProvenNamesAsync`). **Never an address somebody only typed**: anybody could read other people's invitations by entering their address. Whoever has not confirmed theirs reads that on the page and can do it there.

Somebody who is new and comes in through MatIdentity with an invited, confirmed address chooses on `/Account/Join` which company makes their account (it becomes their home); other invitations stay open and are accepted as a guest later.

### Accept, decline (the invited person)

*My account → Companies and mailboxes* (`/Account/Companies`): the company, who invited, which roles. *Accept* or *Decline*.

*Accept* is one POST and does everything in **one transaction in its own unrestricted scope** (the guard of the DbContext stays as it is): the invitation is still open, not expired, the tenant is active, the person is active and the address is still theirs, they are not in the tenant yet. Then: the membership, one `UserRole` per role that still exists (none left: the built-in one for mail), the invitation is closed, the sessions of the person are read again, a line in the activity log of the tenant. *Decline* only closes the invitation (the inviter sees "declined"). An invitation works once. Everything that can be wrong with one gets the same answer.

### Switch

- `SignInService.SwitchTenantAsync` is the only place that decides: a platform administrator into any tenant, everybody else into **their home tenant or an active tenant they are a guest of**.
- `LoadSnapshotAsync` resolves the open tenant (rule 6), loads **only the roles of that tenant**, and works out whether a second factor is needed (below). The snapshot also carries the companies of the person, so the shell needs no query of its own.
- After the switch the person stays in the same area when they may use it in the new company (`ShellCompanies.ReturnUrl`), else they land where they may be.
- **A link never switches.** `/Mail?company=<id>` of another own company shows a page that says so, with a button; `/t/<name>` leads a signed-in person there.
- The switch is logged **in the activity log of the tenant that is entered**, so its administrators can see when somebody came in.
- The look follows the tenant (logo, brand name, accent colour for those who made no choice of their own); its name stands in the switcher on every page.

### Leave, remove, delete

- **A guest leaves** (*Companies and mailboxes → Leave*) or **an administrator removes them** (page of the guest, with the choice for their personal mailbox in this tenant). Rule 5 applies; sessions that have the tenant open go home. The home tenant cannot be left.
- **The user is deleted:** memberships and roles go by cascade, personal mailboxes become owner-less, access goes by cascade.
- **The tenant is deleted:** its memberships and invitations go with it; the guests lose the tenant, nothing else.
- **A tenant is switched off:** nobody can enter it, sessions fall back to home. Whoever is at home in it cannot sign in, except platform administrators.

### Second factor

The policy of a tenant (`Tenant.TwoFactorMode`) and the flag of a role (`RequiresTwoFactor`) are evaluated **per tenant**: a person is bound to the second factor when the rules of their **home** tenant bind them (everywhere, it is their account), or when the rules of the **open** tenant bind them (while they work there, with the roles they hold there). A guest without one can still enter a tenant that demands it, and is held on `/Account/Security` there (`TwoFactorSetupMiddleware`). Whether IMAP and SMTP accept the account password follows the home tenant.

## What the tenant's administrators see and may do

- **The list of people** (*People and roles → People*) also shows the guests, tagged *Guest*, with a filter (`PeopleService`).
- A guest has a **reduced page** (`Admin/Users/Guest`): name, e-mail and username, their role *in this tenant*, their mailboxes here, whether two-factor authentication is on, *Remove from the company*. **No** profile, password, name, deactivation, deletion or reset: that belongs to the home tenant, and the page says so.
- **Nothing names the other tenants.** The administrators of B never read where a guest comes from or where else they work. The administrators of the home tenant only read *that* somebody works in other companies too, when they are about to delete the account. The person sees all of it on their own page.
- **Access to a mailbox** and its **owner** can be a guest, tagged. An owner who is neither at home nor a guest is refused. A guest has **no personal mailbox in the tenant until an administrator creates one**; shared mailboxes are the usual case (a consultant).

## Around the web client

- **Several windows:** the session has one company open for all of them. Every request of the client names the company its page shows; when another one is open the server answers 409, and the client says so in a bar and asks nothing more until the person decides (`mail-company.js`). Forms of the administration and of the mail rules carry their company as well (`CompanyFormMiddleware`).
- **Mail programs:** home tenant only.
- **Notifications:** mail that arrives in a mailbox of B reaches the person's devices whichever company is open, as long as they may use mail there; the text names the company for people with more than one, and a tap opens `/Mail?company=<id>#…`.
- **Offline outbox** (`mail-outbox.js`): every item belongs to a person **and a company**, and only those of the open one are sent.
- **`/t/<name>`** (the company's own sign-in page) starts the session in that company when the person belongs to it. Signing in with the address of a personal mailbox starts in the company of that mailbox.
- Unread counters of the other companies in the switcher: not there (they need reads across the boundary).

## The tenant boundary: where it is crossed

The global filter and the guard of `SaveChanges` stand as they were. Everything for a guest runs inside the open tenant, exactly as for a home user. What crosses on purpose is small, lives in a service and is tested for what it must refuse:

1. the companies of the current person and their mailboxes there (`CompaniesOfAsync`, `MailboxAccessService.ListMineAsync`), and for a platform administrator the names of the others (`OthersOfAsync`);
2. the invitations meant for the current person (the rule above);
3. accept, decline, leave, remove: unrestricted scope, a fixed set of rows, one transaction;
4. the switch and the resolution of the open tenant (rule 6);
5. who a guest is, for the administrators of the tenant (above);
6. names, which are unique on the whole server (`AccountNames`): the answer is "taken", never by whom.

New code that wants to cross the boundary has to be one of these or says why not. **The most likely mistakes are in the permissions** (rule 2 and 3) and in **leftovers after leaving** (rule 5); the tests start there: `TenantMembershipTests`, `CompanySwitchTests`, `CompanyRequestTests`, `PeopleTests`, `MailboxAccessTests`. A test over every entity that has a `UserId` and a `TenantId` fails when one is neither handled when a membership ends nor on an explicit list, so a new one cannot be forgotten.

Closed and expired invitations are deleted after 90 days (`MaintenanceService`).

## Not in this version

Mail programs for other companies than the home one; unread counters of other companies; creating the personal mailbox together with the invitation; pausing a membership; a person asking a company for access; moving somebody to another home company; an approval by an administrator of the home company.
