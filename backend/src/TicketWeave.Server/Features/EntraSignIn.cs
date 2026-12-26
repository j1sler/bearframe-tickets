using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using TicketWeave.Server.Connector;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

/// <summary>Why a sign-in with Microsoft did not work. The code goes to the page in the address, so it is one of a few fixed words.</summary>
public sealed class EntraException(string code, bool keep = false) : Exception(code)
{
    public string Code { get; } = code;
    /// <summary>What was changed until now counts all the same, for example a role that was taken away.</summary>
    public bool Keep { get; } = keep;
}

/// <summary>What we take from a checked ID token. Name and username are for display and never decide who someone is.</summary>
public sealed partial record EntraPerson(string Subject, string? SecurityId, string Name, string Username, UserRole? Role, DateTimeOffset DecidedAt)
{
    public static EntraPerson Read(ClaimsPrincipal token, EntraOptions options, DateTimeOffset now)
    {
        // The issuer was checked before. A guest of this tenant can pass, but only with one of the two roles below.
        if (!Guid.TryParse(token.FindFirstValue("tid"), out var tenant) || tenant != Guid.Parse(options.TenantId)) throw new EntraException("wrong_tenant");
        if (!Guid.TryParse(token.FindFirstValue("oid"), out var person) || token.FindAll("oid").Count() != 1) throw new EntraException("failed");
        var sids = token.FindAll("onprem_sid").Select(c => c.Value).ToList();
        if (sids.Count > 1 || sids.Any(s => !WindowsId().IsMatch(s))) throw new EntraException("failed");
        // A time in the future would lock out every later sign-in of this person.
        if (token.FindAll("iat").Count() != 1 || !long.TryParse(token.FindFirstValue("iat"), out var issued) || issued < 0 || issued > now.AddMinutes(2).ToUnixTimeSeconds()) throw new EntraException("failed");
        var username = Short(token.FindFirstValue("preferred_username"), 64)?.ToLowerInvariant() ?? "microsoft-" + person.ToString("N")[..8];
        // Two roles of the app. Anything else, also "Administrator", means nothing here.
        var roles = token.FindAll("roles").Select(c => c.Value).ToHashSet(StringComparer.Ordinal);
        UserRole? role = roles.Contains("Agent") ? UserRole.Agent : roles.Contains("Requester") ? UserRole.Requester : null;
        return new EntraPerson($"{tenant:D}/{person:D}", sids.SingleOrDefault(), Short(token.FindFirstValue("name"), 80) ?? username, username, role, DateTimeOffset.FromUnixTimeSeconds(issued));
    }

    private static string? Short(string? text, int length)
    {
        var clean = TicketRules.CleanLine(text)?.Normalize();
        return clean is null || clean.Length <= length ? clean : clean[..length].TrimEnd();
    }

    [GeneratedRegex(@"\AS-1-5-21(-(0|[1-9]\d{0,9})){4}\z")] private static partial Regex WindowsId();
}

/// <summary>Finds or makes the account for someone Microsoft has recognized, and starts or extends a session.</summary>
public sealed class EntraSignIn(AppDb db, ServerOptions options, TimeProvider clock, Audit audit)
{
    /// <param name="before">The session this browser had when it left for Microsoft.</param>
    /// <param name="extend">Only extend that session. Never starts a new one, so a page with unsaved text stays as it is.</param>
    public async Task<(UserSession Session, AppUser User)?> CompleteAsync(EntraPerson person, Guid? before, bool extend, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // The same lock as every other account change, also the ones from the directory.
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(1)", ct);
        var now = clock.GetUtcNow();
        var identity = await db.ExternalIdentities.Include(i => i.User).SingleOrDefaultAsync(i => i.Provider == IdentityProvider.EntraId && i.Subject == person.Subject, ct);
        var user = identity?.User;
        UserSession? origin = null;
        if (extend)
        {
            // First of all, so that a trip for one person never changes anything about another.
            origin = await db.Sessions.SingleOrDefaultAsync(s => s.Id == before && s.Provider == IdentityProvider.EntraId, ct) ?? throw new EntraException("session_over");
            if (origin.UserId != user?.Id) throw new EntraException("other_person");
        }
        var older = await DecideAsync(person, now, ct);
        // Before anything else can go wrong: a conflict further down must not leave the higher role and its sessions in place.
        if (!older && user is { Source: AccountSource.EntraId } && person.Role is { } role && Rank(role) < Rank(user.Role))
        {
            (user.Role, user.SecurityStamp) = (role, Guid.NewGuid().ToString("N"));
            user.Version++;
            audit.Add(new Actor(user.Id, user.DisplayName), "microsoft.update", "user", user.Id, "success", ("role", role));
        }
        await db.SaveChangesAsync(ct);
        // Whatever comes next, this decision stays known.
        await transaction.CreateSavepointAsync("decided", ct);
        try
        {
            var result = await WorkAsync(person, identity, origin, before, older, now, ct);
            await transaction.CommitAsync(ct);
            return result;
        }
        catch (EntraException e)
        {
            if (!e.Keep) await transaction.RollbackToSavepointAsync("decided", ct);
            await transaction.CommitAsync(ct);
            throw;
        }
    }

