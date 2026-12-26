using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

public enum TicketSort { Updated, Newest, Priority, Subject }

public static class TicketEndpoints
{
    private const int TimelinePage = 50;

    public static void Map(RouteGroupBuilder api)
    {
        var tickets = api.MapGroup("/tickets").WithTags("Tickets").RequireAuthorization(Policies.User);
        tickets.MapGet("/", ListAsync);
        tickets.MapPost("/", CreateAsync);
        tickets.MapGet("/counts", CountsAsync);
        tickets.MapGet("/{id:guid}", (Guid id, ClaimsPrincipal user, AppDb db, CancellationToken ct) => TicketQueries.DetailAsync(db, user.Caller(), id, ct));
        tickets.MapPatch("/{id:guid}", UpdateAsync).RequireAuthorization(Policies.Staff);
        tickets.MapGet("/{id:guid}/events", TimelineAsync);
        tickets.MapPost("/{id:guid}/comments", CommentAsync);
        api.MapGet("/activity", ActivityAsync).WithTags("Tickets").RequireAuthorization(Policies.User);
    }

    private static async Task<Page<TicketSummary>> ListAsync(ClaimsPrincipal user, AppDb db, CancellationToken ct, int page = 1, int pageSize = Paging.Default,
        string? q = null, string? state = null, string? priority = null, string? type = null, string? category = null, string? assignee = null,
        bool active = false, string? sort = null)
    {
        var caller = user.Caller();
        var tickets = await db.Tickets.AsNoTracking().VisibleTo(caller).SearchAsync(db, caller, q, ct);
        if (Paging.ParseEnum<TicketState>(state, "state") is { } s) tickets = tickets.Where(t => t.State == s);
        if (Paging.ParseEnum<TicketPriority>(priority, "priority") is { } p) tickets = tickets.Where(t => t.Priority == p);
        if (Paging.ParseEnum<TicketType>(type, "type") is { } y) tickets = tickets.Where(t => t.Type == y);
        if (Paging.ParseEnum<TicketCategory>(category, "category") is { } c) tickets = tickets.Where(t => t.Category == c);
        if (active) tickets = tickets.Where(t => t.State != TicketState.Resolved);
        if (assignee == "none") tickets = tickets.Where(t => t.AssigneeId == null);
        else if (!string.IsNullOrEmpty(assignee))
        {
            var id = assignee == "me" ? caller.Id : Guid.TryParse(assignee, out var parsed) ? parsed : throw ApiException.BadQuery("assignee must be me, none or an ID.");
            tickets = tickets.Where(t => t.AssigneeId == id);
        }

        var first = (Paging.ParseEnum<TicketSort>(sort, "sort") ?? TicketSort.Updated) switch
        {
            TicketSort.Newest => tickets.OrderByDescending(t => t.Number),
            TicketSort.Subject => tickets.OrderBy(t => EF.Functions.Collate(t.Subject, "und-x-icu")),
            TicketSort.Priority => tickets.OrderBy(t => t.Priority == TicketPriority.Urgent ? 0 : t.Priority == TicketPriority.High ? 1 : t.Priority == TicketPriority.Normal ? 2 : 3),
            _ => null,
        };
        // Requesters are sorted by their own time. The other one would reveal when an internal note was written.
        var sorted = (caller.IsStaff, first) switch
        {
            (true, null) => tickets.OrderByDescending(t => t.UpdatedAt),
            (true, _) => first.ThenByDescending(t => t.UpdatedAt),
            (false, null) => tickets.OrderByDescending(t => t.PublicUpdatedAt),
            (false, _) => first.ThenByDescending(t => t.PublicUpdatedAt),
        };
        return await sorted.ThenBy(t => t.Id).Select(TicketQueries.Summary(caller)).ToPageAsync(page, pageSize, ct);
    }

    private static async Task<TicketCounts> CountsAsync(ClaimsPrincipal user, AppDb db, CancellationToken ct)
    {
        var caller = user.Caller();
        // Each count matches the list filter with the same meaning. A test compares them.
        return await db.Tickets.VisibleTo(caller).GroupBy(_ => 1).Select(g => new TicketCounts(
            g.Count(),
            g.Count(t => t.State != TicketState.Resolved && t.AssigneeId == caller.Id),
            g.Count(t => t.State == TicketState.Open),
            g.Count(t => t.State != TicketState.Resolved && t.AssigneeId == null),
            g.Count(t => t.State != TicketState.Resolved && t.Priority == TicketPriority.Urgent),
            g.Count(t => t.State == TicketState.Waiting),
            g.Count(t => t.State == TicketState.Resolved))).SingleOrDefaultAsync(ct) ?? new TicketCounts(0, 0, 0, 0, 0, 0, 0);
    }

    private static Task<List<ActivityEntry>> ActivityAsync(ClaimsPrincipal user, AppDb db, CancellationToken ct) =>
        db.TicketEvents.AsNoTracking().VisibleTo(user.Caller()).OrderByDescending(e => e.Sequence).Take(10)
            .Select(e => new ActivityEntry(e.TicketId, e.Ticket.DisplayNumber, e.Ticket.Subject,
                // The start of a text is enough for an overview.
                new TimelineEntry(e.Id, e.At, e.ActorName, e.Kind, !e.IsPublic, e.Body == null ? null : e.Body.Substring(0, 160), e.OldValue, e.NewValue))).ToListAsync(ct);

