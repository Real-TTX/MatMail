using MatMail.Data;

namespace MatMail.Tests.Support;

/// <summary>
/// Tests against a real Active Directory read <c>MATMAIL_TEST_AD</c>: <c>host:port[;ldaps=port]</c>. They are made for a Samba domain controller
/// (Samba of Debian, in a container of the official image), which answers the way Active Directory does: <c>sAMAccountName</c>,
/// <c>userPrincipalName</c>, <c>userAccountControl</c>, <c>memberOf</c> and the in-chain rule for nested groups, <c>objectGUID</c>, referrals to the
/// other partitions, the error codes of a bind (<c>data 52e</c> wrong password, <c>data 533</c> disabled). Not part of the CI (installing Samba and
/// making the domain takes minutes), so without the variable the tests are skipped. The container needs no privileges: Samba keeps the access lists of
/// the domain in <c>security.*</c> attributes, which only a privileged one may write, so <c>acl_xattr:security_acl_name</c> moves them to
/// <c>user.*</c>. Both options are needed while the domain is made and afterwards, in <c>smb.conf</c>. Locally:
/// <code>
/// docker run -d --name ci-ad -h dc1.example.test -p 127.0.0.1:1389:389 -p 127.0.0.1:1636:636 debian:stable-slim sleep infinity
/// docker exec -it ci-ad bash      # the rest runs inside the container
/// apt-get update; apt-get install -y --no-install-recommends samba samba-ad-dc samba-ad-provision winbind python3-samba samba-dsdb-modules samba-vfs-modules
/// rm -f /etc/samba/smb.conf
/// samba-tool domain provision --server-role=dc --use-rfc2307 --dns-backend=SAMBA_INTERNAL --realm=EXAMPLE.TEST --domain=EXAMPLE --adminpass='Adm1n-Passw0rd!' \
///     --option='acl_xattr:security_acl_name = user.NTACL' --option='ldap server require strong auth = no'
/// sed -i 's/^\[global\]/[global]\n\tldap server require strong auth = no\n\tacl_xattr:security_acl_name = user.NTACL/' /etc/samba/smb.conf
/// samba -F --no-process-group >/tmp/samba.log 2>&amp;1 &amp;
/// samba-tool domain passwordsettings set --complexity=off      # as soon as it answers; then the people:
/// samba-tool user create svc-matmail 'Svc-Passw0rd!1'
/// samba-tool user create fry 'Fry-Passw0rd!1' --given-name=Philip --surname=Fry --mail-address=fry@example.test --job-title="Delivery boy" --department=Delivery --telephone-number="+49 721 1"
/// samba-tool user create leela 'Leela-Passw0rd!1' --given-name=Turanga --surname=Leela --mail-address=leela@example.test --job-title=Captain --department=Ship
/// samba-tool user create bender 'Bender-Passw0rd!1' --given-name=Bender --surname=Rodriguez --mail-address=bender@example.test
/// samba-tool user create zoidberg 'Zoidberg-Passw0rd!1' --given-name=John --surname=Zoidberg --mail-address=zoidberg@example.test
/// samba-tool user disable bender
/// samba-tool group add crew;  samba-tool group addmembers crew fry,leela,bender
/// samba-tool group add fleet; samba-tool group addmembers fleet crew      # a group inside a group
/// </code>
/// and then <c>MATMAIL_TEST_AD=localhost:1389;ldaps=1636</c>.
/// </summary>
public static class TestAd
{
    public const string BaseDn = "dc=example,dc=test";
    public const string BindDn = "svc-matmail@example.test";
    public const string BindPassword = "Svc-Passw0rd!1";
    public const string Crew = "CN=crew,CN=Users,DC=example,DC=test";
    public const string Fleet = "CN=fleet,CN=Users,DC=example,DC=test";

    public static string? Setting => Environment.GetEnvironmentVariable("MATMAIL_TEST_AD");

    public static bool Available => !string.IsNullOrWhiteSpace(Setting);

    private static string[] Parts => Setting!.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    public static string Host => Parts[0].Split(':')[0];
    public static int Port => int.Parse(Parts[0].Split(':')[1]);
    public static int LdapsPort => int.Parse(Parts.FirstOrDefault(p => p.StartsWith("ldaps=", StringComparison.OrdinalIgnoreCase))?[6..] ?? "636");

    /// <summary>A connection as the page would store it with the usual values for Active Directory.</summary>
    public static DirectoryConnection Connection(Action<DirectoryConnection>? change = null)
    {
        var dir = new DirectoryConnection
        {
            Name = "Example domain",
            Host = Host,
            Port = Port,
            Security = DirectorySecurity.None,
            BindDn = BindDn,
            BaseDn = BaseDn,
            UserFilter = "(&(objectCategory=person)(objectClass=user))",
            LoginAttribute = "sAMAccountName",
            DisplayNameAttribute = "displayName",
            EmailAttribute = "mail",
            FirstNameAttribute = "givenName",
            LastNameAttribute = "sn",
            JobTitleAttribute = "title",
            PhoneAttribute = "telephoneNumber",
            MobileAttribute = "mobile",
            DepartmentAttribute = "department",
        };
        change?.Invoke(dir);
        return dir;
    }
}

public sealed class AdFactAttribute : FactAttribute
{
    public AdFactAttribute()
    {
        if (!TestAd.Available)
        {
            Skip = "MATMAIL_TEST_AD is not set (needs a Samba Active Directory domain controller, see tests/MatMail.Tests/Support/TestAd.cs).";
        }
    }
}

public sealed class AdDbFactAttribute : FactAttribute
{
    public AdDbFactAttribute()
    {
        if (!TestAd.Available || !TestDatabase.Available)
        {
            Skip = "MATMAIL_TEST_AD and MATMAIL_TEST_DB are needed (a Samba Active Directory and a PostgreSQL server).";
        }
    }
}
