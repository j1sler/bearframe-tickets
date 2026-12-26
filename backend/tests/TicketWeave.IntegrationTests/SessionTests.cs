using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

public sealed class SessionTests(Postgres postgres) : IAsyncLifetime
{
    private Lab _lab = null!;
    public async ValueTask InitializeAsync() => _lab = await Lab.StartAsync(postgres);
    public ValueTask DisposeAsync() => _lab.DisposeAsync();

    private static Task<HttpResponseMessage> TrySignIn(Browser b, string name, string password) => b.Post("/api/v1/session", new SignInRequest(name, password));

    [Fact]
    public async Task Failed_sign_ins_look_the_same_and_never_record_what_was_typed()
    {
        using var user = await _lab.UserAsync(UserRole.Requester, "Lena Park", "lena.park");
        using var gone = await _lab.UserAsync(UserRole.Requester, "Former Person", "former.person");
        using var admin = await _lab.AdminAsync();
        await admin.PatchAsync<UserInfo>($"/api/v1/users/{gone.User.Id}", new UpdateUserRequest(1, Disabled: true));

        using var b = _lab.NewBrowser();
        await b.RefreshAsync();
        const string typed = "my-real-password-by-mistake";
        var answers = new List<string>();
        foreach (var (name, password) in new[] { ("lena.park", typed), (typed, "x"), ("former.person", Lab.Password), ("service-monitor", ""), ("service-monitor", "x") })
            if (password != "") answers.Add(System.Text.RegularExpressions.Regex.Replace(await TrySignIn(b, name, password).ShouldFailAsync(401, "sign_in_failed"), "\"traceId\":\"[^\"]*\"", ""));
        Assert.Single(answers.Distinct());

        var log = await _lab.DbAsync(db => db.AuditEvents.Where(e => e.Outcome == "denied").ToListAsync(Ct));
        Assert.Equal(new[] { "Former Person", "Lena Park", "BearFrame Monitor", "unknown" }.Order(), log.Select(e => e.Actor).Order());
        Assert.DoesNotContain(typed, System.Text.Json.JsonSerializer.Serialize(log) + _lab.Logs.Text);
    }

