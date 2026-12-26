using System.Diagnostics;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>Not a pass or fail test. Set TW_MEASURE to a file name to write the numbers there, and TW_MEASURE_TICKETS for another amount.</summary>
public sealed class Measurements(Postgres postgres)
{
    private static readonly string? Output = Environment.GetEnvironmentVariable("TW_MEASURE");
    private static readonly int Tickets = int.Parse(Environment.GetEnvironmentVariable("TW_MEASURE_TICKETS") ?? "10000", System.Globalization.CultureInfo.InvariantCulture);
    public static bool Off => Output is null;

    [Fact(Skip = "Set TW_MEASURE to run.", SkipWhen = nameof(Off))]
    public async Task Response_times_with_many_tickets()
    {
        await using var lab = await Lab.StartAsync(postgres);
        using var alex = await lab.UserAsync(UserRole.Agent, "Alex Morgan");
        using var lena = await lab.UserAsync(UserRole.Requester, "Lena Park");
        await using var db = new NpgsqlConnection(lab.Options.ConnectionString(asOwner: true));
        await db.OpenAsync(Ct);
        async Task Sql(string sql) { await using var c = new NpgsqlCommand(sql, db) { CommandTimeout = 300 }; await c.ExecuteNonQueryAsync(Ct); }
        await Sql("""
            INSERT INTO users (id, user_name, normalized_user_name, display_name, role, disabled, is_service, created_at, email_confirmed, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, security_stamp)
            SELECT gen_random_uuid(), 'person' || i, 'PERSON' || i, 'Synthetic Person ' || i, 'Requester', false, false, now(), false, false, false, true, 0, 'x' FROM generate_series(1, 500) i;
            """);
        await Sql($$"""
            WITH people AS (SELECT array_agg(id) ids FROM users WHERE role = 'Requester' AND NOT is_service)
            INSERT INTO tickets (id, subject, description, requester_id, assignee_id, state, priority, type, category, source, created_at, updated_at, public_updated_at, version)
            SELECT gen_random_uuid(), (ARRAY['VPN','Printer','Laptop','Calendar','Wi-Fi'])[1 + i % 5] || ' problem in room ' || i, repeat('Synthetic description. ', 20),
              CASE WHEN i % 100 = 0 THEN '{{lena.User.Id}}'::uuid ELSE ids[1 + i % array_length(ids, 1)] END, CASE WHEN i % 3 = 0 THEN '{{alex.User.Id}}'::uuid END,
              (ARRAY['Open','InProgress','Waiting','Resolved','Resolved','Resolved'])[1 + i % 6], (ARRAY['Urgent','High','Normal','Low'])[1 + i % 4], (ARRAY['Incident','Request'])[1 + i % 2],
              (ARRAY['Network','Hardware','Access','Software','Workplace'])[1 + i % 5], 'Portal', now() - i * interval '1 hour', now() - i * interval '7 minutes', now() - i * interval '7 minutes', 1
            FROM generate_series(1, {{Tickets}}) i, people;
            """);
        await Sql($"""
            INSERT INTO ticket_events (id, ticket_id, at, actor_id, actor_name, kind, is_public, body)
            SELECT gen_random_uuid(), t.id, t.created_at + n * interval '1 minute', '{alex.User.Id}', 'Alex Morgan', CASE WHEN n % 3 = 0 THEN 'InternalNote' ELSE 'PublicReply' END, n % 3 <> 0, repeat('Synthetic reply. ', 10)
            FROM tickets t, generate_series(1, 10) n;
            """);
        await Sql("ANALYZE");

        var id = (await alex.ListAsync("q=TK-5000")).Items[0].Id;
        var report = new StringBuilder("| Request | As | Median ms | 95% ms | KB |\n|---|---|---|---|---|\n");
        foreach (var (name, who, path) in new[]
        {
            ("Newest 50 tickets", alex, "/api/v1/tickets"), ("Search by word, every fifth ticket", alex, "/api/v1/tickets?q=printer"), ("Search by number", alex, "/api/v1/tickets?q=TK-5000"),
            ("Search without match", alex, "/api/v1/tickets?q=nothing-like-this"), ("Three filters, by priority", alex, "/api/v1/tickets?state=open&type=incident&assignee=me&sort=priority"),
            ("All, by subject, page 100", alex, "/api/v1/tickets?sort=subject&page=100"), ("Queue counts", alex, "/api/v1/tickets/counts"), ("Recent activity", alex, "/api/v1/activity"),
            ("One ticket", alex, $"/api/v1/tickets/{id}"), ("Its timeline", alex, $"/api/v1/tickets/{id}/events"),
            ("My requests", lena, "/api/v1/tickets"), ("Queue counts", lena, "/api/v1/tickets/counts"), ("Recent activity", lena, "/api/v1/activity"),
        })
        {
            var times = new List<double>();
            var size = 0;
            for (var i = 0; i < 60; i++)
            {
                var start = Stopwatch.GetTimestamp();
                using var response = await who.Get(path);
                size = (await response.Content.ReadAsByteArrayAsync(Ct)).Length;
                response.EnsureSuccessStatusCode();
                if (i >= 10) times.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds); // The first ones warm up.
            }
            times.Sort();
            report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"| {name} | {(who == alex ? "Agent" : "Requester")} | {times[25]:F1} | {times[47]:F1} | {size / 1024.0:F1} |");
        }

        // Do refusals take a different time when there is something to hide? Alternating, so that drift affects both.
        async Task Compare(string name, Func<Task> first, Func<Task> second)
        {
            var times = new[] { new List<double>(), new List<double>() };
            for (var i = 0; i < 220; i++)
                foreach (var (list, run) in new[] { (times[0], first), (times[1], second) })
                {
                    var start = Stopwatch.GetTimestamp();
                    await run();
                    if (i >= 20) list.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
                }
            foreach (var list in times) list.Sort();
            report.AppendLine(System.Globalization.CultureInfo.InvariantCulture, $"{name}: {times[0][100]:F2} ms and {times[1][100]:F2} ms (median of 200)");
        }
        await using var open = await Lab.StartAsync(postgres, o => o.LockoutAttempts = 1_000_000);
        using var stranger = open.NewBrowser();
        await stranger.RefreshAsync();
        report.AppendLine();
        await Compare("Someone else's ticket, no such ticket", () => lena.Get($"/api/v1/tickets/{id}"), () => lena.Get($"/api/v1/tickets/{Guid.NewGuid()}"));
        await Compare("Wrong password, no such user", () => stranger.Post("/api/v1/session", new SignInRequest("admin", "wrong-password-here")), () => stranger.Post("/api/v1/session", new SignInRequest("nobody.here", "wrong-password-here")));

        foreach (var (name, sql) in new[]
        {
            ("newest", "SELECT * FROM tickets ORDER BY updated_at DESC, id LIMIT 50"), ("search", "SELECT * FROM tickets WHERE subject ILIKE '%room 5000%' OR display_number ILIKE '%room 5000%' OR requester_id = ANY('{}'::uuid[])"),
            ("own", $"SELECT * FROM tickets WHERE requester_id = '{lena.User.Id}' ORDER BY public_updated_at DESC LIMIT 50"),
        })
        {
            report.AppendLine($"\n{name}:");
            await using var command = new NpgsqlCommand("EXPLAIN (ANALYZE, COSTS OFF, TIMING OFF, BUFFERS OFF) " + sql, db);
            await using var reader = await command.ExecuteReaderAsync(Ct);
            while (await reader.ReadAsync(Ct)) report.AppendLine("  " + reader.GetString(0));
        }
        await using (var command = new NpgsqlCommand("SELECT pg_size_pretty(pg_database_size(current_database()))", db)) report.AppendLine($"\nDatabase size: {await command.ExecuteScalarAsync(Ct)}");
        await File.WriteAllTextAsync(Output!, report.ToString(), Ct);
    }
}
