using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

/// <summary>Version 1 of what another product may send. Everything in it is a claim by that product, not a fact.</summary>
public sealed record IntegrationEventV1(
    int ContractVersion, string EventId, string ExternalReference, string Subject, string Description,
    TicketType Type, TicketPriority Priority, TicketCategory Category, DateTimeOffset ObservedAt,
    string? AssetReference = null, IReadOnlyDictionary<string, string>? Context = null);

public enum IntakeOutcome { Created, Added, Repeated }
public sealed record IntakeResult(IntakeOutcome Outcome, Guid TicketId);

/// <summary>
/// The entrance for other BearFrame products, behind the address in EventEndpoints. It writes to this database and nothing
/// else: it opens no connection, follows no link and starts no action.
/// </summary>
public sealed class IntegrationIntake(AppDb db, TimeProvider clock, ServerOptions options, Audit audit)
{
    public const int MaxBytes = 16 * 1024;
    private const int MaxContext = 10;
    // Short technical facts only. A key that is not listed is refused, so personal data does not slip in unnoticed.
    private static readonly HashSet<string> ContextKeys = ["hostname", "operatingSystem", "check", "severity", "vulnerability", "application", "applicationVersion"];

    /// <param name="integrationId">Comes from the authenticated connection, never from the payload.</param>
    /// <param name="payload">The JSON text as received.</param>
    /// <param name="keyHash">Of the key it came with. The connection may have got another one since that was checked.</param>
    public async Task<IntakeResult> AcceptAsync(Guid integrationId, string payload, CancellationToken ct, byte[]? keyHash = null)
    {
        var (e, hash) = Read(payload);

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // One event at a time per integration. The unique indexes would catch duplicates too, but only as an error. Whoever
        // turns the integration off needs the same lock, so that comes either before this event or after it.
        var integration = (await db.Integrations.FromSql($"SELECT * FROM integrations WHERE id = {integrationId} FOR NO KEY UPDATE").AsNoTracking().ToListAsync(ct)).SingleOrDefault();
        if (integration is not { Enabled: true } || (keyHash is not null && !keyHash.AsSpan().SequenceEqual(integration.KeyHash)))
            throw new ApiException(403, "integration_disabled", "This integration is not enabled.");
        var now = clock.GetUtcNow(); // After the wait, so that times and the limit follow the order of the events.
        var actor = new Caller(integration.ServiceUserId, integration.Name, UserRole.Requester);

        if (await db.IntegrationEvents.AsNoTracking().SingleOrDefaultAsync(x => x.IntegrationId == integrationId && x.EventId == e.EventId, ct) is { } seen)
            return seen.ContentHash.AsSpan().SequenceEqual(hash)
                ? new IntakeResult(IntakeOutcome.Repeated, seen.TicketId)
                : throw ApiException.Conflict("event_conflict", "This event ID was used before with different content.");

        // The newest observation wins, so one from the future would block all real ones. Clocks may differ a little.
        if (e.ObservedAt - now is var ahead && ahead > ClockTolerance)
            throw new ApiException(422, "observed_in_future", "This was observed in the future, seen from here. Compare the clocks of both programs.") { RetryAfter = Shorter(ahead - ClockTolerance, Window) };

        var context = JsonSerializer.Serialize(new SortedDictionary<string, string>((e.Context ?? new Dictionary<string, string>()).ToDictionary(), StringComparer.Ordinal));
        var reference = await db.TicketReferences.SingleOrDefaultAsync(r => r.IntegrationId == integrationId && r.ExternalReference == e.ExternalReference, ct);
        var outcome = reference is null ? IntakeOutcome.Created : IntakeOutcome.Added;
        // Every connection has a requester of its own, which stands for exactly its tickets. The second time is never earlier
        // than the first and has an index.
        if (reference is null && await WaitAsync(db.Tickets.Where(t => t.RequesterId == integration.ServiceUserId && t.PublicUpdatedAt > now - Window).Select(t => t.CreatedAt), options.ConnectionTicketsPerHour, now, ct) is { } wait)
        {
            // Nothing about the event is stored, so it can come again. That it had to wait is stored, for the page of the staff.
            // The log gets it once an hour. It is asked itself, because LimitReachedAt moves on with every refusal.
            var target = integrationId.ToString();
            if (!await db.AuditEvents.AnyAsync(a => a.Action == "connection.limit" && a.TargetId == target && a.At > now - Window && a.At <= now, ct))
                audit.Add(actor.Actor, "connection.limit", "integration", integrationId, "denied", ("name", integration.Name));
            await db.SaveChangesAsync(ct);
            await db.Integrations.Where(i => i.Id == integrationId).ExecuteUpdateAsync(s => s.SetProperty(i => i.LimitReachedAt, now), ct);
            await transaction.CommitAsync(ct);
            throw new ApiException(429, "ticket_limit", $"This connection already made {options.ConnectionTicketsPerHour} new tickets within an hour. Send the event again later.") { RetryAfter = wait };
        }
        // Far more than an honest product has to say about one incident. Nothing is stored here either.
        if (reference is not null && await WaitAsync(db.TicketEvents.Where(n => n.TicketId == reference.TicketId && n.Kind == TicketEventKind.IntegrationEvent).Select(n => n.At), options.ConnectionNotesPerHour, now, ct) is { } pause)
            throw new ApiException(429, "note_limit", $"This ticket already got {options.ConnectionNotesPerHour} notes from this connection within an hour. Send the event again later.") { RetryAfter = pause };
        Guid ticketId;
        if (reference is null)
        {
            var ticket = new Ticket
            {
                Subject = e.Subject, Description = e.Description, RequesterId = integration.ServiceUserId, State = TicketState.Open, Priority = e.Priority,
                Type = e.Type, Category = e.Category, Source = TicketSource.Integration, CreatedAt = now, UpdatedAt = now, PublicUpdatedAt = now,
            };
            db.Tickets.Add(ticket);
            db.AddEvent(ticket, actor, TicketEventKind.Created, now, newValue: TicketSource.Integration.ToString());
            db.TicketReferences.Add(new TicketReference
            {
                TicketId = ticket.Id, IntegrationId = integrationId, ExternalReference = e.ExternalReference, AssetReference = e.AssetReference, ContextJson = context, LastObservedAt = e.ObservedAt,
            });
            ticketId = ticket.Id;
        }
        else
        {
            // Same incident again, also its end: a note for staff. State, priority and text stay as people left them.
            ticketId = reference.TicketId;
            var ticket = await db.Tickets.AsNoTracking().SingleAsync(t => t.Id == ticketId, ct);
            db.AddEvent(ticket, actor, TicketEventKind.IntegrationEvent, now, body: Note(e, late: e.ObservedAt < reference.LastObservedAt));
            if (e.ObservedAt > reference.LastObservedAt)
                (reference.AssetReference, reference.ContextJson, reference.LastObservedAt) = (e.AssetReference, context, e.ObservedAt);
        }
        db.IntegrationEvents.Add(new IntegrationEvent { IntegrationId = integrationId, EventId = e.EventId, ContentHash = hash, TicketId = ticketId, ReceivedAt = now });
        await db.SaveChangesAsync(ct);
        if (outcome == IntakeOutcome.Added) await db.TouchAsync(ticketId, now, visible: false, ct);
        await transaction.CommitAsync(ct);
        return new IntakeResult(outcome, ticketId);
    }

