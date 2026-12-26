using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;

namespace TicketWeave.Server.Infrastructure;

public sealed record Actor(Guid? Id, string Name)
{
    public static readonly Actor Anonymous = new(null, "unknown");
}

/// <summary>
/// Security log: sign-ins, refusals and accounts. Ticket changes are in ticket_events. Detail fields come from a fixed
/// list, so a secret cannot end up here by accident: an unlisted field is a programming error and throws.
/// </summary>
public sealed class Audit(AppDb db, IDbContextFactory<AppDb> factory, TimeProvider clock, ILogger<Audit> log)
{
    private static readonly HashSet<string> AllowedDetails = ["role", "disabled", "reason", "method", "name"];

    /// <summary>Adds the event to the current unit of work, so it is saved together with the change it describes.</summary>
    public void Add(Actor actor, string action, string targetType, object? targetId, string outcome = "success", params (string Key, object? Value)[] details) =>
        db.AuditEvents.Add(Create(actor, action, targetType, targetId, outcome, details));

    /// <summary>
    /// Saves separately, for refusals. Takes no cancellation token on purpose: a caller must not keep a refusal out of the
    /// log by hanging up. If writing fails, the server log says so and the caller still gets the refusal.
    /// </summary>
    public async Task WriteNowAsync(Actor actor, string action, string targetType, object? targetId, string outcome, params (string Key, object? Value)[] details)
    {
        var entry = Create(actor, action, targetType, targetId, outcome, details);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try
        {
            await using var own = await factory.CreateDbContextAsync(limit.Token);
            own.AuditEvents.Add(entry);
            await own.SaveChangesAsync(limit.Token);
        }
        catch (Exception e) { log.LogError("Audit entry not written: {Action} {Outcome} ({Type}).", action, outcome, e.GetType().Name); }
    }

    private AuditEvent Create(Actor actor, string action, string targetType, object? targetId, string outcome, (string Key, object? Value)[] details)
    {
        var map = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in details)
        {
            if (!AllowedDetails.Contains(key)) throw new InvalidOperationException($"Audit detail '{key}' is not on the allowed list.");
            if (value is not null) map[key] = value is Enum e ? JsonNamingPolicy.CamelCase.ConvertName(e.ToString()) : value.ToString() ?? "";
        }
        return new AuditEvent
        {
            At = clock.GetUtcNow(), ActorId = actor.Id, Actor = actor.Name, Action = action, TargetType = targetType,
            TargetId = targetId?.ToString(), Outcome = outcome, DetailsJson = JsonSerializer.Serialize(map),
        };
    }
}
