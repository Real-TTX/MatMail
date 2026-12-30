using MatMail.Backup;
using MatMail.Configuration;
using MatMail.Data;
using MatMail.Directories;
using MatMail.MailServer.Outbound;
using MatMail.Messaging;
using MatMail.Push;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace MatMail.Services;

public static class ServiceRegistration
{
    /// <summary>
    /// Everything the application needs apart from the web pipeline: database, sign-in, tenants/users/mailboxes and the mail core.
    /// Shared by the real start-up (<c>Program.cs</c>) and by the tests, so both run the same wiring.
    /// </summary>
    public static IServiceCollection AddMatMailServices(this IServiceCollection services, AppConfig config)
    {
        services.AddSingleton(config);
        services.AddDbContext<MatMailDbContext>(options => options.UseNpgsql(config.Database.ConnectionString));

        services.AddHttpContextAccessor();
        services.AddHttpClient();
        services.TryAddSingleton(TimeProvider.System);
        services.AddSingleton<PasswordHasher<User>>();
        services.AddSingleton<SecretProtector>();
        services.AddSingleton<TwoFactorTicket>();
        services.AddSingleton<SessionCache>();
        services.AddSingleton<SetupState>();
        services.AddSingleton<ActivityLogger>();
        services.AddSingleton<TransferLog>();
        services.AddSingleton<Fmt>();
        services.AddSingleton<BrandingService>();

        services.AddScoped<CurrentUser>();
        services.AddScoped<ThemeService>();
        services.AddScoped<AccountNames>();
        services.AddScoped<DomainService>();
        services.AddScoped<SystemMail>();
        services.AddScoped<SystemMailSetting>();
        services.TryAddSingleton<IMxResolver, DnsMxResolver>();   // SystemMail sends without the worker of the queue
        services.AddSingleton<TryLimiter>();
        services.AddSingleton<WebAddress>();
        services.AddScoped<AccountService>();
        services.AddScoped<TwoFactorPolicy>();
        services.AddScoped<AppPasswordService>();
        services.AddScoped<AppDeviceRevocation>();
        services.AddSingleton<DirectoryPasswordCache>();
        services.AddSingleton<DirectoryAttemptLimiter>();
        services.AddSingleton<IDirectoryClientFactory, LdapDirectoryClientFactory>();
        services.AddScoped<DirectoryService>();
        services.AddScoped<DirectoryProvisioner>();
        services.AddScoped<SignInService>();
        services.AddScoped<TwoFactorService>();
        services.AddScoped<SessionCookieEvents>();
        services.AddScoped<TenantService>();
        services.AddScoped<UserService>();
        services.AddScoped<MembershipService>();
        services.AddSingleton<InvitationNotice>();
        services.AddScoped<MailboxAccessService>();
        services.AddScoped<PeopleService>();
        services.AddScoped<KeptPassword>();
        services.AddScoped<MailboxService>();
        services.AddScoped<SetupService>();
        services.AddScoped<ExternalSignInService>();
        services.AddScoped<NewPeopleService>();
        services.AddScoped<IdentitySessionService>();
        services.AddSingleton<EndedIdentitySessions>();
        services.AddScoped<MatMail.Platform.MailIdentityUsers>();   // also IMatIdentityUsers (AddMatIdentitySignIn); the pages link a pending account with it
        services.AddScoped<InstanceOverviewService>();
        services.AddScoped<PlatformListService>();
        services.AddScoped<DashboardService>();
        services.AddScoped<LogListService>();
        services.AddScoped<PlatformAdminService>();
        services.AddSingleton<ServerName>();

        services.AddMessaging();
        services.AddPushNotifications();
        services.AddBackups();
        return services;
    }
}
