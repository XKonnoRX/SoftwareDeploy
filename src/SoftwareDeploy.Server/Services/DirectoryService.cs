using System.Collections.Concurrent;
using System.DirectoryServices;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Options;

namespace SoftwareDeploy.Server.Services;

public sealed record ComputerDirectoryInfo(string DistinguishedName, string Sid, string? DnsName, IReadOnlyList<string> GroupSids);

public sealed record DirectoryObject(string Id, string Name, string Path);

public interface IDirectoryService
{
    bool Enabled { get; }
    Task<ComputerDirectoryInfo?> GetComputerAsync(string computerName, CancellationToken ct = default);
    Task<IReadOnlyList<DirectoryObject>> SearchGroupsAsync(string query, CancellationToken ct = default);
    Task<IReadOnlyList<DirectoryObject>> SearchContainersAsync(string query, CancellationToken ct = default);
    string TranslateSid(string sid);
}

/// <summary>Работа с AD напрямую по LDAP. Членство в группах берётся из tokenGroups,
/// который контроллер домена вычисляет на лету (транзитивно), поэтому изменения
/// в группах видны сразу, без перезагрузки компьютера и обновления билета Kerberos.</summary>
public sealed class ActiveDirectoryService(IOptions<DeployOptions> options, ILogger<ActiveDirectoryService> log) : IDirectoryService
{
    private readonly ActiveDirectoryOptions _opt = options.Value.ActiveDirectory;
    private readonly ConcurrentDictionary<string, string> _sidNames = new(StringComparer.OrdinalIgnoreCase);
    private string? _root;

    public bool Enabled => true;

    private string Root()
    {
        if (_root != null) return _root;
        if (!string.IsNullOrWhiteSpace(_opt.LdapRoot)) return _root = _opt.LdapRoot!;
        using var rootDse = new DirectoryEntry("LDAP://RootDSE");
        var nc = rootDse.Properties["defaultNamingContext"].Value as string
                 ?? throw new InvalidOperationException("Не удалось определить defaultNamingContext домена");
        return _root = "LDAP://" + nc;
    }

    private string ServerPrefix()
    {
        // "LDAP://server/DC=..." -> "LDAP://server/"; "LDAP://DC=..." -> "LDAP://"
        var root = Root();
        var rest = root["LDAP://".Length..];
        var slash = rest.IndexOf('/');
        return slash > 0 ? "LDAP://" + rest[..(slash + 1)] : "LDAP://";
    }

    public Task<ComputerDirectoryInfo?> GetComputerAsync(string computerName, CancellationToken ct = default) => Task.Run(() =>
    {
        using var root = new DirectoryEntry(Root());
        using var searcher = new DirectorySearcher(root,
            $"(&(objectCategory=computer)(sAMAccountName={EscapeFilter(computerName)}$))",
            ["distinguishedName", "objectSid", "dNSHostName"]);
        searcher.SizeLimit = 1;
        var r = searcher.FindOne();
        if (r == null) return (ComputerDirectoryInfo?)null;

        var dn = (string)r.Properties["distinguishedName"][0];
        var sid = new SecurityIdentifier((byte[])r.Properties["objectSid"][0], 0).Value;
        var dns = r.Properties["dNSHostName"].Count > 0 ? r.Properties["dNSHostName"][0] as string : null;

        using var entry = new DirectoryEntry(ServerPrefix() + dn.Replace("/", "\\/"));
        entry.RefreshCache(["tokenGroups"]);
        var groups = new List<string>();
        foreach (var o in entry.Properties["tokenGroups"])
            if (o is byte[] b) groups.Add(new SecurityIdentifier(b, 0).Value);

        return new ComputerDirectoryInfo(dn, sid, dns, groups);
    }, ct);

    public Task<IReadOnlyList<DirectoryObject>> SearchGroupsAsync(string query, CancellationToken ct = default) => Task.Run(() =>
    {
        var q = string.IsNullOrWhiteSpace(query) ? "*" : "*" + EscapeFilter(query.Trim()) + "*";
        using var root = new DirectoryEntry(Root());
        using var searcher = new DirectorySearcher(root,
            $"(&(objectCategory=group)(|(cn={q})(sAMAccountName={q})(description={q})))",
            ["sAMAccountName", "objectSid", "distinguishedName"]);
        searcher.SizeLimit = 50;
        searcher.Sort = new SortOption("sAMAccountName", SortDirection.Ascending);
        var list = new List<DirectoryObject>();
        using var results = searcher.FindAll();
        foreach (SearchResult r in results)
        {
            var sid = new SecurityIdentifier((byte[])r.Properties["objectSid"][0], 0).Value;
            list.Add(new DirectoryObject(sid, (string)r.Properties["sAMAccountName"][0], (string)r.Properties["distinguishedName"][0]));
        }
        return (IReadOnlyList<DirectoryObject>)list;
    }, ct);

    public Task<IReadOnlyList<DirectoryObject>> SearchContainersAsync(string query, CancellationToken ct = default) => Task.Run(() =>
    {
        var q = string.IsNullOrWhiteSpace(query) ? "*" : "*" + EscapeFilter(query.Trim()) + "*";
        using var root = new DirectoryEntry(Root());
        using var searcher = new DirectorySearcher(root,
            $"(|(&(objectClass=organizationalUnit)(ou={q}))(&(objectClass=container)(cn=Computers)))",
            ["distinguishedName", "name"]);
        searcher.SizeLimit = 100;
        var list = new List<DirectoryObject>();
        using var results = searcher.FindAll();
        foreach (SearchResult r in results)
        {
            var dn = (string)r.Properties["distinguishedName"][0];
            list.Add(new DirectoryObject(dn, (string)r.Properties["name"][0], dn));
        }
        return (IReadOnlyList<DirectoryObject>)list.OrderBy(x => x.Path, StringComparer.OrdinalIgnoreCase).ToList();
    }, ct);

    public string TranslateSid(string sid) => _sidNames.GetOrAdd(sid, s =>
    {
        try { return new SecurityIdentifier(s).Translate(typeof(NTAccount)).Value; }
        catch (Exception ex)
        {
            log.LogDebug(ex, "Не удалось разрешить SID {Sid}", s);
            return s;
        }
    });

    /// <summary>Экранирование значения для LDAP-фильтра (RFC 4515).</summary>
    public static string EscapeFilter(string value)
    {
        var sb = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            sb.Append(c switch
            {
                '\\' => @"\5c",
                '*' => @"\2a",
                '(' => @"\28",
                ')' => @"\29",
                '\0' => @"\00",
                _ => c.ToString(),
            });
        }
        return sb.ToString();
    }
}

/// <summary>Заглушка, если AD отключён (тестовый стенд вне домена).</summary>
public sealed class NullDirectoryService : IDirectoryService
{
    public bool Enabled => false;
    public Task<ComputerDirectoryInfo?> GetComputerAsync(string computerName, CancellationToken ct = default) => Task.FromResult<ComputerDirectoryInfo?>(null);
    public Task<IReadOnlyList<DirectoryObject>> SearchGroupsAsync(string query, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DirectoryObject>>([]);
    public Task<IReadOnlyList<DirectoryObject>> SearchContainersAsync(string query, CancellationToken ct = default) => Task.FromResult<IReadOnlyList<DirectoryObject>>([]);
    public string TranslateSid(string sid) => sid;
}