    /// <summary>
    /// Answers can overtake each other. An older one must not bring back what a newer one has taken away. Returns whether this
    /// one is older and says the same.
    /// </summary>
    private async Task<bool> DecideAsync(EntraPerson person, DateTimeOffset now, CancellationToken ct)
    {
        await db.EntraDecisions.Where(d => d.SeenAt < now.AddDays(-1)).ExecuteDeleteAsync(ct);
        // Two servers or apps have their own clocks and roles, so their answers cannot be compared.
        var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{options.Entra.Authority}|{options.Entra.ClientId}|{person.Subject}")));
        var newest = await db.EntraDecisions.SingleOrDefaultAsync(d => d.Key == key, ct);
        var older = person.DecidedAt < newest?.DecidedAt;
        // Within the same second nobody knows the order. Then the one with fewer rights counts.
        if ((older && person.Role != newest!.Role) || (person.DecidedAt == newest?.DecidedAt && Rank(person.Role) > Rank(newest.Role))) throw new EntraException("outdated");
        if (older) return true;
        if (newest is null) db.EntraDecisions.Add(new EntraDecision { Key = key, DecidedAt = person.DecidedAt, Role = person.Role, SeenAt = now });
        else (newest.DecidedAt, newest.Role, newest.SeenAt) = (person.DecidedAt, person.Role, now);
        return false;
    }

    private async Task<(UserSession Session, AppUser User)?> WorkAsync(EntraPerson person, ExternalIdentity? identity, UserSession? origin, Guid? before, bool older, DateTimeOffset now, CancellationToken ct)
    {
        var user = identity?.User;
        if (person.Role is null)
        {
            if (user is not null) await TakeAwayAsync(user, now, ct);
            await db.SaveChangesAsync(ct);
            throw new EntraException("no_role", keep: true);
        }

        // One Windows account belongs to one person. Two of them in Entra ID need someone to look at it.
        if (person.SecurityId is not null && await db.ExternalIdentities.AnyAsync(i => i.Provider == IdentityProvider.EntraId && i.SecurityId == person.SecurityId && i.Subject != person.Subject, ct))
            throw new EntraException("link_conflict");
        if (user is null) user = await LinkOrCreateAsync(person, now, ct);
        else if (user.Source == AccountSource.Directory && await WindowsIdAsync(user.Id, ct) != person.SecurityId) throw new EntraException("link_conflict");
        // Linked under other settings. The domain that counts now does not know this person.
        else if (user.Source == AccountSource.Directory && !OwnDomain(person)) throw new EntraException("not_in_directory");
        else if (user.Source == AccountSource.EntraId)
        {
            // Made before the domain was named in the settings. Now the connector would have to decide about this person.
            if (OwnDomain(person)) throw new EntraException("link_conflict");
            if (!options.Entra.ForCloud) throw new EntraException("not_in_directory");
            if (!older) identity!.SecurityId = person.SecurityId;
            // The role always: the newest decision can have been stored without reaching the account, because of a conflict.
            await UpdateAsync(user, older ? person with { Name = user.DisplayName, Username = user.UserName! } : person, ct);
        }
        await db.SaveChangesAsync(ct);

        // Blocked here, blocked by the directory, or the directory has not been heard of for too long.
        // A new role counts all the same. Otherwise the old one would be back when an administrator lifts the block.
        if (!await db.Users.WithAccess(db, options, now).AnyAsync(u => u.Id == user.Id, ct)) throw new EntraException(user.Blocked ? "blocked" : "directory_stale", keep: true);

        var longest = now.AddMinutes(Math.Min(options.Entra.SessionMinutes, options.SessionHours * 60));
        if (origin is { } session)
        {
            if (session.RevokedAt is not null || session.ExpiresAt <= now || session.SecurityStamp != user.SecurityStamp || session.ProviderSettings != options.Entra.Fingerprint)
                throw new EntraException("session_over", keep: true); // A new role counts, even though it ends the session that was to be extended.
            var end = session.CreatedAt.AddHours(options.SessionHours);
            if (session.ExpiresAt >= end) throw new EntraException("limit_reached");
            session.ExpiresAt = longest < end ? longest : end;
            audit.Add(new Actor(user.Id, user.DisplayName), "session.extend", "session", null, "success", ("reason", "microsoft"));
            await db.SaveChangesAsync(ct);
            return null;
        }
        await db.Sessions.Where(s => s.ExpiresAt < now).ExecuteDeleteAsync(ct);
        await db.Sessions.Where(s => s.Id == before && s.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
        var started = db.Sessions.Add(new UserSession { UserId = user.Id, SecurityStamp = user.SecurityStamp!, CreatedAt = now, ExpiresAt = longest, Provider = IdentityProvider.EntraId, ProviderSettings = options.Entra.Fingerprint }).Entity;
        audit.Add(new Actor(user.Id, user.DisplayName), "session.create", "session", null, "success", ("reason", "microsoft"));
        await db.SaveChangesAsync(ct);
        return (started, user);
    }

    /// <summary>
    /// At every start. Sessions from other settings are refused anyway, but without this they would be back as soon as someone
    /// turns the settings back.
    /// </summary>
    public static async Task EndSessionsOfOtherSettingsAsync(AppDb db, ServerOptions options, DateTimeOffset now)
    {
        var settings = options.Entra.Fingerprint;
        await db.Sessions.Where(s => s.Provider == IdentityProvider.EntraId && s.ProviderSettings != settings && s.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now));
    }

