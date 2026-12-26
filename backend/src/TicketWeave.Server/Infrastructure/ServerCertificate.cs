using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace TicketWeave.Server.Infrastructure;

/// <summary>
/// The certificate for HTTPS, from two PEM files. A new one is used without a restart. One that cannot be right is not
/// used: at the start the server stops, later it keeps the one it has.
/// </summary>
public sealed class ServerCertificate : BackgroundService
{
    public static readonly TimeSpan Warning = TimeSpan.FromDays(30);
    private const string ServerUse = "1.3.6.1.5.5.7.3.1";
    private sealed record Loaded(SslStreamCertificateContext Context, DateTimeOffset Until, string Hash);

    private readonly ServerOptions _options;
    private readonly TimeProvider _clock;
    private readonly ILogger<ServerCertificate> _log;
    private volatile Loaded _current;
    private string? _refused;
    private DateTimeOffset _warned;

    public ServerCertificate(ServerOptions options, TimeProvider clock, ILogger<ServerCertificate> log)
    {
        (_options, _clock, _log) = (options, clock, log);
        _current = Load(ReadFiles());
    }

    public DateTimeOffset ExpiresAt => _current.Until;
    /// <summary>There is a newer file that cannot be used.</summary>
    public bool RenewalFailed => _refused is not null;

    /// <summary>Asked for every new connection, so a renewed certificate counts from the next one on.</summary>
    public SslServerAuthenticationOptions ForConnection() => new()
    {
        ServerCertificateContext = _current.Context, EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13, AllowRenegotiation = false,
    };

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(_options.CertificatePollSeconds));
        try { while (await timer.WaitForNextTickAsync(stoppingToken)) Check(); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Compares contents and not times or events, which are unreliable for files that come from another machine.</summary>
    public void Check()
    {
        var hash = "";
        try
        {
            var files = ReadFiles();
            hash = files.Hash;
            if (hash == _current.Hash) _refused = null;
            else
            {
                // Also what was refused before: one that starts tomorrow is right tomorrow. Only the log says it once.
                // The files are replaced one after the other. In between they do not match, and the next round tries again.
                _current = Load(files);
                _refused = null;
                _log.LogInformation("New certificate in use, valid until {Until:u}.", _current.Until);
            }
        }
        catch (InvalidOperationException e)
        {
            if (_refused != hash) _log.LogError("The new certificate is not used: {Reason} The current one is valid until {Until:u}.", e.Message, _current.Until);
            _refused = hash;
        }
        var now = _clock.GetUtcNow();
        if (_current.Until - now > Warning || now - _warned < TimeSpan.FromDays(1)) return;
        _warned = now;
        _log.LogWarning("The certificate ends at {Until:u}. Renew it before that, or nobody can sign in.", _current.Until);
    }

    private sealed record Files(string Certificates, string Key, string? Authority)
    {
        public string Hash => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\n', Certificates, Key, Authority))));
    }

    private Files ReadFiles()
    {
        try { return new Files(File.ReadAllText(_options.CertificatePath!), File.ReadAllText(_options.CertificateKeyPath!), _options.CertificateAuthorityPath is { } authority ? File.ReadAllText(authority) : null); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { throw new InvalidOperationException("The certificate, its key or the CA cannot be read."); }
    }

    private Loaded Load(Files files)
    {
        X509Certificate2 own;
        var others = new X509Certificate2Collection();
        try
        {
            own = X509Certificate2.CreateFromPem(files.Certificates, files.Key); // The first one in the file has to belong to the key.
            others.ImportFromPem(files.Certificates);
            others.RemoveAt(0);
        }
        catch (Exception e) when (e is CryptographicException or ArgumentException) { throw new InvalidOperationException("The certificate and its key do not fit together, or one of them is damaged."); }
        var now = _clock.GetUtcNow();
        if (now < own.NotBefore.ToUniversalTime() || now >= own.NotAfter.ToUniversalTime()) throw new InvalidOperationException("The certificate is expired or not valid yet.");
        foreach (var host in _options.AllowedHosts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            if (!own.MatchesHostname(host)) throw new InvalidOperationException($"The certificate is not for {host}. AllowedHosts and the certificate must name the same hosts.");
        if (own.Extensions.OfType<X509EnhancedKeyUsageExtension>().FirstOrDefault() is { } usage && !usage.EnhancedKeyUsages.Cast<Oid>().Any(o => o.Value == ServerUse))
            throw new InvalidOperationException("The certificate is not meant for servers.");
        var until = files.Authority is null ? others.Append(own).Min(c => c.NotAfter) : CheckChain(own, others, files.Authority, now);
        if (OperatingSystem.IsWindows())
        {
            // .NET would write them into the certificate store of this PC.
            if (others.Count > 0) throw new InvalidOperationException("Certificates with intermediates are supported in the container only.");
            // Windows cannot use a key that exists only in memory for TLS.
            using var pem = own;
            own = X509CertificateLoader.LoadPkcs12(pem.Export(X509ContentType.Pkcs12), null);
        }
        return new Loaded(SslStreamCertificateContext.Create(own, others, offline: true), until.ToUniversalTime(), files.Hash);
    }

    /// <summary>Builds the chain like a browser that trusts only this CA, but without asking whether something was revoked. Returns when the first certificate of the chain ends.</summary>
    private static DateTime CheckChain(X509Certificate2 own, X509Certificate2Collection others, string authority, DateTimeOffset now)
    {
        using var chain = new X509Chain();
        var policy = chain.ChainPolicy;
        (policy.TrustMode, policy.RevocationMode, policy.DisableCertificateDownloads, policy.VerificationTime) = (X509ChainTrustMode.CustomRootTrust, X509RevocationMode.NoCheck, true, now.LocalDateTime);
        policy.ApplicationPolicy.Add(new Oid(ServerUse));
        policy.ExtraStore.AddRange(others);
        try { policy.CustomTrustStore.ImportFromPem(authority); }
        catch (CryptographicException) { throw new InvalidOperationException("The file with the CA is damaged."); }
        var elements = chain.Build(own) ? chain.ChainElements.Select(e => e.Certificate).ToList() : [];
        // What is in between has to be in our file. Anything found elsewhere on this machine is of no use to a browser.
        if (elements.Count < 2 || elements[1..^1].Any(c => !others.Any(o => o.RawDataMemory.Span.SequenceEqual(c.RawDataMemory.Span))))
            throw new InvalidOperationException("Browsers that trust the CA would refuse this certificate. It comes from another CA, or one in between is missing or expired.");
        return elements.Min(c => c.NotAfter);
    }
}
