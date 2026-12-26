using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>What administrators do with connections to other products, and what becomes of keys and older data.</summary>
public sealed class ConnectionTests(Postgres postgres) : IAsyncLifetime
{
    private const string Connections = "/api/v1/connections";
    private Lab _lab = null!;
    private Browser _admin = null!, _alex = null!;

    public async ValueTask InitializeAsync()
    {
        _lab = await Lab.StartAsync(postgres);
        _admin = await _lab.AdminAsync();
        _alex = await _lab.UserAsync(UserRole.Agent, "Alex Morgan");
    }

    public async ValueTask DisposeAsync()
    {
        _admin.Dispose();
        _alex.Dispose();
        await _lab.DisposeAsync();
    }

    private Task<ConnectionKey> ConnectAsync(string name = "BearFrame Monitor") => _admin.PostAsync<ConnectionKey>(Connections, new CreateConnectionRequest(IntegrationType.Monitor, name));

    [Fact]
    public async Task The_key_is_shown_once_and_stored_nowhere()
    {
        var made = await ConnectAsync();
        Assert.Matches($"^tw_{made.Connection.Id:N}_[A-Za-z0-9_-]{{43}}$", made.Key);
        Assert.True(made.Connection is { Enabled: true, Version: 1, LastEventAt: null, LimitReachedAt: null, Name: "BearFrame Monitor", Type: IntegrationType.Monitor });
        using var monitor = new Sender(_lab, made.Key);
        await monitor.HandInAsync(Sender.Opened());
        await monitor.SendAsync(HttpMethod.Get, "/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");

        var second = await _admin.PostAsync<ConnectionKey>($"{Connections}/{made.Connection.Id}/key", new NewKeyRequest(1));
        await monitor.Send(Sender.Opened()).ShouldFailAsync(401, "key_invalid");
        using var renewed = new Sender(_lab, second.Key);
        Assert.Equal(IntakeOutcome.Repeated, (await renewed.HandInAsync(Sender.Opened())).Outcome); // Still the same connection.

        var tables = await _lab.DbAsync(async db => JsonSerializer.Serialize(new object[]
        {
            await db.Integrations.AsNoTracking().ToListAsync(Ct), await db.AuditEvents.ToListAsync(Ct), await db.IntegrationEvents.ToListAsync(Ct),
            await db.TicketEvents.Select(e => e.Body).ToListAsync(Ct), await db.Users.Select(u => new { u.UserName, u.DisplayName, u.PasswordHash }).ToListAsync(Ct),
        }));
        var answers = string.Concat(await Task.WhenAll(new[] { Connections, "/api/v1/integrations", "/api/v1/audit" }.Select(async p => await (await _admin.Get(p)).Content.ReadAsStringAsync(Ct))));
        foreach (var key in new[] { made.Key, second.Key }) Assert.DoesNotContain(key[36..], tables + answers + _lab.Logs.Text);
        var shown = Assert.Single(await _admin.GetAsync<List<ConnectionDetail>>(Connections));
        Assert.InRange(shown.LastEventAt!.Value, _lab.Clock.GetUtcNow().AddMinutes(-1), _lab.Clock.GetUtcNow());

        var log = (await _admin.GetAsync<Page<AuditEntry>>("/api/v1/audit")).Items;
        Assert.Contains(log, a => a.Action == "connection.create" && a.Actor == "Administrator" && a.Details["name"] == "BearFrame Monitor");
        Assert.Contains(log, a => a.Action == "connection.key" && a.TargetId == made.Connection.Id.ToString());
    }

