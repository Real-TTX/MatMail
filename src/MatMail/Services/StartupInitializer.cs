using MatMail.Data;
using MatMail.Versioning;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace MatMail.Services;

/// <summary>Work that happens once at start-up: bring the database up to date and, if asked, create the first administrator.</summary>
public static class StartupInitializer
{
    /// <summary>
    /// Applies the migrations. PostgreSQL may still be starting (a first start initialises its data directory first) and may not
    /// have the database yet, so the server is waited for and the database created quietly first; what then still fails is retried.
    /// </summary>
    public static async Task MigrateDatabaseAsync(IServiceProvider services, ILogger logger)
    {
        using (IServiceScope scope = services.CreateScope())
        {
            string? connectionString = scope.ServiceProvider.GetRequiredService<MatMailDbContext>().Database.GetConnectionString();
            await EnsureDatabaseExistsAsync(connectionString, logger);
        }

        const int maxAttempts = 20;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using IServiceScope scope = services.CreateScope();
                scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
                var db = scope.ServiceProvider.GetRequiredService<MatMailDbContext>();
                logger.LogInformation("Applying database migrations (attempt {Attempt}/{Max}).", attempt, maxAttempts);

                // Old data may be used by a newer program, never the other way round.
                VersionGuard.EnsureNotNewer(await db.Database.GetAppliedMigrationsAsync(), db.Database.GetMigrations(), dataVersion: 1, knownDataVersion: DataMigrations.Latest);
                await db.Database.MigrateAsync();
                await RecordVersionsAsync(db, AppInfo.DataDir, logger);
                logger.LogInformation("Database is up to date.");
                return;
            }
            catch (IncompatibleVersionException)
            {
                throw;   // retrying does not make a newer database older
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                logger.LogWarning("Migration attempt {Attempt}/{Max} failed: {Message}", attempt, maxAttempts, ex.Message);
                await Task.Delay(TimeSpan.FromSeconds(3));
            }
        }
    }

    /// <summary>
    /// After the schema is current: the id of this installation, the files of the data volume brought to the layout this version expects
    /// (the steps of <see cref="DataMigrations"/>), and the versions noted down, so that a backup and a restore know what they deal with.
    /// </summary>
    internal static async Task RecordVersionsAsync(MatMailDbContext db, string dataDir, ILogger logger)
    {
        await SystemSettings.GetOrCreateInstallationIdAsync(db);
        int dataVersion = await SystemSettings.GetDataVersionAsync(db);
        VersionGuard.EnsureNotNewer([], [], dataVersion, DataMigrations.Latest);

        if (dataVersion < DataMigrations.Latest)
        {
            await using var transaction = await db.Database.BeginTransactionAsync();
            await db.Database.OpenConnectionAsync();
            var context = new DataMigrationContext
            {
                DataDir = dataDir,
                Connection = (NpgsqlConnection)db.Database.GetDbConnection(),
                Transaction = (NpgsqlTransaction)transaction.GetDbTransaction(),
                Logger = logger,
            };
            dataVersion = await DataMigrations.RunAsync(dataVersion, context);
            await SystemSettings.SetAsync(db, SystemSettings.DataVersion, dataVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
            await transaction.CommitAsync();
        }
        else
        {
            await SystemSettings.SetAsync(db, SystemSettings.DataVersion, dataVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        await SystemSettings.SetAsync(db, SystemSettings.AppVersion, AppInfo.Version);
    }

    /// <summary>
    /// Waits until the PostgreSQL server answers and creates the database when the server has none of that name: a fresh container
    /// only has "postgres", so the stack needs neither a health check nor <c>POSTGRES_DB</c>. EF Core would manage both as well, but
    /// logs an error for every failed probe, which looks like a failure on every first start. Anything else that goes wrong here (no
    /// right to create databases, no access to the maintenance database, a server that stays away) is left to the migration, which
    /// decides as before. Never throws.
    /// </summary>
    /// <param name="maxWait">How long a server that is not there yet is waited for (default: 90 seconds).</param>
    public static async Task EnsureDatabaseExistsAsync(string? connectionString, ILogger logger, TimeSpan? maxWait = null)
    {
        DateTime giveUp = DateTime.UtcNow + (maxWait ?? TimeSpan.FromSeconds(90));
        bool announced = false;
        while (true)
        {
            try
            {
                var builder = new NpgsqlConnectionStringBuilder(connectionString);
                string? name = builder.Database;
                if (string.IsNullOrWhiteSpace(name))
                {
                    return;
                }

                string host = $"{builder.Host}:{builder.Port}";
                builder.Database = "postgres";
                builder.Pooling = false;
                try
                {
                    await CreateDatabaseWhenMissingAsync(builder.ConnectionString, name, logger);
                    return;
                }
                catch (Exception ex) when (IsServerNotReady(ex) && DateTime.UtcNow < giveUp)
                {
                    if (!announced)
                    {
                        logger.LogInformation("Waiting for PostgreSQL at {Host} …", host);
                        announced = true;
                    }

                    await Task.Delay(TimeSpan.FromSeconds(1));
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Could not check whether the database exists ({Reason}); the migration decides.", ex.GetType().Name);
                return;
            }
        }
    }

    private static async Task CreateDatabaseWhenMissingAsync(string maintenanceConnectionString, string name, ILogger logger)
    {
        await using var connection = new NpgsqlConnection(maintenanceConnectionString);
        await connection.OpenAsync();

        await using var exists = new NpgsqlCommand("SELECT 1 FROM pg_database WHERE datname = @name", connection);
        exists.Parameters.AddWithValue("name", name);
        if (await exists.ExecuteScalarAsync() is not null)
        {
            return;
        }

        // An identifier cannot be a parameter: it is quoted.
        await using var create = new NpgsqlCommand($"CREATE DATABASE \"{name.Replace("\"", "\"\"")}\"", connection);
        await create.ExecuteNonQueryAsync();
        logger.LogInformation("Created the database '{Database}'.", name);
    }

    /// <summary>Connection refused, host not known yet, "the database system is starting up", timeouts: it may work in a moment.</summary>
    internal static bool IsServerNotReady(Exception ex) => ex is NpgsqlException { IsTransient: true } || ex is TimeoutException;

    /// <summary>
    /// Unattended installation: with MATMAIL_ADMIN_USER and MATMAIL_ADMIN_PASSWORD set (and no user yet) the first tenant and
    /// administrator are created without the setup page: MATMAIL_ADMIN_USER is the e-mail address of the account, or a username.
    /// MATMAIL_TENANT and MATMAIL_ADMIN_NAME are optional.
    /// </summary>
    public static async Task SeedAdministratorFromEnvironmentAsync(IServiceProvider services, ILogger logger)
    {
        string? user = Environment.GetEnvironmentVariable("MATMAIL_ADMIN_USER");
        string? password = Environment.GetEnvironmentVariable("MATMAIL_ADMIN_PASSWORD");
        if (string.IsNullOrWhiteSpace(user) || string.IsNullOrEmpty(password))
        {
            return;
        }

        using IServiceScope scope = services.CreateScope();
        scope.ServiceProvider.GetRequiredService<CurrentUser>().RunAsSystem();
        var signIn = scope.ServiceProvider.GetRequiredService<SignInService>();
        if (await signIn.AnyUsersExistAsync())
        {
            return;
        }

        var setup = scope.ServiceProvider.GetRequiredService<SetupService>();
        (_, string? error) = await setup.CreateFirstAdministratorAsync(
            Environment.GetEnvironmentVariable("MATMAIL_TENANT") ?? "Home",
            Environment.GetEnvironmentVariable("MATMAIL_ADMIN_NAME") ?? user,
            user,
            createMailbox: false,
            password);

        if (error is null)
        {
            logger.LogInformation("Created the first administrator '{User}' from the environment.", user);
        }
        else
        {
            logger.LogError("The administrator from the environment could not be created: {Error}", error);
        }
    }
}

/// <summary>
/// Creates the first tenant and its administrator (setup page and unattended start), everything in one transaction: a refused first try leaves an
/// empty database, so that the second one works.
/// </summary>
public sealed class SetupService(MatMailDbContext db, CurrentUser current, AccountNames names, MailboxService mailboxes, UserService users, SetupState state)
{
    /// <param name="email">What the administrator signs in with: an e-mail address. The unattended start also takes a username.</param>
    /// <param name="createMailbox">Registers the domain of the address and creates the mailbox.</param>
    /// <returns>The id of the administrator, or an error text (English source string) when nothing was created.</returns>
    public async Task<(long? UserId, string? Error)> CreateFirstAdministratorAsync(
        string companyName, string displayName, string email, bool createMailbox, string password)
    {
        await using IDbContextTransaction? own = await names.BeginAsync();   // nor does anybody else set up at the same time
        if (await db.Users.IgnoreQueryFilters().AnyAsync())
        {
            return (null, "The installation is already set up.");
        }

        // Nobody is signed in yet: the very first administrator is created on behalf of the system.
        current.RunAsSystem();
        (long? userId, string? error) = await CreateAsync(companyName, displayName, email, createMailbox, password);
        if (userId is null)
        {
            db.ChangeTracker.Clear();
            return (null, error);
        }

        if (own is not null)
        {
            await own.CommitAsync();
        }

        state.HasUsers = true;
        return (userId, null);
    }

    private async Task<(long? UserId, string? Error)> CreateAsync(string companyName, string displayName, string email, bool createMailbox, string password)
    {
        (Tenant? tenant, string? tenantError) = await TenantService.AddAsync(db, mailboxes, companyName, null);
        if (tenant is null)
        {
            return (null, tenantError);
        }

        if (createMailbox && MailAddresses.TrySplit(email, out _, out string domain))
        {
            db.Domains.Add(DomainService.New(tenant.Id, domain, confirmed: true));
            await db.SaveChangesAsync();
        }

        (string? address, string? username) = AccountNames.Split(email);
        (User? user, string? error) = await users.CreateAsync(
            new UserInput
            {
                Email = address,
                Username = username,
                EmailIsConfirmed = true,
                DisplayName = displayName,
                Password = password,
                IsSystemAdmin = true,
                RoleIds = new[] { await TenantService.AdministratorRoleIdAsync(db, tenant.Id) },
                CreateMailbox = createMailbox,
            },
            tenant.Id);
        return (user?.Id, error);
    }
}
