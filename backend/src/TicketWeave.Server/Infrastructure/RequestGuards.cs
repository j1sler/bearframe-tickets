using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace TicketWeave.Server.Infrastructure;

/// <summary>
/// PostgreSQL cannot store the NUL character in text. This filter checks all bound text on every API endpoint, so a new
/// field is covered without having to remember it.
/// </summary>
public static class TextFilter
{
    public static async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        foreach (var argument in context.Arguments)
        {
            var bad = argument switch
            {
                null => false,
                string s => s.Contains('\0'),
                _ when argument.GetType().Namespace == typeof(Features.SignInRequest).Namespace && argument.GetType().Name.EndsWith("Request", StringComparison.Ordinal) =>
                    HasNul(JsonSerializer.SerializeToUtf8Bytes(argument, argument.GetType(), Json.Options)),
                _ => false,
            };
            if (bad) throw ApiException.Invalid("text_invalid", "The request contains characters that cannot be stored.");
        }
        return await next(context);
    }

    /// <summary>A NUL is always escaped in JSON, so other text is skipped quickly.</summary>
    private static bool HasNul(ReadOnlySpan<byte> json)
    {
        var reader = new Utf8JsonReader(json);
        while (reader.Read())
            if (reader.TokenType is JsonTokenType.String && reader.ValueIsEscaped && reader.GetString()!.Contains('\0')) return true;
        return false;
    }
}

public static class RateLimits
{
    public const string Password = "password";
    public const string External = "external";

