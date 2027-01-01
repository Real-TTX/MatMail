using System.Globalization;
using MatMail;
using MatMail.Api;
using MatMail.Backup;
using MatMail.Configuration;
using MatMail.Controls;
using MatMail.Data;
using MatMail.Directories;
using MatMail.MailServer.Imap;
using MatMail.MailServer.Smtp;
using MatMail.MailSync;
using MatMail.Messaging;
using MatMail.Platform;
using MatMail.Push;
using MatMail.Services;
using MatPlatform;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Localization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.ModelBinding.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;
using Microsoft.Extensions.Options;

// Container health check: `dotnet MatMail.dll --healthcheck`.
if (args.Contains("--healthcheck"))
{
    return await HealthCheck.RunAsync();
}

// ---------------------------------------------------------------------------------------------
// Data directory (config, keys, certificates) and configuration
// ---------------------------------------------------------------------------------------------
string dataDir = AppConfigLoader.ResolveDataDir();
foreach (string sub in new[] { "config", "keys", "certs", "tmp" })
{
    Directory.CreateDirectory(Path.Combine(dataDir, sub));
}

AppConfig config = AppConfigLoader.Load(dataDir);
AppInfo.DataDir = dataDir;

using ILoggerFactory bootstrapLogging = LoggerFactory.Create(b => b.AddConsole());

// ---------------------------------------------------------------------------------------------
// Backup and restore come first, while nothing else uses the database and the data volume: the command line (--backup, --restore),
// a restore that the web interface asked for before it stopped, or one from the environment into an empty installation.
// ---------------------------------------------------------------------------------------------
StartupOutcome startup = await RestoreStartup.RunAsync(args, config, dataDir, bootstrapLogging.CreateLogger("Restore"));
if (startup.ExitCode is int exitCode)
{
    return exitCode;
}

if (startup.Restored)
{
    config = AppConfigLoader.Load(dataDir);   // the settings file of the backup (apart from how this server is deployed)
}

var builder = WebApplication.CreateBuilder(args);
var certificates = new CertificateProvider(config, dataDir, bootstrapLogging.CreateLogger("Certificates"));

// ---------------------------------------------------------------------------------------------
// Web server (Kestrel): one port for the web interface, plain HTTP (a reverse proxy terminates TLS)
// ---------------------------------------------------------------------------------------------
builder.WebHost.ConfigureMatMailWebServer(config);

// ---------------------------------------------------------------------------------------------
// Services
// ---------------------------------------------------------------------------------------------
builder.Services.AddSingleton(certificates);
builder.Services.AddMatMailServices(config);
builder.Services.AddSingleton<Toolkit>();   // the icon sprites of the pages (wwwroot/matui)
builder.Services.AddScoped<ShellMenus>();   // the menus of the shell
builder.Services.AddScoped<ShellCompanies>();   // the companies in it
builder.Services.AddMailSync();
builder.Services.AddImapServer();
builder.Services.AddSmtpServer();
builder.Services.AddHostedService<MaintenanceService>();
builder.Services.AddHostedService<AttachmentNamesService>();
builder.Services.AddHostedService<PushNotifier>();
builder.Services.AddHostedService<BackupScheduler>();
builder.Services.AddHostedService<DirectorySyncService>();

// The Mat platform contract (MatDesign docs/PLATFORM.md): /api, /api/health, /api/state, /api/configure, /api/actions, with MAT_API_KEY and the optional
// MATIDENTITY_* variables. The package MatPlatform (a copy in MatPlatform/) serves the endpoints; MailPlatform describes MatMail and supplies the values.
// Without MATIDENTITY_AUTHORITY nothing about the sign-in changes.
MatPlatformSettings platform = builder.AddMatPlatform<MailPlatform>(
    MailPlatform.Describe,
    options =>
    {
        options.DefaultLanguage = config.Display.Culture.StartsWith("de", StringComparison.OrdinalIgnoreCase) ? "de" : "en";

        // What MatIdentity said about people outlives a restart, and whoever runs the platform sees what MatMail is connected with.
        options.DataDirectory = dataDir;
        options.ConnectionsAccess = http => Task.FromResult(http.User.HasClaim(AppClaims.SystemAdmin, "1"));
    });

builder.Services.AddDataProtection()
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDir, "keys")))
    .SetApplicationName("MatMail");

builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-TOKEN";
    options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;   // like the session cookie: Secure whenever the page came over HTTPS
});

builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
    .AddCookie(options =>
    {
        options.Cookie.Name = "MatMail.Session";
        options.Cookie.HttpOnly = true;
        options.Cookie.SameSite = SameSiteMode.Lax;
        options.Cookie.IsEssential = true;
        options.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
        options.LoginPath = "/Account/Login";
        options.LogoutPath = "/Account/Logout";
        options.AccessDeniedPath = "/Account/AccessDenied";
        options.SlidingExpiration = true;
        options.ExpireTimeSpan = SignInService.SessionLifetime;
        options.EventsType = typeof(SessionCookieEvents);
    })
    // Sign-in through MatIdentity, only when MATIDENTITY_AUTHORITY is set: the person gets MatMail's own session (MailIdentityUsers).
    .AddMatIdentitySignIn<MailIdentityUsers>(platform, options =>
    {
        options.CookieScheme = CookieAuthenticationDefaults.AuthenticationScheme;
        options.LoginPath = "/Account/Login";
        options.AccessDeniedPath = "/Account/AccessDenied";
    })
    // MatMail on a computer or a phone signs in in the browser and gets a key of its own; it is good for /api/apps/v1 only (AppsApi).
    .AddMatDeviceSignIn<AppDeviceStore>(options =>
    {
        options.AppName = "MatMail";
        options.PagePath = "/Account/Devices";
        options.Clients["matmail-desktop"] = "MatMail Desktop";
        options.Clients["matmail-ios"] = "MatMail iOS";
        options.Clients["matmail-android"] = "MatMail Android";
        options.PublicUrl = _ => platform.AppPublicUrl;
    });

// After MatIdentity: the code of the second factor (no session without it), the choice between invitations, or why somebody does not come in.
builder.Services.PostConfigure<OpenIdConnectOptions>(MatIdentitySignIn.Scheme, MailIdentityUsers.Wrap);

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(Permissions.SystemAdminPolicy, policy => policy.RequireClaim(AppClaims.SystemAdmin, "1"));
    foreach (string permission in Permissions.All)
    {
        options.AddPolicy(permission, policy => policy.RequireAssertion(context =>
            context.User.HasClaim(AppClaims.SystemAdmin, "1") || context.User.HasClaim(AppClaims.Permission, permission)));
    }

    options.FallbackPolicy = new AuthorizationPolicyBuilder().RequireAuthenticatedUser().Build();
});

// Localization: the resource keys are the English source strings, so untranslated text still reads in English.
builder.Services.AddLocalization(options => options.ResourcesPath = "Resources");
builder.Services.AddRazorPages(options =>
    {
        options.Conventions.AllowAnonymousToPage("/Error");
        options.Conventions.AllowAnonymousToPage("/Account/Login");
        options.Conventions.AllowAnonymousToPage("/Account/TwoFactor");
        options.Conventions.AllowAnonymousToPage("/Account/Join");
        options.Conventions.AllowAnonymousToPage("/Account/Logout");
        options.Conventions.AllowAnonymousToPage("/Account/Setup");
        options.Conventions.AllowAnonymousToPage("/Account/AccessDenied");
        options.Conventions.AllowAnonymousToPage("/Account/Language");

        // One line per admin area: who may open it.
        options.Conventions.AuthorizeFolder("/Platform", Permissions.SystemAdminPolicy);
        options.Conventions.AuthorizeFolder("/Admin/Users", Permissions.UsersManage);
        options.Conventions.AuthorizeFolder("/Admin/Roles", Permissions.RolesManage);
        options.Conventions.AuthorizeFolder("/Admin/Domains", Permissions.DomainsManage);
        options.Conventions.AuthorizeFolder("/Admin/Mailboxes", Permissions.MailboxesManage);
        options.Conventions.AuthorizeFolder("/Admin/Accounts", Permissions.AccountsManage);
        options.Conventions.AuthorizeFolder("/Admin/Signatures", Permissions.SignaturesManage);
        options.Conventions.AuthorizeFolder("/Admin/Templates", Permissions.SignaturesManage);
        options.Conventions.AuthorizeFolder("/Admin/Relay", Permissions.RelayManage);
        options.Conventions.AuthorizeFolder("/Admin/Queue", Permissions.QueueManage);
        options.Conventions.AuthorizeFolder("/Admin/Logs", Permissions.LogsView);
        options.Conventions.AuthorizeFolder("/Admin/Transfers", Permissions.LogsView);
        options.Conventions.AuthorizeFolder("/Admin/Unassigned", Permissions.UnassignedManage);
        options.Conventions.AuthorizeFolder("/Admin/Branding", Permissions.BrandingManage);
        options.Conventions.AuthorizeFolder("/Admin/Security", Permissions.SecurityManage);
        options.Conventions.AuthorizeFolder("/Admin/Directories", Permissions.DirectoriesManage);
        options.Conventions.AuthorizePage("/Mail/Index", Permissions.MailUse);
        options.Conventions.AuthorizeFolder("/Account/Rules", Permissions.MailUse);
    })
    .AddViewLocalization()
    .AddDataAnnotationsLocalization(options => options.DataAnnotationLocalizerProvider = (_, factory) => factory.Create(typeof(SharedResource)));

