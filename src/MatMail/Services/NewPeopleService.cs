using System.Globalization;
using System.Text.Json;
using MatMail.Data;
using MatMail.Versioning;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Options;

namespace MatMail.Services;

/// <summary>How it stands with MatIdentity.</summary>
public enum IdentityState
{
    /// <summary>There is no address of MatIdentity.</summary>
    Off,

    /// <summary>There is one, but MatIdentity would refuse MatMail: the secret is not set.</summary>
    NoSecret,

    /// <summary>Everything is set, but no MatIdentity answers there.</summary>
    Silent,

    Connected,
}

public enum PlacementKind
{
    /// <summary>The person belongs into this tenant.</summary>
    Company,

    /// <summary>Tenants have invited the person: they choose.</summary>
    Invitations,

    /// <summary>Tenants have invited the person, but the address belongs to the domain of another one: that one has to add them first.</summary>
    ElsewhereFirst,

    /// <summary>Nobody has a place for them.</summary>
    Nowhere,
}

/// <summary>Where a new person of MatIdentity goes.</summary>
/// <param name="Invitations">The invitations to choose from, newest first; for <see cref="PlacementKind.Company"/> the one of that tenant, if it has invited the person: it gives the roles.</param>
public sealed record Placement(PlacementKind Kind, long TenantId = 0, IReadOnlyList<InvitationOffer>? Invitations = null)
{
    /// <summary>What the person reads who has no place.</summary>
    public ExternalRefusal Refusal => Kind switch
    {
        PlacementKind.ElsewhereFirst => ExternalRefusal.ElsewhereFirst,
        PlacementKind.Nowhere => ExternalRefusal.NoCompany,
        _ => ExternalRefusal.None,
    };
}

/// <summary>A tenant new people can go to.</summary>
public sealed record NewPeopleCompany(long Id, string Name);

/// <summary>A domain whose people could join its tenant by themselves.</summary>
/// <param name="Released">They do.</param>
public sealed record NewPeopleDomain(long Id, string Name, long CompanyId, string CompanyName, bool Confirmed, bool Released);

/// <summary>What the platform page about MatIdentity shows.</summary>
/// <param name="CompanyId">Where new people without a released domain and without an invitation go now; null: nowhere, they are turned away.</param>
/// <param name="Nobody">That was decided. Null without this is a decision still to make: there are several tenants, or the chosen one is gone.</param>
/// <param name="Connected">How many people are connected with MatIdentity.</param>
public sealed record NewPeopleView(
    IReadOnlyList<NewPeopleCompany> Companies, long? CompanyId, bool Nobody, IReadOnlyList<NewPeopleDomain> Domains, int Connected, int People)
{
    /// <summary>There are several tenants and nobody has decided, or the chosen one is gone: new people are turned away now.</summary>
    public bool NeedsChoice => CompanyId is null && !Nobody;
}