    private static int Rank(UserRole? role) => role switch { UserRole.Agent => 2, UserRole.Requester => 1, _ => 0 };

    private bool OwnDomain(EntraPerson person) => options.Entra.OnPremisesDomain != "" && person.SecurityId?.StartsWith(options.Entra.OnPremisesDomain + "-", StringComparison.Ordinal) == true;

    private Task<string?> WindowsIdAsync(Guid user, CancellationToken ct) =>
        db.ExternalIdentities.Where(i => i.Provider == IdentityProvider.ActiveDirectory && i.UserId == user).Select(i => i.SecurityId).SingleOrDefaultAsync(ct);

    private async Task<AppUser> LinkOrCreateAsync(EntraPerson person, DateTimeOffset now, CancellationToken ct)
    {
        AppUser user;
        if (OwnDomain(person))
        {
            // Someone from our own domain. There the connector decides who has access, so without it there is none.
            var found = await db.ExternalIdentities.Include(i => i.User).SingleOrDefaultAsync(i => i.Provider == IdentityProvider.ActiveDirectory && i.SecurityId == person.SecurityId, ct)
                ?? throw new EntraException("not_in_directory");
            if (await db.ExternalIdentities.AnyAsync(i => i.Provider == IdentityProvider.EntraId && i.UserId == found.UserId, ct)) throw new EntraException("link_conflict");
            user = found.User;
            audit.Add(new Actor(user.Id, user.DisplayName), "microsoft.link", "user", user.Id);
        }
        else
        {
            if (!options.Entra.ForCloud) throw new EntraException("not_in_directory");
            var username = await FreeNameAsync(person, null, ct);
            user = Migrator.NewUser(username, person.Name, person.Role!.Value, null, now, source: AccountSource.EntraId);
            user.NormalizedUserName = DirectoryPlanner.Key(username);
            db.Users.Add(user);
            audit.Add(new Actor(user.Id, user.DisplayName), "microsoft.create", "user", user.Id, "success", ("role", user.Role));
        }
        db.ExternalIdentities.Add(new ExternalIdentity { Provider = IdentityProvider.EntraId, Subject = person.Subject, SecurityId = person.SecurityId, UserId = user.Id });
        return user;
    }

    /// <summary>For people only Microsoft knows, Microsoft decides name and role at every sign-in.</summary>
    private async Task UpdateAsync(AppUser user, EntraPerson person, CancellationToken ct)
    {
        var username = DirectoryPlanner.Key(user.UserName!) == DirectoryPlanner.Key(person.Username) ? user.UserName! : await FreeNameAsync(person, user, ct);
        var rights = user.Role != person.Role || user.DirectoryBlocked;
        if (!rights && username == user.UserName && person.Name == user.DisplayName) return;
        (user.UserName, user.NormalizedUserName, user.DisplayName, user.Role, user.DirectoryBlocked) = (username, DirectoryPlanner.Key(username), person.Name, person.Role!.Value, false);
        user.Version++;
        if (rights) user.SecurityStamp = Guid.NewGuid().ToString("N"); // Ends every other session.
        audit.Add(new Actor(user.Id, user.DisplayName), "microsoft.update", "user", user.Id, "success", ("role", user.Role));
    }