// Non-nullable reference types would get an implicit [Required] with a framework message that never reaches our resources;
// the page models do their own (localized) checks.
builder.Services.Configure<MvcOptions>(options => options.SuppressImplicitRequiredAttributeForNonNullableReferenceTypes = true);

// The sentences of the framework for a value that does not fit its field; an empty one only fails where a number is asked for.
builder.Services.AddOptions<MvcOptions>().Configure<IStringLocalizer<SharedResource>>((options, l) =>
{
    DefaultModelBindingMessageProvider texts = options.ModelBindingMessageProvider;
    texts.SetValueMustNotBeNullAccessor(_ => l["Enter a number."]);
    texts.SetValueMustBeANumberAccessor(_ => l["Enter a number."]);
    texts.SetNonPropertyValueMustBeANumberAccessor(() => l["Enter a number."]);
    texts.SetAttemptedValueIsInvalidAccessor((_, _) => l["This value is not valid."]);
    texts.SetNonPropertyAttemptedValueIsInvalidAccessor(_ => l["This value is not valid."]);
    texts.SetUnknownValueIsInvalidAccessor(_ => l["This value is not valid."]);
    texts.SetNonPropertyUnknownValueIsInvalidAccessor(() => l["This value is not valid."]);
    texts.SetValueIsInvalidAccessor(_ => l["This value is not valid."]);
});

builder.Services.Configure<RequestLocalizationOptions>(options =>
{
    var languages = new[] { new CultureInfo("en-US"), new CultureInfo("de-DE") };
    CultureInfo configured = languages.FirstOrDefault(c => string.Equals(c.Name, config.Display.Culture, StringComparison.OrdinalIgnoreCase)) ?? languages[0];

    // The neutral parents ("de", "en") are listed too: ASP.NET falls back from de-AT to de, but never from "de" to "de-DE".
    var supported = languages.Concat(languages.Select(c => c.Parent)).ToList();
    options.DefaultRequestCulture = new RequestCulture(configured);
    options.SupportedCultures = supported;
    options.SupportedUICultures = supported;

    // The user's saved language wins, then the cookie of the language switch, then the browser.
    options.RequestCultureProviders.Insert(0, new CookieRequestCultureProvider());
    options.RequestCultureProviders.Insert(0, new CustomRequestCultureProvider(context =>
    {
        string? culture = context.User.FindFirst(AppClaims.Culture)?.Value;
        return Task.FromResult(string.IsNullOrEmpty(culture) ? null : new ProviderCultureResult(culture));
    }));
});

// Behind a reverse proxy without a setting, like the other Mat apps: the real client address and the scheme come from X-Forwarded-*.
builder.Services.Configure<ForwardedHeadersOptions>(ProxyHeaders.Configure);

// ---------------------------------------------------------------------------------------------
// Pipeline
// ---------------------------------------------------------------------------------------------
WebApplication app = builder.Build();
ILogger startupLogger = app.Logger;
startupLogger.LogInformation("MatMail {Version} starting. Data directory: {DataDir}", AppInfo.Version, dataDir);

try
{
    await StartupInitializer.MigrateDatabaseAsync(app.Services, startupLogger);
}
catch (MatMail.Versioning.IncompatibleVersionException ex)
{
    // A database that a newer version upgraded: say so plainly instead of a stack trace, and do not start.
    startupLogger.LogCritical("{Message}", ex.Message);
    return 2;
}

await StartupInitializer.SeedAdministratorFromEnvironmentAsync(app.Services, startupLogger);

app.UseForwardedHeaders();

if (app.Environment.IsDevelopment())
{
    app.UseDeveloperExceptionPage();
}
else
{
    app.UseExceptionHandler("/Error");
}

// Errors get a readable page; re-execute keeps the original status code.
app.UseStatusCodePagesWithReExecute("/Error", "?code={0}");

app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();   // the anonymous endpoints of the platform (/api, /api/health) are rate limited
app.UseAuthentication();
app.UseRequestLocalization(app.Services.GetRequiredService<IOptions<RequestLocalizationOptions>>().Value);
app.UseMiddleware<SetupRedirectMiddleware>();
app.UseMiddleware<MustChangePasswordMiddleware>();
app.Use(MailApi.RequireOpenCompanyAsync);   // the mail client says which company its page shows: 409 when another one is open
app.UseMiddleware<TwoFactorSetupMiddleware>();
app.UseMiddleware<CompanyFormMiddleware>();   // a form of the administration that was opened while another company was open changes nothing
app.UseAuthorization();
app.UseMiddleware<PlatformHomeMiddleware>();   // whoever opens the platform leaves the company they were looking into
app.UseMiddleware<PlatformAdminAuditMiddleware>();   // what a platform administrator changes in another tenant goes into its log
app.UseMiddleware<ServerNameMiddleware>();   // while the server has no name of its own: the one a platform administrator opens it under

