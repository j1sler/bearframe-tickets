using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Npgsql;
using TicketWeave.Server.Domain;

namespace TicketWeave.Server.Infrastructure;

/// <summary>Settings from TicketWeave__* environment variables. Secrets are files, never settings.</summary>
public sealed partial class ServerOptions
{
    public string LabDirectory { get; set; } = LabFiles.DefaultDirectory;
    /// <summary>Where the keys that protect cookies are kept. Losing them only signs everyone out.</summary>
    public string? KeyDirectory { get; set; }
    public string DbHost { get; set; } = "127.0.0.1";
    public int DbPort { get; set; } = 5432;
    public string Database { get; set; } = "ticketweave";
    public int Port { get; set; } = 7463;
    /// <summary>Needs a certificate, or PublishedOnLoopbackOnly.</summary>
    public bool ListenOnAllInterfaces { get; set; }
    /// <summary>Only for containers: states that the published port is bound to 127.0.0.1.</summary>
    public bool PublishedOnLoopbackOnly { get; set; }
    /// <summary>
    /// States that only this PC can reach the server, so that BearFrame Monitor may hand in events. Only compose.override.yaml
    /// says so. Off otherwise, because the server cannot find out by itself: behind Docker, all callers can look the same.
    /// </summary>
    public bool EventsFromThisPc { get; set; }
    public string? CertificatePath { get; set; }
    public string? CertificateKeyPath { get; set; }
    /// <summary>
    /// The CA that browsers trust. With it, the server notices when a certificate in between is missing. Without it, it
    /// cannot know what browsers will say.
    /// </summary>
    public string? CertificateAuthorityPath { get; set; }
    /// <summary>How often the files are compared with the certificate in use.</summary>
    public int CertificatePollSeconds { get; set; } = 30;
    /// <summary>
    /// With HTTPS, how long browsers refuse to use this name without encryption. That cannot be taken back, so it starts with
    /// one day. 0 turns it off.
    /// </summary>
    public int HstsDays { get; set; } = 1;
    /// <summary>Host names a browser may use, separated by semicolons.</summary>
    public string AllowedHosts { get; set; } = "localhost;127.0.0.1";
    public int SessionHours { get; set; } = 8;
    public int LockoutAttempts { get; set; } = 5;
    public int LockoutMinutes { get; set; } = 5;
    /// <summary>With a password, per address.</summary>
    public int SignInsPerMinute { get; set; } = 10;
    /// <summary>With a password, from all addresses together, so that many of them cannot guess together.</summary>
    public int SignInsPerMinuteTotal { get; set; } = 60;
    public int RequestsPerMinute { get; set; } = 600;
    public int WritesPerMinute { get; set; } = 60;
    public int RequestsAtOnce { get; set; } = 64;
    /// <summary>How many new tickets one connection to another product may make within an hour. Later ones have to wait.</summary>
    public int ConnectionTicketsPerHour { get; set; } = 30;
    /// <summary>How many notes one connection may add to the same ticket within an hour. Later ones have to wait.</summary>
    public int ConnectionNotesPerHour { get; set; } = 20;
    /// <summary>
    /// Whether lists from the directory connector may change accounts. The overlays with the connector say so. Off otherwise, and
    /// then a list that was handed in before is closed and never applied.
    /// </summary>
    public bool DirectoryEnabled { get; set; }
    /// <summary>How long people from the directory keep access without a successful run of the connector.</summary>
    public int DirectoryMaxAgeHours { get; set; } = 24;
    /// <summary>
    /// A list from the directory needs an approval if it would, together with the last day, change the rights of more people
    /// than this share and more than DirectoryMinimum. Checked by the server, so the connector cannot loosen it.
    /// </summary>
    public int DirectoryMaxPercent { get; set; } = 20;
    public int DirectoryMinimum { get; set; } = 3;
    public int DirectoryPollSeconds { get; set; } = 2;
    public DirectoryOptions Directory { get; set; } = new();
    public EntraOptions Entra { get; set; } = new();
    public int StatementTimeoutSeconds { get; set; } = 5;
    /// <summary>Lets migrate replace the application's database password.</summary>
    public bool RotateAppPassword { get; set; }

    public bool Https => CertificatePath is not null;
    public LabFiles Files => new(LabDirectory);
    public string Keys => KeyDirectory ?? Path.Combine(LabDirectory, "keys");

    public const string OwnerRole = "tw_owner";
    public const string AppRole = "tw_app";
    public const string DirectoryRole = "tw_directory";