    /// <summary>A taken name is no reason to refuse someone, and never a reason to give them the other account.</summary>
    private async Task<string> FreeNameAsync(EntraPerson person, AppUser? self, CancellationToken ct)
    {
        var key = DirectoryPlanner.Key(person.Username);
        if (!await db.Users.AnyAsync(u => u.NormalizedUserName == key && (self == null || u.Id != self.Id), ct)) return person.Username;
        if (self is not null) return self.UserName!;
        return $"{(person.Username.Length > 27 ? person.Username[..27] : person.Username)}-{person.Subject[^36..]}";
    }

    /// <summary>Without a role in Entra ID, sessions that came from there end. Someone from the directory may still have rights through it.</summary>
    private async Task TakeAwayAsync(AppUser user, DateTimeOffset now, CancellationToken ct)
    {
        await db.Sessions.Where(s => s.UserId == user.Id && s.Provider == IdentityProvider.EntraId && s.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);
        if (user.Source != AccountSource.EntraId || user.DirectoryBlocked) return;
        (user.DirectoryBlocked, user.SecurityStamp) = (true, Guid.NewGuid().ToString("N"));
        user.Version++;
        audit.Add(new Actor(user.Id, user.DisplayName), "microsoft.block", "user", user.Id);
    }
}

public static class EntraEndpoints
{
    public const string Scheme = "Microsoft", StartPath = "/signin/microsoft", ReturnPath = "/signin-microsoft";
    private const string Before = "before", Extend = "extend";

    public static void AddEntra(this AuthenticationBuilder authentication, ServerOptions options, CookieSecurePolicy secure)
    {
        if (!options.Entra.Enabled) return;
        authentication.Services.AddScoped<EntraSignIn>();
        // Read now, so that a missing file stops the start and not the first person who signs in.
        var secret = File.Exists(options.Files.EntraSecret) ? File.ReadAllText(options.Files.EntraSecret).Trim() : "";
        if (secret == "") throw new InvalidOperationException("The Microsoft sign-in is on, but entra-client.secret is missing in the lab folder.");
        authentication.AddOpenIdConnect(Scheme, o =>
        {
            o.Authority = options.Entra.Authority;
            o.RequireHttpsMetadata = options.Entra.TestAuthority is null;
            o.ClientId = options.Entra.ClientId;
            o.ClientSecret = secret;
            o.CallbackPath = ReturnPath;
            // No sign-out through Microsoft, so nothing listens for it.
            o.RemoteSignOutPath = o.SignedOutCallbackPath = default;
            o.ResponseType = OpenIdConnectResponseType.Code;
            o.UsePkce = true;
            // In the address and not as a form from another website. That way the cookies of this trip can stay Lax and all others Strict.
            o.ResponseMode = OpenIdConnectResponseMode.Query;
            o.PushedAuthorizationBehavior = PushedAuthorizationBehavior.Disable;
            foreach (var cookie in new[] { o.CorrelationCookie, o.NonceCookie }) (cookie.SameSite, cookie.SecurePolicy, cookie.HttpOnly) = (SameSiteMode.Lax, secure, true);
            o.Scope.Clear();
            o.Scope.Add("openid");
            o.Scope.Add("profile");
            o.MapInboundClaims = false;
            o.ClaimActions.Remove("iat"); // This list is of claims to drop. We need the time.
            o.SaveTokens = o.GetClaimsFromUserInfoEndpoint = o.UseTokenLifetime = false;
            o.DisableTelemetry = true;
            o.BackchannelTimeout = TimeSpan.FromSeconds(10);
            o.TokenValidationParameters.ValidAlgorithms = ["RS256"];
            o.TokenValidationParameters.ClockSkew = TimeSpan.FromMinutes(2);
            o.Events = new OpenIdConnectEvents
            {
                OnRedirectToIdentityProvider = c =>
                {
                    // Someone who signed out on a shared PC must not be signed in again by the next person's click.
                    if (!c.Properties.Items.ContainsKey(Extend)) c.ProtocolMessage.Prompt = "select_account";
                    return Task.CompletedTask;
                },
                OnTokenValidated = c =>
                {
                    // The library lets unsigned tokens pass in this flow, because they come over the direct connection. We do not rely on that.
                    if (c.SecurityToken.RawSignature is null or "" || c.SecurityToken.Header.Alg != "RS256") c.Fail("unsigned");
                    return Task.CompletedTask;
                },
                OnTicketReceived = c => ReceivedAsync(c, options),
                OnRemoteFailure = c =>
                {
                    c.HandleResponse();
                    // The text of an error from outside is neither shown nor logged.
                    var code = c.Failure?.Data["error"] as string is "access_denied" or "interaction_required" or "login_required" ? "cancelled" : "failed";
                    Log(c.HttpContext).LogWarning("Microsoft sign-in failed: {Type}", c.Failure?.GetType().Name);
                    return LeaveAsync(c.HttpContext, code, c.Properties?.Items.ContainsKey(Extend) == true);
                },
                OnAccessDenied = c =>
                {
                    c.HandleResponse();
                    return LeaveAsync(c.HttpContext, "cancelled", c.Properties?.Items.ContainsKey(Extend) == true);
                },
            };
        });
    }

