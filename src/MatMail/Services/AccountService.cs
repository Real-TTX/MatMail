using System.Security.Cryptography;
using System.Text.Json;
using MatMail.Data;
using MatPlatform;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>What feeds the placeholders of signatures.</summary>
public sealed record AccountDetails(
    string? Salutation, string? Title, string? FirstName, string? LastName, string? JobTitle, string? Department, string? Phone, string? Mobile, string? Fax);

/// <summary>What the pages of the own account show.</summary>
/// <param name="EmailConfirmed">The address proves who the person is (see <see cref="AccountNames"/>), not only: it signs them in.</param>
/// <param name="PendingEmail">The address whose link is still open. It is the current one while only its confirmation is missing.</param>
/// <param name="DirectoryName">The directory that signs the person in, else null.</param>
/// <param name="IdentityEnabled">The sign-in through MatIdentity is on here.</param>
/// <param name="Connected">The account is connected with a person of MatIdentity.</param>
/// <param name="HomeCompany">The name of the tenant the account belongs to.</param>
public sealed record AccountView(
    long Id, string DisplayName, string? Email, bool EmailConfirmed, string? PendingEmail, string? Username, string? ContactEmail,
    bool HasPassword, string? DirectoryName, bool IdentityEnabled, bool Connected, string HomeCompany, AccountDetails Details)
{
    /// <summary>
    /// With another address the mail programs of the person need the new one: there is a mailbox at home they can open, and the address of now is none of their
    /// own mailbox. (That one signs in whatever the address of the account is.)
    /// </summary>
    public bool MailProgramsUseEmail { get; init; }

    /// <summary>There is a password to ask for, here or in the directory. Without one MatIdentity is the only way in.</summary>
    public bool SignsInWithPassword => HasPassword || DirectoryName is not null;
}

/// <summary>What the appearance form edits. A value nobody knows counts as the default.</summary>
public sealed class AppearanceInput
{
    public string Mode { get; set; } = "system";
    public string Accent { get; set; } = "default";

    /// <summary>One of <see cref="AccountService.Cultures"/>; empty = what the browser asks for.</summary>
    public string Culture { get; set; } = string.Empty;
    public string TextSize { get; set; } = "normal";
    public string Density { get; set; } = "comfortable";
    public string? TimeZone { get; set; }
    public bool ShowPreviews { get; set; } = true;
    public string ReadingPane { get; set; } = "off";
    public bool ConversationView { get; set; }
}

public enum EmailRequestStatus
{
    /// <summary>It is the address of the account already, and confirmed.</summary>
    Unchanged,

    /// <summary>The person signs in with it from now on.</summary>
    Changed,

    /// <summary>It counts when the link that was sent to it is opened.</summary>
    LinkSent,
    Refused,
}

/// <param name="Error">Why it was refused (a key).</param>
public sealed record EmailRequest(EmailRequestStatus Status, string? Error = null);

/// <summary>One place the person is signed in.</summary>
public sealed record SessionRow(Guid Token, string? UserAgent, string? IpAddress, DateTime LastSeenDate, DateTime CreateDate);

