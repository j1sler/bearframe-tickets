using System.Linq.Expressions;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

public static class UserEndpoints
{
    private const int PeopleLimit = 50;
    private static Expression<Func<AppUser, UserInfo>> ToInfo(ServerOptions options)
    {
        var (entra, directory) = (options.Entra.ForCloud, options.Entra.ForDirectory);
        return u => new UserInfo(u.Id, u.UserName!, u.DisplayName, u.Role, u.Disabled, u.Source,
            u.Source == AccountSource.Local || (u.Source == AccountSource.EntraId ? entra : directory), u.DirectoryBlocked, u.Version, u.CreatedAt);
    }

    public static void Map(RouteGroupBuilder api)
    {
        var users = api.MapGroup("/users").WithTags("Accounts").RequireAuthorization(Policies.Admin);
        users.MapGet("/", (AppDb db, ServerOptions options, CancellationToken ct, int page = 1, int pageSize = Paging.Default, string? q = null) =>
            db.Users.Named(q).AsNoTracking().Where(u => !u.IsService).OrderBy(u => u.UserName).Select(ToInfo(options)).ToPageAsync(page, pageSize, ct));
        users.MapPost("/", CreateAsync);
        users.MapPatch("/{id:guid}", UpdateAsync);
        users.MapPost("/{id:guid}/password", SetPasswordAsync);

        var people = api.MapGroup("/people").WithTags("Accounts").RequireAuthorization(Policies.Staff);
        people.MapGet("/assignable", (AppDb db, ServerOptions options, TimeProvider clock, CancellationToken ct) => PeopleAsync(db.Users.WithAccess(db, options, clock.GetUtcNow()).Where(u => u.Role == UserRole.Agent || u.Role == UserRole.Admin), 200, ct));
        people.MapGet("/requesters", (AppDb db, ServerOptions options, TimeProvider clock, CancellationToken ct, string? q = null) => PeopleAsync(db.Users.WithAccess(db, options, clock.GetUtcNow()).Named(q), PeopleLimit, ct));

        api.MapGet("/audit", async (AppDb db, CancellationToken ct, int page = 1, int pageSize = Paging.Default) =>
            (await db.AuditEvents.AsNoTracking().OrderByDescending(e => e.Id).ToPageAsync(page, pageSize, ct))
                .Map(e => new AuditEntry(e.Id, e.At, e.Actor, e.Action, e.TargetType, e.TargetId, e.Outcome, JsonSerializer.Deserialize<Dictionary<string, string>>(e.DetailsJson)!)))
            .WithTags("Accounts").RequireAuthorization(Policies.Admin);
    }

    private static IQueryable<AppUser> Named(this IQueryable<AppUser> users, string? q) => TicketQueries.Pattern(q) is { } pattern
        ? users.Where(u => EF.Functions.ILike(u.DisplayName, pattern, "\\") || EF.Functions.ILike(u.UserName!, pattern, "\\")) : users;

    private static Task<List<Person>> PeopleAsync(IQueryable<AppUser> users, int limit, CancellationToken ct) => users.AsNoTracking()
        .OrderBy(u => u.DisplayName).ThenBy(u => u.UserName).Take(limit)
        .Select(u => new Person(u.Id, u.DisplayName, u.UserName!)).ToListAsync(ct);

