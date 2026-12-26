using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>
/// A sign-in server of our own that behaves like Entra ID where it matters, and lies on request. It never asks for a
/// password: whoever is set as the person is signed in. Nothing here contacts Microsoft.
/// </summary>
public sealed class FakeIssuer : IAsyncDisposable
{
    public const string Tenant = "11111111-1111-1111-1111-111111111111", Client = "22222222-2222-2222-2222-222222222222", Secret = "synthetic-client-secret-0123456789";
    private readonly RSA _key = RSA.Create(2048);
    private readonly ConcurrentDictionary<string, Dictionary<string, string?>> _codes = new();
    private WebApplication _app = null!;

    public string Authority { get; private set; } = "";
    public Dictionary<string, object> Person { get; set; } = [];
    /// <summary>Changes the token before it is signed.</summary>
    public Action<SecurityTokenDescriptor>? Forge { get; set; }
    /// <summary>Changes the finished token.</summary>
    public Func<string, string>? Damage { get; set; }
    public string? Error { get; set; }
    public bool TokenDown { get; set; }
    /// <summary>Answers wait for this, as if the server was slow.</summary>
    public Task Slow { get; set; } = Task.CompletedTask;
    private long _issued = DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 60;

    public static async Task<FakeIssuer> StartAsync()
    {
        var issuer = new FakeIssuer();
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        var app = issuer._app = builder.Build();
        app.MapGet("/v2.0/.well-known/openid-configuration", () => new Dictionary<string, object>
        {
            ["issuer"] = issuer.Authority, ["authorization_endpoint"] = issuer.Authority + "/authorize", ["token_endpoint"] = issuer.Authority + "/token",
            ["jwks_uri"] = issuer.Authority + "/keys", ["response_types_supported"] = new[] { "code" }, ["id_token_signing_alg_values_supported"] = new[] { "RS256" },
            // Entra ID announces this one. We must not use it.
            ["pushed_authorization_request_endpoint"] = issuer.Authority + "/par",
        });
        app.MapGet("/v2.0/keys", () =>
        {
            var key = issuer._key.ExportParameters(false);
            return new Dictionary<string, object> { ["keys"] = new[] { new Dictionary<string, string> { ["kty"] = "RSA", ["use"] = "sig", ["kid"] = "test", ["alg"] = "RS256", ["n"] = Base64UrlEncoder.Encode(key.Modulus), ["e"] = Base64UrlEncoder.Encode(key.Exponent) } } };
        });
        app.MapGet("/v2.0/authorize", (HttpContext c) =>
        {
            var query = c.Request.Query.ToDictionary(q => q.Key, q => (string?)q.Value);
            if (issuer.Error is { } error) return Results.Redirect(QueryHelpers.AddQueryString(query["redirect_uri"]!, new Dictionary<string, string?> { ["error"] = error, ["error_description"] = "Call 555-0100 now", ["state"] = query["state"] }));
            var code = Guid.NewGuid().ToString("N");
            issuer._codes[code] = query;
            return Results.Redirect(QueryHelpers.AddQueryString(query["redirect_uri"]!, new Dictionary<string, string?> { ["code"] = code, ["state"] = query["state"] }));
        });
        app.MapPost("/v2.0/token", async (HttpContext c) =>
        {
            var form = await c.Request.ReadFormAsync();
            await issuer.Slow;
            if (issuer.TokenDown) return Results.StatusCode(503);
            // Every code works once, and only for whoever started the sign-in.
            if (!issuer._codes.TryRemove(form["code"].ToString(), out var asked) || form["client_id"] != Client || form["client_secret"] != Secret || form["redirect_uri"] != asked["redirect_uri"]
                || Base64UrlEncoder.Encode(SHA256.HashData(Encoding.ASCII.GetBytes(form["code_verifier"].ToString()))) != asked["code_challenge"])
                return Results.Json(new { error = "invalid_grant" }, statusCode: 400);
            return Results.Json(new { id_token = issuer.Token(asked["nonce"]!), access_token = "not-for-us", token_type = "Bearer", expires_in = 3600 });
        });
        await app.StartAsync();
        issuer.Authority = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single() + "/v2.0";
        return issuer;
    }

    private string Token(string nonce)
    {
        // A second apart at least, so that the order of two answers is clear also when a test is fast.
        var issued = DateTimeOffset.FromUnixTimeSeconds(Interlocked.Increment(ref _issued)).UtcDateTime;
        var token = new SecurityTokenDescriptor
        {
            Issuer = Authority, Audience = Client, IssuedAt = issued, NotBefore = DateTime.UtcNow, Expires = DateTime.UtcNow.AddHours(1),
            Claims = new Dictionary<string, object>(Person) { ["nonce"] = nonce, ["sub"] = "pairwise-subject" },
            SigningCredentials = new SigningCredentials(new RsaSecurityKey(_key) { KeyId = "test" }, SecurityAlgorithms.RsaSha256),
        };
        Forge?.Invoke(token);
        var text = new JsonWebTokenHandler { SetDefaultTimesOnTokenCreation = false }.CreateToken(token);
        return Damage?.Invoke(text) ?? text;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        _key.Dispose();
    }
}

public sealed class EntraTests(Postgres postgres) : IAsyncLifetime
{
    private const string Domain = "S-1-5-21-1-2-3", Done = "/?signin=done";
    private FakeIssuer _microsoft = null!;
    private Lab _lab = null!;

    public async ValueTask InitializeAsync()
    {
        _microsoft = await FakeIssuer.StartAsync();
        await File.WriteAllTextAsync(new LabFiles(postgres.LabDirectory).EntraSecret, FakeIssuer.Secret, Ct);
        _lab = await StartAsync();
    }

    private Task<Lab> StartAsync(int atOnce = 64) => Lab.StartAsync(postgres, o =>
    {
        o.Entra = new EntraOptions { TenantId = FakeIssuer.Tenant, ClientId = FakeIssuer.Client, TestAuthority = _microsoft.Authority, OnPremisesDomain = Domain, CloudOnlyPeople = true };
        o.RequestsAtOnce = atOnce;
    });