    [Fact]
    public async Task Input_is_checked_and_a_name_is_used_once()
    {
        await _admin.Post(Connections, new CreateConnectionRequest(IntegrationType.Security, "Security")).ShouldFailAsync(422, "type_invalid");
        await _admin.Post(Connections, new CreateConnectionRequest(IntegrationType.Monitor, "two\nlines")).ShouldFailAsync(422, "name_invalid");
        foreach (var bad in new[] { "", new string('x', 81) })
            await _admin.Post(Connections, new CreateConnectionRequest(IntegrationType.Monitor, bad)).ShouldFailAsync(400, "validation_failed");
        await ConnectAsync("Monitor");
        await _admin.Post(Connections, new CreateConnectionRequest(IntegrationType.Monitor, " Monitor ")).ShouldFailAsync(409, "name_taken");
        // Two at the same moment as well.
        var pair = await Task.WhenAll(Enumerable.Range(0, 2).Select(_ => _admin.Post(Connections, new CreateConnectionRequest(IntegrationType.Monitor, "Second"))));
        Assert.Equal([200, 409], pair.Select(r => (int)r.StatusCode).Order());

        // For everyone on the staff, a connection takes the place of the product that was not configured.
        (string Name, bool Configured)[] shown = [("Monitor", true), ("BearFrame Endpoint", false), ("BearFrame Security", false), ("Second", true), ("Software Center", false)];
        Assert.Equal(shown.OrderBy(i => i.Name, StringComparer.Ordinal),
            (await _alex.GetAsync<List<IntegrationInfo>>("/api/v1/integrations")).Select(i => (i.Name, i.Configured)));
        // The accounts that stand in as requesters are nobody that people could choose, manage or sign in as.
        Assert.Empty(await _alex.GetAsync<List<Person>>("/api/v1/people/requesters?q=Monitor"));
        Assert.Equal(2, (await _admin.GetAsync<Page<UserInfo>>("/api/v1/users")).Total);
    }

    [Fact]
    public async Task Turning_off_or_retiring_a_connection_keeps_its_tickets()
    {
        var made = await ConnectAsync("Monitor");
        var path = $"{Connections}/{made.Connection.Id}";
        using var monitor = new Sender(_lab, made.Key);
        var id = (await monitor.HandInAsync(Sender.Opened())).TicketId;

        // Off and on again. The key stays the same.
        Assert.True(await _admin.PatchAsync<ConnectionDetail>(path, new UpdateConnectionRequest(1, false)) is { Enabled: false, Version: 2 });
        await monitor.Send(Sender.Resolved()).ShouldFailAsync(401, "key_invalid");
        // Someone with an older page does not undo that by accident.
        await _admin.Patch(path, new UpdateConnectionRequest(1, true)).ShouldFailAsync(409, "concurrent_change");
        await _admin.Post(path + "/key", new NewKeyRequest(1)).ShouldFailAsync(409, "concurrent_change");
        await _admin.SendAsync(HttpMethod.Delete, path + "?version=1").ShouldFailAsync(409, "concurrent_change");
        await _admin.PatchAsync<ConnectionDetail>(path, new UpdateConnectionRequest(2, true));
        Assert.Equal(IntakeOutcome.Added, (await monitor.HandInAsync(Sender.Resolved())).Outcome);

        // Gone for good. The ticket, its history and where it came from stay.
        (await _admin.SendAsync(HttpMethod.Delete, path + "?version=3")).EnsureSuccessStatusCode();
        await _admin.Patch(path, new UpdateConnectionRequest(4, true)).ShouldFailAsync(404, "not_found");
        await _admin.Post(path + "/key", new NewKeyRequest(4)).ShouldFailAsync(404, "not_found");
        await _admin.SendAsync(HttpMethod.Delete, path + "?version=4").ShouldFailAsync(404, "not_found");
        Assert.Empty(await _admin.GetAsync<List<ConnectionDetail>>(Connections));
        Assert.Contains("BearFrame Monitor", (await _alex.GetAsync<List<IntegrationInfo>>("/api/v1/integrations")).Select(i => i.Name));
        Assert.True(Assert.Single((await _alex.TicketAsync(id)).Staff!.References) is { Integration: "Monitor", IntegrationEnabled: false, Reference: "incident:101" });
        Assert.Equal(2, (await _alex.TimelineAsync(id)).Items.Count);

        // The name is free again. It is another connection, so it does not write into the tickets of the earlier one.
        using var next = new Sender(_lab, (await ConnectAsync("Monitor")).Key);
        Assert.Equal(IntakeOutcome.Created, (await next.HandInAsync(Sender.Opened())).Outcome);

        var log = (await _admin.GetAsync<Page<AuditEntry>>("/api/v1/audit")).Items;
        Assert.Equal(["False", "True"], log.Where(a => a.Action == "connection.update").Select(a => a.Details["disabled"]).Order());
        Assert.Contains(log, a => a.Action == "connection.retire" && a.Details["name"] == "Monitor");
    }

