using System.Text;
using MatMail.Data;
using MatMail.Directories;
using MatMail.Services;
using MatMail.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace MatMail.Tests;

/// <summary>
/// The migration <c>AccountEmail</c> over an installation from before it: 43 accounts with every combination of login name, mailbox, contact
/// address, directory and other tenant that could go wrong. Who signed in before signs in afterwards.
/// </summary>
public class AccountEmailMigrationTests : IAsyncLifetime
{
    private const string Before = "20261021172027_AddIdentitySessionId";
    private const long A = 1, B = 2, Off = 3;

    private readonly FakeDirectory _directory = new();
    private readonly StringBuilder _sql = new();
    private readonly Dictionary<string, Person> _people = new();
    private TestHost _host = null!;
    private int _mailboxes;

    private sealed record Person(long Id, string Login, string? Contact);

    private sealed record Row(string? Email, bool Confirmed, string? Username, string? ContactEmail);

    public async Task InitializeAsync()
    {
        _host = await TestHost.CreateAsync(configureServices: s => s.AddSingleton<IDirectoryClientFactory>(_directory));
        await MigrateAsync(Before);
    }

    public async Task DisposeAsync() => await _host.DisposeAsync();

    [DbFact]
    public async Task Every_name_that_signed_in_before_signs_in_the_same_person_afterwards()
    {
        await BuildAsync(withPasswords: true);
        Dictionary<string, long?> before = await WhoSignedInAsync();
        Assert.Equal(43, _people.Count);
        Assert.Equal(IdOf("max: directory UPN"), before["max@corp.test"]);
        Assert.Equal(IdOf("sam: login of a guest mailbox"), before["sam@example.net"]);
        Assert.Equal(IdOf("tom: guest mailbox only"), before["tom@example.net"]);
        Assert.Equal(IdOf("gina: login = freds address"), before["fred@example.com"]);
        Assert.Equal(IdOf("jo: login = shared mailbox"), before["info@example.com"]);

        await MigrateAsync();

        // One name changes hands on purpose. The login of a directory of A is the address of a mailbox somebody has in B, and the domain is confirmed for B:
        // whoever typed it there sent the password of B to the directory of A. Now it means the owner of the mailbox.
        Assert.Equal(IdOf("mia: directory UPN = address of B"), before["boss@example.net"]);
        before["boss@example.net"] = IdOf("boss of B");

        foreach ((string name, long? person) in before.Where(n => !n.Key.StartsWith('*')))
        {
            foreach (SignInPurpose purpose in Enum.GetValues<SignInPurpose>())
            {
                SignInOutcome outcome = await _host.SignInAsync(name, PasswordOf(person ?? 0), purpose);
                SignInStatus expected = person is null ? SignInStatus.InvalidCredentials
                    : person == IdOf("cid: the tenant is switched off") ? SignInStatus.Disabled   // said only after the right password of this person
                    : SignInStatus.Success;
                Assert.True(expected == outcome.Status, $"{purpose}: '{name}' is {outcome.Status}, not {expected}.");
                Assert.Equal(expected == SignInStatus.Success ? person : null, outcome.User?.Id);
            }
        }
    }

    [DbFact]
    public async Task The_live_like_installation_ends_with_the_mailbox_address_and_the_old_name()
    {
        await BuildAsync();
        await MigrateAsync();

        Assert.Equal(new Row("anna@example.com", true, "anna", null), await RowAsync("anna"));
        Assert.Equal(new Row("ben@example.com", true, "ben", " Ben@Mail.example.net "), await RowAsync("ben"));
        Assert.Equal(new Row("carl@example.net", true, "carl", null), await RowAsync("carl"));
        Assert.True(await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().Where(u => u.Username == "carl").Select(u => u.IsSystemAdmin).SingleAsync()));