/// <summary>
/// The own account of whoever is signed in, from whichever tenant they work in: the account is a row of their home, and the context of another
/// tenant refuses to write it. So everything happens in a scope of its own that acts as the person at home. Errors come back as English source strings.
/// <para>
/// The address of the account is what somebody else must not get hold of. Another one asks for the password (and the code) first, and counts only
/// when a link was opened that was sent to it – in a session of the person who asked, once, within a day – unless it is the address of their own mailbox.
/// </para>
/// </summary>
public sealed class AccountService(
    IServiceScopeFactory scopes,
    CurrentUser current,
    SystemMail mail,
    WebAddress webAddress,
    TryLimiter tries,
    SessionCache cache,
    ActivityLogger log,
    IDataProtectionProvider protection,
    TimeProvider time,
    IStringLocalizer<SharedResource> l,
    MatPlatformSettings? platform = null)
{
    public const string EmailFromDirectory = "The e-mail address comes from the directory.";
    public const string TooManyLinks = "You have asked for many links. Try again later.";
    public const string SignsInAlready = "You can sign in with this address already.";
    public const string OnlyAnAdministrator = "Only an administrator can give you this address.";
    public const string LinkInvalid = "This link is no longer valid. Send a new one.";
    public const string NoPasswordHere = "You have no password here yet. An administrator can give you one.";
    private const string OutOfDate = "The page is out of date. Reload it and try again.";

    /// <summary>The languages the pages speak.</summary>
    public static readonly IReadOnlyList<string> Cultures = ["de-DE", "en-US"];

    public static readonly TimeSpan LinkLifetime = TimeSpan.FromHours(24);
    private const int LinksPerHour = 5;

    private readonly ITimeLimitedDataProtector _links = protection.CreateProtector("MatMail.AccountEmail.v1").ToTimeLimitedDataProtector();

    /// <summary>What a link says: who asked for which address, and what the address of the account was then.</summary>
    /// <param name="Id">Tells two links apart that say the same.</param>
    private sealed record EmailLink(Guid Id, long UserId, string Address, string? Before);

    /// <summary>The account at home: a scope of its own that acts as the person in the tenant the account belongs to.</summary>
    private sealed class Home(IServiceScope scope, long userId, long tenantId) : IDisposable
    {
        public long UserId => userId;
        public long TenantId => tenantId;
        public MatMailDbContext Db { get; } = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
        public AccountNames Names { get; } = scope.ServiceProvider.GetRequiredService<AccountNames>();

        public T Service<T>() where T : notnull => scope.ServiceProvider.GetRequiredService<T>();

        public Task<User> ReadAsync(CancellationToken cancel) => Db.Users.AsNoTracking().SingleAsync(u => u.Id == userId, cancel);

        /// <summary>The person as they are now, to be changed.</summary>
        public Task<User> LoadAsync(CancellationToken cancel)
        {
            Db.ChangeTracker.Clear();
            return Db.Users.SingleAsync(u => u.Id == userId, cancel);
        }

        public async Task<IDbContextTransaction> LockNamesAsync(CancellationToken cancel) => (await Names.BeginAsync(cancel))!;   // nobody else has this scope

        public async Task<bool> IsProvenAsync(User user, CancellationToken cancel)
            => user.Email is not null && (user.EmailConfirmedDate is not null || await Names.IsProvenByMailboxAsync(userId, user.Email, cancel));

        public Task<bool> IsOwnMailboxAsync(string address, CancellationToken cancel) => Names.IsOwnMailboxAddressAsync(userId, tenantId, address, cancel);

        public Task<bool> OpensMailboxAsync(CancellationToken cancel)
            => Db.Mailboxes.AnyAsync(m => m.IsActive && (m.OwnerUserId == userId || Db.MailboxPermissions.Any(p => p.MailboxId == m.Id && p.UserId == userId)), cancel);

        public void Dispose() => scope.Dispose();
    }

    private async Task<Home> GoHomeAsync(CancellationToken cancel)
    {
        long userId = current.UserId ?? throw new InvalidOperationException("Nobody is signed in");
        IServiceScope scope = scopes.CreateScope();
        try
        {
            long tenantId = await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Users.IgnoreQueryFilters()
                .Where(u => u.Id == userId).Select(u => u.TenantId).SingleAsync(cancel);
            scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAs(userId, tenantId, displayName: current.DisplayName);
            return new Home(scope, userId, tenantId);
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    /// <summary>Changes the row of the person; the open pages show it with the next request.</summary>
    private async Task ChangeAsync(Action<User> change, CancellationToken cancel)
    {
        using Home home = await GoHomeAsync(cancel);
        change(await home.LoadAsync(cancel));
        await home.Db.SaveChangesAsync(cancel);
        cache.InvalidateUser(home.UserId);
    }

    // ---- profile, look, language -----------------------------------------------------------------------------------------------------------

    public async Task<AccountView> GetAsync(CancellationToken cancel = default)
    {
        using Home home = await GoHomeAsync(cancel);
        User user = await home.ReadAsync(cancel);
        string company = await home.Db.Tenants.Where(t => t.Id == home.TenantId).Select(t => t.Name).SingleAsync(cancel);
        string? directory = user.DirectoryId is null
            ? null
            : await home.Db.DirectoryConnections.Where(d => d.Id == user.DirectoryId).Select(d => d.Name).FirstOrDefaultAsync(cancel);
        bool confirmed = await home.IsProvenAsync(user, cancel);

        return new AccountView(
            user.Id, user.DisplayName, user.Email, confirmed, confirmed && user.PendingEmail == user.Email ? null : user.PendingEmail, user.Username, user.ContactEmail,
            user.HasPassword, directory, platform?.IdentityEnabled ?? false, user.ExternalSubject is not null, company,
            new AccountDetails(user.Salutation, user.Title, user.FirstName, user.LastName, user.JobTitle, user.Department, user.Phone, user.Mobile, user.Fax))
        {
            MailProgramsUseEmail = user.Email is not null && !await home.IsOwnMailboxAsync(user.Email, cancel) && await home.OpensMailboxAsync(cancel),
        };
    }

    /// <summary>Saves the name and the details. <see cref="UserService.FieldOf"/> says which field an error belongs to.</summary>
    public async Task<string?> SaveProfileAsync(string displayName, string? contactEmail, AccountDetails details, CancellationToken cancel = default)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return UserService.NameMissing;
        }

        if (displayName.Trim().Length > UserService.NameLength)
        {
            return UserService.NameTooLong;
        }

        using Home home = await GoHomeAsync(cancel);
        User user = await home.LoadAsync(cancel);
        string? contact = Clean(contactEmail);
        if (contact is not null && contact != user.ContactEmail && !MailAddresses.IsValid(contact))
        {
            return UserService.ContactInvalid;
        }

        user.DisplayName = displayName.Trim();
        user.ContactEmail = contact;
        user.Salutation = Clean(details.Salutation);
        user.Title = Clean(details.Title);
        user.FirstName = Clean(details.FirstName);
        user.LastName = Clean(details.LastName);
        user.JobTitle = Clean(details.JobTitle);
        user.Department = Clean(details.Department);
        user.Phone = Clean(details.Phone);
        user.Mobile = Clean(details.Mobile);
        user.Fax = Clean(details.Fax);
        if (await home.Names.SaveAsync(cancel) is { } error)
        {
            return error;
        }

        cache.InvalidateUser(user.Id);
        return null;
    }

    public Task SaveAppearanceAsync(AppearanceInput input, CancellationToken cancel = default) => ChangeAsync(user =>
    {
        user.ThemeMode = OneOf(ThemeService.Modes, input.Mode) ?? "system";
        user.ThemeAccent = ThemeService.NormalizeAccent(input.Accent) ?? "default";
        user.Culture = OneOf(Cultures, input.Culture);
        user.TextSize = OneOf(ThemeService.TextSizes, input.TextSize) ?? "normal";
        user.Density = OneOf(ThemeService.Densities, input.Density) ?? "comfortable";
        user.TimeZone = Fmt.IsKnownZone(input.TimeZone) && TimeZoneInfo.GetSystemTimeZones().Any(zone => zone.Id == input.TimeZone) ? input.TimeZone : null;
        user.ShowPreviews = input.ShowPreviews;
        user.ReadingPane = input.ReadingPane is "right" or "below" ? input.ReadingPane : null;
        user.ConversationView = input.ConversationView;
    }, cancel);

    public Task SaveThemeModeAsync(string mode, CancellationToken cancel = default) => ChangeAsync(user => user.ThemeMode = OneOf(ThemeService.Modes, mode) ?? "system", cancel);

    public Task SaveLanguageAsync(string culture, CancellationToken cancel = default) => ChangeAsync(user => user.Culture = OneOf(Cultures, culture), cancel);

    // ---- password and sessions -------------------------------------------------------------------------------------------------------------

    /// <summary>A new password for whoever knows the old one; the other sessions end.</summary>
    public async Task<string?> ChangePasswordAsync(string oldPassword, string newPassword, Guid? keepSession, string? remoteIp, CancellationToken cancel = default)
    {
        string? error = SignInService.ValidatePasswordStrength(newPassword);
        if (error is not null)
        {
            return error;
        }

        using Home home = await GoHomeAsync(cancel);
        User user = await home.ReadAsync(cancel);
        error = user.DirectoryId is not null ? UserService.DirectoryPasswordMessage
            : !user.HasPassword ? NoPasswordHere
            : await home.Service<SignInService>().ConfirmPasswordAsync(user, oldPassword, remoteIp);
        return error ?? await home.Service<UserService>().ChangePasswordAsync(user.Id, newPassword, keepSession);
    }

    /// <summary>Everywhere the person is signed in, the last used one first.</summary>
    public async Task<IReadOnlyList<SessionRow>> ListSessionsAsync(CancellationToken cancel = default)
    {
        using Home home = await GoHomeAsync(cancel);
        DateTime now = time.GetUtcNow().UtcDateTime;
        return await home.Db.UserSessions.AsNoTracking()
            .Where(s => s.UserId == home.UserId && s.ExpiresDate > now)
            .OrderByDescending(s => s.LastSeenDate)
            .Select(s => new SessionRow(s.Token, s.UserAgent, s.IpAddress, s.LastSeenDate, s.CreateDate))
            .ToListAsync(cancel);
    }

    /// <summary>Ends one of the person's own sessions; false: it is none of theirs.</summary>
    public async Task<bool> EndSessionAsync(Guid token, CancellationToken cancel = default)
    {
        using Home home = await GoHomeAsync(cancel);
        if (!await home.Db.UserSessions.AnyAsync(s => s.Token == token && s.UserId == home.UserId, cancel))
        {
            return false;
        }

        await home.Service<SignInService>().RevokeAsync(token);
        return true;
    }

    /// <summary>Ends all sessions of the person except one.</summary>
    public async Task EndOtherSessionsAsync(Guid keep, CancellationToken cancel = default)
    {
        using Home home = await GoHomeAsync(cancel);
        await home.Db.UserSessions.Where(s => s.UserId == home.UserId && s.Token != keep).ExecuteDeleteAsync(cancel);
        cache.InvalidateUser(home.UserId);
    }

    // ---- the address of the account --------------------------------------------------------------------------------------------------------

    /// <summary>An address to offer to somebody who wants another one: that of the own mailbox, else the contact address. Null: nothing better than now.</summary>
    public async Task<string?> SuggestEmailAsync(CancellationToken cancel = default)
    {
        using Home home = await GoHomeAsync(cancel);
        User user = await home.ReadAsync(cancel);
        List<string> own = await home.Db.MailboxAliases.AsNoTracking()
            .Where(a => a.Mailbox!.OwnerUserId == home.UserId && a.Mailbox.Type == MailboxType.Personal && !a.Address.StartsWith(MailAddresses.CatchAllPrefix))
            .OrderByDescending(a => a.Mailbox!.IsActive).ThenByDescending(a => a.IsPrimary).ThenBy(a => a.Id)
            .Select(a => a.Address)
            .ToListAsync(cancel);
        string contact = AccountNames.Normalize(user.ContactEmail);
        string? better = own.FirstOrDefault() ?? (MailAddresses.IsValid(contact) ? contact : null);
        return better == user.Email || own.Contains(user.Email ?? string.Empty) ? null : better;
    }

    /// <summary>
    /// The person wants to sign in with this address, or to confirm the one they have. What it takes stands above (<see cref="AccountService"/>).
    /// Whether the address belongs to somebody else is said only after the password, and only a few times an hour.
    /// </summary>
    public async Task<EmailRequest> RequestEmailAsync(string email, Reauthentication proof, CancellationToken cancel = default)
    {
        string address = AccountNames.Normalize(email);
        if (!MailAddresses.IsValid(address))
        {
            return Refused(AccountNames.EmailInvalid);
        }

        using Home home = await GoHomeAsync(cancel);
        User user = await home.ReadAsync(cancel);
        bool onlyConfirms = address == user.Email;
        if (onlyConfirms && await home.IsProvenAsync(user, cancel))
        {
            return new EmailRequest(EmailRequestStatus.Unchanged);
        }

        string? error = !onlyConfirms && user.DirectoryId is not null ? EmailFromDirectory
            : !tries.Allow("e-mail link", user.Id, LinksPerHour, TimeSpan.FromHours(1)) ? TooManyLinks
            : onlyConfirms ? null   // the link goes to the address the account has: whoever opens it has shown enough
            : await home.Service<TwoFactorService>().ConfirmIdentityAsync(user.Id, proof, cancel);
        return error is null ? await TakeOrAskAsync(home, user.Email, address, cancel) : Refused(error);
    }

    /// <param name="before">The address the account had when the person proved who they are.</param>
    private async Task<EmailRequest> TakeOrAskAsync(Home home, string? before, string address, CancellationToken cancel)
    {
        await using IDbContextTransaction transaction = await home.LockNamesAsync(cancel);
        User user = await home.LoadAsync(cancel);
        string? error = user.Email != before ? OutOfDate : await CheckAsync(home, user, address, cancel);
        if (error is not null)
        {
            return Refused(error);
        }

        if (address != user.Email && await home.IsOwnMailboxAsync(address, cancel))
        {
            bool proven = await home.Names.IsProvenByMailboxAsync(user.Id, address, cancel);
            error = await TakeAsync(home, transaction, user, address, proven);
            return error is null ? new EmailRequest(EmailRequestStatus.Changed) : Refused(error);
        }

        await transaction.RollbackAsync(cancel);   // nothing was written, and nobody has to wait for the other mail server

        // The request opens when a server has taken the link. One that nobody got changes nothing: a request from before, or from another tab, stays open.
        if (!await SendLinkAsync(user, address))
        {
            return Refused(await NotSentAsync(home, cancel));
        }

        int opened = await home.Db.Users.Where(u => u.Id == user.Id && u.Email == before).ExecuteUpdateAsync(set => set.SetProperty(u => u.PendingEmail, address));
        return opened == 1 ? new EmailRequest(EmailRequestStatus.LinkSent) : Refused(OutOfDate);
    }

    /// <summary>Why nobody got the link: a platform administrator reads what to do, everybody else whom to tell.</summary>
    private async Task<string> NotSentAsync(Home home, CancellationToken cancel)
        => !current.IsSystemAdmin ? SystemMail.LinkNotSent
            : await home.Service<SystemMailSetting>().ChosenAsync(cancel) is null ? SystemMail.LinkNeedsAccount
            : SystemMail.LinkAccountFails;

    /// <summary>The address a link is about, to be shown before somebody confirms it; null: it is not good, or not for whoever is signed in.</summary>
    public async Task<string?> AddressOfLinkAsync(string? token, CancellationToken cancel = default)
    {
        if (Open(token) is not { } link || link.UserId != current.UserId)
        {
            return null;
        }

        using Home home = await GoHomeAsync(cancel);
        return await IsOpenAsync(home, await home.ReadAsync(cancel), link, cancel) ? link.Address : null;
    }

    /// <summary>The link has done what it says already: it was opened twice, or the button pressed twice. Null: it has not.</summary>
    public async Task<string?> AddressTakenByLinkAsync(string? token, CancellationToken cancel = default)
    {
        if (Open(token) is not { } link || link.UserId != current.UserId)
        {
            return null;
        }

        AccountView me = await GetAsync(cancel);
        return me.EmailConfirmed && me.Email == link.Address ? link.Address : null;
    }

    /// <summary>
    /// The link was opened and the person said yes: the address counts from now on. Only in a session of the person who asked, so that nobody gets
    /// an account by sending somebody a link, and only while the request is open.
    /// </summary>
    public async Task<string?> ConfirmEmailAsync(string? token, CancellationToken cancel = default)
    {
        if (Open(token) is not { } link || link.UserId != current.UserId)
        {
            return LinkInvalid;
        }

        using Home home = await GoHomeAsync(cancel);
        await using IDbContextTransaction transaction = await home.LockNamesAsync(cancel);
        User user = await home.LoadAsync(cancel);

        // The request closes with the first use. The link itself is remembered as well: the same request may be made again within the day.
        return await IsOpenAsync(home, user, link, cancel) && tries.Allow($"link {link.Id}", user.Id, 1, LinkLifetime)
            && await TakeAsync(home, transaction, user, link.Address, proven: true) is null
                ? null
                : LinkInvalid;
    }

    /// <summary>The person does not want the other address any more; links that are out stop working.</summary>
    public Task CancelEmailAsync(CancellationToken cancel = default) => ChangeAsync(user => user.PendingEmail = null, cancel);

    /// <summary>Why the person cannot have the address, also not by a link; null: nothing speaks against it.</summary>
    private static async Task<string?> CheckAsync(Home home, User user, string address, CancellationToken cancel)
    {
        bool another = address != user.Email;
        if (another && await home.Db.MailboxAliases.IgnoreQueryFilters().AnyAsync(
                a => a.Address == address && a.Mailbox!.Type == MailboxType.Personal && a.Mailbox.OwnerUserId == user.Id && a.Mailbox.TenantId != user.TenantId, cancel))
        {
            return SignsInAlready;
        }

        string? error = await home.Names.CheckEmailAsync(address, user.Id, user.TenantId, cancel);
        if (error is not null || !another || await home.IsOwnMailboxAsync(address, cancel))
        {
            return error;
        }

        // Mail to an address of the own company may end with somebody else there: a link would prove nothing.
        string domain = MailAddresses.DomainOf(address);
        return await home.Db.Domains.AnyAsync(d => d.Name == domain && d.VerifiedDate != null, cancel) ? OnlyAnAdministrator : null;
    }

    /// <summary>Whether what the link says is still so: the person waits for it, has the same address as then, and may have the new one.</summary>
    private static async Task<bool> IsOpenAsync(Home home, User user, EmailLink link, CancellationToken cancel)
        => user.PendingEmail == link.Address
           && user.Email == link.Before
           && (user.DirectoryId is null || user.Email == link.Address)
           && await CheckAsync(home, user, link.Address, cancel) is null;

    /// <summary>
    /// Gives the account the address, commits, and tells whom it concerns. Without the token of the request: whoever closes the browser now must neither
    /// lose a link that is used up nor keep the old address from being told.
    /// </summary>
    private async Task<string?> TakeAsync(Home home, IDbContextTransaction transaction, User user, string address, bool proven)
    {
        string nameBefore = user.AccountName;
        string? provenBefore = user.Email != address && await home.IsProvenAsync(user, CancellationToken.None) ? user.Email : null;
        bool another = user.Email != address;

        user.SetEmail(address, proven ? time.GetUtcNow().UtcDateTime : null);
        user.PendingEmail = null;
        if (user.Username == user.Email && user.DirectoryId is null)
        {
            user.Username = null;   // the own address is no second name
        }

        string? error = await home.Names.SaveAsync();
        if (error is not null)
        {
            return error;
        }

        await transaction.CommitAsync();
        cache.InvalidateUser(user.Id);
        if (another)
        {
            await log.InfoAsync(ActivityCategory.Auth, $"'{nameBefore}' signs in with {address} from now on.", tenantId: user.TenantId, userId: user.Id);
        }

        if (provenBefore is not null)
        {
            await TellOldAddressAsync(home, provenBefore, address);
        }

        return null;
    }

    /// <summary>Whoever reads the old address learns of it: that is the person if somebody else has changed it.</summary>
    private async Task TellOldAddressAsync(Home home, string oldAddress, string newAddress)
    {
        string subject = l["Your e-mail for signing in was changed"].Value;
        string text = string.Format(l["You sign in to MatMail with {0} now. If this was not you, tell your administrator."].Value, newAddress);
        if (await home.IsOwnMailboxAsync(oldAddress, CancellationToken.None))
        {
            await mail.DeliverAsync(home.UserId, subject, text);
        }
        else
        {
            await mail.SendOutAsync(oldAddress, subject, text);
        }
    }

    // ---- links -----------------------------------------------------------------------------------------------------------------------------

    private async Task<bool> SendLinkAsync(User user, string address)
    {
        string secret = _links.Protect(JsonSerializer.Serialize(new EmailLink(Guid.NewGuid(), user.Id, address, user.Email)), time.GetUtcNow() + LinkLifetime);
        string here = await webAddress.ForLinksAsync();
        string text = string.Format(
            l["Somebody wants to sign in to MatMail at {0} with this address. Confirm it with this link (valid for 24 hours): {1}"].Value,
            new Uri(here).Authority, $"{here}/Account/ConfirmEmail?token={secret}");
        return await mail.SendOutAsync(address, l["Confirm your e-mail address"].Value, text + "\n\n" + l["If this was not you, there is nothing to do."].Value);
    }

    /// <summary>What a link says; null: MatMail did not write it, or it is too old.</summary>
    private EmailLink? Open(string? token)
    {
        try
        {
            return string.IsNullOrEmpty(token) ? null : JsonSerializer.Deserialize<EmailLink>(_links.Unprotect(token));
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        {
            return null;
        }
    }

    private static EmailRequest Refused(string error) => new(EmailRequestStatus.Refused, error);

    private static string? OneOf(IEnumerable<string> known, string? value) => known.Contains(value) ? value : null;

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