    public static void Map(WebApplication app, ServerOptions options)
    {
        if (!options.Entra.Enabled) return;
        app.MapGet(StartPath, async (HttpContext context, bool extend = false) =>
        {
            var properties = new AuthenticationProperties { RedirectUri = "/" };
            // The session cookie is Strict and will not come along on the way back. The state is protected, so it can carry this.
            if (context.User.SessionId() is { } session) properties.Items[Before] = session.ToString();
            if (extend) properties.Items[Extend] = "1";
            try { await context.ChallengeAsync(Scheme, properties); }
            catch (Exception e) when (e is not OperationCanceledException && !context.Response.HasStarted)
            {
                Log(context).LogWarning("Microsoft cannot be reached: {Type}", e.GetType().Name);
                await LeaveAsync(context, "unavailable", extend);
            }
        }).AllowAnonymous().RequireRateLimiting(RateLimits.External).ExcludeFromDescription();
    }

    /// <summary>For answers that are turned away before anyone looked at them. The protected state says which trip it was.</summary>
    public static void TurnAway(HttpContext context)
    {
        var extend = context.Request.Query.ContainsKey(Extend);
        if (context.Request.Path == ReturnPath)
            extend = context.RequestServices.GetRequiredService<IOptionsMonitor<OpenIdConnectOptions>>().Get(Scheme).StateDataFormat.Unprotect(context.Request.Query["state"])?.Items.ContainsKey(Extend) == true;
        context.Response.Redirect((extend ? "/?extend=" : "/?signin=") + "busy");
    }

    private static ILogger Log(HttpContext context) => context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Microsoft");

    private static async Task ReceivedAsync(TicketReceivedContext context, ServerOptions options)
    {
        context.HandleResponse(); // The ordinary way would keep the token. We only need the answer to "who".
        var (http, items) = (context.HttpContext, context.Properties!.Items);
        var extend = items.ContainsKey(Extend);
        Guid? before = items.TryGetValue(Before, out var text) && Guid.TryParse(text, out var id) ? id : null;
        try
        {
            var person = EntraPerson.Read(context.Principal!, options.Entra, http.RequestServices.GetRequiredService<TimeProvider>().GetUtcNow());
            var started = await http.RequestServices.GetRequiredService<EntraSignIn>().CompleteAsync(person, before, extend, http.RequestAborted);
            if (started is { } made) await http.SignInAsync(Auth.Scheme, Auth.Principal(made.Session, made.User));
            await LeaveAsync(http, "done", extend);
        }
        catch (EntraException e)
        {
            // Without a name: someone who was refused is not one of our people.
            await http.RequestServices.GetRequiredService<Audit>().WriteNowAsync(Actor.Anonymous, extend ? "session.extend" : "session.create", "session", null, "denied", ("reason", "microsoft_" + e.Code));
            await LeaveAsync(http, e.Code, extend);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            Log(http).LogError("Microsoft sign-in not completed: {Type}\n{Stack}", e.GetType().Name, e.StackTrace);
            await LeaveAsync(http, "failed", extend);
        }
    }

    /// <summary>Always back to our own page, never to an address from outside.</summary>
    private static Task LeaveAsync(HttpContext context, string code, bool extend)
    {
        context.Response.Redirect((extend ? "/?extend=" : "/?signin=") + code);
        return Task.CompletedTask;
    }
}