    /// <summary>
    /// Caps how much work reaches the database at the same time, before anything is known about the caller. Below the
    /// database connection pool of 100, so that some connections stay free.
    /// </summary>
    public static RateLimiterOptions AtOnce(ServerOptions options) => new()
    {
        RejectionStatusCode = 503,
        GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c => c.Request.Path == "/health/live"
            ? RateLimitPartition.GetNoLimiter("live") // Needs no database, and busy is not dead.
            : RateLimitPartition.GetConcurrencyLimiter("work", _ => new ConcurrencyLimiterOptions { PermitLimit = options.RequestsAtOnce, QueueLimit = options.RequestsAtOnce * 4 })),
    };

    /// <summary>
    /// Trips to Microsoft can take long when it is slow. They wait for each other here, before they take one of the places
    /// that everyone shares.
    /// </summary>
    public static RateLimiterOptions Trips(ServerOptions options) => new()
    {
        GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(c => c.Request.Path == Features.EntraEndpoints.StartPath || c.Request.Path == Features.EntraEndpoints.ReturnPath
            ? RateLimitPartition.GetConcurrencyLimiter("trips", _ => new ConcurrencyLimiterOptions { PermitLimit = Math.Max(1, options.RequestsAtOnce / 4), QueueLimit = options.RequestsAtOnce / 2 })
            : RateLimitPartition.GetNoLimiter("other")),
        OnRejected = (c, _) =>
        {
            Features.EntraEndpoints.TurnAway(c.HttpContext);
            return ValueTask.CompletedTask;
        },
    };

    /// <summary>Counted per user, or per address before sign-in. The counters are in memory and restart with the server.</summary>
    public static void Configure(RateLimiterOptions limiter, ServerOptions options)
    {
        limiter.RejectionStatusCode = 429;
        limiter.OnRejected = (c, _) =>
        {
            if (c.Lease.TryGetMetadata(MetadataName.RetryAfter, out var wait)) SetRetryAfter(c.HttpContext.Response, wait);
            return ValueTask.CompletedTask;
        };
        limiter.GlobalLimiter = PartitionedRateLimiter.CreateChained(
            PartitionedRateLimiter.Create<HttpContext, string>(c => PerMinute(Key(c), options.RequestsPerMinute)),
            PartitionedRateLimiter.Create<HttpContext, string>(c => HttpMethods.IsGet(c.Request.Method) || HttpMethods.IsHead(c.Request.Method)
                ? RateLimitPartition.GetNoLimiter("") : PerMinute(Key(c), options.WritesPerMinute)),
            // In this order: what one address has too many of must not use up what is left for the others.
            PartitionedRateLimiter.Create<HttpContext, string>(c => IsSignIn(c) ? PerMinute(Address(c), options.SignInsPerMinute) : RateLimitPartition.GetNoLimiter("")),
            PartitionedRateLimiter.Create<HttpContext, string>(c => IsSignIn(c) ? PerMinute("all", options.SignInsPerMinuteTotal) : RateLimitPartition.GetNoLimiter("")));
        limiter.AddPolicy(External, c => PerMinute(Address(c), options.SignInsPerMinute * 3));
        limiter.AddPolicy(Password, c => PerMinute(Key(c), options.SignInsPerMinute));
    }

    /// <summary>
    /// Wrong keys of connections, with the same numbers as sign-ins. Per address and named connection, so that a program with
    /// an old key does not stop another one, and all together.
    /// </summary>
    public static PartitionedRateLimiter<(HttpContext, Guid?)> WrongKeys(ServerOptions options) => PartitionedRateLimiter.CreateChained(
        PartitionedRateLimiter.Create<(HttpContext Context, Guid? Named), string>(x => PerMinute($"{Address(x.Context)} {x.Named}", options.SignInsPerMinute)),
        PartitionedRateLimiter.Create<(HttpContext, Guid?), string>(_ => PerMinute("all", options.SignInsPerMinuteTotal)));

    /// <summary>In whole seconds, never less than was meant.</summary>
    public static void SetRetryAfter(HttpResponse response, TimeSpan wait) => response.Headers.RetryAfter = Math.Max(1, (long)Math.Ceiling(wait.TotalSeconds)).ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Marks the endpoint that checks a password without a session.</summary>
    public sealed class PasswordSignIn;
    private static bool IsSignIn(HttpContext c) => c.GetEndpoint()?.Metadata.GetMetadata<PasswordSignIn>() is not null;

    private static string Address(HttpContext c) => c.Connection.RemoteIpAddress is { } address ? Address(address) : "unknown";

    /// <summary>One computer can choose from billions of IPv6 addresses, but only within its network. That counts as one.</summary>
    public static string Address(System.Net.IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? Convert.ToHexString(address.GetAddressBytes().AsSpan(0, 8)) : address.ToString();
    }

    /// <summary>Programs without a valid key get a count of their own, so that they cannot use up the one of people who want to sign in.</summary>
    private static string Key(HttpContext c) => (c.User.CallerOrNull()?.Id ?? c.User.ConnectedOrNull()?.Id)?.ToString() ?? (c.IsForEvents() ? "events " : "") + Address(c);
    private static RateLimitPartition<string> PerMinute(string key, int permits) =>
        RateLimitPartition.GetFixedWindowLimiter(key, _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = TimeSpan.FromMinutes(1) });
}

public static class SecurityHeaders
{
    private const string Policy = "default-src 'none'; script-src 'self'; style-src 'self'; font-src 'self'; img-src 'self' data:; connect-src 'self'; " +
        "base-uri 'none'; form-action 'self'; frame-ancestors 'none'";

    public static IApplicationBuilder UseSecurityHeaders(this IApplicationBuilder app, ServerOptions options) => app.Use((context, next) =>
    {
        // Set when the response starts, because the error handler clears headers that were set earlier.
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.ContentSecurityPolicy = Policy;
            headers.XContentTypeOptions = "nosniff";
            if (context.Request.IsHttps && options.HstsDays > 0) headers.StrictTransportSecurity = $"max-age={options.HstsDays * 86400}";
            headers["Referrer-Policy"] = "no-referrer";
            headers["Cross-Origin-Opener-Policy"] = "same-origin";
            // Tickets must not stay behind in the browser cache after sign-out.
            if (!context.Request.Path.StartsWithSegments("/assets")) headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        return next(context);
    });
}
