using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

public sealed class TicketTests(Postgres postgres) : IAsyncLifetime
{
    private Lab _lab = null!;
    private Browser _lena = null!, _alex = null!, _mira = null!;

    public async ValueTask InitializeAsync()
    {
        _lab = await Lab.StartAsync(postgres);
        _lena = await _lab.UserAsync(UserRole.Requester, "Lena Park", "lena.park");
        _alex = await _lab.UserAsync(UserRole.Agent, "Alex Morgan", "alex.morgan");
        _mira = await _lab.UserAsync(UserRole.Agent, "Mira Chen", "mira.chen");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var b in new[] { _lena, _alex, _mira }) b.Dispose();
        await _lab.DisposeAsync();
    }

    [Fact]
    public async Task One_ticket_from_request_to_reopening_after_a_restart()
    {
        var created = await _lena.CreateAsync("VPN drops", "Every few minutes.\n<script>alert(1)</script>");
        var id = created.Summary.Id;
        Assert.Matches("^TK-1\\d{3}$", created.Summary.Number);

        var found = Assert.Single((await _alex.ListAsync("q=vpn&assignee=none&state=open")).Items);
        Assert.Equal(id, found.Id);
        await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.InProgress, AssigneeId: _alex.User.Id));
        await _alex.CommentAsync(id, "Certificate looks expired.", note: true);
        await _alex.CommentAsync(id, "Please try again now.");
        await _lena.CommentAsync(id, "Works, thank you.");
        var resolved = await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Resolved));
        Assert.Equal([TicketState.Open], resolved.Staff!.AllowedStates);

        var mine = await _lena.TimelineAsync(id);
        Assert.Equal([TicketEventKind.StateChanged, TicketEventKind.PublicReply, TicketEventKind.PublicReply, TicketEventKind.AssigneeChanged, TicketEventKind.StateChanged, TicketEventKind.Created], mine.Items.Select(e => e.Kind));
        Assert.All(mine.Items, e => Assert.False(e.Internal));
        Assert.Equal("Every few minutes.\n<script>alert(1)</script>", (await _lena.TicketAsync(id)).Description); // Stored as typed, shown as text.

        var before = (await _alex.TicketAsync(id), await _alex.TimelineAsync(id), await _alex.GetAsync<TicketCounts>("/api/v1/tickets/counts"));
        await using var restarted = await _lab.RestartAsync();
        using var alex = new Browser(restarted.Address);
        alex.Cookies.Add(_alex.Cookies.GetAllCookies());
        Assert.Equal("Alex Morgan", (await alex.RefreshAsync()).User!.DisplayName); // Still signed in: the keys were kept.
        Assert.Equivalent(before, (await alex.TicketAsync(id), await alex.TimelineAsync(id), await alex.GetAsync<TicketCounts>("/api/v1/tickets/counts")), strict: true);
        var reopened = await alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Open));
        Assert.Equal(TicketState.Open, reopened.Summary.State);
        var last = (await alex.TimelineAsync(id)).Items[0];
        Assert.Equal((TicketEventKind.StateChanged, "Resolved", "Open", "Alex Morgan"), (last.Kind, last.OldValue, last.NewValue, last.Actor));
    }

    [Fact]
    public async Task Entries_of_one_change_always_keep_their_order()
    {
        for (var i = 0; i < 10; i++)
        {
            var ticket = await _alex.PostAsync<TicketDetail>("/api/v1/tickets", new CreateTicketRequest("Order", "Text", TicketType.Request, TicketCategory.Access, RequesterId: _lena.User.Id, AssigneeId: _alex.User.Id));
            await _alex.PatchAsync<TicketDetail>($"/api/v1/tickets/{ticket.Summary.Id}", new UpdateTicketRequest(1, TicketState.Waiting, TicketPriority.Low, _mira.User.Id, DeviceReference: "LAB-1"));
            Assert.Equal([TicketEventKind.DeviceReferenceChanged, TicketEventKind.AssigneeChanged, TicketEventKind.PriorityChanged, TicketEventKind.StateChanged, TicketEventKind.AssigneeChanged, TicketEventKind.Created],
                (await _alex.TimelineAsync(ticket.Summary.Id)).Items.Select(e => e.Kind));
        }
    }

    [Fact]
    public async Task Only_supported_status_changes_are_accepted_and_a_refused_change_leaves_no_trace()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Resolved));
        var before = await _alex.TicketAsync(id);
        foreach (var bad in new[] { TicketState.InProgress, TicketState.Waiting })
            await _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(before.Staff!.Version, bad, TicketPriority.Urgent, _alex.User.Id)).ShouldFailAsync(422, "transition_invalid");
        Assert.Equivalent(before, await _alex.TicketAsync(id), strict: true);
        Assert.Equal(2, (await _alex.TimelineAsync(id)).Items.Count);

        // Sending what is already there is not a change.
        var same = await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Resolved, TicketPriority.Normal, Unassign: true));
        Assert.Equal(before.Staff!.Version, same.Staff!.Version);
        Assert.Equal(2, (await _alex.TimelineAsync(id)).Items.Count);
    }

    [Fact]
    public async Task When_two_agents_claim_a_ticket_exactly_one_gets_it()
    {
        for (var round = 0; round < 10; round++)
        {
            var id = (await _lena.CreateAsync($"Race {round}")).Summary.Id;
            var results = await Task.WhenAll(new[] { _alex, _mira }.Select(b => b.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, AssigneeId: b.User.Id))));
            Assert.Equal([HttpStatusCode.OK, HttpStatusCode.Conflict], results.Select(r => r.StatusCode).Order());
            var winner = results[0].IsSuccessStatusCode ? "Alex Morgan" : "Mira Chen";
            var ticket = await _alex.TicketAsync(id);
            Assert.Equal((winner, 2), (ticket.Summary.Assignee!.DisplayName, ticket.Staff!.Version));
            Assert.Single((await _alex.TimelineAsync(id)).Items, e => e.Kind == TicketEventKind.AssigneeChanged && e.NewValue == winner);
        }
    }

    [Fact]
    public async Task An_outdated_page_cannot_overwrite_and_comments_do_not_get_in_the_way()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        var version = (await _alex.TicketAsync(id)).Staff!.Version;
        await _lena.CommentAsync(id, "One more detail.");
        await _mira.PatchAsync<TicketDetail>($"/api/v1/tickets/{id}", new UpdateTicketRequest(version, Priority: TicketPriority.High));
        await _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(version, Priority: TicketPriority.Low)).ShouldFailAsync(409, "concurrent_change");
        Assert.Equal(TicketPriority.High, (await _alex.TicketAsync(id)).Summary.Priority);

        // Parallel comments and changes all arrive.
        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => _alex.CommentAsync(id, $"Reply {i}")));
        Assert.Equal(20, (await _lena.TimelineAsync(id)).Items.Count(e => e.Body?.StartsWith("Reply") == true));
    }

    [Fact]
    public async Task Numbers_are_unique_when_many_tickets_arrive_at_once()
    {
        var tickets = await Task.WhenAll(Enumerable.Range(0, 30).Select(i => _lena.CreateAsync($"Ticket {i}")));
        Assert.Equal(30, tickets.Select(t => t.Summary.Number).Distinct().Count());
    }

    [Fact]
    public async Task Search_filters_and_sorting_work_together()
    {
        foreach (var s in new[] { "beta 50% off", "Alpha_one", "alpha two", "gamma" }) await _lena.CreateAsync(s);
        async Task<string[]> Subjects(string q) => [.. (await _alex.ListAsync(q)).Items.Select(t => t.Subject)];
        Assert.Equal(["Alpha_one", "alpha two"], (await Subjects("q=ALPHA&sort=subject")).Order(StringComparer.OrdinalIgnoreCase).Reverse().Order(StringComparer.Ordinal));
        Assert.Equal(["beta 50% off"], await Subjects("q=" + Uri.EscapeDataString("50%")));
        Assert.Equal(["Alpha_one"], await Subjects("q=" + Uri.EscapeDataString("a_o")));
        Assert.Empty(await Subjects("q=" + Uri.EscapeDataString("' OR 1=1 --")));
        Assert.Equal(["gamma", "alpha two", "Alpha_one", "beta 50% off"], await Subjects("sort=newest"));
        Assert.Equal(["alpha two", "Alpha_one", "beta 50% off", "gamma"], (await Subjects("sort=subject")).OrderBy(s => s, StringComparer.OrdinalIgnoreCase));
        Assert.Equal("beta 50% off", (await Subjects("sort=subject"))[2]);
        var number = (await _alex.ListAsync("q=gamma")).Items[0].Number;
        Assert.Equal(["gamma"], await Subjects("q=" + number));
        Assert.Equal(4, (await Subjects("q=TK-1")).Length); // Also while still typing the number.

        var gamma = (await _alex.ListAsync("q=gamma")).Items[0].Id;
        await _alex.ChangeAsync(gamma, v => new UpdateTicketRequest(v, Priority: TicketPriority.Urgent));
        Assert.Equal("gamma", (await Subjects("sort=priority"))[0]);
        Assert.Equal(["gamma"], await Subjects("priority=urgent&type=incident&category=hardware&active=true"));

        var page = await _alex.ListAsync("sort=newest&page=2&pageSize=3");
        Assert.Equal((4, "beta 50% off"), (page.Total, Assert.Single(page.Items).Subject));
        foreach (var bad in new[] { "page=0", "pageSize=101", "pageSize=0", "page=2000000000", "state=closed", "state=3", "sort=1", "assignee=someone", "q=" + new string('x', 121) })
            await _alex.Get("/api/v1/tickets?" + bad).ShouldFailAsync(400, "validation_failed");
        await _alex.Get("/api/v1/tickets?page=abc").ShouldFailAsync(400, "bad_request");
    }

    [Fact]
    public async Task A_choice_is_one_exact_name_and_not_a_list()
    {
        var json = """{"subject":"a","description":"b","type":"incident","category":"access"}""";
        foreach (var (old, bad) in new[] { ("incident", "incident,request"), ("incident", "Incident"), ("access", "network, software"), ("access", "software, workplace") })
            await _lena.Post("/api/v1/tickets", json.Replace($"\"{old}\"", $"\"{bad}\"")).ShouldFailAsync(400, "bad_request");
        var id = (await _lena.PostAsync<TicketDetail>("/api/v1/tickets", json)).Summary.Id;
        foreach (var bad in new[] { "open,waiting", "InProgress", "3" }) await _alex.Patch($"/api/v1/tickets/{id}", $$"""{"version":1,"state":"{{bad}}"}""").ShouldFailAsync(400, "bad_request");
        Assert.Equal(TicketState.InProgress, (await _alex.PatchAsync<TicketDetail>($"/api/v1/tickets/{id}", """{"version":1,"state":"inProgress"}""")).Summary.State);
    }

    [Fact]
    public async Task Bad_input_is_refused_with_a_clear_code_and_no_echo()
    {
        var good = new CreateTicketRequest("Title", "Text", TicketType.Incident, TicketCategory.Access);
        await _lena.Post("/api/v1/tickets", good with { Subject = new string('x', 121) }).ShouldFailAsync(400, "validation_failed");
        await _lena.Post("/api/v1/tickets", good with { Description = new string('x', 10_001) }).ShouldFailAsync(400, "validation_failed");
        await _lena.Post("/api/v1/tickets", good with { Subject = " \t " }).ShouldFailAsync(400, "validation_failed");
        await _lena.Post("/api/v1/tickets", good with { Subject = "a\nb" }).ShouldFailAsync(422, "subject_invalid");
        await _lena.Post("/api/v1/tickets", good with { Description = "nul \0 byte" }).ShouldFailAsync(422, "text_invalid");
        await _lena.Get("/api/v1/tickets?q=%00").ShouldFailAsync(422, "text_invalid");
        foreach (var json in new[] { "{", "[]", "null", "{}", """{"subject":"a","description":"b","type":"incident"}""", """{"subject":"a","subject":"b","description":"b","type":"incident","category":"access"}""", """{"subject":"a","description":"b","type":0,"category":"access"}""" })
            Assert.DoesNotContain("Json", await _lena.Post("/api/v1/tickets", json).ShouldFailAsync(400, "bad_request"));
        await _lena.Post("/api/v1/tickets", $$"""{"subject":"{{new string('x', 70_000)}}"}""").ShouldFailAsync(413, "too_large");
        using var form = new FormUrlEncodedContent([new("subject", "a")]);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/tickets") { Content = form, Headers = { { "X-CSRF-Token", _lena.Token } } };
        await _lena.Http.SendAsync(request, Ct).ShouldFailAsync(404, "not_found"); // No endpoint takes forms.
        await _alex.Patch($"/api/v1/tickets/{Guid.NewGuid()}", "{\"state\":\"open\"}").ShouldFailAsync(400, "bad_request"); // No version.

        var id = (await _lena.CreateAsync()).Summary.Id;
        await _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, DeviceReference: "https://example.test")).ShouldFailAsync(422, "reference_invalid");
        await _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, AssigneeId: _alex.User.Id, Unassign: true)).ShouldFailAsync(422, "assignee_invalid");
        await _lena.Post($"/api/v1/tickets/{id}/comments", new AddCommentRequest(new string('x', 10_001), false)).ShouldFailAsync(400, "validation_failed");
        await _lena.Get("/api/v1/nothing").ShouldFailAsync(404, "not_found");
        await _lena.Get("/favicon.ico").ShouldFailAsync(404, "not_found");
        await _lena.SendAsync(HttpMethod.Put, "/api/v1/tickets", "{}").ShouldFailAsync(404, "not_found");
        await _lena.CreateAsync(new string('ü', 120), new string('ü', 10_000)); // The limits count characters, not bytes.
    }

    [Fact]
    public async Task Long_timelines_come_in_pages()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        for (var i = 0; i < 60; i++) await _alex.CommentAsync(id, $"Entry {i}", note: i % 2 == 0);
        var first = await _alex.TimelineAsync(id);
        Assert.True(first is { HasMore: true, Items.Count: 50 });
        var second = await _alex.GetAsync<Timeline>($"/api/v1/tickets/{id}/events?before={first.Items[^1].Id}");
        Assert.True(second is { HasMore: false, Items.Count: 11 });
        Assert.Equal(61, first.Items.Concat(second.Items).Select(e => e.Id).Distinct().Count());
        Assert.True(await _lena.TimelineAsync(id) is { HasMore: false, Items.Count: 31 });
    }

    [Theory]
    [InlineData("UPDATE ticket_events SET body = 'x'")]
    [InlineData("DELETE FROM ticket_events")]
    [InlineData("TRUNCATE ticket_events")]
    [InlineData("UPDATE audit_events SET actor = 'x'")]
    [InlineData("DELETE FROM audit_events")]
    [InlineData("DELETE FROM tickets")]
    [InlineData("UPDATE tickets SET requester_id = assignee_id")]
    [InlineData("UPDATE tickets SET created_at = now()")]
    [InlineData("DELETE FROM users")]
    [InlineData("UPDATE integrations SET service_user_id = id")]
    [InlineData("UPDATE integrations SET name = 'x'")]
    [InlineData("DELETE FROM integrations")]
    [InlineData("UPDATE integration_events SET event_id = 'x'")]
    [InlineData("SELECT * FROM identity_user_tokens")]
    [InlineData("CREATE TABLE extra (id int)")]
    public async Task The_servers_database_role_cannot_rewrite_history(string sql)
    {
        await using var connection = new NpgsqlConnection(_lab.Options.ConnectionString(asOwner: false));
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
    }

    [Fact]
    public async Task The_database_itself_refuses_a_public_internal_note()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        await using var connection = new NpgsqlConnection(_lab.Options.ConnectionString(asOwner: false));
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand($"INSERT INTO ticket_events (id, ticket_id, at, actor_id, actor_name, kind, is_public, body) VALUES (gen_random_uuid(), '{id}', now(), '{_alex.User.Id}', 'x', 'InternalNote', true, 'x')", connection);
        var error = await Assert.ThrowsAsync<PostgresException>(() => command.ExecuteNonQueryAsync(Ct));
        Assert.Equal("ck_ticket_events_visibility", error.ConstraintName);
    }

    [Fact]
    public async Task Migrating_twice_and_loading_samples_are_safe()
    {
        await Migrator.RunAsync(_lab.Options, _lab.Clock, Ct);
        Assert.Equal(4, await _lab.DbAsync(db => db.Users.CountAsync(u => !u.IsService, Ct)));

        await using var fresh = await Lab.StartAsync(postgres);
        var accounts = await DemoSeed.RunAsync(fresh.Options, fresh.Clock, Ct);
        await Assert.ThrowsAsync<InvalidOperationException>(() => DemoSeed.RunAsync(fresh.Options, fresh.Clock, Ct));
        using var alex = await fresh.SignInAsync("alex.morgan", accounts.Single(a => a.Username == "alex.morgan").Password);
        Assert.Equal(new TicketCounts(24, 7, 8, 4, 3, 5, 5), await alex.GetAsync<TicketCounts>("/api/v1/tickets/counts"));
        Assert.True((await alex.GetAsync<ServerMeta>("/api/v1/meta")).DemoData);
        Assert.False((await _alex.GetAsync<ServerMeta>("/api/v1/meta")).DemoData);
        Assert.Equal("TK-1024", (await alex.ListAsync()).Items[0].Number);

        // The sample history has to be one that real use could have produced.
        var history = await fresh.DbAsync(db => db.TicketEvents.Include(e => e.Ticket).OrderBy(e => e.Sequence).ToListAsync(Ct));
        Assert.Equal(history.Select(e => e.At).Order(), history.Select(e => e.At));
        Assert.All(history, e => Assert.Null(e.Body));
        Assert.All(history.Where(e => e.Kind == TicketEventKind.StateChanged), e => Assert.Equal(("Open", e.Ticket.State.ToString()), (e.OldValue, e.NewValue)));
        Assert.All(history.GroupBy(e => e.Ticket), t => Assert.Equal((t.Key.CreatedAt, t.Key.UpdatedAt), (t.First().At, t.Last().At)));
    }

    [Fact]
    public async Task A_database_of_the_first_version_is_upgraded_with_its_content()
    {
        var options = Lab.NewOptions(postgres);
        await using (var db = Migrator.OwnerDb(options))
        {
            await db.GetService<IMigrator>().MigrateAsync("Initial", cancellationToken: Ct);
            // As the first version would have written it: without any column that came later.
            await db.Database.ExecuteSqlRawAsync("""
                INSERT INTO server_state (id, demo_data) VALUES (1, false);
                INSERT INTO users (id, user_name, normalized_user_name, display_name, role, disabled, is_service, created_at, email_confirmed, phone_number_confirmed, two_factor_enabled, lockout_enabled, access_failed_count, security_stamp, password_hash)
                VALUES ('11111111-1111-1111-1111-111111111111', 'old.admin', 'OLD.ADMIN', 'Old Admin', 'Admin', false, false, now(), false, false, false, true, 0, 'x', {0});
                INSERT INTO tickets (id, subject, description, requester_id, state, priority, type, category, source, created_at, updated_at, public_updated_at, version)
                VALUES (gen_random_uuid(), 'Old ticket', 'Text', '11111111-1111-1111-1111-111111111111', 'Open', 'High', 'Incident', 'Access', 'Portal', now(), now(), now(), 1);
                """, [new Microsoft.AspNetCore.Identity.PasswordHasher<AppUser>().HashPassword(null!, Lab.Password)], Ct);
        }
        await Migrator.RunAsync(options, new TestClock(), Ct);
        await using var lab = await Lab.StartServerAsync(postgres, options, new TestClock());
        using var admin = await lab.SignInAsync("old.admin");
        Assert.Equal("Old ticket", Assert.Single((await admin.ListAsync()).Items).Subject);
        Assert.Equal(1, Assert.Single((await admin.GetAsync<Page<UserInfo>>("/api/v1/users")).Items).Version); // And no second administrator.
    }

    [Fact]
    public async Task Without_a_database_the_answer_is_an_honest_and_empty_error()
    {
        await using var lab = await Lab.StartAsync(postgres);
        using var admin = await lab.AdminAsync();
        var name = lab.Options.Database;
        await using (var owner = new NpgsqlConnection(lab.Options.ConnectionString(asOwner: true, "postgres")))
        {
            await owner.OpenAsync(Ct);
            await new NpgsqlCommand($"ALTER DATABASE \"{name}\" WITH ALLOW_CONNECTIONS false", owner).ExecuteNonQueryAsync(Ct);
            await new NpgsqlCommand($"SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = '{name}'", owner).ExecuteNonQueryAsync(Ct);
        }
        using var monitor = lab.NewBrowser();
        await monitor.Get("/health/ready").ShouldFailAsync(503, "not_ready");
        Assert.Equal("ok", await monitor.Http.GetStringAsync("/health/live", Ct));
        var text = await admin.Get("/api/v1/tickets").ShouldFailAsync(503, "unavailable");
        Assert.DoesNotContain(name, text);
        Assert.DoesNotContain("Npgsql", text);
    }
}