    private static readonly TimeSpan Window = TimeSpan.FromHours(1), ClockTolerance = TimeSpan.FromMinutes(5);
    private static TimeSpan Shorter(TimeSpan a, TimeSpan b) => a < b ? a : b;

    /// <summary>
    /// Null if there may be one more within the hour, otherwise the time until then. The tickets and notes themselves are
    /// counted, so a restart changes nothing.
    /// </summary>
    private static async Task<TimeSpan?> WaitAsync(IQueryable<DateTimeOffset> times, int limit, DateTimeOffset now, CancellationToken ct)
    {
        var since = now - Window;
        // Times after now are left from a clock that was set back, and nobody should wait for those.
        var recent = await times.Where(t => t > since && t <= now).OrderByDescending(t => t).Skip(limit - 1).Select(t => (DateTimeOffset?)t).FirstOrDefaultAsync(ct);
        return recent - since;
    }

    /// <summary>
    /// The product's own words, and when it saw this. That can be long before the time of the entry, and before news that is
    /// already here.
    /// </summary>
    private static string Note(IntegrationEventV1 e, bool late)
    {
        var note = $"{e.Subject} ({(late ? "arrived late, " : "")}observed {e.ObservedAt.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC)\n{e.Description}";
        if (note.Length <= TicketRules.TextLength) return note;
        var end = TicketRules.TextLength - 1;
        return note[..(char.IsHighSurrogate(note[end - 1]) ? end - 1 : end)] + "…"; // Never half a character.
    }