    [Fact]
    public async Task A_server_that_others_can_reach_takes_no_events_also_not_from_an_older_connection()
    {
        var (made, off) = (await ConnectAsync("Monitor"), await ConnectAsync("Second"));
        var (path, other) = ($"{Connections}/{made.Connection.Id}", $"{Connections}/{off.Connection.Id}");
        using (var before = new Sender(_lab, made.Key)) await before.HandInAsync(Sender.Opened());
        await _admin.PatchAsync<ConnectionDetail>(other, new UpdateConnectionRequest(1, false));

        // The same database and the same keys, started without the setting.
        _lab.Options.EventsFromThisPc = new ServerOptions().EventsFromThisPc;
        _lab = await _lab.RestartAsync();
        _admin.Dispose();
        _admin = await _lab.AdminAsync();
        static string Plain(string answer) => System.Text.RegularExpressions.Regex.Replace(answer, "\"traceId\":\"[^\"]*\"", "");
        var unknown = Plain(await _admin.Post("/api/v1/nothing-here", "{}").ShouldFailAsync(404, "not_found"));
        var commands = _lab.Gate.Commands;
        Assert.True(commands > 0);
        foreach (var key in new[] { made.Key, off.Key, ConnectionKeys.Create(made.Connection.Id).Key, "nonsense", null })
        {
            using var sender = new Sender(_lab, key);
            Assert.Equal(unknown, Plain(await sender.Send(Sender.Resolved()).ShouldFailAsync(404, "not_found")));
        }
        Assert.Equal(commands, _lab.Gate.Commands); // Refused before the database is asked anything.
        Assert.Equal(1, (await _admin.ListAsync()).Total);
        Assert.Equal(1, await _lab.DbAsync(db => db.IntegrationEvents.CountAsync(Ct)));

        // Nobody gets a key or turns one on.
        await _admin.Post(Connections, new CreateConnectionRequest(IntegrationType.Monitor, "Third")).ShouldFailAsync(409, "events_off");
        await _admin.Post(path + "/key", new NewKeyRequest(1)).ShouldFailAsync(409, "events_off");
        await _admin.Patch(other, new UpdateConnectionRequest(2, true)).ShouldFailAsync(409, "events_off");
        Assert.All(await _admin.GetAsync<List<IntegrationInfo>>("/api/v1/integrations"), i => Assert.False(i.EventsAllowed));
        // Whoever looks sees which key would work again on another server.
        Assert.Equal([("Monitor", true), ("Second", false)], (await _admin.GetAsync<List<IntegrationInfo>>("/api/v1/integrations")).Where(i => i.Configured).Select(i => (i.Name, i.Enabled)));
        // What is there can still be ended.
        Assert.Equal(["Monitor", "Second"], (await _admin.GetAsync<List<ConnectionDetail>>(Connections)).Select(c => c.Name));
        await _admin.PatchAsync<ConnectionDetail>(path, new UpdateConnectionRequest(1, false));
        (await _admin.SendAsync(HttpMethod.Delete, path + "?version=2")).EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task A_change_during_an_event_comes_either_before_it_or_after_it()
    {
        var made = await ConnectAsync();
        var path = $"{Connections}/{made.Connection.Id}";
        using var monitor = new Sender(_lab, made.Key);
        // After the key was checked and before anything is written.
        const string next = "FROM integrations WHERE id";
        using (var late = await _lab.Gate.HoldAsync(next, () => monitor.Send(Sender.Opened()), () => _admin.PatchAsync<ConnectionDetail>(path, new UpdateConnectionRequest(1, false))))
            await Task.FromResult(late).ShouldFailAsync(401, "key_invalid");
        await _admin.PatchAsync<ConnectionDetail>(path, new UpdateConnectionRequest(2, true));
        var second = "";
        using (var late = await _lab.Gate.HoldAsync(next, () => monitor.Send(Sender.Opened()), async () => second = (await _admin.PostAsync<ConnectionKey>(path + "/key", new NewKeyRequest(3))).Key))
            await Task.FromResult(late).ShouldFailAsync(401, "key_invalid");
        Assert.Equal(0, (await _alex.ListAsync()).Total);

        // While it is written, the change waits for it.
        using var renewed = new Sender(_lab, second);
        Task<HttpResponseMessage> off = null!;
        using var first = await _lab.Gate.HoldAsync("INSERT INTO tickets", () => renewed.Send(Sender.Opened()), async () =>
        {
            off = _admin.Patch(path, new UpdateConnectionRequest(4, false));
            await Task.Delay(500, Ct);
            Assert.False(off.IsCompleted);
        });
        Assert.Equal(200, (int)first.StatusCode);
        (await off).EnsureSuccessStatusCode();
        await renewed.Send(Sender.Resolved()).ShouldFailAsync(401, "key_invalid");
    }

    [Fact]
    public async Task An_administrator_who_loses_the_role_meanwhile_makes_no_key()
    {
        using var second = await _lab.UserAsync(UserRole.Admin, "Second Admin");
        using var late = await _lab.Gate.HoldAsync("pg_advisory_xact_lock", () => second.Post(Connections, new CreateConnectionRequest(IntegrationType.Monitor, "Back door")),
            () => _admin.PatchAsync<UserInfo>($"/api/v1/users/{second.User.Id}", new UpdateUserRequest(1, Role: UserRole.Requester)));
        await Task.FromResult(late).ShouldFailAsync(401, "unauthenticated");
        Assert.Empty(await _admin.GetAsync<List<ConnectionDetail>>(Connections));
    }

    [Fact]
    public async Task An_older_database_keeps_its_tickets_and_starts_with_everything_off()
    {
        var (service, integration, ticket) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var options = Lab.NewOptions(postgres);
        await using (var db = Migrator.OwnerDb(options))
        {
            await db.GetService<IMigrator>().MigrateAsync("FirstPasswords", cancellationToken: Ct);
            // With one integration that somebody had turned on in the database for a test, and its ticket.
            await db.Database.ExecuteSqlAsync($$"""
                INSERT INTO server_state (id, demo_data, directory_sequence) VALUES (1, false, 0);
                INSERT INTO users (id, user_name, normalized_user_name, display_name, role, disabled, directory_blocked, must_change_password, is_service, created_at, email_confirmed, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, security_stamp, password_hash)
                VALUES (gen_random_uuid(), 'old.admin', 'OLD.ADMIN', 'Old Admin', 'Admin', false, false, false, false, now(), false, false, false, true, 0, 'x', {{Passwords.Hash(Lab.Password)}}),
                       ({{service}}, 'service-monitor', 'SERVICE-MONITOR', 'BearFrame Monitor', 'Requester', false, false, false, true, now(), false, false, false, true, 0, 'x', NULL);
                INSERT INTO integrations (id, type, name, enabled, service_user_id) VALUES ({{integration}}, 'Monitor', 'BearFrame Monitor', true, {{service}});
                INSERT INTO tickets (id, subject, description, requester_id, state, priority, type, category, source, created_at, updated_at, public_updated_at, version)
                VALUES ({{ticket}}, 'Old alert', 'Text', {{service}}, 'Open', 'High', 'Incident', 'Network', 'Integration', now(), now(), now(), 1);
                INSERT INTO ticket_references (id, ticket_id, integration_id, external_reference, context_json, last_observed_at) VALUES (gen_random_uuid(), {{ticket}}, {{integration}}, 'incident:101', jsonb_build_object(), now());
                """, Ct);
        }
        await Migrator.RunAsync(options, new TestClock(), Ct);
        await using var lab = await Lab.StartServerAsync(postgres, options, new TestClock());
        using var admin = await lab.SignInAsync("old.admin");
        using (var nobody = new Sender(lab, ConnectionKeys.Create(integration).Key)) await nobody.Send(Sender.Opened()).ShouldFailAsync(404, "not_found");
        Assert.All(await admin.GetAsync<List<IntegrationInfo>>("/api/v1/integrations"), i => Assert.False(i.Configured));

        // The name of the row from before is not taken, and nobody new writes into the old ticket.
        using var monitor = new Sender(lab, (await admin.PostAsync<ConnectionKey>(Connections, new CreateConnectionRequest(IntegrationType.Monitor, "BearFrame Monitor"))).Key);
        Assert.Equal(IntakeOutcome.Created, (await monitor.HandInAsync(Sender.Opened())).Outcome);
        Assert.Equal("incident:101", Assert.Single((await admin.TicketAsync(ticket)).Staff!.References).Reference);
        await Migrator.RunAsync(options, lab.Clock, Ct); // As at every later start.
        Assert.Equal(IntakeOutcome.Repeated, (await monitor.HandInAsync(Sender.Opened())).Outcome);
    }

    [Fact]
    public async Task A_database_from_before_the_new_name_gets_it_and_keeps_its_connection()
    {
        const string old = Migrator.OldFamily;
        var made = await ConnectAsync($"{old} Monitor");
        using var monitor = new Sender(_lab, made.Key);
        var opened = await monitor.HandInAsync(Sender.Opened());
        var own = await ConnectAsync($"{old} in the cellar"); // Somebody chose this one.
        await _lab.DbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE integrations SET name = replace(name, 'BearFrame', {old}) WHERE key_hash IS NULL", Ct));
        await _lab.DbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE users SET display_name = replace(display_name, 'BearFrame', {old}) WHERE is_service", Ct));

        for (var start = 0; start < 2; start++) await Migrator.RunAsync(_lab.Options, _lab.Clock, Ct);

        Assert.Equal(["BearFrame Endpoint", "BearFrame Monitor", "BearFrame Security", own.Connection.Name, "Software Center"],
            (await _alex.GetAsync<List<IntegrationInfo>>("/api/v1/integrations")).Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["BearFrame Endpoint", "BearFrame Monitor", "BearFrame Monitor", "BearFrame Security", own.Connection.Name, "Software Center"],
            (await _lab.DbAsync(db => db.Users.Where(u => u.IsService).Select(u => u.DisplayName).ToListAsync(Ct))).Order(StringComparer.Ordinal));
        // The same key and the same ticket. What was written before stays as it was.
        Assert.Equal(opened with { Outcome = IntakeOutcome.Added }, await monitor.HandInAsync(Sender.Resolved()));
        Assert.Equal(["BearFrame Monitor", $"{old} Monitor"], (await _alex.TimelineAsync(opened.TicketId)).Items.Select(e => e.Actor).Order(StringComparer.Ordinal));

        // The new name is in use already, so a second connection with the old one keeps it, and the start does not fail.
        await ConnectAsync($"{old} Monitor");
        await Migrator.RunAsync(_lab.Options, _lab.Clock, Ct);
        Assert.Equal(["BearFrame Monitor", $"{old} Monitor", own.Connection.Name], (await _admin.GetAsync<List<ConnectionDetail>>(Connections)).Select(c => c.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task A_restored_backup_brings_back_the_keys_of_its_time()
    {
        var made = await ConnectAsync();
        await _lab.App.StopAsync(Ct);
        Npgsql.NpgsqlConnection.ClearAllPools();
        var copy = Lab.NewOptions(postgres);
        await using (var db = new AppDb(new DbContextOptionsBuilder<AppDb>().UseNpgsql(copy.ConnectionString(asOwner: true, "postgres")).Options))
#pragma warning disable EF1003 // Both names are made here.
            await db.Database.ExecuteSqlRawAsync("CREATE DATABASE \"" + copy.Database + "\" TEMPLATE \"" + _lab.Options.Database + "\"", Ct);
#pragma warning restore EF1003
        await using var original = await Lab.StartServerAsync(postgres, _lab.Options, _lab.Clock);
        using var admin = await original.AdminAsync();
        await admin.PostAsync<ConnectionKey>($"{Connections}/{made.Connection.Id}/key", new NewKeyRequest(1));
        using var outdated = new Sender(original, made.Key);
        await outdated.Send(Sender.Opened()).ShouldFailAsync(401, "key_invalid");

        // README says what to do after going back to the copy: make new keys again.
        await Migrator.RunAsync(copy, _lab.Clock, Ct);
        await using var restored = await Lab.StartServerAsync(postgres, copy, _lab.Clock);
        using var back = new Sender(restored, made.Key);
        Assert.Equal(IntakeOutcome.Created, (await back.HandInAsync(Sender.Opened())).Outcome);
    }
}
