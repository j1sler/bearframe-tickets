using System.Net.Http.Headers;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.RegularExpressions;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Authentication;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TicketWeave.Server.Data;

namespace TicketWeave.Server.Infrastructure;

/// <summary>Marks the one address that programs use, with a key instead of a cookie.</summary>
public sealed class ForEvents;

/// <summary>The connection that showed the right key. Not a person: it has no role, no session and no name in any policy but one.</summary>
public sealed record Connected(Guid Id, byte[] KeyHash);

/// <summary>
/// The key of a connection. It names the connection, so that there is exactly one hash to compare it with, and holds 256
/// random bits. Nobody can guess those, so one round of SHA-256 is enough here, unlike for a password.
/// </summary>
public static partial class ConnectionKeys
{
    public const string Scheme = "Connection";
    private const string IdClaim = "connection_id", HashClaim = "connection_key";

    public static (string Key, byte[] Hash) Create(Guid connection)
    {
        var key = $"tw_{connection:N}_{LabBootstrap.NewSecret()}";
        return (key, Hash(key));
    }

    public static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));

    public static Guid? Named(string key) => Shape().Match(key) is { Success: true } m ? Guid.ParseExact(m.Groups[1].Value, "N") : null;

    /// <summary>The same for no key, a wrong one, an old one and one that is turned off. The log says which.</summary>
    public static ApiException Refused() => new(401, "key_invalid", "This key is not valid here.");

    public static ClaimsPrincipal Principal(Connected c) => new(new ClaimsIdentity([new Claim(IdClaim, c.Id.ToString()), new Claim(HashClaim, Convert.ToHexString(c.KeyHash))], Scheme));

    public static Connected? ConnectedOrNull(this ClaimsPrincipal user) => user.Identity is { IsAuthenticated: true, AuthenticationType: Scheme }
        ? new Connected(Guid.Parse(user.FindFirstValue(IdClaim)!), Convert.FromHexString(user.FindFirstValue(HashClaim)!)) : null;

    public static bool IsForEvents(this HttpContext context) => context.GetEndpoint()?.Metadata.GetMetadata<ForEvents>() is not null;

    [GeneratedRegex(@"\Atw_([0-9a-f]{32})_[A-Za-z0-9_-]{43}\z")] private static partial Regex Shape();
}

/// <summary>
/// Checks the key at the address for events, instead of the cookie. The cookie is not read there and the key nowhere else,
/// so neither can stand in for the other.
/// </summary>
public sealed class ConnectionKeyHandler(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logging, UrlEncoder encoder,
    AppDb db, Audit audit, ServerOptions server, PartitionedRateLimiter<(HttpContext, Guid?)> wrongKeys) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logging, encoder)
{
    private ApiException _refusal = ConnectionKeys.Refused();

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Before any key is looked at, so that connections from before do not work either.
        if (!server.EventsFromThisPc) return Refuse(ApiException.NotFound("Address"));
        var connections = await db.Integrations.AsNoTracking().Where(i => i.KeyHash != null).Select(i => new { i.Id, i.Name, i.ServiceUserId, i.Enabled, i.KeyHash }).ToListAsync(Context.RequestAborted);
        // Off by default: as long as nobody made a connection, there is nothing at this address.
        if (connections.Count == 0) return Refuse(ApiException.NotFound("Address"));

        var key = AuthenticationHeaderValue.TryParse(Request.Headers.Authorization, out var header) && "Bearer".Equals(header.Scheme, StringComparison.OrdinalIgnoreCase) ? header.Parameter ?? "" : "";
        var named = ConnectionKeys.Named(key) is { } id ? connections.SingleOrDefault(c => c.Id == id) : null;
        // Looked at first, so that whoever tried too often does not learn whether the next one is right. Only wrong keys are
        // counted: many messages with the right one are no attack.
        using (var left = wrongKeys.AttemptAcquire((Context, named?.Id), 0))
            if (!left.IsAcquired) return Refuse(TooMany(left));

        var hash = ConnectionKeys.Hash(key);
        // Always one comparison, also if there is nothing to compare with.
        var right = CryptographicOperations.FixedTimeEquals(hash, named?.KeyHash ?? new byte[SHA256.HashSizeInBytes]);
        if (right && named is { Enabled: true })
            return AuthenticateResult.Success(new AuthenticationTicket(ConnectionKeys.Principal(new Connected(named.Id, hash)), Scheme.Name));

        using var counted = wrongKeys.AttemptAcquire((Context, named?.Id));
        if (!counted.IsAcquired) return Refuse(TooMany(counted));
        await audit.WriteNowAsync(named is null ? Actor.Anonymous : new Actor(named.ServiceUserId, named.Name), "event.receive", "integration", named?.Id, "denied",
            ("reason", named is null ? "unknown" : right ? "disabled" : "key"));
        return Refuse(ConnectionKeys.Refused());
    }

    private AuthenticateResult Refuse(ApiException refusal)
    {
        _refusal = refusal;
        return AuthenticateResult.NoResult();
    }

    private static ApiException TooMany(RateLimitLease lease) => new(429, "rate_limited", "Too many wrong keys. Wait a minute.")
    {
        RetryAfter = lease.TryGetMetadata(MetadataName.RetryAfter, out var wait) ? wait : TimeSpan.FromMinutes(1),
    };

    /// <summary>Only now, after the request was counted like any other.</summary>
    protected override Task HandleChallengeAsync(AuthenticationProperties properties) => throw _refusal;
}