    public static ApiException Invalid() => new(400, "event_invalid", "The event does not follow the contract.");

    /// <summary>Names of fields count letter by letter here.</summary>
    private static readonly JsonSerializerOptions Strict = new(Json.Options) { PropertyNameCaseInsensitive = false };

    /// <summary>
    /// Other than line breaks and tabs. Asked before the text is cleaned as for people, because that turns some of them into
    /// line breaks and cuts them off at the ends.
    /// </summary>
    private static bool HasOtherControls(string? text) => text is not null && text.Any(c => c is '\u2028' or '\u2029' || (char.IsControl(c) && c is not ('\n' or '\r' or '\t')));

    private static (IntegrationEventV1 Event, byte[] Hash) Read(string payload)
    {
        if (Encoding.UTF8.GetByteCount(payload) > MaxBytes) throw new ApiException(413, "too_large", "The event is too large.");
        IntegrationEventV1 e;
        try
        {
            // Before everything else, because another version may have other fields.
            using var json = JsonDocument.Parse(payload);
            if (json.RootElement is { ValueKind: JsonValueKind.Object } root && root.TryGetProperty("contractVersion", out var version) && version.ValueKind == JsonValueKind.Number && version.GetRawText() != "1")
                throw new ApiException(400, "contract_version_unsupported", "This server accepts events with contractVersion 1 only.");
            e = JsonSerializer.Deserialize<IntegrationEventV1>(payload, Strict) ?? throw new JsonException();
            // Without a time zone it was read as the local time of this server. The date has ten characters and dashes of its own.
            if (!json.RootElement.GetProperty("observedAt").GetString().AsSpan(10).ContainsAny("Z+-")) throw new JsonException();
        }
        catch (Exception x) when (x is JsonException or ArgumentException) { throw Invalid(); } // The second one is for half a character.

        var context = e.Context ?? new Dictionary<string, string>();
        var ok = e.ContractVersion == 1 && TicketRules.IsReference(e.EventId) && TicketRules.IsReference(e.ExternalReference)
            && (e.AssetReference is null || TicketRules.IsReference(e.AssetReference))
            && !HasOtherControls(e.Subject) && !HasOtherControls(e.Description) && !context.Values.Any(HasOtherControls)
            && TicketRules.CleanLine(e.Subject) is { Length: <= TicketRules.SubjectLength } && TicketRules.CleanText(e.Description) is { Length: <= TicketRules.TextLength }
            && context.Count <= MaxContext && context.All(c => ContextKeys.Contains(c.Key) && TicketRules.CleanLine(c.Value) is { Length: <= 200 });
        if (!ok) throw Invalid();
        e = e with { Subject = TicketRules.CleanLine(e.Subject)!, Description = TicketRules.CleanText(e.Description)!, ObservedAt = e.ObservedAt.ToUniversalTime() };

        // Hash of the meaning, so key order and spaces do not turn a retry into a conflict.
        var canonical = e with { Context = new SortedDictionary<string, string>(context.ToDictionary(), StringComparer.Ordinal) };
        return (e, SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(canonical, Json.Options)));
    }
}
