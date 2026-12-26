using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;

namespace TicketWeave.Server.Infrastructure;

public static class Policies
{
    /// <summary>Everyone who is signed in, also with a password that has to be changed first.</summary>
    public const string Self = "self";
    public const string User = "user";
    public const string Staff = "staff";
    public const string Admin = "admin";
    /// <summary>Not for people: a program with the key of a connection, and only to hand in events.</summary>
    public const string Events = "events";
}

/// <summary>The signed-in person, as the database described them at the start of this request.</summary>
public sealed record Caller(Guid Id, string DisplayName, UserRole Role, Guid? SessionId = null)
{
    public bool IsStaff => Role is UserRole.Agent or UserRole.Admin;
    public Actor Actor => new(Id, DisplayName);
}

public static class Auth
{
    public const string Scheme = "Session";
    public const string CsrfHeader = "X-CSRF-Token";
    /// <summary>
    /// The sign-in a page was opened for. All tabs share one cookie, so another tab may have changed it. The value only names
    /// the session. It cannot replace the cookie, which is protected by a key.
    /// </summary>
    public const string ExpectedSessionHeader = "X-Expected-Session";
    private const string SessionClaim = "session_id", ExpiresClaim = "session_expires", ProviderClaim = "session_provider", PasswordClaim = "password_change";

    public static void AddTicketWeaveAuth(this IServiceCollection services, ServerOptions options)
    {
        // Host-only name prefix and Secure need HTTPS. On loopback HTTP the browser would drop such a cookie.
        var prefix = options.Https ? "__Host-" : "";
        var secure = options.Https ? CookieSecurePolicy.Always : CookieSecurePolicy.SameAsRequest;

        var authentication = services.AddAuthentication(Scheme).AddCookie(Scheme, o =>
        {
            o.Cookie.Name = prefix + "ticketweave-session";
            o.Cookie.HttpOnly = true;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = secure;
            o.Cookie.Path = "/";
            o.ExpireTimeSpan = TimeSpan.FromHours(options.SessionHours);
            o.SlidingExpiration = false;
            o.ForwardDefaultSelector = c => c.IsForEvents() ? ConnectionKeys.Scheme : null;
            o.EventsType = typeof(SessionEvents);
        });
        services.AddScoped<SessionEvents>();
        authentication.AddScheme<AuthenticationSchemeOptions, ConnectionKeyHandler>(ConnectionKeys.Scheme, null);
        services.AddSingleton(RateLimits.WrongKeys(options));
        authentication.AddEntra(options, secure);

        AuthorizationPolicy Role(params UserRole[] roles) => new AuthorizationPolicyBuilder(Scheme)
            .RequireAuthenticatedUser().RequireRole(roles.Select(r => r.ToString())).RequireAssertion(c => !c.User.MustChangePassword()).Build();
        services.AddAuthorizationBuilder()
            .AddPolicy(Policies.Self, new AuthorizationPolicyBuilder(Scheme).RequireAuthenticatedUser().Build())
            .AddPolicy(Policies.User, Role(UserRole.Requester, UserRole.Agent, UserRole.Admin))
            .AddPolicy(Policies.Staff, Role(UserRole.Agent, UserRole.Admin))
            .AddPolicy(Policies.Admin, Role(UserRole.Admin))
            .AddPolicy(Policies.Events, new AuthorizationPolicyBuilder(ConnectionKeys.Scheme).RequireAuthenticatedUser().Build())
            // An endpoint that forgets to name a policy is denied to everyone.
            .SetFallbackPolicy(new AuthorizationPolicyBuilder(Scheme).RequireAssertion(_ => false).Build());

        services.Configure<PasswordHasherOptions>(o => o.IterationCount = Passwords.Iterations);
        services.AddIdentityCore<AppUser>(o =>
        {
            // Length instead of composition rules.
            o.Password.RequiredLength = 14;
            o.Password.RequireDigit = o.Password.RequireLowercase = o.Password.RequireUppercase = o.Password.RequireNonAlphanumeric = false;
            o.Lockout.MaxFailedAccessAttempts = options.LockoutAttempts;
            o.Lockout.DefaultLockoutTimeSpan = TimeSpan.FromMinutes(options.LockoutMinutes);
        }).AddEntityFrameworkStores<AppDb>().AddSignInManager();

        services.AddAntiforgery(o =>
        {
            o.HeaderName = CsrfHeader;
            o.Cookie.Name = prefix + "ticketweave-csrf";
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.SecurePolicy = secure;
            o.Cookie.Path = "/";
        });

        var protection = services.AddDataProtection().SetApplicationName("TicketWeave").PersistKeysToFileSystem(new DirectoryInfo(options.Keys));
        if (OperatingSystem.IsWindows()) protection.ProtectKeysWithDpapi();
    }

