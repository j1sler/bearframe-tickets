using System.Buffers.Binary;
using System.Diagnostics;
using System.DirectoryServices.Protocols;
using System.Net;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Connector;

/// <summary>An expected failure. The code is stored and shown, so it must not contain anything from the directory.</summary>
public sealed class DirectoryException(string code) : Exception(code)
{
    public string Code { get; } = code;

    /// <summary>All the connector may report. Other texts, also codes that only the server uses, are not taken from it.</summary>
    public static readonly IReadOnlySet<string> Codes = new HashSet<string>(StringComparer.Ordinal)
    {
        "unreachable_or_untrusted", "sign_in_refused", "password_missing", "ca_missing", "ca_invalid", "group_missing", "attribute_missing", "read_failed",
        "too_slow", "changed_while_reading", "several_domains", "internal_error",
    };
}

/// <param name="Domain">Security ID of the one domain all people belong to.</param>
public sealed record DirectoryContent(string Domain, IReadOnlyList<DirectoryPerson> People);

public interface IDirectorySource
{
    /// <summary>Returns everyone in the mapped groups, or throws. Never a part of them.</summary>
    Task<DirectoryContent> ReadAsync(DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// Reads one Active Directory domain over LDAPS. Runs only in the Linux container: a certificate is checked by OpenLDAP
/// against the one configured CA there. .NET's own callback for that and StartTLS did not work on Linux, so neither is offered.
/// </summary>
public sealed class LdapSource(DirectoryOptions options, LabFiles files) : IDirectorySource, IDisposable
{
    private const int PageSize = 500;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    private static readonly string[] Attributes = ["objectGUID", "objectSid", "sAMAccountName", "displayName", "userAccountControl", "accountExpires"];
    /// <summary>Every domain mentions these parts of itself. A child domain would be mentioned the same way, and its people would be missing.</summary>
    private static readonly string[] HarmlessParts = ["CN=Configuration,", "DC=DomainDnsZones,", "DC=ForestDnsZones,"];
    private string? _trusted;

    public Task<DirectoryContent> ReadAsync(DateTimeOffset now, CancellationToken ct) => Task.Run(() => Read(now, ct), ct);

    private DirectoryContent Read(DateTimeOffset now, CancellationToken ct)
    {
        using var connection = Connect();
        var root = Root(connection);
        var groups = new[] { (Dn: options.RequesterGroup, Role: UserRole.Requester), (Dn: options.AgentGroup, Role: UserRole.Agent) }
            .Select(g => (g.Dn, g.Role, Sid: GroupId(connection, g.Dn))).ToList();
        var domain = groups[0].Sid[..groups[0].Sid.LastIndexOf('-')];
        if (groups[1].Sid[..groups[1].Sid.LastIndexOf('-')] != domain) throw new DirectoryException("several_domains");

        var people = new Dictionary<string, DirectoryPerson>(StringComparer.Ordinal);
        // Agents last, so that they win for people in both groups.
        foreach (var (dn, role, sid) in groups)
            foreach (var entry in Members(connection, root, dn, sid, ct))
            {
                var person = ToPerson(entry, role, domain, now);
                // Read twice with different answers: the directory changed in between.
                if (people.TryGetValue(person.Subject, out var before) && before with { Role = role } != person with { Role = role }) throw new DirectoryException("changed_while_reading");
                people[person.Subject] = person;
            }
        // Someone who moved from the agents to the requesters in between was seen in neither group.
        var (first, _, firstSid) = groups[0];
        if (Members(connection, root, first, firstSid, ct).Any(e => !people.ContainsKey(new Guid(Bytes(e, "objectGUID")).ToString()))) throw new DirectoryException("changed_while_reading");
        return new DirectoryContent(domain, [.. people.Values]);
    }

    private LdapConnection Connect()
    {
        if (!OperatingSystem.IsLinux()) throw new InvalidOperationException("The directory connector runs only in the Linux container.");
        var password = File.ReadAllText(files.DirectoryPassword).TrimEnd('\r', '\n');
        // Many directories answer a name without a password with "success", as an anonymous connection.
        if (password.Length == 0) throw new DirectoryException("password_missing");
        _trusted ??= TrustOnly(files.DirectoryCa);
        var connection = new LdapConnection(new LdapDirectoryIdentifier(options.Host, options.Port, fullyQualifiedDnsHostName: true, connectionless: false),
            new NetworkCredential(options.User, password), AuthType.Basic) { AutoBind = false, Timeout = Timeout };
        try
        {
            connection.SessionOptions.ProtocolVersion = 3;
            connection.SessionOptions.ReferralChasing = ReferralChasingOptions.None;
            connection.SessionOptions.TrustedCertificatesDirectory = _trusted;
            connection.SessionOptions.StartNewTlsSessionContext();
            connection.SessionOptions.SecureSocketLayer = true;
            connection.Bind();
            return connection;
        }
        catch (LdapException e)
        {
            connection.Dispose();
            throw new DirectoryException(e.ErrorCode == 49 ? "sign_in_refused" : "unreachable_or_untrusted");
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    /// <summary>OpenLDAP finds a CA by a file name made from its subject, one certificate per file. Done once per start.</summary>
    private static string TrustOnly(string pem)
    {
        var certificates = new X509Certificate2Collection();
        certificates.ImportFromPemFile(pem);
        if (certificates.Count == 0) throw new DirectoryException("ca_missing");
        var folder = Directory.CreateTempSubdirectory("directory-ca-").FullName;
        try
        {
            for (var i = 0; i < certificates.Count; i++) File.WriteAllText(Path.Combine(folder, $"ca{i}.pem"), certificates[i].ExportCertificatePem());
            using var rehash = Process.Start(new ProcessStartInfo("/usr/bin/openssl", ["rehash", folder]))!;
            if (!rehash.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                rehash.Kill();
                rehash.WaitForExit();
            }
            else if (rehash.ExitCode == 0) return folder;
            throw new DirectoryException("ca_invalid");
        }
        catch
        {
            Directory.Delete(folder, recursive: true);
            throw;
        }
    }

    public void Dispose()
    {
        if (_trusted is not null) Directory.Delete(_trusted, recursive: true);
        _trusted = null;
    }

    /// <summary>A wrong group name must be an error. "Nobody is in it" would block everyone.</summary>
    private static string GroupId(LdapConnection connection, string group)
    {
        SearchResponse found;
        try { found = (SearchResponse)connection.SendRequest(new SearchRequest(group, "(objectClass=group)", SearchScope.Base, "objectSid"), Timeout); }
        catch (DirectoryOperationException) { throw new DirectoryException("group_missing"); }
        catch (LdapException) { throw new DirectoryException("read_failed"); }
        if (found.Entries.Count != 1) throw new DirectoryException("group_missing");
        var sid = SecurityId(Bytes(found.Entries[0], "objectSid"));
        // Built-in groups such as S-1-5-32-544 belong to no domain.
        return sid.StartsWith("S-1-5-21-", StringComparison.Ordinal) ? sid : throw new DirectoryException("group_missing");
    }

    /// <summary>The whole domain, as the directory itself names it. A smaller part would silently leave people out.</summary>
    private static string Root(LdapConnection connection)
    {
        try
        {
            var response = (SearchResponse)connection.SendRequest(new SearchRequest("", "(objectClass=*)", SearchScope.Base, "defaultNamingContext"), Timeout);
            return response.Entries.Count == 1 ? Text(response.Entries[0], "defaultNamingContext") : throw new DirectoryException("read_failed");
        }
        catch (Exception e) when (e is DirectoryOperationException or LdapException) { throw new DirectoryException("read_failed"); }
    }

    private static List<SearchResultEntry> Members(LdapConnection connection, string root, string group, string groupId, CancellationToken ct)
    {
        // The long number makes the directory follow groups inside groups. A primary group is not part of memberOf.
        var filter = $"(&(objectCategory=person)(objectClass=user)(|(memberOf:1.2.840.113556.1.4.1941:={Escape(group)})(primaryGroupID={groupId[(groupId.LastIndexOf('-') + 1)..]})))";
        var page = new PageResultRequestControl(PageSize) { IsCritical = true };
        var entries = new List<SearchResultEntry>();
        do
        {
            ct.ThrowIfCancellationRequested();
            var request = new SearchRequest(root, filter, SearchScope.Subtree, Attributes) { TimeLimit = Timeout };
            request.Controls.Add(page);
            SearchResponse response;
            try { response = (SearchResponse)connection.SendRequest(request, Timeout); }
            catch (Exception e) when (e is DirectoryOperationException or LdapException) { throw new DirectoryException("read_failed"); }
            if (response.ResultCode != ResultCode.Success) throw new DirectoryException("read_failed");
            if (response.References.Cast<SearchResultReference>().SelectMany(r => r.Reference).Any(r => !IsHarmless(r))) throw new DirectoryException("several_domains");
            entries.AddRange(response.Entries.Cast<SearchResultEntry>());
            // Without the answer to the paging control it is unknown whether there is more.
            page.Cookie = (response.Controls.OfType<PageResultResponseControl>().SingleOrDefault() ?? throw new DirectoryException("read_failed")).Cookie;
        } while (page.Cookie.Length > 0);
        return entries;
    }

    /// <summary>ldaps://lab.example/CN=Configuration,DC=lab,DC=example</summary>
    public static bool IsHarmless(Uri reference)
    {
        var dn = Uri.UnescapeDataString(reference.AbsolutePath.TrimStart('/'));
        return HarmlessParts.Any(p => dn.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    private static DirectoryPerson ToPerson(SearchResultEntry entry, UserRole role, string domain, DateTimeOffset now)
    {
        var id = Bytes(entry, "objectGUID");
        var sid = SecurityId(Bytes(entry, "objectSid"));
        if (id.Length != 16 || !int.TryParse(Text(entry, "userAccountControl"), out var flags)) throw new DirectoryException("attribute_missing");
        if (sid[..sid.LastIndexOf('-')] != domain) throw new DirectoryException("several_domains");
        var username = TicketRules.CleanLine(Text(entry, "sAMAccountName"))?.Normalize().ToLowerInvariant();
        if (username is not { Length: <= 64 }) throw new DirectoryException("attribute_missing");
        var name = TicketRules.CleanLine(entry.Attributes["displayName"] is null ? null : Text(entry, "displayName")) ?? username;
        return new DirectoryPerson(new Guid(id).ToString(), sid, username, name.Length > 80 ? name[..80].TrimEnd() : name, role, Enabled: (flags & 2) == 0 && !IsExpired(Text(entry, "accountExpires"), now));
    }

    // Exactly one value. A missing one means missing read rights, and must not look like a person without restrictions.
    private static T Single<T>(SearchResultEntry entry, string name) where T : class =>
        entry.Attributes[name]?.GetValues(typeof(T)) is [T value] ? value : throw new DirectoryException("attribute_missing");
    private static byte[] Bytes(SearchResultEntry entry, string name) => Single<byte[]>(entry, name);
    private static string Text(SearchResultEntry entry, string name) => Single<string>(entry, name);

    /// <summary>Windows file time. 0 and the largest number both mean "never".</summary>
    public static bool IsExpired(string value, DateTimeOffset now) =>
        !long.TryParse(value, out var time) || time < 0 ? throw new DirectoryException("attribute_missing") : time is > 0 and < long.MaxValue && time <= now.ToFileTime();

    /// <summary>S-1-5-21-… from its binary form. .NET can do this on Windows only.</summary>
    public static string SecurityId(byte[] sid)
    {
        if (sid.Length < 12 || sid[0] != 1 || sid.Length != 8 + sid[1] * 4) throw new DirectoryException("attribute_missing");
        long authority = 0;
        for (var i = 2; i < 8; i++) authority = (authority << 8) | sid[i];
        var text = new StringBuilder($"S-1-{authority}");
        for (var i = 0; i < sid[1]; i++) text.Append('-').Append(BinaryPrimitives.ReadUInt32LittleEndian(sid.AsSpan(8 + i * 4)));
        return text.ToString();
    }

    /// <summary>Makes any text safe inside a search filter (RFC 4515).</summary>
    public static string Escape(string text)
    {
        var escaped = new StringBuilder();
        foreach (var c in text) escaped.Append(c is '\\' or '*' or '(' or ')' or '\0' ? $"\\{(int)c:x2}" : c.ToString());
        return escaped.ToString();
    }
}
