using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>HTTPS and what more than one person needs. Real certificates in a browser are tested by smoke-https.mjs.</summary>
public sealed class HttpsTests(Postgres postgres)
{
    public static (string Certificate, string Key) Make(string[]? names = null, double fromDays = -1, double untilDays = 90)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var alternatives = new SubjectAlternativeNameBuilder();
        foreach (var name in names ?? ["localhost", "127.0.0.1"])
            if (IPAddress.TryParse(name, out var address)) alternatives.AddIpAddress(address); else alternatives.AddDnsName(name);
        request.CertificateExtensions.Add(alternatives.Build());
        using var certificate = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(fromDays), DateTimeOffset.UtcNow.AddDays(untilDays));
        return (certificate.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
    }

    private sealed class Folder : IDisposable
    {
        public string Path { get; } = Directory.CreateTempSubdirectory("ticketweave-tls-").FullName;
        public string Certificate => System.IO.Path.Combine(Path, "server.crt");
        public string Key => System.IO.Path.Combine(Path, "server.key");
        public void Write((string Certificate, string Key) pair) { File.WriteAllText(Certificate, pair.Certificate); File.WriteAllText(Key, pair.Key); }
        public void Dispose() => Directory.Delete(Path, true);
    }

    private static SocketsHttpHandler Anything() => new() { SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } };

    /// <summary>What the server shows to the next one who connects.</summary>
    private static async Task<(string Certificate, string Protocol)> ShownAsync(Uri address)
    {
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(IPAddress.Loopback, address.Port, Ct);
        await using var tls = new SslStream(tcp.GetStream());
        await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost", RemoteCertificateValidationCallback = (_, _, _, _) => true, ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11] }, Ct);
        return (new X509Certificate2(tls.RemoteCertificate!).ExportCertificatePem(), tls.NegotiatedApplicationProtocol.ToString());
    }

    [Fact]
    public async Task A_renewed_certificate_is_used_at_once_and_a_bad_one_never()
    {
        using var folder = new Folder();
        var first = Make(untilDays: 40);
        folder.Write(first);
        await using var lab = await Lab.StartAsync(postgres, o => (o.CertificatePath, o.CertificateKeyPath, o.CertificatePollSeconds) = (folder.Certificate, folder.Key, 86_400));
        var watcher = lab.App.Services.GetRequiredService<ServerCertificate>();
        Assert.Equal((first.Certificate, "h2"), await ShownAsync(lab.Address));
        using var admin = new Browser(lab.Address, Anything());
        await admin.SignInAsync("admin", postgres.AdminPassword);
        Task<CertificateInfo> InfoAsync() => admin.GetAsync<CertificateInfo>("/api/v1/certificate");
        Assert.False((await InfoAsync()).RenewalFailed);

        var good = Make();
        foreach (var (what, bad) in new Dictionary<string, (string, string)>
        {
            ["key of the old one"] = (good.Certificate, first.Key), ["expired"] = Make(fromDays: -9, untilDays: -1), ["not yet valid"] = Make(fromDays: 1), ["other name"] = Make(["tickets.lab.test"]),
            ["one name missing"] = Make(["localhost"]), ["text"] = ("hello", good.Key), ["empty"] = ("", ""),
        })
        {
            folder.Write(bad);
            watcher.Check();
            Assert.True((await InfoAsync()).RenewalFailed, what);
            Assert.Equal(first.Certificate, (await ShownAsync(lab.Address)).Certificate);
        }
        File.Delete(folder.Key);
        watcher.Check();
        Assert.True(watcher.RenewalFailed);

        folder.Write(good);
        watcher.Check();
        Assert.Equal(good.Certificate, (await ShownAsync(lab.Address)).Certificate);
        var info = await InfoAsync(); // Over the connection from before, which goes on.
        Assert.False(info.RenewalFailed);
        Assert.InRange(info.ExpiresAt!.Value - DateTimeOffset.UtcNow, TimeSpan.FromDays(89), TimeSpan.FromDays(91));
        Assert.Contains("New certificate in use", lab.Logs.Text);
        Assert.DoesNotContain("PRIVATE KEY", lab.Logs.Text);

        // A reminder in the log, once a day.
        int Reminders() => lab.Logs.Text.Split("Renew it before that").Length - 1;
        Assert.Equal(0, Reminders());
        lab.Clock.Advance(TimeSpan.FromDays(61));
        watcher.Check();
        watcher.Check();
        Assert.Equal(1, Reminders());
    }

    [Fact]
    public async Task The_server_does_not_start_with_a_certificate_nobody_can_trust()
    {
        using var folder = new Folder();
        foreach (var bad in new[] { Make(fromDays: -9, untilDays: -1), Make(["tickets.lab.test"]), (Make().Certificate, Make().Key), ("", "") })
        {
            folder.Write(bad);
            await Assert.ThrowsAsync<InvalidOperationException>(() => Lab.StartAsync(postgres, o => (o.CertificatePath, o.CertificateKeyPath) = (folder.Certificate, folder.Key)));
        }
    }

    /// <summary>A CA, one step in between, and certificates from there.</summary>
    private sealed class Company
    {
        private static readonly X509KeyUsageExtension Signs = new(X509KeyUsageFlags.KeyCertSign, true);
        private readonly X509Certificate2 _root, _step;
        public string Root => _root.ExportCertificatePem();
        public string Step => _step.ExportCertificatePem();

        public Company(double stepDays = 50)
        {
            using var key = RSA.Create(2048);
            var root = new CertificateRequest("CN=Test root " + Guid.NewGuid(), key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) { CertificateExtensions = { new X509BasicConstraintsExtension(true, false, 0, true), Signs } };
            _root = root.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-20), DateTimeOffset.UtcNow.AddDays(400));
            var stepKey = RSA.Create(2048);
            var step = new CertificateRequest("CN=Test step " + Guid.NewGuid(), stepKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1) { CertificateExtensions = { new X509BasicConstraintsExtension(true, false, 0, true), Signs } };
            _step = step.Create(_root, DateTimeOffset.UtcNow.AddDays(-10), DateTimeOffset.UtcNow.AddDays(stepDays), [7]).CopyWithPrivateKey(stepKey);
        }

        public (string Certificate, string Key) Issue(bool direct, string use = "1.3.6.1.5.5.7.3.1", double from = -5)
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=test", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("localhost");
            names.AddIpAddress(IPAddress.Loopback);
            request.CertificateExtensions.Add(names.Build());
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(use)], false));
            // Signed without a look at the dates, as a careless CA would.
            var issuer = direct ? _root : _step;
            using var made = request.Create(issuer.SubjectName, X509SignatureGenerator.CreateForRSA(issuer.GetRSAPrivateKey()!, RSASignaturePadding.Pkcs1), DateTimeOffset.UtcNow.AddDays(from), DateTimeOffset.UtcNow.AddDays(90), RandomNumberGenerator.GetBytes(8));
            return (made.ExportCertificatePem(), key.ExportPkcs8PrivateKeyPem());
        }
    }

    [Fact]
    public async Task A_certificate_that_browsers_would_refuse_does_not_replace_a_good_one()
    {
        using var folder = new Folder();
        var authority = Path.Combine(folder.Path, "ca.crt");
        var (company, other, late) = (new Company(), new Company(), new Company(stepDays: -2));
        void Put(Company trusted, (string Certificate, string Key) pair) { File.WriteAllText(authority, trusted.Root); folder.Write(pair); }
        var good = company.Issue(direct: true);
        Put(company, good);
        await using var lab = await Lab.StartAsync(postgres, o => (o.CertificatePath, o.CertificateKeyPath, o.CertificateAuthorityPath, o.CertificatePollSeconds) = (folder.Certificate, folder.Key, authority, 86_400));
        var watcher = lab.App.Services.GetRequiredService<ServerCertificate>();
        void Refused(string why, string reason)
        {
            watcher.Check();
            Assert.True(watcher.RenewalFailed, why);
            Assert.Contains(reason, lab.Logs.Text);
        }
        Put(company, company.Issue(direct: false));
        Refused("step in between missing", "one in between is missing");
        Put(company, other.Issue(direct: true));
        Refused("other CA", "one in between is missing");
        var expired = late.Issue(direct: false);
        Put(late, (expired.Certificate + "\n" + late.Step, expired.Key));
        Refused("step in between expired", "one in between is missing");
        // The step is known to the server through the wrong file, so browsers would not get it.
        Put(company, company.Issue(direct: false));
        File.AppendAllText(authority, "\n" + company.Step);
        Refused("step only in the CA file", "one in between is missing");
        Put(company, company.Issue(direct: true, use: "1.3.6.1.5.5.7.3.2"));
        Refused("for people, not for servers", "not meant for servers");
        Put(company, good);
        File.WriteAllText(authority, "hello");
        Refused("no CA in the file", "one in between is missing");
        Assert.Equal(good.Certificate, (await ShownAsync(lab.Address)).Certificate);

        // Put in place early: refused today, and used without another touch as soon as it is valid.
        var early = company.Issue(direct: true, from: 1);
        Put(company, early);
        Refused("not valid yet", "expired or not valid yet");
        lab.Clock.Advance(TimeSpan.FromDays(2));
        watcher.Check();
        Assert.False(watcher.RenewalFailed);
        Assert.Equal(early.Certificate, (await ShownAsync(lab.Address)).Certificate);

        Put(company, company.Issue(direct: true));
        watcher.Check();
        Assert.False(watcher.RenewalFailed);
        Assert.NotEqual(good.Certificate, (await ShownAsync(lab.Address)).Certificate);
    }

    [Fact]
    public async Task Browsers_are_told_to_stay_with_https_and_plain_http_gets_no_answer()
    {
        using var folder = new Folder();
        folder.Write(Make());
        await using var lab = await Lab.StartAsync(postgres, o => (o.CertificatePath, o.CertificateKeyPath) = (folder.Certificate, folder.Key));
        using var secure = new HttpClient(Anything()) { BaseAddress = lab.Address };
        using (var answer = await secure.GetAsync("/api/v1/session", Ct)) Assert.Equal("max-age=86400", answer.Headers.GetValues("Strict-Transport-Security").Single());
        using var plain = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        await Assert.ThrowsAsync<HttpRequestException>(() => plain.GetAsync($"http://127.0.0.1:{lab.Address.Port}/api/v1/session", Ct));

        await using var local = await Lab.StartAsync(postgres);
        using var admin = await local.AdminAsync();
        using (var answer = await admin.Get("/api/v1/session")) Assert.False(answer.Headers.Contains("Strict-Transport-Security"));
        Assert.Equal(new CertificateInfo(false, null, false), await admin.GetAsync<CertificateInfo>("/api/v1/certificate"));
    }

    [Fact]
    public void The_lab_authority_vouches_only_for_names_that_do_not_exist()
    {
        using var ca = new Folder();
        using var server = new Folder();
        LabCertificates.Issue("tickets.lab.test", ca.Path, server.Path, TimeProvider.System);
        var root = File.ReadAllText(Path.Combine(ca.Path, "ca.crt"));
        using var authority = X509Certificate2.CreateFromPemFile(Path.Combine(ca.Path, "ca.crt"), Path.Combine(ca.Path, "ca.key"));
        bool Trusted(X509Certificate2 certificate)
        {
            using var chain = new X509Chain();
            (chain.ChainPolicy.TrustMode, chain.ChainPolicy.RevocationMode, chain.ChainPolicy.DisableCertificateDownloads) = (X509ChainTrustMode.CustomRootTrust, X509RevocationMode.NoCheck, true);
            chain.ChainPolicy.CustomTrustStore.Add(authority);
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid("1.3.6.1.5.5.7.3.1"));
            return chain.Build(certificate);
        }
        using (var made = X509Certificate2.CreateFromPemFile(server.Certificate, server.Key)) Assert.True(Trusted(made) && made.MatchesHostname("tickets.lab.test") && !made.MatchesHostname("other.lab.test"));

        // Someone with the stolen key.
        X509Certificate2 Forge(Action<SubjectAlternativeNameBuilder> names)
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=x", key, HashAlgorithmName.SHA256);
            var builder = new SubjectAlternativeNameBuilder();
            names(builder);
            request.CertificateExtensions.Add(builder.Build());
            return request.Create(authority, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddDays(1), [1, 2, 3]);
        }
        using (var good = Forge(n => n.AddDnsName("other.lab.test"))) Assert.True(Trusted(good)); // So the next ones fail because of the name.
        foreach (var name in new[] { "bank.example", "evillab.test", "lab.test.com" }) using (var bad = Forge(n => n.AddDnsName(name))) Assert.False(Trusted(bad), name);
        foreach (var address in new[] { "192.168.1.1", "2001:db8::1" }) using (var bad = Forge(n => n.AddIpAddress(IPAddress.Parse(address)))) Assert.False(Trusted(bad), address);

        foreach (var name in new[] { "tickets.example.com", "tickets.lab.example", "tickets.labxtest", "lab.test", "*.lab.test", "TICKETS.lab.test", "a..lab.test", "../x.lab.test", "x.lab.test\n" })
            Assert.Throws<InvalidOperationException>(() => LabCertificates.Issue(name, ca.Path, server.Path, TimeProvider.System));
        // A second one comes from the same authority, so nothing has to be trusted anew.
        var before = File.ReadAllText(server.Certificate);
        LabCertificates.Issue("tickets.lab.test", ca.Path, server.Path, TimeProvider.System);
        Assert.Equal(root, File.ReadAllText(Path.Combine(ca.Path, "ca.crt")));
        Assert.NotEqual(before, File.ReadAllText(server.Certificate));
        Assert.Equal(root, File.ReadAllText(Path.Combine(server.Path, "ca.crt")));
        Assert.Equal(["ca.crt", "server.crt", "server.key"], Directory.GetFiles(server.Path).Select(Path.GetFileName).Order()); // No drafts, no key of the CA.

        // Half a CA is no reason to make a new one that nobody trusts.
        foreach (var lost in new[] { "ca.key", "ca.crt" })
        {
            var (from, aside) = (Path.Combine(ca.Path, lost), Path.Combine(ca.Path, "aside"));
            File.Move(from, aside);
            var rest = Directory.GetFiles(ca.Path).Order().Select(File.ReadAllText).ToList();
            Assert.Throws<InvalidOperationException>(() => LabCertificates.Issue("tickets.lab.test", ca.Path, server.Path, TimeProvider.System));
            Assert.Equal(rest, Directory.GetFiles(ca.Path).Order().Select(File.ReadAllText));
            File.Move(aside, from);
        }
    }

    [Fact]
    public void A_lab_CA_for_another_zone_is_refused_and_left_alone()
    {
        using var ca = new Folder();
        using var server = new Folder();
        byte[] otherZone = [0x30, 17, 0xA0, 15, 0x30, 13, 0x82, 11, .. "lab.example"u8]; // The limit of a CA from before lab.test.
        foreach (var limit in new[] { otherZone, null })
        {
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=TicketWeave lab CA", key, HashAlgorithmName.SHA256);
            request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
            request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
            if (limit is not null) request.CertificateExtensions.Add(new X509Extension(new Oid("2.5.29.30"), limit, critical: true));
            using var old = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddYears(1));
            File.WriteAllText(Path.Combine(ca.Path, "ca.crt"), old.ExportCertificatePem());
            File.WriteAllText(Path.Combine(ca.Path, "ca.key"), key.ExportPkcs8PrivateKeyPem());
            var before = Directory.GetFiles(ca.Path).Order().Select(File.ReadAllText).ToList();

            var error = Assert.Throws<InvalidOperationException>(() => LabCertificates.Issue("tickets.lab.test", ca.Path, server.Path, TimeProvider.System));
            Assert.Contains("Delete that folder yourself", error.Message);
            Assert.Equal(before, Directory.GetFiles(ca.Path).Order().Select(File.ReadAllText));
            Assert.Empty(Directory.GetFiles(server.Path));
        }
    }

    [Fact]
    public async Task The_door_passes_everything_on_and_nothing_else()
    {
        using var stop = new CancellationTokenSource();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        var door = Door.RunAsync(port, "127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port, stop.Token);
        Assert.True(await Door.IsOpenAsync(port));
        (await server.AcceptTcpClientAsync(Ct)).Dispose(); // From the check.

        var sent = RandomNumberGenerator.GetBytes(3_000_000);
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            using var other = await server.AcceptTcpClientAsync(Ct);
            var (near, far) = (client.GetStream(), other.GetStream());
            var writing = Task.Run(async () => { await near.WriteAsync(sent, Ct); client.Client.Shutdown(SocketShutdown.Send); }, Ct);
            using var received = new MemoryStream();
            await far.CopyToAsync(received, Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);
            await writing;
            Assert.Equal(sent, received.ToArray());
            // The other direction still works after this one has ended.
            await far.WriteAsync("answer"u8.ToArray(), Ct);
            other.Client.Shutdown(SocketShutdown.Send);
            Assert.Equal("answer", await new StreamReader(near).ReadToEndAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }
        // Server gone: the caller is not left waiting.
        server.Stop();
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port, Ct);
            Assert.Equal(0, await client.GetStream().ReadAsync(new byte[1], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }
        await stop.CancelAsync();
        await door.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    [Fact]
    public async Task A_connection_on_which_nothing_happens_gives_its_place_back()
    {
        using var stop = new CancellationTokenSource();
        using var server = new TcpListener(IPAddress.Loopback, 0);
        server.Start();
        var free = new TcpListener(IPAddress.Loopback, 0);
        free.Start();
        var port = ((IPEndPoint)free.LocalEndpoint).Port;
        free.Stop();
        var door = Door.RunAsync(port, "127.0.0.1", ((IPEndPoint)server.LocalEndpoint).Port, stop.Token, TimeSpan.FromSeconds(1), most: 2);
        async Task<(TcpClient Near, TcpClient Far)> OpenAsync()
        {
            var near = new TcpClient();
            await near.ConnectAsync(IPAddress.Loopback, port, Ct);
            return (near, await server.AcceptTcpClientAsync(Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(10), Ct));
        }
        // Both places are taken: by one where nobody says anything, and by one that is closed on one side only.
        var silent = await OpenAsync();
        var half = await OpenAsync();
        half.Near.Client.Shutdown(SocketShutdown.Send);
        // The third gets a turn when the first two have had their time.
        var third = await OpenAsync();
        // One that is slow but alive stays, much longer than the limit.
        var stream = third.Far.GetStream();
        for (var i = 0; i < 6; i++)
        {
            await third.Near.GetStream().WriteAsync(new byte[] { (byte)i }, Ct);
            var got = new byte[1];
            Assert.Equal(1, await stream.ReadAsync(got, Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct));
            Assert.Equal(i, got[0]);
            await Task.Delay(400, Ct);
        }
        // An error on the side of the server reaches the caller at once.
        third.Far.Client.LingerState = new LingerOption(true, 0);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        third.Far.Close();
        try { Assert.Equal(0, await third.Near.GetStream().ReadAsync(new byte[1], Ct).AsTask().WaitAsync(TimeSpan.FromSeconds(5), Ct)); }
        catch (IOException) { }
        Assert.True(clock.ElapsedMilliseconds < 800);
        var last = await OpenAsync();
        foreach (var c in new[] { silent, half, third, last }) { c.Near.Dispose(); c.Far.Dispose(); }
        await stop.CancelAsync();
        await door.WaitAsync(TimeSpan.FromSeconds(5), Ct);
    }

    /// <summary>This PC answers on all addresses from 127.0.0.1 to 127.255.255.254, so each can stand for another computer.</summary>
    private static Browser From(string address, Lab lab) => new(lab.Address, new SocketsHttpHandler
    {
        ConnectCallback = async (c, ct) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            socket.Bind(new IPEndPoint(IPAddress.Parse(address), 0));
            await socket.ConnectAsync(c.DnsEndPoint.Host, c.DnsEndPoint.Port, ct);
            return new NetworkStream(socket, true);
        },
    });

    [Fact]
    public async Task One_computer_cannot_use_up_the_sign_ins_of_the_others()
    {
        await using var lab = await Lab.StartAsync(postgres, o => (o.SignInsPerMinute, o.SignInsPerMinuteTotal, o.LockoutAttempts) = (3, 8, 1000));
        async Task<string> TryAsync(string address, int times)
        {
            using var browser = From(address, lab);
            await browser.RefreshAsync();
            List<int> results = [];
            for (var i = 0; i < times; i++)
                using (var answer = await browser.Post("/api/v1/session", new SignInRequest("nobody", "wrong-password-" + i))) results.Add((int)answer.StatusCode);
            return string.Join(' ', results);
        }
        Assert.Equal("401 401 401 429 429 429 429 429 429 429", await TryAsync("127.0.0.2", 10));
        using (var other = From("127.0.0.3", lab)) await other.SignInAsync("admin", postgres.AdminPassword); // Not affected.
        Assert.Equal("401 401 401 429", await TryAsync("127.0.0.4", 4));
        // Seven so far. Many computers together do not get further than the total.
        Assert.Equal("401 429 429", await TryAsync("127.0.0.5", 3));
        Assert.Equal("429", await TryAsync("127.0.0.6", 1));
    }

    [Theory]
    [InlineData("::ffff:192.0.2.11", "192.0.2.11")]
    [InlineData("192.0.2.11", "192.0.2.11")]
    [InlineData("2001:db8:1:2:3:4:5:6", "20010DB800010002")]
    [InlineData("2001:db8:1:2:ffff::1", "20010DB800010002")]
    public void Addresses_of_one_network_count_as_one(string address, string counted) => Assert.Equal(counted, RateLimits.Address(IPAddress.Parse(address)));

    [Fact]
    public async Task A_password_from_an_administrator_opens_only_the_way_to_a_new_one()
    {
        await using var lab = await Lab.StartAsync(postgres);
        using var admin = await lab.AdminAsync();
        Assert.False((await admin.RefreshAsync()).User!.MustChangePassword);
        var made = await admin.PostAsync<UserInfo>("/api/v1/users", new CreateUserRequest("lena.park", "Lena Park", UserRole.Requester, Lab.Password));
        using var lena = await lab.SignInAsync("lena.park");
        Assert.True((await lena.RefreshAsync()).User!.MustChangePassword);
        await lena.Get("/api/v1/tickets").ShouldFailAsync(403, "password_change_required");
        await lena.Post("/api/v1/tickets", new CreateTicketRequest("Title", "Text", TicketType.Request, TicketCategory.Access)).ShouldFailAsync(403, "password_change_required");

        const string own = "her-own-synthetic-password";
        await lena.Post("/api/v1/session/password", new ChangePasswordRequest("not-the-first-password", own)).ShouldFailAsync(422, "password_wrong");
        await lena.Post("/api/v1/session/password", new ChangePasswordRequest(Lab.Password, Lab.Password)).ShouldFailAsync(422, "password_same");
        Assert.True((await lena.RefreshAsync()).User!.MustChangePassword);
        lena.Accept(await lena.PostAsync<SessionInfo>("/api/v1/session/password", new ChangePasswordRequest(Lab.Password, own)));
        Assert.False(lena.User.MustChangePassword);
        await lena.CreateAsync();

        // A reset puts the password back into someone else's hands.
        var version = (await admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=lena")).Items.Single().Version;
        (await admin.Post($"/api/v1/users/{made.Id}/password", new SetPasswordRequest(version, Lab.Password))).EnsureSuccessStatusCode();
        await lena.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        using var again = await lab.SignInAsync("lena.park");
        await again.Get("/api/v1/tickets").ShouldFailAsync(403, "password_change_required");
        (await again.SendAsync(HttpMethod.Delete, "/api/v1/session")).EnsureSuccessStatusCode(); // Leaving is always possible.
        Assert.Equal(1, await lab.DbAsync(db => db.Users.CountAsync(u => u.MustChangePassword, Ct)));
    }
}