    private static async Task<Timeline> TimelineAsync(Guid id, ClaimsPrincipal user, AppDb db, CancellationToken ct, Guid? before = null)
    {
        var caller = user.Caller();
        if (!await db.Tickets.VisibleTo(caller).AnyAsync(t => t.Id == id, ct)) throw ApiException.NotFound("Ticket");
        var visible = db.TicketEvents.AsNoTracking().VisibleTo(caller).Where(e => e.TicketId == id);
        var events = visible;
        if (before is { } cursor)
        {
            var sequence = await visible.Where(e => e.Id == cursor).Select(e => (long?)e.Sequence).SingleOrDefaultAsync(ct) ?? throw ApiException.NotFound("Timeline entry");
            events = events.Where(e => e.Sequence < sequence);
        }
        var items = await events.OrderByDescending(e => e.Sequence).Take(TimelinePage + 1).Select(TicketQueries.Entry).ToListAsync(ct);
        return new Timeline([.. items.Take(TimelinePage)], items.Count > TimelinePage);
    }

    private static string Subject(string text) => TicketRules.CleanLine(text) ?? throw ApiException.Invalid("subject_invalid", "Enter a title on one line.");
    private static string Text(string text) => TicketRules.CleanText(text) ?? throw ApiException.Invalid("text_invalid", "Enter some text.");
    private static string? Reference(string? text) => string.IsNullOrEmpty(text) ? null
        : TicketRules.IsReference(text) ? text : throw ApiException.Invalid("reference_invalid", "A device reference may contain letters, digits and . _ : # - only.");

    /// <summary>
    /// Called inside the transaction of the change. The shared lock keeps every account as it is until the commit, because
    /// all account changes need the same lock for themselves.
    /// </summary>
    private static async Task<AppUser> PersonAsync(AppDb db, ServerOptions options, DateTimeOffset now, Guid id, bool staffOnly, CancellationToken ct) =>
        await db.Users.WithAccess(db, options, now).SingleOrDefaultAsync(u => u.Id == id && (!staffOnly || u.Role == UserRole.Agent || u.Role == UserRole.Admin), ct)
        ?? throw (staffOnly ? ApiException.Invalid("assignee_invalid", "Choose an active agent.") : ApiException.Invalid("requester_invalid", "Choose an active requester."));
    private static Task HoldAccountsAsync(AppDb db, CancellationToken ct) => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock_shared(1)", ct);

    private static async Task<IResult> CreateAsync(CreateTicketRequest request, ClaimsPrincipal user, AppDb db, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        var caller = user.Caller();
        if (!caller.IsStaff)
        {
            // Refused rather than ignored, so nobody believes an urgent ticket was created when it was not.
            if (request.Priority is not null) throw ApiException.FieldNotAllowed("priority");
            if (request.RequesterId is not null) throw ApiException.FieldNotAllowed("requesterId");
            if (request.AssigneeId is not null) throw ApiException.FieldNotAllowed("assigneeId");
            if (request.DeviceReference is not null) throw ApiException.FieldNotAllowed("deviceReference");
        }
        else if (request.RequesterId is null) throw ApiException.Invalid("requester_invalid", "Choose an active requester.");

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (caller.IsStaff) await HoldAccountsAsync(db, ct);
        var now = clock.GetUtcNow(); // After the wait, because rights can run out during it.
        await db.StillAllowedAsync(caller, options, now, ct);
        var requesterId = caller.IsStaff ? (await PersonAsync(db, options, now, request.RequesterId!.Value, staffOnly: false, ct)).Id : caller.Id;
        var assignee = request.AssigneeId is { } a ? await PersonAsync(db, options, now, a, staffOnly: true, ct) : null;
        var ticket = new Ticket
        {
            Subject = Subject(request.Subject), Description = Text(request.Description), RequesterId = requesterId, AssigneeId = assignee?.Id,
            State = TicketState.Open, Priority = request.Priority ?? TicketPriority.Normal, Type = request.Type, Category = request.Category,
            Source = caller.IsStaff ? TicketSource.Manual : TicketSource.Portal, DeviceReference = Reference(request.DeviceReference),
            CreatedAt = now, UpdatedAt = now, PublicUpdatedAt = now,
        };
        db.Tickets.Add(ticket);
        db.AddEvent(ticket, caller, TicketEventKind.Created, now, newValue: ticket.Source.ToString());
        if (assignee is not null) db.AddEvent(ticket, caller, TicketEventKind.AssigneeChanged, now, newValue: assignee.DisplayName);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return TypedResults.Created($"/api/v1/tickets/{ticket.Id}", await TicketQueries.DetailAsync(db, caller, ticket.Id, ct));
    }