    [Fact]
    public async Task Too_many_wrong_passwords_lock_the_account_for_a_while()
    {
        using var user = await _lab.UserAsync(UserRole.Requester, "Lena Park", "lena.park");
        using var b = _lab.NewBrowser();
        await b.RefreshAsync();
        for (var i = 0; i < _lab.Options.LockoutAttempts; i++) await TrySignIn(b, "lena.park", "wrong-password-here").ShouldFailAsync(401, "sign_in_failed");
        await TrySignIn(b, "lena.park", Lab.Password).ShouldFailAsync(401, "sign_in_failed");
        await user.ListAsync(); // Existing sessions go on, so a stranger cannot throw someone out.
        // Identity uses the system clock for this, so the end of the lockout is moved instead of the clock.
        await _lab.DbAsync(db => db.Users.Where(u => u.UserName == "lena.park").ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddSeconds(-1)), Ct));
        (await TrySignIn(b, "lena.park", Lab.Password)).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task Sign_ins_and_writes_are_rate_limited()
    {
        await using var strict = await Lab.StartAsync(postgres, o => { o.SignInsPerMinute = 3; o.WritesPerMinute = 6; });
        using var b = strict.NewBrowser();
        await b.SignInAsync("admin", postgres.AdminPassword);
        await TrySignIn(b, "admin", "wrong-password-here").ShouldFailAsync(401, "sign_in_failed");
        await TrySignIn(b, "admin", "wrong-password-here").ShouldFailAsync(401, "sign_in_failed");
        await TrySignIn(b, "admin", postgres.AdminPassword).ShouldFailAsync(429, "rate_limited");
        var codes = new List<int>();
        for (var i = 0; i < 8; i++) { using var r = await b.Post("/api/v1/tickets", "{}"); codes.Add((int)r.StatusCode); }
        Assert.Contains(400, codes);
        Assert.Equal(429, codes[^1]);
        await b.ListAsync(); // Reading still works.
    }

    [Fact]
    public async Task Sessions_end_on_sign_out_expiry_disabling_role_change_and_new_password()
    {
        using var admin = await _lab.AdminAsync();

        // A copy of the cookie is worthless after sign-out.
        using var user = await _lab.UserAsync(UserRole.Agent, "Alex Morgan", "alex.morgan");
        using var thief = _lab.NewBrowser();
        thief.Cookies.Add(user.Cookies.GetAllCookies());
        await thief.ListAsync();
        (await user.SendAsync(HttpMethod.Delete, "/api/v1/session")).EnsureSuccessStatusCode();
        await thief.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");

        // A new role ends the session, so rights never linger.
        await user.SignInAsync("alex.morgan", Lab.Password);
        await admin.PatchAsync<UserInfo>($"/api/v1/users/{user.User.Id}", new UpdateUserRequest(1, Role: UserRole.Requester));
        await user.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        await user.SignInAsync("alex.morgan", Lab.Password);
        Assert.Equal(UserRole.Requester, user.User.Role);
        await user.Get("/api/v1/people/assignable").ShouldFailAsync(403, "forbidden");

        // A new password ends all other sessions and keeps this one.
        using var elsewhere = await _lab.SignInAsync("alex.morgan");
        const string changed = "another-synthetic-password";
        await user.Post("/api/v1/session/password", new ChangePasswordRequest("not-the-password", changed)).ShouldFailAsync(422, "password_wrong");
        user.Accept(await user.PostAsync<SessionInfo>("/api/v1/session/password", new ChangePasswordRequest(Lab.Password, changed)));
        await user.CreateAsync();
        await elsewhere.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");

        // A reset by the administrator ends it too.
        (await admin.Post($"/api/v1/users/{user.User.Id}/password", new SetPasswordRequest(3, Lab.Password))).EnsureSuccessStatusCode();
        await user.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        await user.SignInAsync("alex.morgan", Lab.Password);
        await admin.PatchAsync<UserInfo>($"/api/v1/users/{user.User.Id}", new UpdateUserRequest(4, Disabled: true));
        await user.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");

        _lab.Clock.Advance(TimeSpan.FromHours(_lab.Options.SessionHours) + TimeSpan.FromMinutes(1));
        await admin.Get("/api/v1/users").ShouldFailAsync(401, "unauthenticated");
    }

    [Fact]
    public async Task The_server_checks_expiry_itself_and_does_not_rely_on_the_cookie()
    {
        using var admin = await _lab.AdminAsync();
        await _lab.DbAsync(db => db.Sessions.ExecuteUpdateAsync(s => s.SetProperty(x => x.ExpiresAt, DateTimeOffset.UtcNow.AddMinutes(-1)), Ct));
        await admin.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
    }

    [Fact]
    public async Task An_older_password_hash_is_upgraded_without_ending_any_session()
    {
        static int Rounds(string hash) => (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(Convert.FromBase64String(hash).AsSpan(5));
        Task<string> Hash() => _lab.DbAsync(db => db.Users.Where(u => u.UserName == "lena.park").Select(u => u.PasswordHash!).SingleAsync(Ct));
        async Task MakeOld()
        {
            var old = new Microsoft.AspNetCore.Identity.PasswordHasher<Server.Data.AppUser>().HashPassword(null!, Lab.Password);
            Assert.Equal(100_000, Rounds(old));
            await _lab.DbAsync(db => db.Users.Where(u => u.UserName == "lena.park").ExecuteUpdateAsync(s => s.SetProperty(u => u.PasswordHash, old), Ct));
        }
        using var first = await _lab.UserAsync(UserRole.Requester, "Lena Park", "lena.park");
        Assert.Equal(Passwords.Iterations, Rounds(await Hash()));

        await MakeOld();
        using var second = await _lab.SignInAsync("lena.park");
        Assert.Equal(Passwords.Iterations, Rounds(await Hash()));
        await first.ListAsync();
        await second.ListAsync();

        await MakeOld();
        await second.PostAsync<SessionInfo>("/api/v1/session/password", new ChangePasswordRequest(Lab.Password, "another-synthetic-password"));
        Assert.Equal(Passwords.Iterations, Rounds(await Hash()));
        Assert.Equal(Passwords.Iterations, Rounds(await File.ReadAllTextAsync(_lab.Options.Files.AdminHash, Ct)));
    }

    [Fact]
    public async Task Signing_in_again_replaces_the_session()
    {
        using var b = await _lab.AdminAsync();
        using var old = _lab.NewBrowser();
        old.Cookies.Add(b.Cookies.GetAllCookies());
        await b.SignInAsync("admin", postgres.AdminPassword);
        await old.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        await b.ListAsync();
    }

    [Fact]
    public async Task Every_write_needs_the_matching_token()
    {
        using var victim = await _lab.AdminAsync();
        using var other = await _lab.UserAsync(UserRole.Agent, "Alex Morgan");
        var good = victim.Token;
        foreach (var bad in new[] { null, "nonsense", other.Token })
        {
            victim.Token = bad;
            await victim.Post("/api/v1/users", new CreateUserRequest("new.user", "New", UserRole.Admin, Lab.Password)).ShouldFailAsync(400, "csrf_invalid");
            await victim.Patch($"/api/v1/users/{other.User.Id}", new UpdateUserRequest(1, Role: UserRole.Admin)).ShouldFailAsync(400, "csrf_invalid");
            await victim.SendAsync(HttpMethod.Delete, "/api/v1/session").ShouldFailAsync(400, "csrf_invalid");
        }
        victim.Token = good;
        await victim.PostAsync<UserInfo>("/api/v1/users", new CreateUserRequest("new.user", "New", UserRole.Agent, Lab.Password));

        using var login = _lab.NewBrowser();
        await TrySignIn(login, "admin", postgres.AdminPassword).ShouldFailAsync(400, "csrf_invalid");
    }

    [Fact]
    public async Task Cookies_are_strict_and_other_websites_get_no_access()
    {
        using var admin = await _lab.AdminAsync();
        using var b = _lab.NewBrowser();
        await b.RefreshAsync();
        using var response = await TrySignIn(b, "admin", postgres.AdminPassword);
        var session = response.Headers.GetValues("Set-Cookie").Single(c => c.StartsWith("ticketweave-session="));
        Assert.Contains("httponly", session);
        Assert.Contains("samesite=strict", session);

        using var cross = new HttpRequestMessage(HttpMethod.Get, "/api/v1/session");
        cross.Headers.Add("Origin", "http://evil.example");
        using var answer = await b.Http.SendAsync(cross, Ct);
        Assert.False(answer.Headers.Contains("Access-Control-Allow-Origin"));
        Assert.Contains("default-src 'none'", answer.Headers.GetValues("Content-Security-Policy").Single());
        Assert.Contains("no-store", answer.Headers.CacheControl!.ToString());

        // DNS rebinding: a foreign name that resolves to 127.0.0.1.
        using var rebound = new HttpRequestMessage(HttpMethod.Get, "/api/v1/session") { Headers = { Host = "evil.example" } };
        Assert.Equal(HttpStatusCode.BadRequest, (await b.Http.SendAsync(rebound, Ct)).StatusCode);
    }

    [Fact]
    public async Task Over_https_cookies_are_secure_and_bound_to_the_host()
    {
        var made = HttpsTests.Make();
        using var certificate = X509Certificate2.CreateFromPem(made.Certificate);
        var (cert, pem) = (Path.Combine(postgres.LabDirectory, "https-test.crt.pem"), Path.Combine(postgres.LabDirectory, "https-test.key.pem"));
        await File.WriteAllTextAsync(cert, made.Certificate, Ct);
        await File.WriteAllTextAsync(pem, made.Key, Ct);
        await using var lab = await Lab.StartAsync(postgres, o => (o.CertificatePath, o.CertificateKeyPath) = (cert, pem));
        Assert.Equal("https", lab.Address.Scheme);

        // Trusts exactly this one certificate.
        var handler = new SocketsHttpHandler { SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = (_, c, _, _) => c!.GetCertHashString() == certificate.GetCertHashString() } };
        using var b = new Browser(lab.Address, handler);
        await b.RefreshAsync();
        using var response = await TrySignIn(b, "admin", postgres.AdminPassword);
        foreach (var cookie in response.Headers.GetValues("Set-Cookie"))
        {
            Assert.StartsWith("__Host-", cookie);
            Assert.Contains("secure", cookie);
            Assert.Contains("path=/", cookie);
        }
        Assert.All(b.Cookies.GetAllCookies(), c => Assert.True(c.Secure));
    }

    [Fact]
    public async Task An_administrator_always_remains()
    {
        using var admin = await _lab.AdminAsync();
        await admin.Patch($"/api/v1/users/{admin.User.Id}", new UpdateUserRequest(1, Disabled: true)).ShouldFailAsync(422, "own_access");
        await admin.Patch($"/api/v1/users/{admin.User.Id}", new UpdateUserRequest(1, Role: UserRole.Agent)).ShouldFailAsync(422, "own_access");
        await admin.Post($"/api/v1/users/{admin.User.Id}/password", new SetPasswordRequest(1, Lab.Password)).ShouldFailAsync(422, "own_password");
        Assert.Equal("Ada", (await admin.PatchAsync<UserInfo>($"/api/v1/users/{admin.User.Id}", new UpdateUserRequest(1, "Ada"))).DisplayName); // A new name is fine.

        // Two administrators who demote each other at the same moment.
        using var second = await _lab.UserAsync(UserRole.Admin, "Second Admin");
        var both = await Task.WhenAll(
            admin.Patch($"/api/v1/users/{second.User.Id}", new UpdateUserRequest(1, Role: UserRole.Agent)),
            second.Patch($"/api/v1/users/{admin.User.Id}", new UpdateUserRequest(2, Role: UserRole.Agent)));
        Assert.Contains(both, r => r.IsSuccessStatusCode);
        Assert.Contains(both, r => !r.IsSuccessStatusCode);
        Assert.Equal(1, await _lab.DbAsync(db => db.Users.CountAsync(u => u.Role == UserRole.Admin && !u.Disabled, Ct)));
    }

    [Fact]
    public async Task Account_input_is_checked_and_changes_are_recorded_without_secrets()
    {
        using var admin = await _lab.AdminAsync();
        var good = new CreateUserRequest("mira.chen", "Mira Chen", UserRole.Agent, Lab.Password);
        foreach (var bad in new[] { good with { Username = "Mira Chen" }, good with { Username = "ab" }, good with { Password = "too-short" }, good with { DisplayName = new string('x', 81) } })
            await admin.Post("/api/v1/users", bad).ShouldFailAsync(400, "validation_failed");
        await admin.Post("/api/v1/users", good with { DisplayName = "two\nlines" }).ShouldFailAsync(422, "name_invalid");
        await admin.Post("/api/v1/users", """{"username":"mira.chen","displayName":"M","role":"agent","password":"synthetic-test-password","isService":true}""").ShouldFailAsync(400, "bad_request");
        await admin.PostAsync<UserInfo>("/api/v1/users", good);
        await admin.Post("/api/v1/users", good).ShouldFailAsync(409, "username_taken");
        var service = await _lab.DbAsync(db => db.Users.FirstAsync(u => u.IsService, Ct));
        await admin.Post($"/api/v1/users/{service.Id}/password", new SetPasswordRequest(1, Lab.Password)).ShouldFailAsync(404, "not_found");

        async Task<string[]> Find(string q) => [.. (await admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=" + Uri.EscapeDataString(q))).Items.Select(u => u.Username)];
        Assert.Equal(["admin", "mira.chen"], await Find("")); // Never the stand-ins of integrations.
        Assert.Equal(["mira.chen"], await Find("CHEN"));
        Assert.Empty(await Find("%"));
        Assert.Empty(await Find("service"));

        var log = (await admin.GetAsync<Page<AuditEntry>>("/api/v1/audit")).Items;
        Assert.Contains(log, a => a.Action == "user.create" && a.Details["role"] == "agent" && a.Actor == "Administrator");
        var stored = await _lab.DbAsync(db => db.Users.ToListAsync(Ct));
        Assert.DoesNotContain(Lab.Password, System.Text.Json.JsonSerializer.Serialize((log, stored)) + _lab.Logs.Text);
    }
}