    public async ValueTask DisposeAsync()
    {
        await _lab.DisposeAsync();
        await _microsoft.DisposeAsync();
    }

    private static string Oid(int id) => $"33333333-0000-0000-0000-{id:d12}";

    private void Become(int id, string? role = "Requester", string? sid = null, string? username = null, string? name = null)
    {
        _microsoft.Person = new() { ["tid"] = FakeIssuer.Tenant, ["oid"] = Oid(id), ["name"] = name ?? "Cloud Person " + id, ["preferred_username"] = username ?? $"person{id}@lab.example", ["email"] = "admin@lab.example" };
        if (role is not null) _microsoft.Person["roles"] = new[] { role };
        if (sid is not null) _microsoft.Person["onprem_sid"] = sid;
    }

    /// <summary>Like a browser: on the way back from another website, Strict cookies stay behind.</summary>
    private async Task<HttpResponseMessage> ReturnAsync(Browser browser, Uri address)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false });
        var request = new HttpRequestMessage(HttpMethod.Get, address);
        request.Headers.Add("Sec-Fetch-Site", "cross-site");
        var lax = browser.Cookies.GetAllCookies().Where(c => !c.Expired && !c.Name.StartsWith("ticketweave-", StringComparison.Ordinal)).Select(c => $"{c.Name}={c.Value}").ToList();
        if (lax.Count > 0) request.Headers.Add("Cookie", string.Join("; ", lax));
        var response = await http.SendAsync(request, Ct);
        if (response.Headers.TryGetValues("Set-Cookie", out var cookies)) foreach (var cookie in cookies) browser.Cookies.SetCookies(address, cookie);
        return response;
    }

    private async Task<Uri> LeaveAsync(Browser browser, bool extend = false)
    {
        using var start = await browser.SendAsync(HttpMethod.Get, "/signin/microsoft" + (extend ? "?extend=true" : ""), null, ("Sec-Fetch-Site", "same-origin"));
        Assert.Equal(302, (int)start.StatusCode);
        return start.Headers.Location!;
    }

    private static async Task<Uri> ApproveAsync(Uri authorize)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false });
        using var answer = await http.GetAsync(authorize, Ct);
        return answer.Headers.Location!;
    }

    /// <summary>The whole trip. Returns where the browser ends up.</summary>
    private async Task<string> TripAsync(Browser browser, bool extend = false)
    {
        var leave = await LeaveAsync(browser, extend);
        if (!leave.IsAbsoluteUri) return leave.ToString();
        using var back = await ReturnAsync(browser, await ApproveAsync(leave));
        Assert.Equal(302, (int)back.StatusCode);
        return back.Headers.Location!.ToString();
    }

    private async Task<(Browser Browser, SessionInfo Info)> SignInAsync()
    {
        var browser = _lab.NewBrowser();
        Assert.Equal(Done, await TripAsync(browser));
        return (browser, await browser.RefreshAsync());
    }

    private Task<AppUser?> AccountAsync(int id) => _lab.DbAsync(db => db.ExternalIdentities.Where(i => i.Provider == IdentityProvider.EntraId && i.Subject == $"{FakeIssuer.Tenant}/{Oid(id)}").Select(i => i.User).SingleOrDefaultAsync(Ct))!;
    private Task<int> PeopleAsync() => _lab.DbAsync(db => db.Users.CountAsync(u => !u.IsService, Ct));

    /// <summary>What the connector would have made.</summary>
    private Task<AppUser> FromDirectoryAsync(int id, UserRole role = UserRole.Requester) => _lab.DbAsync(async db =>
    {
        var user = Migrator.NewUser("person." + id, "Directory Person " + id, role, null, _lab.Clock.GetUtcNow(), source: AccountSource.Directory);
        db.Users.Add(user);
        db.ExternalIdentities.Add(new ExternalIdentity { Provider = IdentityProvider.ActiveDirectory, Subject = Guid.NewGuid().ToString(), SecurityId = $"{Domain}-{1000 + id}", UserId = user.Id });
        await db.SaveChangesAsync(Ct);
        await db.ServerState.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastDirectoryRunAt, _lab.Clock.GetUtcNow()).SetProperty(x => x.DirectoryDomain, Domain), Ct);
        return user;
    });

    [Fact]
    public async Task Someone_new_gets_an_account_and_keeps_it()
    {
        Become(1, "Agent");
        using var browser = _lab.NewBrowser();
        Assert.Equal(MicrosoftSignIn.Test, (await browser.RefreshAsync()).Microsoft);
        var leave = await LeaveAsync(browser);
        var asked = QueryHelpers.ParseQuery(leave.Query);
        Assert.Equal(("code", "S256", "openid profile", "select_account"), (asked["response_type"].ToString(), asked["code_challenge_method"].ToString(), asked["scope"].ToString(), asked["prompt"].ToString()));
        Assert.Equal(_lab.Address + "signin-microsoft", asked["redirect_uri"]);
        Assert.False(asked.ContainsKey("response_mode")); // The answer comes in the address then, not as a form from another website.
        Assert.False(asked.ContainsKey("client_secret") || asked.ContainsKey("request_uri"));
        using var back = await ReturnAsync(browser, await ApproveAsync(leave));
        Assert.Equal(Done, back.Headers.Location!.ToString());
        Assert.Contains(back.Headers.GetValues("Set-Cookie"), c => c.StartsWith("ticketweave-session=") && c.Contains("samesite=strict") && c.Contains("httponly"));
        Assert.DoesNotContain(browser.Cookies.GetAllCookies(), c => !c.Expired && c.Name.Contains("OpenIdConnect")); // Nothing is left of the trip.

        var info = await browser.RefreshAsync();
        Assert.Equal(("Cloud Person 1", UserRole.Agent, true), (info.User!.DisplayName, info.User.Role, info.FromMicrosoft));
        Assert.InRange(info.ExpiresAt!.Value - _lab.Clock.GetUtcNow(), TimeSpan.FromMinutes(58), TimeSpan.FromMinutes(60));
        await browser.CreateAsyncForRequester(_lab);
        var account = (await AccountAsync(1))!;
        Assert.Equal((AccountSource.EntraId, "person1@lab.example", null), (account.Source, account.UserName, account.PasswordHash));
        await _lab.NewBrowser().SignInFailsAsync("person1@lab.example");

        // Again, now with another name and address: the same account and a new session.
        Become(1, "Agent", username: "married@lab.example", name: "Cloud Person One");
        var (second, again) = await SignInAsync();
        using (second) Assert.Equal((info.User.Id, "Cloud Person One"), (again.User!.Id, again.User.DisplayName));
        Assert.NotEqual(info.SessionId, again.SessionId);
        Assert.Equal("married@lab.example", (await AccountAsync(1))!.UserName);

        _lab.Clock.Advance(TimeSpan.FromMinutes(61));
        await browser.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        using var admin = await _lab.AdminAsync();
        var log = (await admin.GetAsync<Page<AuditEntry>>("/api/v1/audit?pageSize=100")).Items;
        Assert.Contains(log, a => a is { Action: "microsoft.create", Actor: "Cloud Person 1" });
        Assert.Equal(2, log.Count(a => a.Action == "session.create" && a.Details.GetValueOrDefault("reason") == "microsoft"));
        foreach (var secret in new[] { "Cloud Person", "person1@", Oid(1), "eyJ", FakeIssuer.Secret, "code=" }) Assert.DoesNotContain(secret, _lab.Logs.Text);
    }

    [Fact]
    public async Task A_name_or_address_never_leads_to_an_existing_account()
    {
        using var local = await _lab.UserAsync(UserRole.Agent, "Lena Park", "lena");
        await FromDirectoryAsync(7, UserRole.Agent);
        Become(1, username: "LENA", name: "Lena Park");
        var (one, info) = await SignInAsync();
        using (one) Assert.NotEqual(local.User.Id, info.User!.Id);
        Become(2, username: "person.7", name: "Directory Person 7");
        var (two, other) = await SignInAsync();
        using (two) Assert.Equal(UserRole.Requester, other.User!.Role);
        Assert.Equal(("lena-" + Oid(1), "person.7-" + Oid(2)), ((await AccountAsync(1))!.UserName, (await AccountAsync(2))!.UserName));
        // "admin" is the address in every token here, and the name of our administrator.
        Become(3, username: "admin");
        var (three, third) = await SignInAsync();
        using (three) Assert.Equal(UserRole.Requester, third.User!.Role);
    }

    [Fact]
    public async Task Someone_from_our_domain_gets_the_account_the_connector_made()
    {
        var known = await FromDirectoryAsync(1, UserRole.Agent);
        Become(1, "Requester", $"{Domain}-1001");
        var (browser, info) = await SignInAsync();
        using var _ = browser;
        // The directory decides about name and role.
        Assert.Equal((known.Id, "Directory Person 1", UserRole.Agent), (info.User!.Id, info.User.DisplayName, info.User.Role));
        Assert.Equal((AccountSource.Directory, "person.1"), ((await AccountAsync(1))!.Source, (await AccountAsync(1))!.UserName));

        // Not known to the connector: no account, and nothing is made up.
        var before = await PeopleAsync();
        Become(2, "Agent", $"{Domain}-1002");
        Assert.Equal("/?signin=not_in_directory", await TripAsync(_lab.NewBrowser()));
        // A second person in Entra ID with the Windows account of the first, and the first with another Windows account.
        Become(3, "Agent", $"{Domain}-1001");
        Assert.Equal("/?signin=link_conflict", await TripAsync(_lab.NewBrowser()));
        foreach (var changed in new[] { $"{Domain}-1009", null, "S-1-5-21-9-9-9-1001" })
        {
            Become(1, "Agent", changed);
            Assert.Equal("/?signin=link_conflict", await TripAsync(_lab.NewBrowser()));
        }
        Assert.Equal(before, await PeopleAsync());

        // Another domain that only starts alike is not ours.
        Become(4, sid: Domain + "4-1001");
        Assert.Equal("/?signin=failed", await TripAsync(_lab.NewBrowser().Also(b => _microsoft.Person["onprem_sid"] = Domain + "-4-1001")));
        Become(4, sid: "S-1-5-21-1-2-34-1001");
        var (elsewhere, cloud) = await SignInAsync();
        using (elsewhere) Assert.NotEqual(known.Id, cloud.User!.Id);
    }

    [Fact]
    public async Task Someone_blocked_in_the_directory_does_not_come_back_as_a_second_person()
    {
        // Settings can change between two starts, and people who already have an account must not slip through.
        Become(1, "Agent");
        var (early, _) = await SignInAsync();
        early.Dispose();
        await FromDirectoryAsync(2, UserRole.Agent);
        await _lab.DbAsync(db => db.Users.Where(u => u.UserName == "person.2").ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryBlocked, true), Ct));
        _lab.Options.Entra.CloudOnlyPeople = false;
        var before = await PeopleAsync();
        // Microsoft was not set up to send the Windows ID, or sends one from elsewhere.
        foreach (var (id, sid) in new (int, string?)[] { (2, null), (2, "S-1-5-21-9-9-9-1002"), (1, null) })
        {
            Become(id, "Agent", sid);
            Assert.Equal("/?signin=not_in_directory", await TripAsync(_lab.NewBrowser()));
        }
        Assert.Equal(before, await PeopleAsync());
        using var admin = await _lab.AdminAsync();
        Assert.False((await admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=Cloud")).Items.Single().CanSignIn);
        // With the ID it is the blocked account.
        Become(2, "Agent", $"{Domain}-1002");
        Assert.Equal("/?signin=blocked", await TripAsync(_lab.NewBrowser()));
    }

    [Fact]
    public async Task A_block_in_either_place_wins()
    {
        var known = await FromDirectoryAsync(1);
        Become(1, sid: $"{Domain}-1001");
        var (browser, _) = await SignInAsync();
        using (browser)
        {
            await _lab.DbAsync(db => db.Users.Where(u => u.Id == known.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryBlocked, true), Ct));
            await browser.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
            Assert.Equal("/?signin=blocked", await TripAsync(browser));
            Assert.True((await AccountAsync(1))!.DirectoryBlocked); // Entra ID does not lift what the directory decided.
            await _lab.DbAsync(db => db.Users.Where(u => u.Id == known.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.DirectoryBlocked, false), Ct));
            Assert.Equal(Done, await TripAsync(browser));
            // Nothing heard from the directory for more than a day.
            _lab.Clock.Advance(TimeSpan.FromHours(25));
            Assert.Equal("/?signin=directory_stale", await TripAsync(browser));
        }

        // Someone only Entra ID knows, blocked here.
        Become(2, "Agent");
        var (cloud, info) = await SignInAsync();
        using var ignored = cloud;
        using var admin = await _lab.AdminAsync();
        var row = (await admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=Cloud")).Items.Single();
        Assert.True(row.CanSignIn && (await admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=Directory")).Items.Single().CanSignIn);
        await admin.Patch($"/api/v1/users/{row.Id}", new UpdateUserRequest(row.Version, Role: UserRole.Admin)).ShouldFailAsync(422, "directory_account");
        await admin.PatchAsync<UserInfo>($"/api/v1/users/{row.Id}", new UpdateUserRequest(row.Version, Disabled: true));
        await cloud.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        Assert.Equal("/?signin=blocked", await TripAsync(cloud));
        Assert.True((await AccountAsync(2))!.Disabled);
    }

    [Fact]
    public async Task Without_a_role_there_is_no_access_and_nobody_becomes_administrator()
    {
        var before = await PeopleAsync();
        foreach (var role in new[] { null, "Administrator", "Admin", "agent", "Agent " })
        {
            Become(1, role);
            Assert.Equal("/?signin=no_role", await TripAsync(_lab.NewBrowser()));
        }
        Assert.Equal(before, await PeopleAsync());

        Become(1, "Agent");
        var (first, _) = await SignInAsync();
        using var a = first;
        Become(1, "Requester");
        var (second, info) = await SignInAsync();
        using var b = second;
        Assert.Equal(UserRole.Requester, info.User!.Role);
        await first.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated"); // Still had the old role.

        // The role is taken away: whoever tries again also loses what was still open, on every computer.
        Become(1, null);
        Assert.Equal("/?signin=no_role", await TripAsync(_lab.NewBrowser()));
        await second.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        Assert.True((await AccountAsync(1))!.Blocked);
        Become(1, "Requester");
        var (third, back) = await SignInAsync();
        using (third) Assert.Equal(info.User.Id, back.User!.Id);
    }

    [Theory]
    [InlineData("tenant", "wrong_tenant")]
    [InlineData("no tenant", "wrong_tenant")]
    [InlineData("no person", "failed")]
    [InlineData("person is text", "failed")]
    [InlineData("two windows accounts", "failed")]
    [InlineData("audience", "failed")]
    [InlineData("issuer", "failed")]
    [InlineData("expired", "failed")]
    [InlineData("not yet valid", "failed")]
    [InlineData("nonce", "failed")]
    [InlineData("other key", "failed")]
    [InlineData("shared secret", "failed")]
    [InlineData("other algorithm", "failed")]
    [InlineData("from the future", "failed")]
    [InlineData("without a time", "failed")]
    [InlineData("unsigned", "failed")]
    [InlineData("signature cut off", "failed")]
    [InlineData("changed", "failed")]
    [InlineData("not a token", "failed")]
    public async Task A_token_that_is_not_right_in_every_way_is_worth_nothing(string flaw, string code)
    {
        Become(1, "Agent");
        using var other = RSA.Create(2048);
        switch (flaw)
        {
            case "tenant": _microsoft.Person["tid"] = Guid.NewGuid().ToString(); break;
            case "no tenant": _microsoft.Person.Remove("tid"); break;
            case "no person": _microsoft.Person.Remove("oid"); break;
            case "person is text": _microsoft.Person["oid"] = "admin"; break;
            case "two windows accounts": _microsoft.Person["onprem_sid"] = new[] { $"{Domain}-1001", $"{Domain}-1002" }; break;
            case "audience": _microsoft.Forge = t => t.Audience = Guid.NewGuid().ToString(); break;
            case "issuer": _microsoft.Forge = t => t.Issuer = "https://evil.lab.example/v2.0"; break;
            case "expired": _microsoft.Forge = t => (t.NotBefore, t.IssuedAt, t.Expires) = (DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddHours(-2), DateTime.UtcNow.AddMinutes(-3)); break;
            case "not yet valid": _microsoft.Forge = t => (t.NotBefore, t.Expires) = (DateTime.UtcNow.AddMinutes(10), DateTime.UtcNow.AddHours(1)); break;
            case "nonce": _microsoft.Forge = t => t.Claims["nonce"] = "from-another-sign-in"; break;
            case "other key": _microsoft.Forge = t => t.SigningCredentials = new SigningCredentials(new RsaSecurityKey(other) { KeyId = "test" }, SecurityAlgorithms.RsaSha256); break;
            case "shared secret": _microsoft.Forge = t => t.SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(FakeIssuer.Secret)) { KeyId = "test" }, SecurityAlgorithms.HmacSha256); break;
            case "other algorithm": _microsoft.Forge = t => t.SigningCredentials = new SigningCredentials(t.SigningCredentials.Key, SecurityAlgorithms.RsaSha512); break;
            case "from the future": _microsoft.Forge = t => t.IssuedAt = DateTime.UtcNow.AddHours(1); break;
            case "without a time": _microsoft.Forge = t => t.IssuedAt = null; break;
            case "unsigned": _microsoft.Forge = t => t.SigningCredentials = null; break;
            case "signature cut off": _microsoft.Damage = t => t[..(t.LastIndexOf('.') + 1)]; break;
            case "changed": _microsoft.Damage = t => t.Split('.') is var p ? $"{p[0]}.{Base64UrlEncoder.Encode(Base64UrlEncoder.Decode(p[1]).Replace(Oid(1), Oid(2)))}.{p[2]}" : t; break;
            case "not a token": _microsoft.Damage = _ => "<script>alert(1)</script>"; break;
        }
        var before = await PeopleAsync();
        using var browser = _lab.NewBrowser();
        Assert.Equal("/?signin=" + code, await TripAsync(browser));
        Assert.Null((await browser.RefreshAsync()).User);
        Assert.Equal(before, await PeopleAsync());
        Assert.DoesNotContain("eyJ", _lab.Logs.Text);

        // The same person without the flaw gets in, so it was the flaw.
        (_microsoft.Forge, _microsoft.Damage) = (null, null);
        Become(1, "Agent");
        Assert.Equal(Done, await TripAsync(browser));
    }

    [Fact]
    public async Task An_answer_works_once_and_only_in_the_browser_that_asked()
    {
        Become(1);
        using var victim = _lab.NewBrowser();
        using var attacker = _lab.NewBrowser();
        // Someone starts a sign-in and sends the finished address to another person, who would then work in the wrong account.
        var finished = await ApproveAsync(await LeaveAsync(attacker));
        using (var trap = await ReturnAsync(victim, finished)) Assert.Equal("/?signin=failed", trap.Headers.Location!.ToString());
        Assert.Null((await victim.RefreshAsync()).User);

        var cookies = attacker.Cookies.GetAllCookies().Select(c => new Cookie(c.Name, c.Value, c.Path, c.Domain)).ToList();
        using (var good = await ReturnAsync(attacker, finished)) Assert.Equal(Done, good.Headers.Location!.ToString());
        using var copy = _lab.NewBrowser();
        foreach (var cookie in cookies) copy.Cookies.Add(cookie);
        using (var replay = await ReturnAsync(copy, finished)) Assert.Equal("/?signin=failed", replay.Headers.Location!.ToString());
        Assert.Null((await copy.RefreshAsync()).User);

        // Another website cannot start the trip, and addresses that were never asked for lead nowhere.
        await victim.SendAsync(HttpMethod.Get, "/signin/microsoft", null, ("Sec-Fetch-Site", "cross-site")).ShouldFailAsync(403, "cross_origin");
        foreach (var junk in new[] { "", "?code=x&state=y", "?error=x&error_description=Call", "?state=" + new string('a', 5000) })
            using (var answer = await ReturnAsync(victim, new Uri(_lab.Address, "/signin-microsoft" + junk)))
                Assert.True((int)answer.StatusCode is 302 or 404 && answer.Headers.Location?.ToString() is null or "/?signin=failed", $"{junk[..Math.Min(20, junk.Length)]}: {(int)answer.StatusCode} {answer.Headers.Location}");
        // Not a way to be sent to another website.
        Assert.DoesNotContain("evil", QueryHelpers.ParseQuery((await LeaveAsync(victim)).Query)["redirect_uri"].ToString() + (await victim.Get("/signin/microsoft?returnUrl=https://evil.lab.example")).Headers.Location);
    }

    [Fact]
    public async Task When_Microsoft_does_not_answer_or_the_person_changes_their_mind()
    {
        Become(1);
        using var browser = _lab.NewBrowser();
        _microsoft.Error = "access_denied";
        Assert.Equal("/?signin=cancelled", await TripAsync(browser));
        Assert.Equal("/?extend=cancelled", await TripAsync(browser, extend: true));
        _microsoft.Error = "server_error";
        Assert.Equal("/?signin=failed", await TripAsync(browser));
        (_microsoft.Error, _microsoft.TokenDown) = (null, true);
        Assert.Equal("/?signin=failed", await TripAsync(browser));
        Assert.DoesNotContain("555-0100", _lab.Logs.Text);
        _microsoft.TokenDown = false;
        Assert.Equal(Done, await TripAsync(browser));

        // After a restart the server first has to ask how to reach Microsoft. Signing in with a password still works.
        await _microsoft.DisposeAsync();
        var lab = await _lab.RestartAsync();
        try
        {
            using var later = lab.NewBrowser();
            using var start = await later.Get("/signin/microsoft");
            Assert.Equal("/?signin=unavailable", start.Headers.Location!.ToString());
            using var admin = await lab.AdminAsync();
            Assert.Equal(UserRole.Admin, admin.User.Role);
        }
        finally { _lab = lab; }
    }

    [Fact]
    public async Task A_session_can_be_extended_only_by_the_same_person_and_not_forever()
    {
        Become(1, "Agent");
        var (browser, info) = await SignInAsync();
        using var _ = browser;
        _lab.Clock.Advance(TimeSpan.FromMinutes(50));
        Assert.False(QueryHelpers.ParseQuery((await LeaveAsync(browser, extend: true)).Query).ContainsKey("prompt"));
        Assert.Equal("/?extend=done", await TripAsync(browser, extend: true));
        var longer = await browser.RefreshAsync();
        Assert.Equal((info.SessionId, info.User!.Id), (longer.SessionId, longer.User!.Id));
        Assert.InRange(longer.ExpiresAt!.Value - info.ExpiresAt!.Value, TimeSpan.FromMinutes(49), TimeSpan.FromMinutes(52));

        Become(2, "Agent");
        Assert.Equal("/?extend=other_person", await TripAsync(browser, extend: true));
        Assert.Null(await AccountAsync(2));
        var (second, _) = await SignInAsync();
        second.Dispose();
        Assert.Equal("/?extend=other_person", await TripAsync(browser, extend: true));
        Assert.Equal((longer.SessionId, longer.ExpiresAt, longer.User.Id), await browser.RefreshAsync() is var same ? (same.SessionId, same.ExpiresAt, same.User!.Id) : default);

        // Every hour, but at most for a working day.
        Become(1, "Agent");
        for (var i = 0; i < 9; i++)
        {
            _lab.Clock.Advance(TimeSpan.FromMinutes(45));
            Assert.Equal("/?extend=done", await TripAsync(browser, extend: true));
        }
        var last = (await browser.RefreshAsync()).ExpiresAt!.Value;
        Assert.InRange(last - info.ExpiresAt.Value, TimeSpan.FromMinutes(419), TimeSpan.FromMinutes(421));
        Assert.Equal("/?extend=limit_reached", await TripAsync(browser, extend: true));
        _lab.Clock.Advance(TimeSpan.FromMinutes(26));
        Assert.Equal("/?extend=session_over", await TripAsync(browser, extend: true));
        Assert.Null((await browser.RefreshAsync()).User);
    }

    [Fact]
    public async Task Extending_brings_back_nothing_that_has_ended()
    {
        Become(1, "Agent");
        var (browser, _) = await SignInAsync();
        using var a = browser;
        // Signed out in another tab while the window was open.
        var leave = await LeaveAsync(browser, extend: true);
        (await browser.SendAsync(HttpMethod.Delete, "/api/v1/session")).EnsureSuccessStatusCode();
        using (var back = await ReturnAsync(browser, await ApproveAsync(leave))) Assert.Equal("/?extend=session_over", back.Headers.Location!.ToString());
        Assert.Null((await browser.RefreshAsync()).User);

        // A new role counts at once, although it ends the session that was to be extended.
        Assert.Equal(Done, await TripAsync(browser));
        Become(1, "Requester");
        Assert.Equal("/?extend=session_over", await TripAsync(browser, extend: true));
        Assert.Equal(UserRole.Requester, (await AccountAsync(1))!.Role);
        await browser.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        Assert.Equal(Done, await TripAsync(browser));
        Become(1, null);
        Assert.Equal("/?extend=no_role", await TripAsync(browser, extend: true));
        await browser.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");

        // A session that began with a password does not turn into one from Microsoft, and is not extended by it.
        Become(1, "Requester");
        using var local = await _lab.UserAsync(UserRole.Agent, "Alex Morgan");
        var before = await local.RefreshAsync();
        Assert.False(before.FromMicrosoft);
        Assert.Equal("/?extend=session_over", await TripAsync(local, extend: true));
        Assert.Equal((before.SessionId, before.ExpiresAt), await local.RefreshAsync() is var after ? (after.SessionId, after.ExpiresAt) : default);
        // The ordinary button on the other hand replaces it.
        Assert.Equal(Done, await TripAsync(local));
        Assert.NotNull(await _lab.DbAsync(db => db.Sessions.Where(s => s.Id == before.SessionId).Select(s => s.RevokedAt).SingleAsync(Ct)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Requester")]
    public async Task An_older_answer_does_not_bring_back_what_a_newer_one_took_away(string? newer)
    {
        Become(1, "Agent");
        var (open, _) = await SignInAsync();
        using var a = open;
        // Microsoft says Agent, but that answer is still on its way when the next one says something else.
        using var late = _lab.NewBrowser();
        Assert.Equal("/?signin=outdated", await _lab.Gate.HoldAsync("pg_advisory_xact_lock(1)", () => TripAsync(late), async () =>
        {
            Become(1, newer);
            Assert.Equal(newer is null ? "/?signin=no_role" : Done, await TripAsync(_lab.NewBrowser()));
        }));
        Assert.Null((await late.RefreshAsync()).User);
        await open.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        var account = (await AccountAsync(1))!;
        Assert.Equal(newer is null ? (UserRole.Agent, true) : (UserRole.Requester, false), (account.Role, account.Blocked));
        // A newer decision counts again.
        Become(1, "Agent");
        var (back, info) = await SignInAsync();
        using (back) Assert.Equal(UserRole.Agent, info.User!.Role);
    }

    [Fact]
    public async Task A_newer_decision_is_known_even_if_nobody_got_in_with_it()
    {
        // Never seen before: no account, and the refusal still counts.
        Become(1, "Agent");
        Assert.Equal("/?signin=outdated", await _lab.Gate.HoldAsync("pg_advisory_xact_lock(1)", () => TripAsync(_lab.NewBrowser()), async () =>
        {
            Become(1, null);
            Assert.Equal("/?signin=no_role", await TripAsync(_lab.NewBrowser()));
        }));
        Assert.Null(await AccountAsync(1));
        // The key says nothing about who it was.
        Assert.All(await _lab.DbAsync(db => db.EntraDecisions.Select(d => d.Key).ToListAsync(Ct)), k => Assert.Matches(@"\A[0-9A-F]{64}\z", k));

        // Blocked here when the lower role arrives, and unblocked before the older answer does.
        Become(2, "Agent");
        var (browser, info) = await SignInAsync();
        browser.Dispose();
        Task Block(bool blocked) => _lab.DbAsync(db => db.Users.Where(u => u.Id == info.User!.Id).ExecuteUpdateAsync(u => u.SetProperty(x => x.Disabled, blocked), Ct));
        Assert.Equal("/?signin=outdated", await _lab.Gate.HoldAsync("pg_advisory_xact_lock(1)", () => TripAsync(_lab.NewBrowser()), async () =>
        {
            await Block(true);
            Become(2, "Requester");
            Assert.Equal("/?signin=blocked", await TripAsync(_lab.NewBrowser()));
            await Block(false);
        }));
        Assert.Equal(UserRole.Requester, (await AccountAsync(2))!.Role);

        // From the directory, and the newer answer runs into a conflict.
        await FromDirectoryAsync(3, UserRole.Agent);
        Become(3, "Agent", $"{Domain}-1003");
        (await SignInAsync()).Browser.Dispose();
        Assert.Equal("/?signin=outdated", await _lab.Gate.HoldAsync("pg_advisory_xact_lock(1)", () => TripAsync(_lab.NewBrowser()), async () =>
        {
            Become(3, "Requester", $"{Domain}-1009");
            Assert.Equal("/?signin=link_conflict", await TripAsync(_lab.NewBrowser()));
        }));

        // The lower role was stored, but a conflict kept it from the account. An older answer that says the same must not
        // open the door with the role from before.
        Become(5, "Agent", name: "Before");
        var (agent, _) = await SignInAsync();
        using var old = agent;
        Become(6, sid: "S-1-5-21-9-9-9-1006");
        (await SignInAsync()).Browser.Dispose();
        Become(5, "Requester", name: "Older");
        using var late = _lab.NewBrowser();
        Assert.Equal(Done, await _lab.Gate.HoldAsync("pg_advisory_xact_lock(1)", () => TripAsync(late), async () =>
        {
            Become(5, "Requester", "S-1-5-21-9-9-9-1006");
            Assert.Equal("/?signin=link_conflict", await TripAsync(_lab.NewBrowser()));
            // Refused, but the lower role counts from now on, also for what is already open.
            await old.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
            Assert.Equal(UserRole.Requester, (await AccountAsync(5))!.Role);
        }));
        var result = (await late.RefreshAsync()).User!;
        Assert.Equal((UserRole.Requester, "Before"), (result.Role, result.DisplayName));
        await old.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");

        // Forgotten after a day.
        _lab.Clock.Advance(TimeSpan.FromHours(25));
        Become(4);
        (await SignInAsync()).Browser.Dispose();
        Assert.Equal(1, await _lab.DbAsync(db => db.EntraDecisions.CountAsync(Ct)));
    }

    [Fact]
    public async Task Within_one_second_the_lower_role_counts_and_clocks_of_other_servers_do_not()
    {
        var second = DateTime.UtcNow.AddMinutes(-1);
        async Task<string> At(DateTime issued, string? role)
        {
            _microsoft.Forge = t => t.IssuedAt = issued;
            Become(1, role);
            return await TripAsync(_lab.NewBrowser());
        }
        Assert.Equal(Done, await At(second, "Requester"));
        Assert.Equal("/?signin=outdated", await At(second, "Agent"));
        Assert.Equal(Done, await At(second, "Requester"));
        Assert.Equal(Done, await At(second.AddSeconds(1), "Agent"));
        Assert.Equal("/?signin=no_role", await At(second.AddSeconds(1), null));
        Assert.Equal("/?signin=outdated", await At(second.AddSeconds(-5), "Requester"));
        // A clock that is ahead costs time, not access: later answers count again.
        Assert.Equal(Done, await At(second.AddSeconds(2), "Requester"));

        // The same person through another sign-in server with a clock of its own.
        await using var other = await FakeIssuer.StartAsync();
        Become(1, "Agent");
        (other.Person, other.Forge) = (_microsoft.Person, t => t.IssuedAt = second.AddHours(-1).AddMinutes(1));
        _lab.Options.Entra.TestAuthority = other.Authority;
        _lab = await _lab.RestartAsync();
        Assert.Equal(Done, await TripAsync(_lab.NewBrowser()));
    }

    [Fact]
    public async Task Someone_from_the_directory_without_a_role_stays_out_when_an_older_answer_is_late()
    {
        await FromDirectoryAsync(1, UserRole.Agent);
        Become(1, "Agent", $"{Domain}-1001");
        (await SignInAsync()).Browser.Dispose();
        Assert.Equal("/?signin=outdated", await _lab.Gate.HoldAsync("pg_advisory_xact_lock(1)", () => TripAsync(_lab.NewBrowser()), async () =>
        {
            Become(1, null, $"{Domain}-1001");
            Assert.Equal("/?signin=no_role", await TripAsync(_lab.NewBrowser()));
        }));
    }

    [Fact]
    public async Task Other_settings_end_the_sessions_that_began_under_the_old_ones()
    {
        var before = _lab.Options.Entra;
        EntraOptions With(Action<EntraOptions> change)
        {
            var options = new EntraOptions { TenantId = before.TenantId, ClientId = before.ClientId, TestAuthority = before.TestAuthority, OnPremisesDomain = before.OnPremisesDomain, CloudOnlyPeople = before.CloudOnlyPeople };
            change(options);
            return options;
        }
        await FromDirectoryAsync(1);
        using var local = await _lab.UserAsync(UserRole.Agent, "Local Person");
        async Task<int> Status(Browser old)
        {
            using var now = new Browser(_lab.Address);
            foreach (Cookie cookie in old.Cookies.GetAllCookies()) now.Cookies.Add(new Cookie(cookie.Name, cookie.Value, cookie.Path, cookie.Domain));
            using var answer = await now.Get("/api/v1/tickets");
            return (int)answer.StatusCode;
        }
        async Task<(Browser Known, Browser Cloud)> BothAsync()
        {
            Become(1, sid: $"{Domain}-1001");
            var (known, _) = await SignInAsync();
            Become(2, "Agent");
            return (known, (await SignInAsync()).Browser);
        }
        foreach (var change in new Action<EntraOptions>[] { o => o.TenantId = "", o => o.TenantId = Guid.NewGuid().ToString(), o => o.ClientId = Guid.NewGuid().ToString(), o => o.CloudOnlyPeople = false, o => o.OnPremisesDomain = "S-1-5-21-7-7-7" })
        {
            var (known, cloud) = await BothAsync();
            _lab.Options.Entra = With(change);
            _lab = await _lab.RestartAsync();
            Assert.Equal((401, 401, 200), (await Status(known), await Status(cloud), await Status(local)));
            // Turned back: over is over.
            _lab.Options.Entra = With(_ => { });
            _lab = await _lab.RestartAsync();
            Assert.Equal((401, 401, 200), (await Status(known), await Status(cloud), await Status(local)));
        }
        // How long a session lasts does not decide who gets in.
        var (first, second) = await BothAsync();
        _lab.Options.Entra = With(o => o.SessionMinutes = 30);
        _lab = await _lab.RestartAsync();
        Assert.Equal((200, 200), (await Status(first), await Status(second)));

        // The check inside a change looks as well, not only the one at the start of a request.
        Become(2, "Agent");
        var (writer, _) = await SignInAsync();
        using var requester = await _lab.UserAsync(UserRole.Requester, "Lena Park");
        using (var late = await _lab.Gate.HoldAsync("FROM sessions", () => writer.Post("/api/v1/tickets", new CreateTicketRequest("Late", "Text", TicketType.Request, TicketCategory.Access, RequesterId: requester.User.Id)), () =>
        {
            _lab.Options.Entra = With(o => o.CloudOnlyPeople = false);
            return Task.CompletedTask;
        })) Assert.Equal(401, (int)late.StatusCode);
        // Linked before, but that domain is not ours any more.
        _lab.Options.Entra = With(o => o.OnPremisesDomain = "S-1-5-21-7-7-7");
        _lab = await _lab.RestartAsync();
        Become(1, sid: $"{Domain}-1001");
        Assert.Equal("/?signin=not_in_directory", await TripAsync(_lab.NewBrowser()));
    }

    [Fact]
    public async Task Extending_for_one_person_changes_nothing_about_another()
    {
        Become(2, "Agent");
        var (other, _) = await SignInAsync();
        using var b = other;
        Become(1, "Agent");
        var (browser, _) = await SignInAsync();
        using var a = browser;
        var leave = await LeaveAsync(browser, extend: true);
        (await browser.SendAsync(HttpMethod.Delete, "/api/v1/session")).EnsureSuccessStatusCode();
        foreach (var role in new[] { "Requester", null })
        {
            Become(2, role, "S-1-5-21-9-9-9-1002");
            using var back = await ReturnAsync(browser, await ApproveAsync(leave));
            Assert.Equal("/?extend=other_person", back.Headers.Location!.ToString());
            Assert.Equal((UserRole.Agent, false), ((await AccountAsync(2))!.Role, (await AccountAsync(2))!.Blocked));
            Assert.Null(await _lab.DbAsync(db => db.ExternalIdentities.Where(i => i.Subject.EndsWith(Oid(2))).Select(i => i.SecurityId).SingleAsync(Ct)));
            (await other.Get("/api/v1/tickets")).EnsureSuccessStatusCode();
            Become(1, "Agent");
            Assert.Equal(Done, await TripAsync(browser));
            leave = await LeaveAsync(browser, extend: true);
        }
    }

    [Fact]
    public async Task A_slow_Microsoft_does_not_hold_up_everyone_else()
    {
        await _lab.DisposeAsync();
        _lab = await StartAsync(atOnce: 8);
        Become(1);
        var (open, _) = await SignInAsync();
        using var extending = open;
        var extension = await ApproveAsync(await LeaveAsync(extending, extend: true));
        var browsers = Enumerable.Range(0, 10).Select(_ => _lab.NewBrowser()).ToList();
        List<Uri> answers = [];
        foreach (var browser in browsers) answers.Add(await ApproveAsync(await LeaveAsync(browser)));
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _microsoft.Slow = release.Task;
        var waiting = browsers.Zip(answers, ReturnAsync).ToList();
        try
        {
            // Two at a time, four in the queue, and the others hear about it at once.
            for (var i = 0; i < 100 && waiting.Count(w => w.IsCompleted) < 4; i++) await Task.Delay(50, Ct);
            Assert.Equal(4, waiting.Count(w => w.IsCompleted));
            using var admin = await _lab.AdminAsync().WaitAsync(TimeSpan.FromSeconds(5), Ct);
            using (var turned = await ReturnAsync(extending, extension)) Assert.Equal("/?extend=busy", turned.Headers.Location!.ToString());
            using (var forged = await ReturnAsync(extending, new Uri(_lab.Address, "/signin-microsoft?state=made-up"))) Assert.Equal("/?signin=busy", forged.Headers.Location!.ToString());
            using var tickets = await admin.Get("/api/v1/tickets").WaitAsync(TimeSpan.FromSeconds(5), Ct);
            Assert.True(tickets.IsSuccessStatusCode);
            Assert.All(waiting.Where(w => w.IsCompleted), w => Assert.Equal("/?signin=busy", w.Result.Headers.Location!.ToString()));
        }
        finally { release.TrySetResult(); }
        Assert.Equal(6, (await Task.WhenAll(waiting)).Count(r => r.Headers.Location!.ToString() == Done));
        browsers.ForEach(b => b.Dispose());
    }

    [Fact]
    public async Task A_short_working_day_also_limits_the_first_hour()
    {
        (_lab.Options.SessionHours, _lab.Options.Entra.SessionMinutes) = (1, 480);
        Become(1);
        var (browser, info) = await SignInAsync();
        using (browser)
        {
            Assert.InRange(info.ExpiresAt!.Value - _lab.Clock.GetUtcNow(), TimeSpan.FromMinutes(58), TimeSpan.FromMinutes(60));
            Assert.Equal("/?extend=limit_reached", await TripAsync(browser, extend: true));
        }
        Assert.Throws<InvalidOperationException>(new ServerOptions { SessionHours = 9 }.Validate);
        Assert.Throws<InvalidOperationException>(new ServerOptions { RequestsAtOnce = 3, Entra = _lab.Options.Entra }.Validate);
    }

    [Fact]
    public async Task Two_first_sign_ins_at_once_make_one_account()
    {
        Become(1);
        var before = await PeopleAsync();
        var browsers = Enumerable.Range(0, 8).Select(_ => _lab.NewBrowser()).ToList();
        Assert.All(await Task.WhenAll(browsers.Select(b => TripAsync(b))), end => Assert.Equal(Done, end));
        Assert.Single((await Task.WhenAll(browsers.Select(b => b.RefreshAsync()))).Select(i => i.User!.Id).Distinct());
        Assert.Equal(before + 1, await PeopleAsync());
        browsers.ForEach(b => b.Dispose());
    }

    [Fact]
    public async Task Nothing_is_there_until_it_is_turned_on()
    {
        await using var lab = await Lab.StartAsync(postgres);
        using var browser = lab.NewBrowser();
        Assert.Equal(MicrosoftSignIn.Off, (await browser.RefreshAsync()).Microsoft);
        await browser.Get("/signin/microsoft").ShouldFailAsync(404, "not_found");
        await browser.Get("/signin-microsoft?code=x").ShouldFailAsync(404, "not_found");
    }
}

file static class Extras
{
    public static Browser Also(this Browser browser, Action<Browser> action) { action(browser); return browser; }

    public static async Task SignInFailsAsync(this Browser browser, string username)
    {
        using (browser)
        {
            await browser.RefreshAsync();
            foreach (var password in new[] { "", Lab.Password }) Assert.False((await browser.Post("/api/v1/session", new SignInRequest(username, password))).IsSuccessStatusCode);
        }
    }

    /// <summary>The session is good for writing too, with the token that belongs to it.</summary>
    public static async Task CreateAsyncForRequester(this Browser agent, Lab lab)
    {
        using var lena = await lab.UserAsync(UserRole.Requester, "Lena Park");
        await agent.PostAsync<TicketDetail>("/api/v1/tickets", new CreateTicketRequest("Title", "Text", TicketType.Request, TicketCategory.Access, RequesterId: lena.User.Id));
    }
}