    /// <summary>
    /// Browsers say where a request comes from, and a page cannot change that. Refusing other websites here, before anything
    /// is counted, also keeps them from using up the request limits. Programs that are not browsers do not send the header.
    /// </summary>
    public static IApplicationBuilder UseSameOriginOnly(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        var site = context.Request.Headers["Sec-Fetch-Site"].ToString();
        if (site is not ("" or "same-origin" or "none") && (context.Request.Path.StartsWithSegments("/api") || context.Request.Path.StartsWithSegments("/health") || context.Request.Path.StartsWithSegments(Features.EntraEndpoints.StartPath)))
            throw new ApiException(403, "cross_origin", "Other websites may not use this server.");
        return next(context);
    });

    /// <summary>
    /// Every request that can change something needs the token, including sign-in and sign-out. Not at the address for events:
    /// the token protects a cookie from being used by other websites, and no cookie counts there.
    /// </summary>
    public static IApplicationBuilder UseCsrfProtection(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        // First, so that a page of one person neither shows nor changes anything in the name of another. The same person with
        // a new role also has a new session.
        var expected = context.Request.Headers[ExpectedSessionHeader].ToString();
        if (expected != "" && context.User.SessionId() is { } session && !string.Equals(expected, session.ToString(), StringComparison.OrdinalIgnoreCase))
            throw ApiException.Conflict("session_changed", "This browser was signed in again. The page is reloaded.");
        var method = context.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method) && !context.IsForEvents())
            await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
        await next(context);
    });

    public static ClaimsPrincipal Principal(UserSession session, AppUser user) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()), new Claim(ClaimTypes.Name, user.DisplayName),
        new Claim(ClaimTypes.Role, user.Role.ToString()), new Claim(SessionClaim, session.Id.ToString()),
        new Claim(ExpiresClaim, session.ExpiresAt.ToString("O")), new Claim(ProviderClaim, session.Provider?.ToString() ?? ""),
        .. user.MustChangePassword ? [new Claim(PasswordClaim, "")] : Array.Empty<Claim>(),
    ], Scheme));

    public static Guid? SessionId(this ClaimsPrincipal? user) => Guid.TryParse(user?.FindFirstValue(SessionClaim), out var id) ? id : null;

    public static DateTimeOffset? SessionExpires(this ClaimsPrincipal user) => user.FindFirstValue(ExpiresClaim) is { } text ? DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture) : null;
    public static bool MustChangePassword(this ClaimsPrincipal user) => user.HasClaim(c => c.Type == PasswordClaim);
    /// <summary>Whether Microsoft vouched for this session and can confirm it again.</summary>
    public static bool FromMicrosoft(this ClaimsPrincipal user) => user.FindFirstValue(ProviderClaim) == nameof(IdentityProvider.EntraId);

    public static Caller? CallerOrNull(this ClaimsPrincipal user) => user.Identity is { IsAuthenticated: true, AuthenticationType: Scheme }
        ? new Caller(Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier)!), user.Identity.Name!, Enum.Parse<UserRole>(user.FindFirstValue(ClaimTypes.Role)!), user.SessionId())
        : null;

    public static Caller Caller(this ClaimsPrincipal user) => user.CallerOrNull() ?? throw new InvalidOperationException("The endpoint allowed an anonymous caller.");

    /// <summary>
    /// People who have access right now. Rights from the directory run out when no list arrives any more. Otherwise a
    /// connector that stands still would keep them forever.
    /// </summary>
    public static IQueryable<AppUser> WithAccess(this IQueryable<AppUser> users, AppDb db, ServerOptions options, DateTimeOffset now)
    {
        var (oldest, newest) = options.DirectoryFresh(now);
        return users.Where(u => !u.Blocked && !u.IsService && (u.Source != AccountSource.Directory || db.ServerState.Any(d => d.LastDirectoryRunAt > oldest && d.LastDirectoryRunAt <= newest)));
    }

    /// <summary>A time slightly ahead is normal after the clock was corrected. One far ahead would never run out.</summary>
    private static (DateTimeOffset Oldest, DateTimeOffset Newest) DirectoryFresh(this ServerOptions options, DateTimeOffset now) => (now.AddHours(-options.DirectoryMaxAgeHours), now.AddMinutes(5));

    /// <summary>
    /// Checks again, inside the transaction of a change, that the session and role from the start of the request still hold.
    /// The rows stay locked until the commit, so whoever takes the access away either comes first and stops this change, or
    /// waits until it is complete.
    /// </summary>
    /// <param name="changesAccounts">
    /// Set when the caller's own row may be changed next. Two requests that both hold the weaker lock would wait for each
    /// other forever when both want to write.
    /// </param>
    public static async Task StillAllowedAsync(this AppDb db, Caller caller, ServerOptions options, DateTimeOffset now, CancellationToken ct, bool changesAccounts = false)
    {
        var (oldest, newest) = options.DirectoryFresh(now);
        var settings = options.Entra.Fingerprint;
        if (db.Database.CurrentTransaction is null) throw new InvalidOperationException("This check needs a transaction.");
        // The two differ in the last line only. Assembling them from parts would lose the protection against SQL injection.
        var role = await (changesAccounts
            ? db.Database.SqlQuery<string>($"""
            SELECT u.role AS "Value" FROM sessions s JOIN users u ON u.id = s.user_id
            WHERE s.id = {caller.SessionId} AND u.id = {caller.Id} AND s.revoked_at IS NULL AND s.expires_at > {now} AND NOT u.blocked AND s.security_stamp = u.security_stamp AND (s.provider IS NULL OR s.provider_settings = {settings})
              AND (u.source <> 'Directory' OR EXISTS (SELECT 1 FROM server_state d WHERE d.last_directory_run_at > {oldest} AND d.last_directory_run_at <= {newest}))
            FOR NO KEY UPDATE OF u FOR SHARE OF s
            """)
            : db.Database.SqlQuery<string>($"""
            SELECT u.role AS "Value" FROM sessions s JOIN users u ON u.id = s.user_id
            WHERE s.id = {caller.SessionId} AND u.id = {caller.Id} AND s.revoked_at IS NULL AND s.expires_at > {now} AND NOT u.blocked AND s.security_stamp = u.security_stamp AND (s.provider IS NULL OR s.provider_settings = {settings})
              AND (u.source <> 'Directory' OR EXISTS (SELECT 1 FROM server_state d WHERE d.last_directory_run_at > {oldest} AND d.last_directory_run_at <= {newest}))
            FOR SHARE OF s, u
            """)).ToListAsync(ct);
        if (role is not [var current] || current != caller.Role.ToString()) throw AccessChanged();
    }

    public static ApiException AccessChanged() => new(401, "unauthenticated", "Your access has changed. Sign in again.");

    public sealed class LiveSession
    {
        public required UserSession Session { get; init; }
        public required AppUser User { get; init; }
    }

    /// <summary>The session with this ID and its person, if both count right now. Nothing otherwise.</summary>
    public static IQueryable<LiveSession> LiveSessions(this AppDb db, Guid? id, ServerOptions options, DateTimeOffset now)
    {
        var settings = options.Entra.Fingerprint;
        return db.Sessions.AsNoTracking().Where(s => s.Id == id && s.RevokedAt == null && s.ExpiresAt > now && (s.Provider == null || s.ProviderSettings == settings))
            .Join(db.Users.WithAccess(db, options, now), s => new { Id = s.UserId, Stamp = (string?)s.SecurityStamp }, u => new { u.Id, Stamp = u.SecurityStamp }, (s, u) => new LiveSession { Session = s, User = u });
    }
}

