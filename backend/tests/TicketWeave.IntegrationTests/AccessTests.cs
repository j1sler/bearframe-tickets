using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>Who can see and do what. Two requesters, an agent and an administrator against the whole API.</summary>
public sealed class AccessTests(Postgres postgres) : IAsyncLifetime
{
    private Lab _lab = null!;
    private Browser _lena = null!, _owen = null!, _alex = null!, _admin = null!;

    public async ValueTask InitializeAsync()
    {
        _lab = await Lab.StartAsync(postgres);
        _lena = await _lab.UserAsync(UserRole.Requester, "Lena Park");
        _owen = await _lab.UserAsync(UserRole.Requester, "Owen Reed");
        _alex = await _lab.UserAsync(UserRole.Agent, "Alex Morgan");
        _admin = await _lab.AdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var b in new[] { _lena, _owen, _alex, _admin }) b.Dispose();
        await _lab.DisposeAsync();
    }

    // Written by hand on purpose. A new endpoint fails the test below until someone decides who may use it.
    private static readonly Dictionary<string, string> Expected = new()
    {
        ["GET /health/live"] = "anyone", ["GET /health/ready"] = "anyone", ["GET /openapi/{documentName}.json"] = "anyone",
        ["ANY {*path}"] = "anyone", // Always 404.
        ["GET /api/v1/meta"] = "anyone", ["GET /api/v1/session/"] = "anyone", ["POST /api/v1/session/"] = "anyone",
        ["DELETE /api/v1/session/"] = Policies.Self, ["POST /api/v1/session/password"] = Policies.Self, ["GET /api/v1/certificate"] = Policies.Admin,
        ["GET /api/v1/tickets/"] = Policies.User, ["POST /api/v1/tickets/"] = Policies.User, ["GET /api/v1/tickets/counts"] = Policies.User,
        ["GET /api/v1/tickets/{id:guid}"] = Policies.User, ["GET /api/v1/tickets/{id:guid}/events"] = Policies.User,
        ["POST /api/v1/tickets/{id:guid}/comments"] = Policies.User, ["GET /api/v1/activity"] = Policies.User,
        ["PATCH /api/v1/tickets/{id:guid}"] = Policies.Staff, ["GET /api/v1/people/assignable"] = Policies.Staff, ["GET /api/v1/people/requesters"] = Policies.Staff,
        ["GET /api/v1/integrations"] = Policies.Staff, ["POST /api/v1/events"] = Policies.Events,
        ["GET /api/v1/connections/"] = Policies.Admin, ["POST /api/v1/connections/"] = Policies.Admin, ["PATCH /api/v1/connections/{id:guid}"] = Policies.Admin,
        ["POST /api/v1/connections/{id:guid}/key"] = Policies.Admin, ["DELETE /api/v1/connections/{id:guid}"] = Policies.Admin,
        ["GET /api/v1/users/"] = Policies.Admin, ["POST /api/v1/users/"] = Policies.Admin, ["PATCH /api/v1/users/{id:guid}"] = Policies.Admin,
        ["POST /api/v1/users/{id:guid}/password"] = Policies.Admin, ["GET /api/v1/audit"] = Policies.Admin,
        ["GET /api/v1/directory/"] = Policies.Admin, ["POST /api/v1/directory/runs/{id:guid}/approve"] = Policies.Admin,
        ["GET /api/v1/directory/runs/{id:guid}/changes"] = Policies.Admin,
    };

    [Fact]
    public async Task Every_endpoint_enforces_the_role_table()
    {
        var endpoints = _lab.App.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        Assert.Equal(Expected.Keys.Order(), endpoints.Select(Name).Order());
        using var nobody = _lab.NewBrowser();
        await nobody.RefreshAsync();
        await _admin.PostAsync<UserInfo>("/api/v1/users", new CreateUserRequest("fresh.admin", "Fresh Admin", UserRole.Admin, Lab.Password));
        using var fresh = await _lab.SignInAsync("fresh.admin");
        foreach (var e in endpoints)
        {
            var needed = Expected[Name(e)];
            Assert.Equal(needed == "anyone", e.Metadata.GetMetadata<IAllowAnonymous>() is not null);
            if (needed is "anyone" or Policies.Events) continue; // Not for people at all. See EventTests.
            var method = new HttpMethod(e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0]);
            var path = Regex.Replace(e.RoutePattern.RawText!, @"\{[^}]+\}", Guid.NewGuid().ToString());
            async Task<int> As(Browser b) { using var r = await b.SendAsync(method, path, method == HttpMethod.Get || method == HttpMethod.Delete ? null : "{}"); return (int)r.StatusCode; }
            Assert.True(401 == await As(nobody), $"{Name(e)} without sign-in");
            // Not even an administrator gets anywhere with a password that someone else knows.
            if (needed != Policies.Self) Assert.True(403 == await As(fresh), $"{Name(e)} with a first password");
            if (needed is Policies.Self or Policies.User) continue;
            Assert.True(403 == await As(_lena), $"{Name(e)} as requester");
            if (needed == Policies.Admin) Assert.True(403 == await As(_alex), $"{Name(e)} as agent");
        }
        static string Name(RouteEndpoint e) => (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods[0] ?? "ANY") + " " + e.RoutePattern.RawText;

        var refusals = (await _admin.GetAsync<Page<AuditEntry>>("/api/v1/audit?pageSize=100")).Items.Where(a => a.Action == "access.denied").ToList();
        Assert.Contains(refusals, a => a.Actor == "Lena Park" && a.TargetId == "/api/v1/users/" && a.Outcome == "denied");
    }

    [Fact]
    public async Task A_requester_cannot_find_another_persons_ticket_in_any_way()
    {
        var secret = await _lena.CreateAsync("Zebra project laptop", "Confidential zebra details");
        var id = secret.Summary.Id;
        await _alex.CommentAsync(id, "We are looking at the zebra.");

        // The same answer as for a ticket that does not exist, word for word.
        var other = await _owen.Get($"/api/v1/tickets/{id}").ShouldFailAsync(404, "not_found");
        var missing = await _owen.Get($"/api/v1/tickets/{Guid.NewGuid()}").ShouldFailAsync(404, "not_found");
        string Plain(string s) => Regex.Replace(s, "\"traceId\":\"[^\"]*\"", "");
        Assert.Equal(Plain(missing), Plain(other));
        await _owen.Get($"/api/v1/tickets/{id}/events").ShouldFailAsync(404, "not_found");
        await _owen.Post($"/api/v1/tickets/{id}/comments", new AddCommentRequest("hello", false)).ShouldFailAsync(404, "not_found");
        await _owen.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, TicketState.Resolved)).ShouldFailAsync(403, "forbidden");

        foreach (var query in new[] { "", "q=zebra", "q=" + secret.Summary.Number, "q=Lena", "state=open", "sort=subject", "assignee=none", "active=true", "priority=normal" })
        {
            var page = await _owen.ListAsync(query);
            Assert.True(page is { Total: 0, Items.Count: 0 }, query);
        }
        Assert.Equal(new TicketCounts(0, 0, 0, 0, 0, 0, 0), await _owen.GetAsync<TicketCounts>("/api/v1/tickets/counts"));
        Assert.Empty(await _owen.GetAsync<List<ActivityEntry>>("/api/v1/activity"));

        // The owner and staff do find it.
        Assert.Equal(1, (await _lena.ListAsync("q=zebra")).Total);
        Assert.Equal(1, (await _alex.ListAsync("q=Lena")).Total);
    }

    [Fact]
    public async Task Nothing_a_requester_receives_changes_when_an_internal_note_is_written()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        var second = (await _lena.CreateAsync("Second ticket")).Summary.Id;
        string[] paths = [$"/api/v1/tickets/{id}", $"/api/v1/tickets/{id}/events", "/api/v1/tickets/", "/api/v1/tickets?sort=priority", "/api/v1/tickets?sort=newest", "/api/v1/tickets?sort=subject",
            "/api/v1/tickets?active=true&state=open", "/api/v1/tickets?q=whisper", "/api/v1/tickets?q=LAB-7", "/api/v1/tickets/counts", "/api/v1/activity"];
        // Everything a requester may read has to be in this list. A new address fails here until it is added.
        foreach (var readable in Expected.Where(e => e.Value == Policies.User && e.Key.StartsWith("GET ")).Select(e => e.Key[4..].Replace("{id:guid}", id.ToString()))) Assert.Contains(readable, paths);
        async Task<string> Everything() => string.Join("\n", await Task.WhenAll(paths.Select(async p => await (await _lena.Get(p)).Content.ReadAsStringAsync(Ct))));

        var before = await Everything();
        _lab.Clock.Advance(TimeSpan.FromMinutes(5));
        var note = await _alex.CommentAsync(id, "whisper: probably user error", note: true);
        await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, DeviceReference: "LAB-7"));
        Assert.Equal(before, await Everything());

        // The ID of the note is no way in either, and gives the same answer as an unknown one.
        await _lena.Get($"/api/v1/tickets/{id}/events?before={note.Id}").ShouldFailAsync(404, "not_found");

        // Staff see both, and the ticket moves to the top for them.
        Assert.Contains((await _alex.TimelineAsync(id)).Items, e => e is { Kind: TicketEventKind.InternalNote, Internal: true, Body: "whisper: probably user error" });
        Assert.Equal(id, (await _alex.ListAsync()).Items[0].Id);
        Assert.Equal(second, (await _lena.ListAsync()).Items[0].Id);

        // Writing in the same ticket brings nothing out either.
        using var answer = await _lena.Post($"/api/v1/tickets/{id}/comments", new AddCommentRequest("Any news?", false));
        Assert.Equal(201, (int)answer.StatusCode);
        Assert.DoesNotContain("whisper", await answer.Content.ReadAsStringAsync(Ct) + await Everything());
        Assert.DoesNotContain("whisper", _lab.Logs.Text);
    }

    [Fact]
    public async Task Requesters_get_no_staff_fields_and_cannot_set_them()
    {
        var ticket = await _lena.CreateAsync();
        Assert.Null(ticket.Staff);
        Assert.Equal((TicketPriority.Normal, TicketSource.Portal, "Lena Park"), (ticket.Summary.Priority, ticket.Summary.Source, ticket.Summary.Requester.DisplayName));

        var valid = new CreateTicketRequest("Title", "Text", TicketType.Request, TicketCategory.Access);
        foreach (var bad in new[] { valid with { Priority = TicketPriority.Urgent }, valid with { RequesterId = _owen.User.Id }, valid with { AssigneeId = _alex.User.Id }, valid with { DeviceReference = "LAB-1" } })
            await _lena.Post("/api/v1/tickets", bad).ShouldFailAsync(403, "field_not_allowed");
        await _lena.Post($"/api/v1/tickets/{ticket.Summary.Id}/comments", new AddCommentRequest("pretend note", true)).ShouldFailAsync(403, "field_not_allowed");
        // Fields the server decides are not part of the contract at all.
        foreach (var extra in new[] { "\"source\":\"integration\"", "\"state\":\"resolved\"", "\"number\":1", "\"requester\":\"x\"" })
            await _lena.Post("/api/v1/tickets", $$"""{"subject":"a","description":"b","type":"incident","category":"access",{{extra}}}""").ShouldFailAsync(400, "bad_request");
        Assert.Equal(1, (await _lena.ListAsync()).Total);
    }

    [Fact]
    public async Task Tickets_go_only_to_people_who_can_work_on_them()
    {
        var id = (await _lena.CreateAsync()).Summary.Id;
        var service = await _lab.DbAsync(db => db.Users.FirstAsync(u => u.IsService, Ct));
        foreach (var bad in new[] { _owen.User.Id, service.Id, Guid.NewGuid() })
            await _alex.Patch($"/api/v1/tickets/{id}", new UpdateTicketRequest(1, AssigneeId: bad)).ShouldFailAsync(422, "assignee_invalid");
        var create = new CreateTicketRequest("Title", "Text", TicketType.Request, TicketCategory.Access);
        await _alex.Post("/api/v1/tickets", create).ShouldFailAsync(422, "requester_invalid");
        await _alex.Post("/api/v1/tickets", create with { RequesterId = service.Id }).ShouldFailAsync(422, "requester_invalid");

        var made = await _alex.PostAsync<TicketDetail>("/api/v1/tickets", create with { RequesterId = _owen.User.Id, AssigneeId = _alex.User.Id, Priority = TicketPriority.High, DeviceReference = "LAB-9" });
        Assert.Equal((TicketSource.Manual, "LAB-9"), (made.Summary.Source, made.Staff!.DeviceReference));
        Assert.Equal(1, (await _owen.ListAsync()).Total);
        Assert.Equal(["Alex Morgan", "Administrator"], (await _alex.GetAsync<List<Person>>("/api/v1/people/assignable")).Select(p => p.DisplayName).OrderDescending().Reverse().Order().Reverse());
        Assert.Equal(["Owen Reed"], (await _alex.GetAsync<List<Person>>("/api/v1/people/requesters?q=owen")).Select(p => p.DisplayName));
    }

    [Fact]
    public async Task Counts_match_the_lists_with_the_same_name()
    {
        for (var i = 0; i < 6; i++) await _lena.CreateAsync($"Ticket {i}");
        await _owen.CreateAsync("Someone else");
        var ids = (await _alex.ListAsync("sort=newest")).Items.Select(t => t.Id).ToList();
        await _alex.ChangeAsync(ids[0], v => new UpdateTicketRequest(v, TicketState.Waiting, TicketPriority.Urgent, _alex.User.Id));
        await _alex.ChangeAsync(ids[1], v => new UpdateTicketRequest(v, TicketState.Resolved, TicketPriority.Urgent, _alex.User.Id));
        await _alex.ChangeAsync(ids[2], v => new UpdateTicketRequest(v, TicketState.InProgress, AssigneeId: _alex.User.Id));
        foreach (var who in new[] { _alex, _lena, _owen, _admin })
        {
            var c = await who.GetAsync<TicketCounts>("/api/v1/tickets/counts");
            async Task<int> Total(string q) => (await who.ListAsync(q)).Total;
            Assert.Equal(c, new TicketCounts(await Total(""), await Total("active=true&assignee=me"), await Total("state=open"), await Total("active=true&assignee=none"),
                await Total("active=true&priority=urgent"), await Total("state=waiting"), await Total("state=resolved")));
        }
        Assert.Equal(new TicketCounts(7, 2, 4, 4, 1, 1, 1), await _alex.GetAsync<TicketCounts>("/api/v1/tickets/counts"));
    }

    [Fact]
    public async Task The_published_contract_is_up_to_date()
    {
        using var answer = await _admin.Get("/openapi/v1.json");
        Assert.True(answer.IsSuccessStatusCode, _lab.Logs.Text);
        using var json = JsonDocument.Parse(await answer.Content.ReadAsStringAsync(Ct));
        var actual = JsonSerializer.Serialize(json, new JsonSerializerOptions { WriteIndented = true }).ReplaceLineEndings("\n") + "\n";
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "TicketWeave.slnx"))) directory = directory.Parent;
        var file = Path.Combine(directory.FullName, "docs", "openapi.json");
        if (Environment.GetEnvironmentVariable("TW_UPDATE_OPENAPI") == "1") await File.WriteAllTextAsync(file, actual, Ct);
        Assert.True(File.Exists(file) && (await File.ReadAllTextAsync(file, Ct)).ReplaceLineEndings("\n") == actual, "docs/openapi.json is out of date. Run the tests once with TW_UPDATE_OPENAPI=1.");
    }
}
