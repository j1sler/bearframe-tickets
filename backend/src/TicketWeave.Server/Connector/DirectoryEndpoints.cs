using System.Security.Claims;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Connector;

/// <summary>Shows what came from the directory. The web server itself never talks to it.</summary>
public static class DirectoryEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        var directory = api.MapGroup("/directory").WithTags("Directory").RequireAuthorization(Policies.Admin);
        directory.MapGet("/", StatusAsync);
        directory.MapGet("/runs/{id:guid}/changes", ChangesAsync);
        directory.MapPost("/runs/{id:guid}/approve", async (Guid id, ClaimsPrincipal user, DirectoryApply apply, Audit audit, CancellationToken ct) =>
        {
            await apply.ApproveAsync(id, user.Caller(), audit, ct);
            return TypedResults.NoContent();
        });
    }

    private static DirectoryRunInfo Info(DirectoryRun r) => new(r.Id, r.FinishedAt, r.Trial, r.Outcome, r.ErrorCode, r.Found, r.Active, r.Changes, r.Conflicts, r.Losses, r.NewAgents, r.ApprovedAt, r.ApprovedBy);

    private static async Task<DirectoryStatus> StatusAsync(AppDb db, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var last = await db.ServerState.Select(s => s.LastDirectoryRunAt).SingleAsync(ct);
        var runs = await db.DirectoryRuns.AsNoTracking().OrderByDescending(r => r.Sequence).Take(10).ToListAsync(ct);
        // On its own, because trials can push it out of the ten.
        var newest = await db.DirectoryRuns.AsNoTracking().Where(r => !r.Trial && r.ErrorCode != "superseded").OrderByDescending(r => r.Sequence).FirstOrDefaultAsync(ct);
        // Without its names, for example after the connector was turned off, nobody can approve it any more.
        var waiting = options.DirectoryEnabled && newest is { Outcome: DirectoryOutcome.Stopped } && newest.ReceivedAt > now.AddHours(-24)
            && await db.DirectorySnapshots.AnyAsync(s => s.Id == newest.SnapshotId && s.PeopleJson != null, ct);
        var active = await db.Users.WithAccess(db, options, now).CountAsync(u => u.Source == AccountSource.Directory, ct);
        var blocked = await db.Users.CountAsync(u => u.Source == AccountSource.Directory && u.Blocked, ct);
        return new DirectoryStatus(last, last?.AddHours(options.DirectoryMaxAgeHours), active, blocked, options.Entra.ForDirectory, [.. runs.Select(Info)], waiting ? Info(newest!) : null);
    }

    private static async Task<Page<DirectoryChange>> ChangesAsync(Guid id, AppDb db, CancellationToken ct, int page = 1, int pageSize = Paging.Default)
    {
        if (page is < 1 or > 1_000_000 || pageSize is < 1 or > Paging.Max) throw ApiException.BadQuery($"page must be at least 1 and pageSize 1 to {Paging.Max}.");
        // The database cuts out the page, so a long list is never read as a whole.
        var total = await db.Database.SqlQuery<int?>($"SELECT jsonb_array_length(changes_json) AS \"Value\" FROM directory_runs WHERE id = {id}").ToListAsync(ct);
        if (total is not [{ } count]) throw ApiException.NotFound("Run");
        var skip = (long)(page - 1) * pageSize;
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT c.change::text AS "Value" FROM directory_runs r, jsonb_array_elements(r.changes_json) WITH ORDINALITY AS c(change, place)
            WHERE r.id = {id} AND c.place > {skip} ORDER BY c.place LIMIT {pageSize}
            """).ToListAsync(ct);
        return new Page<DirectoryChange>([.. rows.Select(r => JsonSerializer.Deserialize<DirectoryChange>(r, Json.Options)!)], page, pageSize, count);
    }
}