/// <summary>
/// Looks at the session once more after an endpoint has read its data and before anything is sent. Sign-in is checked at the
/// start of a request, and somebody can lose access while it runs. It holds for the whole API, so a new endpoint is covered
/// without having to remember it. It reads only and waits for no lock, so it does not tell what others are doing.
/// </summary>
public static class LastLook
{
    /// <summary>Marks the two endpoints that end the session of the caller themselves. They return nothing about others.</summary>
    public sealed class EndsOwnSession;

    public static async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var marks = http.GetEndpoint()!.Metadata;
        if (marks.GetMetadata<IAllowAnonymous>() is not null || marks.GetMetadata<EndsOwnSession>() is not null || http.User.CallerOrNull() is not { } caller) return await next(context);
        object? result;
        try { result = await next(context); }
        // "Not found" and the like say something about the data too.
        catch (ApiException)
        {
            await CheckAsync(http, caller);
            throw;
        }
        // Would be read only after this look.
        if (result is IQueryable or IAsyncEnumerable<object?>) throw new InvalidOperationException("An endpoint has to read its data before it returns.");
        await CheckAsync(http, caller);
        return result;
    }

    private static async Task CheckAsync(HttpContext http, Caller caller)
    {
        var services = http.RequestServices;
        var now = services.GetRequiredService<TimeProvider>().GetUtcNow();
        var role = await services.GetRequiredService<AppDb>().LiveSessions(caller.SessionId, services.GetRequiredService<ServerOptions>(), now).Select(x => (UserRole?)x.User.Role).SingleOrDefaultAsync(http.RequestAborted);
        if (role != caller.Role) throw Auth.AccessChanged();
    }
}

/// <summary>
/// The cookie only names a session. Role, name and validity are read from the database on every request, so sign-out,
/// disabling, a new password and a new role count at once and nothing in the cookie has to be believed.
/// </summary>
public sealed class SessionEvents(AppDb db, TimeProvider clock, Audit audit, ServerOptions options) : CookieAuthenticationEvents
{
    public override async Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var found = await db.LiveSessions(context.Principal.SessionId(), options, clock.GetUtcNow()).SingleOrDefaultAsync(context.HttpContext.RequestAborted);
        if (found is null) context.RejectPrincipal();
        else context.ReplacePrincipal(Auth.Principal(found.Session, found.User));
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        context.Response.StatusCode = 401;
        return Task.CompletedTask;
    }

    public override async Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (context.HttpContext.User.MustChangePassword()) throw new ApiException(403, "password_change_required", "Choose your own password first.");
        var route = (context.HttpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText;
        if (context.HttpContext.User.CallerOrNull() is { } caller)
            await audit.WriteNowAsync(caller.Actor, "access.denied", "endpoint", route, "denied", ("method", context.Request.Method));
        context.Response.StatusCode = 403;
    }
}