app.MapGet("/healthz", async (MatMailDbContext db, CancellationToken cancel) =>
{
    bool database = await db.Database.CanConnectAsync(cancel);
    return database
        ? Results.Ok(new { status = "ok", version = AppInfo.Version })
        : Results.Json(new { status = "database unavailable", version = AppInfo.Version }, statusCode: 503);
}).AllowAnonymous();

// The logo of a tenant (part of its sign-in page, so no sign-in needed). The address holds a token that changes with every upload.
app.MapGet("/brand/{token:guid}", async (Guid token, HttpContext http, BrandingService branding, CancellationToken cancel) =>
{
    (byte[] Bytes, string ContentType)? logo = await branding.FindLogoAsync(token, cancel);
    if (logo is null)
    {
        return Results.NotFound();
    }

    http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    http.Response.Headers.XContentTypeOptions = "nosniff";
    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; sandbox";
    return Results.Bytes(logo.Value.Bytes, logo.Value.ContentType);
}).AllowAnonymous();

// The accent colour of a tenant as the custom accent of the toolkit (<html data-accent="custom">). The colour is in the address, so the answer never changes.
app.MapGet("/brand/accent.css", (string? c, HttpContext http) =>
{
    string? color = BrandingService.NormalizeColor(c is null ? null : "#" + c.TrimStart('#'));
    if (color is null)
    {
        return Results.NotFound();
    }

    http.Response.Headers.CacheControl = "public, max-age=31536000, immutable";
    http.Response.Headers.XContentTypeOptions = "nosniff";
    return Results.Text($":root {{ --mat-custom-accent: {color}; --mat-custom-on-accent: {BrandingService.TextOn(color)}; }}\n", "text/css");
}).AllowAnonymous();

// The web app manifest. The link in the layouts asks with the cookies, so a signed-in person gets the name of their tenant and the
// colours of their theme; without a session it is the plain MatMail one.
app.MapGet("/manifest.webmanifest", async (HttpContext http, BrandingService branding, CurrentUser user, ThemeService themes, Microsoft.Extensions.Localization.IStringLocalizer<SharedResource> l, CancellationToken cancel) =>
{
    Brand brand = await branding.GetAsync(user.TenantId, cancel);
    string json = System.Text.Json.JsonSerializer.Serialize(PwaManifest.Build(brand.Name ?? "MatMail", l["Compose"].Value, themes.Resolve().Mode == "dark"));
    http.Response.Headers.CacheControl = "no-cache";
    return Results.Text(json, "application/manifest+json");
}).AllowAnonymous();

// A tenant's own address: /t/<name>. It is its sign-in page. Whoever is signed in already goes to its mail when they belong to it; a link never changes the
// tenant of a session, so the mail client asks first.
app.MapGet("/t/{slug}", async (string slug, HttpContext http, CurrentUser user, BrandingService branding, MembershipService members, Microsoft.Extensions.Localization.IStringLocalizer<SharedResource> l, CancellationToken cancel) =>
{
    if (!user.IsAuthenticated)
    {
        return Results.Redirect("/Account/Login?t=" + Uri.EscapeDataString(slug));
    }

    if ((await branding.FindBySlugAsync(slug, cancel))?.TenantId is long tenant)
    {
        if (user.TenantId == tenant || user.Companies.Any(c => c.Id == tenant))   // somebody of the platform may be in it without belonging to it
        {
            return Results.Redirect(user.Can(Permissions.MailUse) ? $"/Mail?company={tenant}" : "/Account/Companies");
        }

        if ((await members.ListOffersAsync()).Any(offer => offer.TenantId == tenant))
        {
            return Results.Redirect("/Account/Companies");   // they are invited: that page asks for the answer
        }
    }

    http.Notify(l[MembershipService.CannotBeOpened].Value, NoticeKind.Warn);
    return Results.Redirect("/");
}).AllowAnonymous();

// The pages of the whole installation moved from /Admin to /Platform: bookmarks and the links in older mails (a failed backup) still arrive.
foreach (string moved in new[] { "Tenants", "Settings", "Backup" })
{
    app.MapGet($"/Admin/{moved}/{{**rest}}", (HttpContext http, string? rest)
        => Results.Redirect($"/Platform/{moved}{(string.IsNullOrEmpty(rest) ? string.Empty : "/" + rest)}{http.Request.QueryString}", permanent: true));
}

app.MapRazorPages();
app.MapMailApi();
app.MapMatDeviceSignIn();
app.MapAppsApi();
app.MapMatPlatform();
await app.RunAsync();
return 0;

// Makes the Program class visible to the integration tests.
public partial class Program
{
}