    private static async Task<TicketDetail> UpdateAsync(Guid id, UpdateTicketRequest request, ClaimsPrincipal user, AppDb db, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        var caller = user.Caller();
        if (request.Unassign && request.AssigneeId is not null) throw ApiException.Invalid("assignee_invalid", "Choose either an assignee or unassign.");
        var ticket = await db.Tickets.VisibleTo(caller).Include(t => t.Assignee).SingleOrDefaultAsync(t => t.Id == id, ct) ?? throw ApiException.NotFound("Ticket");
        // Catches a page that was already out of date. The version check of the database catches two changes at once.
        if (ticket.Version != request.Version) throw ApiException.Stale();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        if (request.AssigneeId is not null) await HoldAccountsAsync(db, ct);
        var now = clock.GetUtcNow(); // After the wait, because rights can run out during it.
        await db.StillAllowedAsync(caller, options, now, ct);
        bool changed = false, visible = false;
        void Record(TicketEventKind kind, string? from, string? to)
        {
            db.AddEvent(ticket, caller, kind, now, oldValue: from, newValue: to);
            changed = true;
            visible |= TicketRules.IsPublic(kind);
        }

        if (request.State is { } state && state != ticket.State)
        {
            if (!TicketRules.CanMove(ticket.State, state)) throw ApiException.Invalid("transition_invalid", "This ticket cannot move to that status. Reopen it first.");
            Record(TicketEventKind.StateChanged, ticket.State.ToString(), state.ToString());
            ticket.State = state;
        }
        if (request.Priority is { } priority && priority != ticket.Priority)
        {
            Record(TicketEventKind.PriorityChanged, ticket.Priority.ToString(), priority.ToString());
            ticket.Priority = priority;
        }
        if ((request.Unassign && ticket.AssigneeId is not null) || (request.AssigneeId is { } wanted && wanted != ticket.AssigneeId))
        {
            var next = request.Unassign ? null : await PersonAsync(db, options, now, request.AssigneeId!.Value, staffOnly: true, ct);
            Record(TicketEventKind.AssigneeChanged, ticket.Assignee?.DisplayName, next?.DisplayName);
            ticket.AssigneeId = next?.Id;
            ticket.Assignee = next;
        }
        if (request.DeviceReference is not null && Reference(request.DeviceReference) is var reference && reference != ticket.DeviceReference)
        {
            Record(TicketEventKind.DeviceReferenceChanged, ticket.DeviceReference, reference);
            ticket.DeviceReference = reference;
        }
        if (changed)
        {
            ticket.Version++;
            await db.SaveChangesAsync(ct);
            // Not a field of the save above: a reply that came in meanwhile may carry a newer time.
            await db.TouchAsync(id, now, visible, ct);
        }
        await transaction.CommitAsync(ct);
        return await TicketQueries.DetailAsync(db, caller, id, ct);
    }

    private static async Task<IResult> CommentAsync(Guid id, AddCommentRequest request, ClaimsPrincipal user, AppDb db, ServerOptions options, TimeProvider clock, CancellationToken ct)
    {
        var caller = user.Caller();
        if (request.Internal && !caller.IsStaff) throw ApiException.FieldNotAllowed("internal");
        var ticket = await db.Tickets.AsNoTracking().VisibleTo(caller).SingleOrDefaultAsync(t => t.Id == id, ct) ?? throw ApiException.NotFound("Ticket");
        var now = clock.GetUtcNow();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.StillAllowedAsync(caller, options, now, ct);
        var entry = db.AddEvent(ticket, caller, request.Internal ? TicketEventKind.InternalNote : TicketEventKind.PublicReply, now, body: Text(request.Body));
        await db.SaveChangesAsync(ct);
        await db.TouchAsync(id, now, entry.IsPublic, ct);
        await transaction.CommitAsync(ct);
        return TypedResults.Created((string?)null, TicketQueries.Entry.Compile()(entry));
    }
}

public static class TicketChanges
{
    /// <summary>The only way to add history. Visibility follows from the kind and cannot be chosen by a caller.</summary>
    public static TicketEvent AddEvent(this AppDb db, Ticket ticket, Caller actor, TicketEventKind kind, DateTimeOffset at, string? body = null, string? oldValue = null, string? newValue = null)
    {
        var entry = new TicketEvent
        {
            TicketId = ticket.Id, At = at, ActorId = actor.Id, ActorName = actor.DisplayName, Kind = kind, IsPublic = TicketRules.IsPublic(kind),
            Body = body, OldValue = oldValue, NewValue = newValue,
        };
        db.TicketEvents.Add(entry);
        return entry;
    }

    /// <summary>Moves the times forward only, whatever order parallel changes are saved in.</summary>
    public static Task TouchAsync(this AppDb db, Guid id, DateTimeOffset now, bool visible, CancellationToken ct) =>
        db.Tickets.Where(t => t.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(t => t.UpdatedAt, t => t.UpdatedAt > now ? t.UpdatedAt : now)
            .SetProperty(t => t.PublicUpdatedAt, t => !visible || t.PublicUpdatedAt > now ? t.PublicUpdatedAt : now), ct);
}