/// <summary>
/// Where somebody goes who comes from MatIdentity for the first time: into the tenant that has released the domain of their address, else to the
/// invitations they have, else into the tenant a platform administrator has chosen (or the only one there is), else nowhere. An address that
/// belongs to somebody or to another tenant is never placed: the check is the one of every new account (<see cref="AccountNames.CheckEmailAsync"/>).
/// </summary>
public sealed class NewPeopleService(
    MatMailDbContext db, AccountNames names, DomainService domains, CurrentUser current, SessionCache cache, ActivityLogger log,
    IOptionsMonitor<OpenIdConnectOptions>? identity = null, MatPlatformSettings? platform = null)
{
    /// <summary>The value of the setting for "nobody comes in without an invitation".</summary>
    private const string Nobody = "0";

    private static readonly TimeSpan AnswerTime = TimeSpan.FromSeconds(3);

    public async Task<Placement> PlaceAsync(string confirmedEmail, CancellationToken cancel = default)
    {
        string address = AccountNames.Normalize(confirmedEmail);
        string domain = MailAddresses.DomainOf(address);
        List<TenantInvitation> invited = await MembershipService.OpenInvitationsAsync(db, [address], [], cancel);

        long? released = await db.Domains.IgnoreQueryFilters()
            .Where(d => d.Name == domain && d.TakesNewPeople && d.IsActive && d.VerifiedDate != null && db.Tenants.Any(t => t.Id == d.TenantId && t.IsActive))
            .Select(d => (long?)d.TenantId).FirstOrDefaultAsync(cancel);
        if (released is long home && await MayHaveAsync(home))
        {
            return new Placement(PlacementKind.Company, home, await MembershipService.DescribeAsync(db, invited.FindAll(i => i.TenantId == home), cancel));
        }

        var offers = new List<TenantInvitation>();
        foreach (TenantInvitation invitation in invited)
        {
            if (await MayHaveAsync(invitation.TenantId))
            {
                offers.Add(invitation);
            }
        }

        if (offers.Count > 0)
        {
            return new Placement(PlacementKind.Invitations, 0, await MembershipService.DescribeAsync(db, offers, cancel));
        }

        if (await DefaultAsync(cancel) is long tenantId && await MayHaveAsync(tenantId))
        {
            return new Placement(PlacementKind.Company, tenantId);
        }

        // Whoever was invited must not read that they need an invitation.
        long[] companies = invited.Select(i => i.TenantId).ToArray();
        bool elsewhereFirst = companies.Length > 0
            && await db.Domains.IgnoreQueryFilters().AnyAsync(d => d.Name == domain && d.VerifiedDate != null && !companies.Contains(d.TenantId), cancel);
        return new Placement(elsewhereFirst ? PlacementKind.ElsewhereFirst : PlacementKind.Nowhere);

        async Task<bool> MayHaveAsync(long tenantId) => await names.CheckEmailAsync(address, null, tenantId, cancel) is null;
    }

    /// <summary>
    /// The tenant for everybody else. Without a decision it is the only one, and only while there is exactly one: with a second one nobody can tell
    /// any more whose people they are. A chosen tenant that was deleted or switched off is "nobody" and not the next best.
    /// </summary>
    private async Task<long?> DefaultAsync(CancellationToken cancel)
    {
        string? chosen = await SystemSettings.GetAsync(db, SystemSettings.NewPeopleTenant, cancel);
        var tenants = await db.Tenants.AsNoTracking().OrderBy(t => t.Id).Select(t => new { t.Id, t.IsActive }).ToListAsync(cancel);
        if (chosen is null)
        {
            return tenants.Count == 1 && tenants[0].IsActive ? tenants[0].Id : null;
        }

        return long.TryParse(chosen, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && tenants.Exists(t => t.Id == id && t.IsActive) ? id : null;
    }

    // ---- the page of the platform administrators -------------------------------------------------------------------------------------------

    public async Task<NewPeopleView?> GetAsync(CancellationToken cancel = default)
    {
        if (!current.IsSystemAdmin)
        {
            return null;
        }

        List<NewPeopleCompany> companies = await db.Tenants.AsNoTracking().Where(t => t.IsActive).OrderBy(t => t.Name).Select(t => new NewPeopleCompany(t.Id, t.Name)).ToListAsync(cancel);
        List<NewPeopleDomain> shown = await (
            from d in db.Domains.IgnoreQueryFilters().AsNoTracking()
            join t in db.Tenants on d.TenantId equals t.Id
            where d.IsActive && t.IsActive
            orderby t.Name, d.Name
            select new NewPeopleDomain(d.Id, d.Name, t.Id, t.Name, d.VerifiedDate != null, d.TakesNewPeople)).ToListAsync(cancel);
        return new NewPeopleView(
            companies,
            await DefaultAsync(cancel),
            await SystemSettings.GetAsync(db, SystemSettings.NewPeopleTenant, cancel) == Nobody,
            shown,
            await db.Users.IgnoreQueryFilters().CountAsync(u => u.ExternalSubject != null, cancel),
            await db.Users.IgnoreQueryFilters().CountAsync(cancel));
    }

    /// <summary>
    /// Saves where new people go. Returns what is wrong (a key) or null. Releasing a domain confirms it as well: whoever says that its people belong to
    /// the tenant says that the domain does.
    /// </summary>
    /// <param name="tenantId">For everybody without a released domain and without an invitation; ignored with <paramref name="nobody"/>.</param>
    /// <param name="domainIds">The released domains, all of them: one that is missing is no longer released.</param>
    public async Task<string?> SaveAsync(long? tenantId, bool nobody, IReadOnlyCollection<long> domainIds, CancellationToken cancel = default)
    {
        if (!current.IsSystemAdmin)
        {
            return UserService.OnlyPlatform;
        }

        if (!nobody && (tenantId is not long wanted || !await db.Tenants.AnyAsync(t => t.Id == wanted && t.IsActive, cancel)))
        {
            return MembershipService.CannotBeOpened;
        }

        await using (IDbContextTransaction? own = await names.BeginAsync(cancel))
        {
            await SystemSettings.SetAsync(db, SystemSettings.NewPeopleTenant, nobody ? Nobody : tenantId!.Value.ToString(CultureInfo.InvariantCulture), cancel);
            await domains.ReleaseAsync(domainIds, cancel);
            if (own is not null)
            {
                await own.CommitAsync(cancel);
            }
        }

        cache.Clear();   // a domain that was confirmed with this proves who somebody is, and so which invitations are theirs
        await log.InfoAsync(ActivityCategory.System, "Where new people of MatIdentity go was changed", userId: current.UserId);
        return null;
    }

    /// <summary>How it stands with MatIdentity now. It is asked: when nobody answers there, this takes three seconds.</summary>
    public async Task<IdentityState> StateAsync(CancellationToken cancel = default)
        => platform is not { IdentityEnabled: true } ? IdentityState.Off
            : platform.ClientSecret is null ? IdentityState.NoSecret
            : await AnswersAsync(cancel) ? IdentityState.Connected : IdentityState.Silent;

    /// <summary>Whether MatIdentity answers now. False as well when it is not configured, and when something else answers there: a web page is no sign-in.</summary>
    public async Task<bool> AnswersAsync(CancellationToken cancel = default)
    {
        // The client of the sign-in itself: it knows the address of MatIdentity inside a cluster, if there is one.
        OpenIdConnectOptions? options = identity?.Get(MatIdentitySignIn.Scheme);
        if (options?.Backchannel is not { } client || string.IsNullOrEmpty(options.MetadataAddress))
        {
            return false;
        }

        using var time = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        time.CancelAfter(AnswerTime);
        try
        {
            using HttpResponseMessage response = await client.GetAsync(options.MetadataAddress, time.Token);
            if (!response.IsSuccessStatusCode)
            {
                return false;
            }

            using JsonDocument about = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(time.Token));
            return about.RootElement.ValueKind == JsonValueKind.Object && about.RootElement.TryGetProperty("authorization_endpoint", out _);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException || (ex is OperationCanceledException && !cancel.IsCancellationRequested))
        {
            return false;
        }
    }
}
