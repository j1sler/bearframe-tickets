using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;

namespace TicketWeave.Server.Infrastructure;

/// <summary>Loads the fictional tickets of the frontend prototype (fixtures.ts). Runs only on request and only into an empty ticket list.</summary>
public static class DemoSeed
{
    // Subject | description | state, priority, category, agent, type as positions in the lists below.
    private static readonly string[] Rows =
    [
        "VPN disconnects every few minutes|The tunnel drops during video calls on the guest network.|00000",
        "New laptop for design team|Please prepare a workstation with a drawing tablet by Friday.|12121",
        "Shared drive access denied|The studio folder stopped appearing after a team transfer.|21210",
        "Meeting room display flickers|The wall display cuts out when the dock is connected.|11430",
        "Add calendar permissions|Please grant scheduling access for the training room.|02211",
        "Printer queue stuck on floor 3|Jobs stay pending even after restarting the printer.|31140",
        "Email search returns no results|Search stopped indexing new messages yesterday.|13310",
        "Wi-Fi unavailable in east wing|All three meeting rooms have lost wireless coverage.|00020",
        "Replace damaged keyboard|Several keys no longer register consistently.|23111",
        "Install vector drawing tools|A new designer needs the illustration suite.|32331",
        "Cannot open project archive|The archive reports missing permissions.|01200",
        "Audio delay in conference calls|Incoming audio trails video by two seconds.|12420",
        "Dock fails to detect monitors|Both displays stay dark after waking the laptop.|21110",
        "Guest network for workshop|We need temporary wireless coverage for the studio.|02041",
        "Spreadsheet crashes on export|Exporting a large workbook closes the editor.|31320",
        "Restore deleted planning folder|Please recover the planning folder from yesterday.|12211",
        "Badge reader offline|The north entrance reader is showing a fault.|00400",
        "Order ergonomic mouse|Please supply a left-handed pointing device.|03131",
        "Slow downloads in training lab|Transfers slow down after several minutes.|22010",
        "Update team distribution list|Please add the new research group.|32241",
        "Camera missing after update|The camera is missing in every meeting app.|11130",
        "Reserve loaner tablet|A tablet is needed for the exhibition next week.|02101",
        "Time tracking app freezes|The weekly summary becomes unresponsive.|21320",
        "Relocate desk phone|Please move the handset to the south studio.|33411",
    ];
    private static readonly string[] Agents = ["Alex Morgan", "Mira Chen", "Theo Brooks", "Sam Vale"];
    private static readonly string[] Requesters =
        ["Lena Park", "Owen Reed", "Iris Bell", "Finn Wells", "June Cole", "Robin Hart", "Nina Fox", "Eli Hayes", "Mae Westin", "Jules Kim", "Ari Moss", "Kit Lane", "Eva Lake"];

    /// <summary>Returns the generated password of each new account.</summary>
    public static async Task<IReadOnlyList<(string Username, string Password)>> RunAsync(ServerOptions options, TimeProvider clock, CancellationToken ct = default)
    {
        await using var db = Migrator.OwnerDb(options);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlAsync($"LOCK TABLE tickets IN EXCLUSIVE MODE", ct);
        if (await db.Tickets.AnyAsync(ct)) throw new InvalidOperationException("There are tickets already. Sample data is only loaded into an empty database.");

        var now = clock.GetUtcNow();
        var passwords = new List<(string, string)>();
        AppUser Add(string name, UserRole role)
        {
            var password = LabBootstrap.NewSecret(15);
            var user = Migrator.NewUser(name.ToLowerInvariant().Replace(' ', '.'), name, role, Passwords.Hash(password), now);
            db.Users.Add(user);
            passwords.Add((user.UserName!, password));
            return user;
        }
        var agents = Agents.Select(n => Add(n, UserRole.Agent)).ToList();
        var requesters = Requesters.Select(n => Add(n, UserRole.Requester)).ToList();
        (await db.ServerState.SingleAsync(ct)).DemoData = true;
        await db.SaveChangesAsync(ct);

        // Tickets oldest first, so that numbers follow time. Then all history entries in the order they would have happened.
        var history = new List<(DateTimeOffset At, Action Add)>();
        for (var i = Rows.Length - 1; i >= 0; i--)
        {
            var parts = Rows[i].Split('|');
            var code = parts[2].Select(c => c - '0').ToArray();
            var requester = requesters[i % requesters.Count];
            var agent = code[3] == 0 ? null : agents[code[3] - 1];
            var state = Enum.GetValues<TicketState>()[code[0]];
            var changed = now.AddMinutes(-(2 + i * 4 + i * i * 3));
            var created = agent is null && state == TicketState.Open ? changed : changed.AddMinutes(-30);
            var ticket = new Ticket
            {
                Subject = parts[0], Description = parts[1], RequesterId = requester.Id, AssigneeId = agent?.Id, State = state,
                Priority = Enum.GetValues<TicketPriority>()[code[1]], Category = Enum.GetValues<TicketCategory>()[code[2]], Type = Enum.GetValues<TicketType>()[code[4]],
                Source = i % 3 == 0 ? TicketSource.Portal : TicketSource.Manual, DeviceReference = i % 3 == 0 ? $"LAB-{420 + i}" : null,
                CreatedAt = created, UpdatedAt = changed, PublicUpdatedAt = changed,
            };
            db.Tickets.Add(ticket);
            await db.SaveChangesAsync(ct);

            static Caller As(AppUser u) => new(u.Id, u.DisplayName, u.Role);
            var worker = As(agent ?? agents[0]);
            var creator = ticket.Source == TicketSource.Portal ? As(requester) : worker;
            history.Add((created, () => db.AddEvent(ticket, creator, TicketEventKind.Created, created, newValue: ticket.Source.ToString())));
            if (agent is not null) history.Add((changed, () => db.AddEvent(ticket, worker, TicketEventKind.AssigneeChanged, changed, newValue: agent.DisplayName)));
            if (state != TicketState.Open)
                history.Add((changed, () => db.AddEvent(ticket, worker, TicketEventKind.StateChanged, changed, oldValue: nameof(TicketState.Open), newValue: state.ToString())));
        }
        foreach (var (_, add) in history.OrderBy(h => h.At)) add();
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return passwords;
    }
}
