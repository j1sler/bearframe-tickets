using System.Linq.Expressions;
using System.Security.Claims;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

/// <summary>Connections to other products. What a product may do with its key is in EventEndpoints.</summary>
public static class ConnectionEndpoints
{
    public static void Map(RouteGroupBuilder api)
    {
        // Shows what is configured: every connection, and the products that have none.
        api.MapGet("/integrations", (AppDb db, ServerOptions options, CancellationToken ct) => db.Integrations.AsNoTracking()
            .Where(i => i.KeyHash != null || (i.RetiredAt == null && !db.Integrations.Any(c => c.Type == i.Type && c.KeyHash != null)))
            .OrderBy(i => i.Name).Select(i => new IntegrationInfo(i.Type, i.Name, i.Enabled, i.KeyHash != null, i.LimitReachedAt, options.EventsFromThisPc)).ToListAsync(ct))
            .RequireAuthorization(Policies.Staff).WithTags("Integrations");

        var connections = api.MapGroup("/connections").WithTags("Integrations").RequireAuthorization(Policies.Admin);
        connections.MapGet("/", (AppDb db, CancellationToken ct) => db.Integrations.AsNoTracking().Where(i => i.KeyHash != null).OrderBy(i => i.Name).Select(ToDetail(db)).ToListAsync(ct));
        connections.MapPost("/", CreateAsync);
        connections.MapPatch("/{id:guid}", SwitchAsync);
        connections.MapPost("/{id:guid}/key", NewKeyAsync);
        connections.MapDelete("/{id:guid}", RetireAsync);
    }

    private static Expression<Func<Integration, ConnectionDetail>> ToDetail(AppDb db) => i => new ConnectionDetail(i.Id, i.Type, i.Name, i.Enabled, i.Version, i.KeyCreatedAt!.Value,
        db.IntegrationEvents.Where(e => e.IntegrationId == i.Id).Max(e => (DateTimeOffset?)e.ReceivedAt), i.LimitReachedAt);

    /// <summary>Nobody gets a key that cannot work here. Turning off and retiring stay possible.</summary>
    private static void NeedsEvents(ServerOptions options)
    {
        if (!options.EventsFromThisPc) throw ApiException.Conflict("events_off", "This server does not accept events from other products, because it was not started for this PC only.");
    }

    private static async Task<ConnectionKey> CreateAsync(CreateConnectionRequest request, ClaimsPrincipal caller, AppDb db, Audit audit, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        NeedsEvents(options);
        if (request.Type != IntegrationType.Monitor) throw ApiException.Invalid("type_invalid", "Only BearFrame Monitor can be connected so far.");
        var name = TicketRules.CleanLine(request.Name) ?? throw ApiException.Invalid("name_invalid", "Enter a name on one line.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await UserEndpoints.LockAsync(db, caller, options, clock, ct); // It gets an account to stand in as the requester.
        if (await db.Integrations.AnyAsync(i => i.Name == name && i.KeyHash != null, ct)) throw ApiException.Conflict("name_taken", "There is a connection with this name already.");
        var (id, now) = (Guid.NewGuid(), clock.GetUtcNow());
        var (key, hash) = ConnectionKeys.Create(id);
        var service = Migrator.NewUser($"service-{id:N}", name, UserRole.Requester, null, now, service: true);
        db.Users.Add(service);
        db.Integrations.Add(new Integration { Id = id, Type = request.Type, Name = name, Enabled = true, ServiceUserId = service.Id, KeyHash = hash, KeyCreatedAt = now });
        audit.Add(caller.Caller().Actor, "connection.create", "integration", id, "success", ("name", name));
        return new ConnectionKey(await SaveAsync(db, id, transaction, ct), key);
    }

    /// <summary>
    /// Waits for an event that is being written with the old state. Whoever comes after it finds the new one. The lock of the
    /// caller is taken first, as for accounts.
    /// </summary>
    private static async Task<Integration> FindAsync(Guid id, int version, ClaimsPrincipal caller, AppDb db, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        await UserEndpoints.LockAsync(db, caller, options, clock, ct);
        var connection = (await db.Integrations.FromSql($"SELECT * FROM integrations WHERE id = {id} AND key_hash IS NOT NULL FOR NO KEY UPDATE").ToListAsync(ct)).SingleOrDefault() ?? throw ApiException.NotFound("Connection");
        if (connection.Version != version) throw ApiException.Conflict("concurrent_change", "Someone else changed this connection. Look at it again first.");
        connection.Version++;
        return connection;
    }

    private static async Task<ConnectionDetail> SaveAsync(AppDb db, Guid id, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction, CancellationToken ct)
    {
        await db.SaveChangesAsync(ct);
        var detail = await db.Integrations.AsNoTracking().Where(i => i.Id == id).Select(ToDetail(db)).SingleAsync(ct);
        await transaction.CommitAsync(ct);
        return detail;
    }

    private static async Task<ConnectionDetail> SwitchAsync(Guid id, UpdateConnectionRequest request, ClaimsPrincipal caller, AppDb db, Audit audit, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        if (request.Enabled) NeedsEvents(options);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var connection = await FindAsync(id, request.Version, caller, db, options, clock, ct);
        connection.Enabled = request.Enabled;
        audit.Add(caller.Caller().Actor, "connection.update", "integration", id, "success", ("name", connection.Name), ("disabled", !request.Enabled));
        return await SaveAsync(db, id, transaction, ct);
    }

    /// <summary>The old key ends at once. The connection stays the same, so open incidents keep their tickets.</summary>
    private static async Task<ConnectionKey> NewKeyAsync(Guid id, NewKeyRequest request, ClaimsPrincipal caller, AppDb db, Audit audit, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        NeedsEvents(options);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var connection = await FindAsync(id, request.Version, caller, db, options, clock, ct);
        var (key, hash) = ConnectionKeys.Create(id);
        (connection.KeyHash, connection.KeyCreatedAt) = (hash, clock.GetUtcNow());
        audit.Add(caller.Caller().Actor, "connection.key", "integration", id, "success", ("name", connection.Name));
        return new ConnectionKey(await SaveAsync(db, id, transaction, ct), key);
    }

    /// <summary>For good. The row stays, because tickets and their history name it.</summary>
    private static async Task<NoContent> RetireAsync(Guid id, int version, ClaimsPrincipal caller, AppDb db, Audit audit, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var connection = await FindAsync(id, version, caller, db, options, clock, ct);
        (connection.Enabled, connection.KeyHash, connection.KeyCreatedAt, connection.RetiredAt) = (false, null, null, clock.GetUtcNow());
        audit.Add(caller.Caller().Actor, "connection.retire", "integration", id, "success", ("name", connection.Name));
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.NoContent();
    }
}