    public static void Require(IdentityResult result)
    {
        if (result.Succeeded) return;
        if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.DuplicateUserName))) throw ApiException.Conflict("username_taken", "This username exists already.");
        if (result.Errors.Any(e => e.Code == nameof(IdentityErrorDescriber.ConcurrencyFailure))) throw ApiException.Conflict("concurrent_change", "This account was changed at the same time. Try again.");
        throw ApiException.Invalid("password_rejected", "The password does not meet the rules: at least 14 characters.");
    }

    /// <summary>
    /// One account change at a time, so two administrators cannot remove each other at the same moment. Whoever had to wait
    /// may have lost the role meanwhile, so that is checked after the wait.
    /// </summary>
    internal static async Task LockAsync(AppDb db, ClaimsPrincipal caller, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        await db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(1)", ct);
        await db.StillAllowedAsync(caller.Caller(), options, clock.GetUtcNow(), ct, changesAccounts: true);
    }

    private static ApiException ManagedElsewhere() => ApiException.Invalid("directory_account", "This account is managed in the directory. Change it there. You can still block it here.");

    private static string Name(string text) => TicketRules.CleanLine(text) ?? throw ApiException.Invalid("name_invalid", "Enter a display name on one line.");

    private static async Task<UserInfo> CreateAsync(CreateUserRequest request, ClaimsPrincipal caller, AppDb db, UserManager<AppUser> users, Audit audit, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, caller, options, clock, ct);
        var user = Migrator.NewUser(request.Username, Name(request.DisplayName), request.Role, null, clock.GetUtcNow());
        user.MustChangePassword = true;
        Require(await users.CreateAsync(user, request.Password));
        audit.Add(caller.Caller().Actor, "user.create", "user", user.Id, "success", ("role", user.Role));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ToInfo(options).Compile()(user);
    }

    /// <summary>Called under the account lock, so the version cannot change before the save.</summary>
    private static async Task<AppUser> FindAsync(AppDb db, Guid id, int version, CancellationToken ct)
    {
        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == id && !u.IsService, ct) ?? throw ApiException.NotFound("User");
        if (user.Version != version) throw ApiException.Conflict("concurrent_change", "Someone else changed this account. Close this and open it again.");
        user.Version++;
        return user;
    }

    private static async Task<UserInfo> UpdateAsync(Guid id, UpdateUserRequest request, ClaimsPrincipal caller, AppDb db, UserManager<AppUser> users, Audit audit, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        // Nobody locks themselves out by accident, and a stolen session cannot be used to keep the account.
        if (id == caller.Caller().Id && (request.Role is not null || request.Disabled is not null))
            throw ApiException.Invalid("own_access", "Another administrator has to change your role and access.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, caller, options, clock, ct);
        var user = await FindAsync(db, id, request.Version, ct);
        if (user.Source != AccountSource.Local && (request.DisplayName is not null || request.Role is not null)) throw ManagedElsewhere();
        var (role, disabled) = (request.Role ?? user.Role, request.Disabled ?? user.Disabled);
        var access = role != user.Role || disabled != user.Disabled;
        if (request.DisplayName is { } name) user.DisplayName = Name(name);
        if (access)
        {
            if ((role != UserRole.Admin || disabled) && !await db.Users.AnyAsync(u => u.Id != id && u.Role == UserRole.Admin && !u.Disabled, ct))
                throw ApiException.Conflict("last_administrator", "At least one active administrator must remain.");
            (user.Role, user.Disabled) = (role, disabled);
            Require(await users.UpdateSecurityStampAsync(user)); // Ends every session of this user.
        }
        audit.Add(caller.Caller().Actor, "user.update", "user", id, "success", ("role", role), ("disabled", disabled));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return ToInfo(options).Compile()(user);
    }

    private static async Task<IResult> SetPasswordAsync(Guid id, SetPasswordRequest request, ClaimsPrincipal caller, AppDb db, UserManager<AppUser> users, Audit audit, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        if (id == caller.Caller().Id) throw ApiException.Invalid("own_password", "Use Change password, which asks for your current one.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(db, caller, options, clock, ct);
        var user = await FindAsync(db, id, request.Version, ct);
        if (user.Source != AccountSource.Local) throw ManagedElsewhere();
        user.MustChangePassword = true;
        Require(await users.RemovePasswordAsync(user)); // Ends every session of this user.
        Require(await users.AddPasswordAsync(user, request.Password));
        Require(await users.SetLockoutEndDateAsync(user, null));
        Require(await users.ResetAccessFailedCountAsync(user));
        audit.Add(caller.Caller().Actor, "password.reset", "user", id);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }
}
