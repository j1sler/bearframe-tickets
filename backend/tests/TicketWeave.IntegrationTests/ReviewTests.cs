using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>One test for each defect found in the independent review of 2026-12-23. All of them failed before the fix.</summary>
public sealed class ReviewTests(Postgres postgres) : IAsyncLifetime
{
    private Lab _lab = null!;
    private Browser _admin = null!, _lena = null!, _alex = null!;

    public async ValueTask InitializeAsync()
    {
        _lab = await Lab.StartAsync(postgres);
        _admin = await _lab.AdminAsync();
        _lena = await _lab.UserAsync(UserRole.Requester, "Lena Park", "lena.park");
        _alex = await _lab.UserAsync(UserRole.Agent, "Alex Morgan", "alex.morgan");
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var b in new[] { _admin, _lena, _alex }) b.Dispose();
        await _lab.DisposeAsync();
    }

    private Task DemoteAsync(Browser who) => _admin.PatchAsync<UserInfo>($"/api/v1/users/{who.User.Id}", new UpdateUserRequest(1, Role: UserRole.Requester));

    [Fact]
    public async Task An_account_change_already_under_way_stops_when_the_administrator_loses_the_role()
    {
        using var second = await _lab.UserAsync(UserRole.Admin, "Second Admin");
        var create = new CreateUserRequest("back.door", "Back Door", UserRole.Admin, Lab.Password);
        using (var late = await _lab.Gate.HoldAsync("pg_advisory_xact_lock", () => second.Post("/api/v1/users", create), () => DemoteAsync(second)))
            await Task.FromResult(late).ShouldFailAsync(401, "unauthenticated");
        Assert.False(await _lab.DbAsync(db => db.Users.AnyAsync(u => u.UserName == "back.door", Ct)));
        Assert.False(await _lab.DbAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "user.create" && e.Actor == "Second Admin", Ct)));

        using var third = await _lab.UserAsync(UserRole.Admin, "Third Admin");
        using var reset = await _lab.Gate.HoldAsync("pg_advisory_xact_lock", () => third.Post($"/api/v1/users/{_admin.User.Id}/password", new SetPasswordRequest(1, "stolen-synthetic-password")), () => DemoteAsync(third));
        await Task.FromResult(reset).ShouldFailAsync(401, "unauthenticated");
        await _admin.ListAsync(); // The attacked session goes on.
    }

    [Fact]
    public async Task A_ticket_change_already_under_way_stops_when_the_agent_loses_access()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        using (var late = await _lab.Gate.HoldAsync("FROM tickets", () => _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, TicketState.Resolved)), () => DemoteAsync(_alex)))
            await Task.FromResult(late).ShouldFailAsync(401, "unauthenticated");
        using var mira = await _lab.UserAsync(UserRole.Agent, "Mira Chen");
        using (var late = await _lab.Gate.HoldAsync("FROM tickets", () => mira.Post($"/api/v1/tickets/{id}/comments", new AddCommentRequest("late", true)), () => DemoteAsync(mira)))
            await Task.FromResult(late).ShouldFailAsync(401, "unauthenticated");
        var ticket = await _lab.DbAsync(db => db.Tickets.SingleAsync(Ct));
        Assert.Equal((TicketState.Open, 1), (ticket.State, ticket.Version));
        Assert.Equal(1, await _lab.DbAsync(db => db.TicketEvents.CountAsync(Ct)));
    }

    [Theory]
    [InlineData("role")]
    [InlineData("block")]
    [InlineData("password")]
    [InlineData("sign-out")]
    [InlineData("time")]
    public async Task A_read_already_under_way_returns_nothing_after_the_access_was_taken_away(string how)
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        await _alex.CommentAsync(id, "whisper: first note", note: true);
        using var mira = await _lab.UserAsync(UserRole.Agent, "Mira Chen", "mira.chen");
        using var tab = _lab.NewBrowser(); // Another tab of the same browser.
        tab.Cookies.Add(mira.Cookies.GetAllCookies());
        await tab.RefreshAsync();
        var path = $"/api/v1/users/{mira.User.Id}";
        async Task TakeAwayAsync()
        {
            if (how == "role") await DemoteAsync(mira);
            if (how == "block") await _admin.PatchAsync<UserInfo>(path, new UpdateUserRequest(1, Disabled: true));
            if (how == "password") (await _admin.Post(path + "/password", new SetPasswordRequest(1, "reset-synthetic-password"))).EnsureSuccessStatusCode();
            if (how == "sign-out") (await tab.SendAsync(HttpMethod.Delete, "/api/v1/session")).EnsureSuccessStatusCode();
            if (how == "time") _lab.Clock.Advance(TimeSpan.FromHours(_lab.Options.SessionHours) + TimeSpan.FromMinutes(1));
            else await _alex.CommentAsync(id, "whisper: written after that", note: true);
        }
        // The first command of a request is the look at the session. Held before the second one, which reads the ticket.
        using var late = await _lab.Gate.HoldAsync("", () => mira.Get($"/api/v1/tickets/{id}/events"), TakeAwayAsync, skip: 1);
        Assert.DoesNotContain("whisper", await Task.FromResult(late).ShouldFailAsync(401, "unauthenticated"));
        if (how != "role") return;
        // Signed in again with the new role, the person gets no more than any other requester.
        await mira.SignInAsync("mira.chen", Lab.Password);
        await mira.Get($"/api/v1/tickets/{id}/events").ShouldFailAsync(404, "not_found");
        Assert.DoesNotContain((await _lena.TimelineAsync(id)).Items, e => e.Internal);
    }

    /// <summary>Goes through the real list of addresses, so that a new one is tested without anybody thinking of it.</summary>
    [Fact]
    public async Task Every_read_looks_at_the_session_again_before_it_answers()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        var endpoints = _lab.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        static string Method(RouteEndpoint e) => e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods[0] ?? "ANY";
        Assert.Equal(["DELETE /api/v1/session/", "POST /api/v1/session/password"], endpoints.Where(e => e.Metadata.GetMetadata<LastLook.EndsOwnSession>() is not null).Select(e => $"{Method(e)} {e.RoutePattern.RawText}").Order());
        Task<int> Revoke(DateTimeOffset? at) => _lab.DbAsync(db => db.Sessions.Where(s => s.Id == _admin.Session).ExecuteUpdateAsync(s => s.SetProperty(x => x.RevokedAt, at), Ct));

        var reads = endpoints.Where(e => Method(e) == "GET" && e.Metadata.GetMetadata<IAllowAnonymous>() is null).Select(e => e.RoutePattern.RawText!.Replace("{id:guid}", id.ToString())).ToList();
        Assert.True(reads.Count >= 14, string.Join(' ', reads));
        foreach (var path in reads)
        {
            using (var usual = await _admin.Get(path)) Assert.True((int)usual.StatusCode is 200 or 404, path);
            // Once before the data is read, once after it and before the answer.
            foreach (var (text, skip) in new[] { ("", 1), ("FROM sessions", 1) })
            {
                using var late = await _lab.Gate.HoldAsync(text, () => _admin.Get(path), () => Revoke(DateTimeOffset.UtcNow), skip);
                Assert.True(401 == (int)late.StatusCode, $"{path} after \"{text}\"");
                await Revoke(null);
            }
        }
    }

    [Fact]
    public async Task The_answer_to_a_change_shows_nothing_after_the_access_was_taken_away()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        // Held after the change was saved and before the ticket is read for the answer.
        using var late = await _lab.Gate.HoldAsync("FROM tickets", () => _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, TicketState.Resolved)), () => DemoteAsync(_alex), skip: 1);
        await Task.FromResult(late).ShouldFailAsync(401, "unauthenticated");
        Assert.Equal(TicketState.Resolved, await _lab.DbAsync(db => db.Tickets.Select(t => t.State).SingleAsync(Ct))); // Alex was allowed to do that.
    }

    [Fact]
    public async Task A_page_from_an_earlier_sign_in_gets_nothing_and_changes_nothing()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        // The cookie belongs to Lena by now, but this page was opened by Alex.
        (string, string) stale = ("X-Expected-Session", _alex.Session.ToString()!), right = ("X-Expected-Session", _lena.Session.ToString()!);
        await _lena.SendAsync(HttpMethod.Get, $"/api/v1/tickets/{id}", null, stale).ShouldFailAsync(409, "session_changed");
        await _lena.SendAsync(HttpMethod.Post, $"/api/v1/tickets/{id}/comments", new AddCommentRequest("Written by Alex", false), stale).ShouldFailAsync(409, "session_changed");
        Assert.Single((await _lena.TimelineAsync(id)).Items);
        await _lena.SendAsync(HttpMethod.Delete, "/api/v1/session", null, stale).ShouldFailAsync(409, "session_changed");
        (await _lena.SendAsync(HttpMethod.Get, $"/api/v1/tickets/{id}", null, right)).EnsureSuccessStatusCode();

        // The same person after signing in again, for instance with another role.
        await _lena.SignInAsync("lena.park", Lab.Password);
        await _lena.SendAsync(HttpMethod.Get, $"/api/v1/tickets/{id}", null, right).ShouldFailAsync(409, "session_changed");
    }

    [Fact]
    public async Task A_slow_change_does_not_move_the_ticket_back_in_time()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        using (var slow = await _lab.Gate.HoldAsync("INSERT INTO ticket_events", () => _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, Priority: TicketPriority.High)), async () =>
        {
            _lab.Clock.Advance(TimeSpan.FromMinutes(1));
            await _lena.CommentAsync(id, "Newer reply");
        })) slow.EnsureSuccessStatusCode();
        var ticket = await _lab.DbAsync(db => db.Tickets.SingleAsync(Ct));
        var reply = await _lab.DbAsync(db => db.TicketEvents.SingleAsync(e => e.Kind == TicketEventKind.PublicReply, Ct));
        Assert.Equal((TicketPriority.High, reply.At, reply.At), (ticket.Priority, ticket.UpdatedAt, ticket.PublicUpdatedAt));
    }

    [Fact]
    public async Task Other_websites_cannot_use_up_the_sign_in_attempts()
    {
        await using var strict = await Lab.StartAsync(postgres, o => o.SignInsPerMinute = 3);
        using var stranger = strict.NewBrowser();
        for (var i = 0; i < 6; i++) await stranger.Post("/api/v1/session", new SignInRequest("admin", "x")).ShouldFailAsync(400, "csrf_invalid");
        // Browsers add this header themselves, and pages cannot change it. Another port on this PC counts as another website.
        foreach (var site in new[] { "cross-site", "same-site" })
            foreach (var path in new[] { "/api/v1/session", "/health/ready" })
                await stranger.SendAsync(HttpMethod.Get, path, null, ("Sec-Fetch-Site", site)).ShouldFailAsync(403, "cross_origin");
        using var admin = await strict.AdminAsync();
        // Changing a password has its own allowance.
        for (var i = 0; i < 3; i++) await admin.Post("/api/v1/session/password", new ChangePasswordRequest("not-the-password", "another-synthetic-password")).ShouldFailAsync(422, "password_wrong");
        using var again = await strict.AdminAsync();
    }

    [Fact]
    public async Task Sign_in_and_sign_out_happen_completely_or_not_at_all()
    {
        _lab.Gate.FailWhen("INSERT INTO audit_events");
        await _alex.SendAsync(HttpMethod.Delete, "/api/v1/session").ShouldFailAsync(500, "internal_error");
        await _alex.Post("/api/v1/session", new SignInRequest("alex.morgan", Lab.Password)).ShouldFailAsync(500, "internal_error");
        _lab.Gate.FailWhen(null);
        await _alex.ListAsync(); // Nothing was recorded, so the old session is still there.
        Assert.Equal(0, await _lab.DbAsync(db => db.Sessions.CountAsync(s => s.RevokedAt != null, Ct)));
        Assert.Equal(1, await _lab.DbAsync(db => db.Sessions.CountAsync(s => s.UserId == _alex.User.Id, Ct)));
        Assert.Equal(1, await _lab.DbAsync(db => db.AuditEvents.CountAsync(e => e.Action == "session.create" && e.ActorId == _alex.User.Id, Ct)));
    }

    [Fact]
    public async Task Changing_a_password_while_an_administrator_resets_it_does_not_block()
    {
        const string changed = "another-synthetic-password";
        Task<HttpResponseMessage> reset = null!;
        using var first = await _lab.Gate.HoldAsync("UPDATE users", () => _alex.Post("/api/v1/session/password", new ChangePasswordRequest(Lab.Password, changed)), async () =>
        {
            reset = _admin.Post($"/api/v1/users/{_alex.User.Id}/password", new SetPasswordRequest(1, "reset-synthetic-password"));
            for (var i = 0; i < 200 && !reset.IsCompleted; i++)
            {
                if (await _lab.DbAsync(db => db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'").SingleAsync(Ct)) > 0) break;
                await Task.Delay(20, Ct);
            }
        });
        Assert.Equal(200, (int)first.StatusCode);
        // The dialog of the administrator was opened before the person chose a new password.
        await reset.ShouldFailAsync(409, "concurrent_change");
        using var again = await _lab.SignInAsync("alex.morgan", changed);
    }

    [Fact]
    public async Task An_outdated_account_dialog_cannot_undo_a_newer_decision()
    {
        using var second = await _lab.UserAsync(UserRole.Admin, "Second Admin");
        var path = $"/api/v1/users/{_alex.User.Id}";
        var blocked = await _admin.PatchAsync<UserInfo>(path, new UpdateUserRequest(1, Disabled: true));
        await second.PatchAsync<UserInfo>(path, new UpdateUserRequest(blocked.Version, Role: UserRole.Requester));
        await _admin.Patch(path, new UpdateUserRequest(blocked.Version, Disabled: false)).ShouldFailAsync(409, "concurrent_change");
        await _admin.Post(path + "/password", new SetPasswordRequest(blocked.Version, "reset-synthetic-password")).ShouldFailAsync(409, "concurrent_change");
        await _admin.Patch(path, "{\"disabled\":false}").ShouldFailAsync(400, "bad_request"); // No version.
        var now = await _lab.DbAsync(db => db.Users.SingleAsync(u => u.Id == _alex.User.Id, Ct));
        Assert.Equal((UserRole.Requester, true, 3), (now.Role, now.Disabled, now.Version));
    }

    [Fact]
    public async Task A_password_that_was_reset_during_the_sign_in_no_longer_opens_a_session()
    {
        using var b = _lab.NewBrowser();
        await b.RefreshAsync();
        // Held between the password check and the new session.
        using var late = await _lab.Gate.HoldAsync("FOR NO KEY UPDATE", () => b.Post("/api/v1/session", new SignInRequest("alex.morgan", Lab.Password)),
            async () => (await _admin.Post($"/api/v1/users/{_alex.User.Id}/password", new SetPasswordRequest(1, "reset-synthetic-password"))).EnsureSuccessStatusCode(), skip: 1);
        await Task.FromResult(late).ShouldFailAsync(401, "sign_in_failed");
        Assert.Equal(1, await _lab.DbAsync(db => db.Sessions.CountAsync(s => s.UserId == _alex.User.Id, Ct)));
    }

    [Fact]
    public async Task A_flood_is_turned_away_and_the_server_recovers()
    {
        await using var small = await Lab.StartAsync(postgres, o => o.RequestsAtOnce = 1); // One at work, four waiting.
        using var admin = await small.AdminAsync();
        Task<HttpResponseMessage[]> flood = null!;
        using var slow = await small.Gate.HoldAsync("FROM tickets", () => admin.Get("/api/v1/tickets"), async () =>
        {
            flood = Task.WhenAll(Enumerable.Range(0, 10).Select(_ => admin.Get("/api/v1/tickets/counts")));
            await Task.Delay(500, Ct);
            Assert.Equal("ok", await admin.Http.GetStringAsync("/health/live", Ct)); // Busy is not dead.
            await admin.SendAsync(HttpMethod.Get, "/api/v1/tickets", null, ("Sec-Fetch-Site", "cross-site")).ShouldFailAsync(403, "cross_origin"); // Takes nobody's place.
        });
        Assert.Equal([200, 200, 200, 200, 503, 503, 503, 503, 503, 503], (await flood).Select(r => (int)r.StatusCode).Order());
        await admin.ListAsync();
    }

    [Fact]
    public async Task Many_wrong_passwords_at_once_still_lock_the_account()
    {
        var browsers = Enumerable.Range(0, 20).Select(_ => _lab.NewBrowser()).ToList();
        await Task.WhenAll(browsers.Select(b => b.RefreshAsync()));
        var answers = await Task.WhenAll(browsers.Select(b => b.Post("/api/v1/session", new SignInRequest("lena.park", "wrong-password-here"))));
        Assert.All(answers, a => Assert.Equal(401, (int)a.StatusCode));
        await browsers[0].Post("/api/v1/session", new SignInRequest("lena.park", Lab.Password)).ShouldFailAsync(401, "sign_in_failed");
        var reasons = await _lab.DbAsync(db => db.AuditEvents.Where(e => e.Outcome == "denied").Select(e => e.DetailsJson).ToListAsync(Ct));
        Assert.Equal(_lab.Options.LockoutAttempts, reasons.Count(r => r.Contains("\"password\""))); // Not one guess more.
        browsers.ForEach(b => b.Dispose());
    }

    [Fact]
    public async Task Requesters_page_through_long_timelines_without_noticing_hidden_entries()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        TimelineEntry note = null!;
        for (var i = 0; i < 55; i++)
        {
            await _alex.CommentAsync(id, $"Reply {i}");
            note = await _alex.CommentAsync(id, $"Note {i}", note: true);
        }
        var first = await _lena.TimelineAsync(id);
        Assert.True(first is { HasMore: true, Items.Count: 50 });
        var second = await _lena.GetAsync<Timeline>($"/api/v1/tickets/{id}/events?before={first.Items[^1].Id}");
        Assert.True(second is { HasMore: false, Items.Count: 6 });
        Assert.DoesNotContain(first.Items.Concat(second.Items), e => e.Internal || e.Body?.StartsWith("Note") == true);

        async Task<string> Cursor(Guid before) => System.Text.RegularExpressions.Regex.Replace(await _lena.Get($"/api/v1/tickets/{id}/events?before={before}").ShouldFailAsync(404, "not_found"), "\"traceId\":\"[^\"]*\"", "");
        Assert.Equal(await Cursor(Guid.NewGuid()), await Cursor(note.Id));
    }
}