    public void Validate()
    {
        if (CertificatePath is null != CertificateKeyPath is null) throw new InvalidOperationException("Set both CertificatePath and CertificateKeyPath, or neither.");
        if (CertificateAuthorityPath is not null && !Https) throw new InvalidOperationException("CertificateAuthorityPath needs a certificate.");
        if (ListenOnAllInterfaces && !Https && !PublishedOnLoopbackOnly)
            throw new InvalidOperationException("Refusing to serve plain HTTP to the network. Configure a certificate or listen on loopback.");
        if (CertificatePollSeconds < 1 || HstsDays is < 0 or > 365) throw new InvalidOperationException("Check CertificatePollSeconds (from 1) and HstsDays (0 to 365).");
        if (SignInsPerMinute < 1 || SignInsPerMinuteTotal < SignInsPerMinute) throw new InvalidOperationException("SignInsPerMinute must be at least 1, and SignInsPerMinuteTotal at least as much.");
        if (SessionHours is < 1 or > 8) throw new InvalidOperationException("SessionHours must be between 1 and 8.");
        if (RequestsAtOnce is < 1 or > 1000) throw new InvalidOperationException("RequestsAtOnce must be between 1 and 1000.");
        if (ConnectionTicketsPerHour is < 1 or > 1000 || ConnectionNotesPerHour is < 1 or > 1000) throw new InvalidOperationException("ConnectionTicketsPerHour and ConnectionNotesPerHour must be between 1 and 1000.");
        if (Entra.Enabled && RequestsAtOnce < 4) throw new InvalidOperationException("RequestsAtOnce must be at least 4 with the Microsoft sign-in, so that a slow answer does not stop everyone.");
        if (DirectoryMaxPercent is < 0 or > 100 || DirectoryMinimum < 0 || DirectoryPollSeconds < 1 || DirectoryMaxAgeHours is < 1 or > 720)
            throw new InvalidOperationException("Check the Directory settings: MaxPercent 0 to 100, Minimum from 0, PollSeconds from 1, MaxAgeHours 1 to 720.");
        Entra.Validate();
        if (AllowedHosts.Contains('*')) throw new InvalidOperationException("AllowedHosts must name each host. Wildcards are not supported.");
    }

    public string ConnectionString(bool asOwner, string? database = null) =>
        ConnectionString(asOwner ? OwnerRole : AppRole, asOwner ? Files.OwnerPassword : Files.AppPassword, asOwner ? null : StatementTimeoutSeconds, database);

    /// <summary>For the connector, which has its own role.</summary>
    public string DirectoryConnectionString() => ConnectionString(DirectoryRole, Files.DirectoryDbPassword, 60);

    private string ConnectionString(string role, string passwordFile, int? timeoutSeconds, string? database = null) => new NpgsqlConnectionStringBuilder
    {
        Host = DbHost,
        Port = DbPort,
        Database = database ?? Database,
        Username = role,
        Password = ReadPassword(passwordFile),
        IncludeErrorDetail = false,
        GssEncryptionMode = GssEncryptionMode.Disable,
        Options = timeoutSeconds is null ? null : $"-c statement_timeout={timeoutSeconds}s",
    }.ConnectionString;

    public static string ReadPassword(string path)
    {
        var value = File.ReadAllText(path).Trim();
        return SafePassword().IsMatch(value) ? value : throw new InvalidOperationException("A generated database password file is damaged. Put it back from a copy, or begin again with \"Stop and reset\" in backend/README.md.");
    }

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{32,64}\z")] private static partial Regex SafePassword();
}

/// <summary>TicketWeave__Entra__* settings of the Microsoft sign-in. Off as long as TenantId is empty.</summary>
public sealed partial class EntraOptions
{
    public string TenantId { get; set; } = "";
    public string ClientId { get; set; } = "";
    /// <summary>
    /// Security ID of the domain whose people Entra ID knows as well, for example S-1-5-21-1-2-3. They get the account the
    /// directory connector made for them, and none without it. Empty: everyone gets an account of their own.
    /// </summary>
    public string OnPremisesDomain { get; set; } = "";
    /// <summary>
    /// Only matters with OnPremisesDomain: whether people who exist in Entra ID alone get accounts too. Off, because the server
    /// cannot tell them from someone in the domain whose Windows ID Microsoft did not send. That person could be blocked there.
    /// </summary>
    public bool CloudOnlyPeople { get; set; }
    /// <summary>How long a session lasts before Microsoft has to confirm it again.</summary>
    public int SessionMinutes { get; set; } = 60;
    /// <summary>A throwaway sign-in server for tests. Only names that cannot exist on the internet are accepted.</summary>
    public string? TestAuthority { get; set; }