        // a login name that is the own address becomes the address; one of a directory stays, because the directory finds the person by it
        Assert.Equal(new Row("dora@example.com", true, null, null), await RowAsync("dora: login = own address"));
        Assert.Equal(new Row("max@example.com", true, "max@corp.test", null), await RowAsync("max: directory UPN"));
        // the own mailbox comes before a login name of elsewhere; without a mailbox the login name is the address, but not confirmed
        Assert.Equal(new Row("emil@example.com", true, "emil@private.test", null), await RowAsync("emil: login outside, own mailbox"));
        Assert.Equal(new Row("vince@outside.test", false, null, null), await RowAsync("vince: login outside"));
        // the active mailbox before the one that is switched off, the oldest of two; an address that was never stored in lower case is none
        Assert.Equal(new Row("zac@example.com", true, "zac", null), await RowAsync("zac: inactive first, active second"));
        Assert.Equal(new Row("zoe1@example.com", true, "zoe", null), await RowAsync("zoe: two mailboxes"));
        Assert.Equal(new Row(null, false, "ada", null), await RowAsync("ada: upper case address"));
        // a contact address signs nobody in and goes only when it says the same as the address or nothing at all
        Assert.Equal(new Row(null, false, "vera", "vince@outside.test"), await RowAsync("vera: contact = login of vince"));
        Assert.Equal(new Row("xaver@example.com", true, "xaver", null), await RowAsync("xaver: contact = own address, case"));
        Assert.Equal(new Row(null, false, "wanda", null), await RowAsync("wanda: contact blanks"));
    }

    [DbFact]
    public async Task An_address_two_accounts_could_claim_goes_to_neither()
    {
        await BuildAsync();
        await MigrateAsync();

        Assert.Equal(new Row(null, false, "fred", null), await RowAsync("fred: address is ginas login"));
        Assert.Equal(new Row(null, false, "fred@example.com", null), await RowAsync("gina: login = freds address"));
        Assert.Equal(new Row("office@example.com", true, "hans", null), await RowAsync("hans: like fred, second address"));
        Assert.Equal(new Row("ines@example.com", true, "hans@example.com", null), await RowAsync("ines: login = hans address"));
        Assert.Equal(new Row(null, false, "boss@example.net", null), await RowAsync("mia: directory UPN = address of B"));
        Assert.Equal(new Row(null, false, "boss", null), await RowAsync("boss of B"));

        // the address of a shared mailbox, of a mailbox of nobody, of a mailbox or a domain of another tenant
        Assert.Equal(new Row(null, false, "info@example.com", null), await RowAsync("jo: login = shared mailbox"));
        Assert.Equal(new Row(null, false, "ghost@example.com", null), await RowAsync("kai: login = mailbox without owner"));
        Assert.Equal(new Row(null, false, "sam@example.net", null), await RowAsync("sam: login of a guest mailbox"));
        Assert.Equal(new Row(null, false, "lea@example.net", null), await RowAsync("lea: login in domain of B"));
        Assert.Equal(new Row(null, false, "tom", null), await RowAsync("tom: guest mailbox only"));

        // nobody's address is anybody else's name
        List<User> users = await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().AsNoTracking().ToListAsync());
        string[] names = users.SelectMany(u => new[] { u.Email, u.Username }).OfType<string>().ToArray();
        Assert.Equal(43, users.Count);
        Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
    }

    [DbFact]
    public async Task The_domains_of_before_count_as_confirmed()
    {
        await BuildAsync();
        await MigrateAsync();

        List<Domain> domains = await _host.ReadAsync(db => db.Domains.IgnoreQueryFilters().AsNoTracking().ToListAsync());
        Assert.Equal(6, domains.Count);
        Assert.All(domains, domain => Assert.NotNull(domain.VerifiedDate));
        Assert.All(domains, domain => Assert.False(domain.TakesNewPeople));

        // one that comes later is not confirmed by itself
        await _host.WriteAsync(db =>
        {
            db.Domains.Add(new Domain { TenantId = A, Name = "later.test" });
            return Task.CompletedTask;
        });
        Assert.Null(await _host.ReadAsync(db => db.Domains.IgnoreQueryFilters().Where(d => d.Name == "later.test").Select(d => d.VerifiedDate).SingleAsync()));
    }

    [DbFact]
    public async Task An_empty_database_migrates()
    {
        await MigrateAsync();

        Assert.Equal(0, await _host.ReadAsync(db => db.Users.IgnoreQueryFilters().CountAsync()));
        Assert.False(await _host.ReadAsync(db => Task.FromResult(db.Database.HasPendingModelChanges())));   // model, snapshot and migration say the same

        // from now on an account has at least one name, whoever writes it
        var refused = await Assert.ThrowsAsync<PostgresException>(() => ExecuteAsync(
            Insert("Tenant", "\"Name\",\"IsActive\",\"TwoFactorMode\"", "'Home',true,'Optional'")
            + Insert("User", "\"TenantId\",\"DisplayName\",\"PasswordHash\",\"IsActive\",\"IsSystemAdmin\",\"MustChangePassword\",\"FailedLoginCount\"",
                "(SELECT max(\"Id\") FROM \"Tenant\"),'Nobody','',true,false,false,0")));
        Assert.Equal("CK_User_Name", refused.ConstraintName);
    }

    [DbFact]
    public async Task The_migration_can_be_undone()
    {
        await BuildAsync();
        await MigrateAsync();
        Dictionary<string, Row> there = await RowsAsync();

        await MigrateAsync(Before);

        List<(long Id, string Login, string? Contact)> back = await QueryAsync(
            "SELECT \"Id\", \"LoginName\", \"Email\" FROM \"User\"", r => (r.GetInt64(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2)));
        Assert.Equal(_people.Values.Select(p => (p.Id, p.Login)).Order().ToArray(), back.Select(p => (p.Id, p.Login)).Order().ToArray());
        Assert.Equal(" Ben@Mail.example.net ", back.Single(p => p.Login == "ben").Contact);
        Assert.Equal("anna@example.com", back.Single(p => p.Login == "anna").Contact);   // the address stays known
        Assert.Equal(1L, (await QueryAsync("SELECT count(*) FROM pg_indexes WHERE indexname = 'IX_User_LoginName'", r => r.GetInt64(0))).Single());

        // and forwards again: everybody has the address and the name they had
        await MigrateAsync();
        Dictionary<string, Row> again = await RowsAsync();
        Assert.All(there, person => Assert.Equal(person.Value with { ContactEmail = null }, again[person.Key] with { ContactEmail = null }));
    }

    // ---- the installation from before --------------------------------------------------------------------------------------------

    private async Task BuildAsync(bool withPasswords = false)
    {
        Tenant(A, "Company A");
        Tenant(B, "Company B");
        Tenant(Off, "Company off", active: false);
        Domain(A, "example.com", "catch.test", "müller.test");
        Domain(B, "example.net", "corp.test", "moved.test");
        _sql.Append(Insert(
            "DirectoryConnection",
            "\"Id\",\"TenantId\",\"Name\",\"IsActive\",\"Host\",\"Port\",\"Security\",\"AllowInvalidCertificate\",\"BaseDn\",\"UserFilter\",\"LoginAttribute\",\"DisplayNameAttribute\",\"GroupLookup\",\"NestedGroups\",\"CreateUsersOnSignIn\",\"CreateMailbox\",\"DefaultRoleIds\"",
            $"1,{A},'Office directory',true,'ldap.example.test',389,'None',false,{Quote(FakeDirectory.People)},'(objectClass=inetOrgPerson)','uid','cn','UserMemberOf',false,false,false,ARRAY[]::bigint[]"));

        // like the live server
        Add("anna", A, "anna", "anna@example.com");
        Add("ben", A, "ben", contact: " Ben@Mail.example.net ", addresses: "ben@example.com");
        Add("carl", B, "carl", admin: true, addresses: "carl@example.net");

        // an address as the login name
        Add("dora: login = own address", A, "dora@example.com", "dora@example.com", "d@example.com");
        Add("emil: login outside, own mailbox", A, "emil@private.test", "emil@example.com");
        Add("fred: address is ginas login", A, "fred", "fred@example.com");
        Add("gina: login = freds address", A, "fred@example.com");
        Add("hans: like fred, second address", A, "hans", "hans@example.com", "office@example.com");
        Add("ines: login = hans address", A, "hans@example.com", "ines@example.com");
        Add("jo: login = shared mailbox", A, "info@example.com");
        Mailbox(A, null, ["info@example.com"], type: MailboxType.Shared);
        Add("kai: login = mailbox without owner", A, "ghost@example.com");
        Mailbox(A, null, ["ghost@example.com"]);
        Add("lea: login in domain of B", A, "lea@example.net");
        Add("max: directory UPN", A, "max@corp.test", directory: true, addresses: "max@example.com");
        Add("mia: directory UPN = address of B", A, "boss@example.net", directory: true);
        Add("boss of B", B, "boss", "boss@example.net");
        Add("ned: odd characters", A, "o'brien@example.com", "o'brien@example.com");
        Add("Ola upper case", A, "Ola@Example.com");
        Add("ola lower case", A, "ola@example.com", "ola@example.com");
        Add("pia: 70 characters", A, new string('p', 70) + "@example.com");
        Add("quin: umlaut", A, "müller@example.com", "müller@example.com");
        Add("rob: blank at the end", A, "rob@example.com ");
        Add("sam: login of a guest mailbox", A, "sam@example.net");
        Guest(B, "sam: login of a guest mailbox", "sam@example.net");
        Add("tom: guest mailbox only", A, "tom");
        Guest(B, "tom: guest mailbox only", "tom@example.net");

        // contact addresses
        Add("uta: same contact 1", A, "uta", contact: "same@outside.test");
        Add("ulf: same contact 2", B, "ulf", contact: "Same@Outside.test");
        Add("vera: contact = login of vince", A, "vera", contact: "vince@outside.test");
        Add("vince: login outside", B, "vince@outside.test");
        Add("wim: contact empty", A, "wim", contact: "");
        Add("wanda: contact blanks", A, "wanda", contact: "   ");
        Add("xaver: contact = own address, case", A, "xaver", contact: " XAVER@example.com", addresses: "xaver@example.com");

        // mailboxes
        Add("yan: mailbox without address", A, "yan");
        Mailbox(A, "yan: mailbox without address", []);
        Add("yve: only a catch-all", A, "yve", "*@catch.test");
        Add("zac: inactive first, active second", A, "zac");
        Mailbox(A, "zac: inactive first, active second", ["zac.old@example.com"], active: false);
        Mailbox(A, "zac: inactive first, active second", ["zac@example.com"]);
        Add("zoe: two mailboxes", A, "zoe", "zoe1@example.com");
        Mailbox(A, "zoe: two mailboxes", ["zoe2@example.com"]);
        Add("abe: no primary address", A, "abe");
        Mailbox(A, "abe: no primary address", ["abe.b@example.com", "abe.a@example.com"], primary: false);
        Add("ada: upper case address", A, "ada", "Ada@Example.com");
        Add("bea: domain meanwhile of B", A, "bea", "bea@moved.test");
        Add("bob: domain registered nowhere", A, "bob", "bob@gone.test");
        Add("cid: the tenant is switched off", Off, "cid", "cid@off.test");
        Add("dan: nothing", A, "dan");
        Add("eve: @ but no domain", A, "eve@localhost");
        Add("eva: login with two @", A, "eva@x@example.com");
        Add("fay: address in a domain of B", A, "fay@corp.test");

        foreach (string table in new[] { "Tenant", "User", "Mailbox", "DirectoryConnection" })
        {
            _sql.Append($"SELECT setval(pg_get_serial_sequence('\"{table}\"','Id'), (SELECT max(\"Id\") FROM \"{table}\"));");
        }

        await ExecuteAsync(_sql.ToString());
        if (!withPasswords)
        {
            return;
        }

        using IServiceScope scope = _host.Scope();
        var signIn = scope.ServiceProvider.GetRequiredService<SignInService>();
        await ExecuteAsync(string.Concat(_people.Values.Select(p =>
            $"UPDATE \"User\" SET \"PasswordHash\" = {Quote(signIn.HashPassword(new User(), PasswordOf(p.Id)))} WHERE \"Id\" = {p.Id};")));
    }

    private static string PasswordOf(long person) => $"Start-{person}-Passw0rd";

    private long IdOf(string key) => _people[key].Id;

    private void Tenant(long id, string name, bool active = true)
        => _sql.Append(Insert("Tenant", "\"Id\",\"Name\",\"IsActive\",\"TwoFactorMode\"", $"{id},{Quote(name)},{active},'Optional'"));

    private void Domain(long tenant, params string[] names)
    {
        foreach (string name in names)
        {
            _sql.Append(Insert("Domain", "\"TenantId\",\"Name\",\"IsActive\"", $"{tenant},{Quote(name)},true"));
        }
    }

    private void Add(string key, long tenant, string login, params string[] addresses) => Add(key, tenant, login, null, false, false, addresses);

    private void Add(string key, long tenant, string login, string? contact = null, bool directory = false, bool admin = false, params string[] addresses)
    {
        long id = _people.Count + 1;
        _people[key] = new Person(id, login, contact);
        _sql.Append(Insert(
            "User",
            "\"Id\",\"TenantId\",\"LoginName\",\"DisplayName\",\"Email\",\"PasswordHash\",\"IsActive\",\"IsSystemAdmin\",\"MustChangePassword\",\"FailedLoginCount\",\"DirectoryId\"",
            $"{id},{tenant},{Quote(login)},{Quote(key)},{Quote(contact)},'x',true,{admin},false,0,{(directory ? "1" : "NULL")}"));
        if (directory)
        {
            _directory.AddPerson(login, key.Split(':')[0], password: PasswordOf(id));
        }

        if (addresses.Length > 0)
        {
            Mailbox(tenant, key, addresses);
        }
    }

    private void Guest(long tenant, string key, string address)
    {
        _sql.Append(Insert("TenantMembership", "\"TenantId\",\"UserId\"", $"{tenant},{IdOf(key)}"));
        Mailbox(tenant, key, [address]);
    }

    private void Mailbox(long tenant, string? owner, string[] addresses, MailboxType type = MailboxType.Personal, bool active = true, bool primary = true)
    {
        long id = ++_mailboxes;
        _sql.Append(Insert(
            "Mailbox", "\"Id\",\"TenantId\",\"Name\",\"Type\",\"OwnerUserId\",\"IsActive\"",
            $"{id},{tenant},'Mailbox {id}','{type}',{(owner is null ? "NULL" : IdOf(owner))},{active}"));
        for (int i = 0; i < addresses.Length; i++)
        {
            _sql.Append(Insert(
                "MailboxAlias", "\"TenantId\",\"MailboxId\",\"Address\",\"IsPrimary\",\"CanSend\"", $"{tenant},{id},{Quote(addresses[i])},{primary && i == 0},true"));
        }
    }

    private static string Insert(string table, string columns, string values)
        => $"INSERT INTO \"{table}\" ({columns},\"CreateDate\",\"UpdateDate\") VALUES ({values},now(),now());\n";

    private static string Quote(string? value) => value is null ? "NULL" : "'" + value.Replace("'", "''") + "'";

    /// <summary>
    /// Every name somebody could type and whom it signed in with the program before: the login name, then the address of a personal mailbox,
    /// both compared in lower case and without blanks around.
    /// </summary>
    private async Task<Dictionary<string, long?>> WhoSignedInAsync()
    {
        List<string> stored = await QueryAsync("SELECT \"LoginName\" FROM \"User\" UNION SELECT \"Address\" FROM \"MailboxAlias\"", r => r.GetString(0));
        var who = new Dictionary<string, long?>();
        foreach (string name in stored.Select(n => n.Trim().ToLowerInvariant()).Distinct())
        {
            List<long> ids = await QueryAsync(
                $"""
                 SELECT id FROM (
                   SELECT 1 AS rule, "Id" AS id FROM "User" WHERE "LoginName" = {Quote(name)}
                   UNION ALL
                   SELECT 2, m."OwnerUserId" FROM "MailboxAlias" a JOIN "Mailbox" m ON m."Id" = a."MailboxId"
                   WHERE a."Address" = {Quote(name)} AND m."Type" = 'Personal' AND m."OwnerUserId" IS NOT NULL) found
                 ORDER BY rule LIMIT 1
                 """, r => r.GetInt64(0));
            who[name] = ids.Count == 0 ? null : ids[0];
        }

        return who;
    }

    // ---- the database ------------------------------------------------------------------------------------------------------------

    private async Task MigrateAsync(string? migration = null)
    {
        using IServiceScope scope = _host.Scope();
        await scope.ServiceProvider.GetRequiredService<MatMailDbContext>().GetService<IMigrator>().MigrateAsync(migration);
    }

    private async Task<Row> RowAsync(string key) => (await RowsAsync())[key];

    private async Task<Dictionary<string, Row>> RowsAsync()
        => await _host.ReadAsync(async db => (await db.Users.IgnoreQueryFilters().AsNoTracking().ToListAsync())
            .ToDictionary(u => u.DisplayName, u => new Row(u.Email, u.EmailConfirmedDate is not null, u.Username, u.ContactEmail)));

    private async Task ExecuteAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_host.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private async Task<List<T>> QueryAsync<T>(string sql, Func<NpgsqlDataReader, T> read)
    {
        await using var connection = new NpgsqlConnection(_host.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using NpgsqlDataReader reader = await command.ExecuteReaderAsync();
        var rows = new List<T>();
        while (await reader.ReadAsync())
        {
            rows.Add(read(reader));
        }

        return rows;
    }
}
