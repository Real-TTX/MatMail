using System.Globalization;
using MatMail.Configuration;
using MatMail.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace MatMail.Services;

/// <summary>
/// Tells somebody who has an account here already that a tenant has invited them: a message in their own mailbox. It has no link on purpose: people
/// should not learn to follow one out of a message that says somebody invites them. Whoever invites never learns of it, one way or the other.
/// </summary>
public sealed class InvitationNotice(IServiceScopeFactory scopes, TryLimiter tries, AppConfig config, IStringLocalizer<SharedResource> l, ActivityLogger log)
{
    private static readonly TimeSpan Pause = TimeSpan.FromDays(1);

    /// <summary>Finds the person the invitation is for and writes to them. Runs after the answer, in the background: nothing comes back and nothing is thrown.</summary>
    public async Task SendAsync(long invitationId, long? invitedBy)
    {
        try
        {
            await TellAsync(invitationId, invitedBy);
        }
        catch (Exception ex)
        {
            // Without a tenant: its administrators would read out of it that there is an account.
            await log.WarnAsync(ActivityCategory.System, "Somebody could not be told about an invitation", ex.GetType().Name);
        }
    }

    private async Task TellAsync(long invitationId, long? invitedBy)
    {
        using IServiceScope scope = scopes.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();

        TenantInvitation? invitation = await db.TenantInvitations.AsNoTracking().FirstOrDefaultAsync(i => i.Id == invitationId && i.State == InvitationState.Open);
        if (invitation is null || await scope.ServiceProvider.GetRequiredService<AccountNames>().FindProvenAsync(invitation.Identifier) is not long userId)
        {
            return;
        }

        var person = await db.Users.AsNoTracking().Where(u => u.Id == userId && u.IsActive && u.DirectoryDisabledDate == null)
            .Select(u => new { u.Culture, u.TimeZone }).FirstOrDefaultAsync();
        string? company = await db.Tenants.AsNoTracking().Where(t => t.Id == invitation.TenantId && t.IsActive).Select(t => t.Name).FirstOrDefaultAsync();

        // Once a day for the same person, also when the invitation is withdrawn and made again.
        if (person is null || company is null || !tries.Allow($"invitation-notice:{invitation.TenantId}", userId, 1, Pause))
        {
            return;
        }

        string? name = await db.Users.AsNoTracking().Where(u => u.Id == invitedBy).Select(u => u.DisplayName).FirstOrDefaultAsync();
        string inviter = SystemMail.Plain(string.IsNullOrWhiteSpace(name) ? company : name);
        CultureInfo culture = CultureOf(person.Culture);
        CultureInfo.CurrentCulture = CultureInfo.CurrentUICulture = culture;   // of this task only: it flows down, never back up
        string until = TimeZoneInfo.ConvertTimeFromUtc(invitation.ExpiresDate, ZoneOf(person.TimeZone)).ToString("d", culture);
        await scope.ServiceProvider.GetRequiredService<SystemMail>().DeliverAsync(
            userId,
            string.Format(culture, l["{0} has invited you"].Value, inviter),
            string.Format(
                culture, l["{0} has invited you to work in {1}. In MatMail, open “Companies and mailboxes” to accept or decline. The invitation is valid until {2}."].Value,
                inviter, SystemMail.Plain(company), until));
    }

    private CultureInfo CultureOf(string? chosen)
        => CultureInfo.GetCultures(CultureTypes.SpecificCultures).FirstOrDefault(c => c.Name == (string.IsNullOrWhiteSpace(chosen) ? config.Display.Culture : chosen))
           ?? CultureInfo.InvariantCulture;

    private TimeZoneInfo ZoneOf(string? chosen)
        => TimeZoneInfo.TryFindSystemTimeZoneById(string.IsNullOrWhiteSpace(chosen) ? config.Display.TimeZone : chosen, out TimeZoneInfo? zone) ? zone : TimeZoneInfo.Utc;
}
