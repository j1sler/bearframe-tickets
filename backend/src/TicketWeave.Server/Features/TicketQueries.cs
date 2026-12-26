using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

/// <summary>
/// The only place that decides who sees what. Every endpoint that returns ticket data starts from VisibleTo.
/// </summary>
public static class TicketQueries
{
    public static IQueryable<Ticket> VisibleTo(this IQueryable<Ticket> tickets, Caller caller) =>
        caller.IsStaff ? tickets : tickets.Where(t => t.RequesterId == caller.Id);

    public static IQueryable<TicketEvent> VisibleTo(this IQueryable<TicketEvent> events, Caller caller) =>
        caller.IsStaff ? events : events.Where(e => e.IsPublic && e.Ticket.RequesterId == caller.Id);

    public static Expression<Func<Ticket, TicketSummary>> Summary(Caller caller)
    {
        // Two versions, so that a requester's query never even reads the internal time.
        if (caller.IsStaff)
            return t => new TicketSummary(t.Id, t.DisplayNumber, t.Subject, new PersonRef(t.Requester.Id, t.Requester.DisplayName),
                t.Assignee == null ? null : new PersonRef(t.Assignee.Id, t.Assignee.DisplayName),
                t.State, t.Priority, t.Type, t.Category, t.Source, t.CreatedAt, t.UpdatedAt);
        return t => new TicketSummary(t.Id, t.DisplayNumber, t.Subject, new PersonRef(t.Requester.Id, t.Requester.DisplayName),
            t.Assignee == null ? null : new PersonRef(t.Assignee.Id, t.Assignee.DisplayName),
            t.State, t.Priority, t.Type, t.Category, t.Source, t.CreatedAt, t.PublicUpdatedAt);
    }

    public static readonly Expression<Func<TicketEvent, TimelineEntry>> Entry =
        e => new TimelineEntry(e.Id, e.At, e.ActorName, e.Kind, !e.IsPublic, e.Body, e.OldValue, e.NewValue);

    /// <summary>Turns typed text into a LIKE pattern in which % and _ are ordinary characters.</summary>
    public static string? Pattern(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed)) return null;
        if (trimmed.Length > 120) throw ApiException.BadQuery("The search text may have at most 120 characters.");
        return $"%{trimmed.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
    }

    public static async Task<IQueryable<Ticket>> SearchAsync(this IQueryable<Ticket> tickets, AppDb db, Caller caller, string? text, CancellationToken ct)
    {
        if (Pattern(text) is not { } pattern) return tickets;
        // Every ticket a requester can see has the same requester, so searching by that name is for staff only.
        // Names are looked up first, which lets the database combine its indexes.
        var people = caller.IsStaff
            ? await db.Users.Where(u => EF.Functions.ILike(u.DisplayName, pattern, "\\")).OrderBy(u => u.DisplayName).Select(u => u.Id).Take(500).ToListAsync(ct)
            : [];
        return tickets.Where(t => EF.Functions.ILike(t.Subject, pattern, "\\") || EF.Functions.ILike(t.DisplayNumber, pattern, "\\") || people.Contains(t.RequesterId));
    }

    public static async Task<TicketDetail> DetailAsync(AppDb db, Caller caller, Guid id, CancellationToken ct)
    {
        // One statement on purpose. A version read separately could be newer than the fields shown with it, and the next
        // change would then overwrite something nobody saw.
        IQueryable<Ticket> query = db.Tickets.AsNoTracking().VisibleTo(caller).Include(t => t.Requester).Include(t => t.Assignee);
        if (caller.IsStaff) query = query.Include(t => t.References).ThenInclude(r => r.Integration);
        var ticket = await query.SingleOrDefaultAsync(t => t.Id == id, ct) ?? throw ApiException.NotFound("Ticket");
        var summary = Summary(caller).Compile()(ticket);
        if (!caller.IsStaff) return new TicketDetail(summary, ticket.Description, null);
        return new TicketDetail(summary, ticket.Description, new StaffDetail(ticket.Version, TicketRules.Next(ticket.State), ticket.DeviceReference,
        [
            .. ticket.References.OrderBy(r => r.LastObservedAt).Select(r => new ExternalReference(r.Integration.Name, r.Integration.Type, r.Integration.Enabled,
                r.ExternalReference, r.AssetReference, JsonSerializer.Deserialize<Dictionary<string, string>>(r.ContextJson)!, r.LastObservedAt)),
        ]));
    }
}

public static class Paging
{
    public const int Default = 50;
    public const int Max = 100;
    /// <summary>Skipping rows gets slower with depth, so there is an end. Search and filters are the way to old tickets.</summary>
    public const int MaxDepth = 20_000;

    /// <summary>Reads an enum from the query string in the same camelCase form the JSON uses.</summary>
    public static T? ParseEnum<T>(string? value, string name) where T : struct, Enum
    {
        if (string.IsNullOrEmpty(value)) return null;
        foreach (var candidate in Enum.GetValues<T>())
            if (JsonNamingPolicy.CamelCase.ConvertName(candidate.ToString()) == value) return candidate;
        throw ApiException.BadQuery($"{name} must be one of: {string.Join(", ", Enum.GetNames<T>().Select(JsonNamingPolicy.CamelCase.ConvertName))}.");
    }

    public static async Task<Page<T>> ToPageAsync<T>(this IQueryable<T> query, int page, int pageSize, CancellationToken ct)
    {
        if (page < 1 || pageSize is < 1 or > Max || (long)page * pageSize > MaxDepth)
            throw ApiException.BadQuery($"page must be at least 1, pageSize 1 to {Max}, and both together at most {MaxDepth} items.");
        var total = await query.CountAsync(ct);
        return new Page<T>(await query.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct), page, pageSize, total);
    }

    public static Page<TOut> Map<T, TOut>(this Page<T> page, Func<T, TOut> map) => new([.. page.Items.Select(map)], page.PageNumber, page.PageSize, page.Total);
}