    public bool Enabled => TenantId != "";
    public MicrosoftSignIn Mode => !Enabled ? MicrosoftSignIn.Off : TestAuthority is null ? MicrosoftSignIn.On : MicrosoftSignIn.Test;
    /// <summary>Whether people without an account from the directory connector can sign in.</summary>
    public bool ForCloud => Enabled && (OnPremisesDomain == "" || CloudOnlyPeople);
    /// <summary>Whether accounts from the directory connector have a way to sign in.</summary>
    public bool ForDirectory => Enabled && OnPremisesDomain != "";
    /// <summary>Everything that decides who gets in. Empty while the sign-in is off, which fits no session.</summary>
    public string Fingerprint => !Enabled ? "" : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('|', TenantId.ToLowerInvariant(), ClientId.ToLowerInvariant(), Authority, OnPremisesDomain, CloudOnlyPeople))));
    public string Authority => TestAuthority ?? $"https://login.microsoftonline.com/{TenantId}/v2.0";

    public void Validate()
    {
        if (!Enabled) return;
        if (!Guid.TryParseExact(TenantId, "D", out _) || !Guid.TryParseExact(ClientId, "D", out _)) throw new InvalidOperationException("Entra__TenantId and Entra__ClientId must be IDs like 00000000-0000-0000-0000-000000000000.");
        if (SessionMinutes is < 5 or > 480) throw new InvalidOperationException("Entra__SessionMinutes must be between 5 and 480.");
        if (OnPremisesDomain != "" && !Domain().IsMatch(OnPremisesDomain)) throw new InvalidOperationException("Entra__OnPremisesDomain must look like S-1-5-21-1-2-3.");
        if (TestAuthority is not null && !(Uri.TryCreate(TestAuthority, UriKind.Absolute, out var test) && test.Scheme is "http" or "https" && (test.IsLoopback || test.Host.EndsWith(".lab.example", StringComparison.Ordinal))))
            throw new InvalidOperationException("Entra__TestAuthority is only for a sign-in server on this PC or under lab.example.");
    }

    [GeneratedRegex(@"\AS-1-5-21(-(0|[1-9]\d{0,9})){3}\z")] private static partial Regex Domain();
}

/// <summary>TicketWeave__Directory__* settings of the connector.</summary>
public sealed class DirectoryOptions
{
    /// <summary>Name of a domain controller, as in its certificate.</summary>
    public string Host { get; set; } = "";
    public int Port { get; set; } = 636;
    /// <summary>A read-only account, for example ticketweave@lab.example.</summary>
    public string User { get; set; } = "";
    /// <summary>Full names of the groups, for example CN=TicketWeave Agents,OU=Groups,DC=lab,DC=example.</summary>
    public string RequesterGroup { get; set; } = "";
    public string AgentGroup { get; set; } = "";
    public int IntervalMinutes { get; set; } = 15;

    public void Validate()
    {
        foreach (var (name, value) in new[] { (nameof(Host), Host), (nameof(User), User), (nameof(RequesterGroup), RequesterGroup), (nameof(AgentGroup), AgentGroup) })
            if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException($"Set TicketWeave__Directory__{name}.");
        if (Host.Contains("://", StringComparison.Ordinal) || Port == 389) throw new InvalidOperationException("Directory__Host is a name without ldap://, and only LDAPS is supported. The usual port is 636.");
        if (IntervalMinutes is < 1 or > 1440) throw new InvalidOperationException("IntervalMinutes must be between 1 and 1440.");
        // These would quietly switch off the check of the certificate.
        if (Environment.GetEnvironmentVariables().Keys.Cast<string>().Any(k => k.StartsWith("LDAP", StringComparison.OrdinalIgnoreCase) || k.StartsWith("SSL_", StringComparison.OrdinalIgnoreCase) || k.StartsWith("OPENSSL", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Remove all environment variables that start with LDAP, SSL_ or OPENSSL. They can weaken the encrypted connection.");
    }
}

public sealed record LabFiles(string Directory)
{
    public static string DefaultDirectory => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TicketWeave", "lab");

    public string OwnerPassword => Path.Combine(Directory, "db-owner.pass");
    public string AppPassword => Path.Combine(Directory, "db-app.pass");
    public string AdminHash => Path.Combine(Directory, "admin.hash");
    /// <summary>Only with the directory connector, so not part of All.</summary>
    public string DirectoryDbPassword => Path.Combine(Directory, "db-directory.pass");
    public string DirectoryPassword => Path.Combine(Directory, "directory.pass");
    /// <summary>Only with the Microsoft sign-in.</summary>
    public string EntraSecret => Path.Combine(Directory, "entra-client.secret");
    public string DirectoryCa => Path.Combine(Directory, "directory-ca.pem");
    public IReadOnlyList<string> All => [OwnerPassword, AppPassword, AdminHash];
}
