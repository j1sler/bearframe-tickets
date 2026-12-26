using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

public static class SessionEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var session = api.MapGroup("/session").WithTags("Session");
        session.MapGet("/", (HttpContext context, IAntiforgery antiforgery, ServerOptions options) => Info(context, antiforgery, options)).AllowAnonymous();
        session.MapPost("/", SignInAsync).AllowAnonymous().WithMetadata(new RateLimits.PasswordSignIn());
        session.MapDelete("/", SignOutAsync).RequireAuthorization(Policies.Self).WithMetadata(new LastLook.EndsOwnSession()).Produces(StatusCodes.Status204NoContent);
        session.MapPost("/password", ChangePasswordAsync).RequireAuthorization(Policies.Self).WithMetadata(new LastLook.EndsOwnSession()).RequireRateLimiting(RateLimits.Password);
    }

    private static SessionInfo Info(HttpContext context, IAntiforgery antiforgery, ServerOptions options) => new(
        context.User.CallerOrNull() is { } c ? new CurrentUser(c.Id, c.DisplayName, c.Role, context.User.MustChangePassword()) : null,
        context.User.SessionId(), context.User.SessionExpires(), context.User.FromMicrosoft(), options.Entra.Mode,
        antiforgery.GetAndStoreTokens(context).RequestToken!);

    private static async Task<SessionInfo> SignInAsync(SignInRequest request, HttpContext context, AppDb db, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, Audit audit, IAntiforgery antiforgery, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        var user = await users.FindByNameAsync(request.Username);
        var refused = user is null ? "unknown" : await CheckPasswordAsync(user, request.Password, db, users, signIn, ct);
        if (refused is not null)
        {
            if (refused != "password") Passwords.PretendToVerify(request.Password);
            // An unknown name is not recorded: people sometimes type a password into the name field.
            await audit.WriteNowAsync(user is null ? Actor.Anonymous : new Actor(user.Id, user.DisplayName), "session.create", "session", null, "denied", ("reason", refused));
            throw new ApiException(401, "sign_in_failed", "Username or password is wrong, or the account is locked for a few minutes.");
        }

        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var stamp = user!.SecurityStamp;
        await HoldAsync(db, user, ct);
        if (user.Blocked || user.SecurityStamp != stamp) // Blocked or reset since the password was checked.
            throw new ApiException(401, "sign_in_failed", "Username or password is wrong, or the account is locked for a few minutes.");
        await db.Sessions.Where(s => s.ExpiresAt < now).ExecuteDeleteAsync(ct);
        await RevokeAsync(db, context.User.SessionId(), now, ct);
        audit.Add(new Actor(user.Id, user.DisplayName), "session.create", "session", null);
        var session = NewSession(db, user, options, now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await IssueAsync(session, user, context, antiforgery, options);
    }

    /// <summary>
    /// Returns why the password is refused, or null. One attempt at a time per account: checked in parallel, many guesses
    /// would all see the same failure count and the lockout would come too late.
    /// </summary>
    private static async Task<string?> CheckPasswordAsync(AppUser user, string password, AppDb db, UserManager<AppUser> users, SignInManager<AppUser> signIn, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, user.Id, ct);
        await HoldAsync(db, user, ct);
        if (user.IsService) return "service";
        if (user.Blocked) return "disabled";
        if (await users.IsLockedOutAsync(user)) return "locked";
        var stamp = user.SecurityStamp;
        var result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
        // Identity renews an old hash here and treats that like a new password, which would end every session.
        if (result.Succeeded && user.SecurityStamp != stamp)
        {
            user.SecurityStamp = stamp;
            await db.SaveChangesAsync(ct);
        }
        await transaction.CommitAsync(ct); // Also after a failure, because that is what has to be counted.
        return result.Succeeded ? null : "password";
    }

    private static Task LockAsync(AppDb db, Guid userId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"password " + userId}, 0))", ct);

    /// <summary>Reads the account again and keeps others from changing it until the transaction ends.</summary>
    private static async Task HoldAsync(AppDb db, AppUser user, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT 1 FROM users WHERE id = {user.Id} FOR NO KEY UPDATE", ct);
        await db.Entry(user).ReloadAsync(ct);
    }

    /// <summary>Always a new session with a new ID, never an existing one with more rights.</summary>
    private static UserSession NewSession(AppDb db, AppUser user, ServerOptions options, DateTimeOffset now) =>
        db.Sessions.Add(new UserSession { UserId = user.Id, SecurityStamp = user.SecurityStamp!, CreatedAt = now, ExpiresAt = now.AddHours(options.SessionHours) }).Entity;

    /// <summary>Only after the commit, so the browser never gets a cookie for a session that does not exist.</summary>
    private static async Task<SessionInfo> IssueAsync(UserSession session, AppUser user, HttpContext context, IAntiforgery antiforgery, ServerOptions options)
    {
        context.User = Auth.Principal(session, user);
        await context.SignInAsync(Auth.Scheme, context.User);
        return Info(context, antiforgery, options); // The token is tied to the user, so sign-in needs a new one.
    }

    private static Task RevokeAsync(AppDb db, Guid? id, DateTimeOffset now, CancellationToken ct) =>
        id is null ? Task.CompletedTask : db.Sessions.Where(s => s.Id == id && s.RevokedAt == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, now), ct);

    private static async Task<IResult> SignOutAsync(HttpContext context, AppDb db, Audit audit, TimeProvider clock, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await RevokeAsync(db, context.User.SessionId(), clock.GetUtcNow(), ct);
        audit.Add(context.User.Caller().Actor, "session.end", "session", null);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        await context.SignOutAsync(Auth.Scheme);
        return TypedResults.NoContent();
    }

    private static async Task<SessionInfo> ChangePasswordAsync(ChangePasswordRequest request, HttpContext context, AppDb db, UserManager<AppUser> users,
        SignInManager<AppUser> signIn, Audit audit, IAntiforgery antiforgery, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        var caller = context.User.Caller();
        var user = await db.Users.SingleAsync(u => u.Id == caller.Id, ct);
        if (await CheckPasswordAsync(user, request.CurrentPassword, db, users, signIn, ct) is { } refused)
        {
            await audit.WriteNowAsync(caller.Actor, "password.change", "user", user.Id, "denied", ("reason", refused));
            throw ApiException.Invalid("password_wrong", "The current password is wrong, or the account is locked for a few minutes.");
        }
        if (request.NewPassword == request.CurrentPassword) throw ApiException.Invalid("password_same", "Choose a different password.");
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, user.Id, ct);
        await db.StillAllowedAsync(caller, options, now, ct, changesAccounts: true);
        user.MustChangePassword = false;
        // Also changes the security stamp, which ends every session of this user.
        UserEndpoints.Require(await users.ChangePasswordAsync(user, request.CurrentPassword, request.NewPassword));
        user.Version++; // A reset dialog that was opened before is out of date now.
        audit.Add(caller.Actor, "password.change", "user", user.Id);
        var session = NewSession(db, user, options, now);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return await IssueAsync(session, user, context, antiforgery, options);
    }
}
