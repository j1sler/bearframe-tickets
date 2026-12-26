using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.RegularExpressions;

namespace TicketWeave.Server.Infrastructure;

/// <summary>
/// A small certificate authority for tests. It can only vouch for names under lab.test, which do not exist on the
/// internet, so its key is of little use to a thief. The server never gets that key.
/// </summary>
public static partial class LabCertificates
{
    private const string Zone = "lab.test", Constraint = "2.5.29.30";

    /// <summary>Makes the authority if there is none yet, and a new certificate for the server. Returns when that one ends.</summary>
    public static DateTimeOffset Issue(string name, string authorityFolder, string serverFolder, TimeProvider clock)
    {
        if (name.Length > 253 || !Name().IsMatch(name)) throw new InvalidOperationException($"The name must be under {Zone}, for example tickets.{Zone}.");
        var now = clock.GetUtcNow();
        var (authorityFile, authorityKey) = (Path.Combine(authorityFolder, "ca.crt"), Path.Combine(authorityFolder, "ca.key"));
        // Never half of one: a new CA would replace the one that others trust already.
        if (File.Exists(authorityFile) != File.Exists(authorityKey))
            throw new InvalidOperationException("The lab CA is incomplete: ca.crt or ca.key is missing. Bring the file back, or delete both to start with a new CA that has to be trusted anew.");
        if (!File.Exists(authorityKey)) MakeAuthority(authorityFile, authorityKey, now);
        using var authority = X509Certificate2.CreateFromPemFile(authorityFile, authorityKey);
        // Windows and the server refuse what a CA for another zone signs, with a reason that does not lead here.
        if (authority.Extensions[Constraint]?.RawData.AsSpan().SequenceEqual(OnlyOurZone()) != true)
            throw new InvalidOperationException($"The lab CA in the folder ca is not limited to {Zone}, so an older version made it. Nothing was changed. Delete that folder yourself, run this again, and wherever the old ca.crt is trusted, remove it and trust the new one.");
        DateTimeOffset end = authority.NotAfter.ToUniversalTime(), until = now.AddDays(90);
        if (end < now.AddDays(7)) throw new InvalidOperationException("The lab CA ends soon. Delete its folder to make a new one, and replace ca.crt wherever it is trusted.");
        if (until > end) until = end;

        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=" + (name.Length > 64 ? Zone : name), key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName(name);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false)); // Server only.
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(authority, true, false));
        using var certificate = request.Create(authority, now.AddMinutes(-5), until, RandomNumberGenerator.GetBytes(16));
        // The certificate last: the server ignores the files until all of them fit together.
        Replace(Path.Combine(serverFolder, "ca.crt"), authority.ExportCertificatePem());
        Replace(Path.Combine(serverFolder, "server.key"), key.ExportPkcs8PrivateKeyPem());
        Replace(Path.Combine(serverFolder, "server.crt"), certificate.ExportCertificatePem());
        return until;
    }

    private static void MakeAuthority(string file, string keyFile, DateTimeOffset now)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=TicketWeave lab CA", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        request.CertificateExtensions.Add(new X509Extension(new Oid(Constraint), OnlyOurZone(), critical: true));
        using var authority = request.CreateSelfSigned(now.AddMinutes(-5), now.AddYears(1));
        Replace(keyFile, key.ExportPkcs8PrivateKeyPem());
        Replace(file, authority.ExportCertificatePem());
    }

    /// <summary>RFC 5280, 4.2.1.10: names under the zone are allowed, IP addresses are not.</summary>
    private static byte[] OnlyOurZone()
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0)))
            using (writer.PushSequence()) writer.WriteCharacterString(UniversalTagNumber.IA5String, Zone, new Asn1Tag(TagClass.ContextSpecific, 2));
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1)))
                foreach (var length in new[] { 8, 32 }) // Address and mask, all zero: every IPv4 and every IPv6 address.
                    using (writer.PushSequence()) writer.WriteOctetString(new byte[length], new Asn1Tag(TagClass.ContextSpecific, 7));
        }
        return writer.Encode();
    }

    private static void Replace(string path, string content)
    {
        var draft = $"{path}.{Guid.NewGuid():N}.new";
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        try
        {
            using (var writer = new StreamWriter(draft, new UTF8Encoding(false), options)) writer.Write(content);
            File.Move(draft, path, overwrite: true);
        }
        finally { File.Delete(draft); }
    }

    [GeneratedRegex(@"\A([a-z0-9]([a-z0-9-]{0,61}[a-z0-9])?\.)+lab\.test\z")] private static partial Regex Name();
}
