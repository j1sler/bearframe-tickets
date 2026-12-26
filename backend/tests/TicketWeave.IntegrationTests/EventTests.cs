using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>Stands for Monitor: a program with a key, without cookies and without a token for changes.</summary>
public sealed class Sender(Lab lab, string? key) : IDisposable
{
    public const string Address = "/api/v1/events";
    private readonly HttpClient _http = new(new SocketsHttpHandler { UseProxy = false, UseCookies = false, AllowAutoRedirect = false }) { BaseAddress = lab.Address };

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, HttpContent? content = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path) { Content = content };
        if (key is not null) request.Headers.TryAddWithoutValidation("Authorization", key.Contains(' ') ? key : "Bearer " + key);
        foreach (var (name, value) in headers) request.Headers.TryAddWithoutValidation(name, value);
        return _http.SendAsync(request, Ct);
    }

    public Task<HttpResponseMessage> Send(string json, string type = "application/json") => SendAsync(HttpMethod.Post, Address, new StringContent(json, new UTF8Encoding(false), type));
    public Task<HttpResponseMessage> Send(IntegrationEventV1 e) => Send(JsonSerializer.Serialize(e, Json.Options));
    public async Task<EventReceipt> HandInAsync(IntegrationEventV1 e) => await (await Send(e)).ReadAsync<EventReceipt>();
    public void Dispose() => _http.Dispose();

    /// <summary>Checks the refusal and returns the seconds after which the sender should come back.</summary>
    public static async Task<int> WaitAsync(Task<HttpResponseMessage> request, int status, string code)
    {
        var response = await request;
        await Task.FromResult(response).ShouldFailAsync(status, code);
        return (int)(response.Headers.RetryAfter?.Delta ?? TimeSpan.Zero).TotalSeconds;
    }

    public static readonly DateTimeOffset Noon = new(2026, 12, 24, 12, 0, 0, TimeSpan.Zero);

    public static IntegrationEventV1 Opened(string incident = "101") => new(1, $"incident:{incident}:opened", $"incident:{incident}", "Web shop is down", "The check http-status failed three times.",
        TicketType.Incident, TicketPriority.High, TicketCategory.Network, Noon, "LAB-WEB-01", new Dictionary<string, string> { ["hostname"] = "LAB-WEB-01", ["check"] = "http-status" });

    public static IntegrationEventV1 Resolved(string incident = "101") => Opened(incident) with
    {
        EventId = $"incident:{incident}:resolved", Subject = "Resolved: Web shop is down", Description = "The check works again. The outage lasted 12 minutes.", ObservedAt = Noon.AddMinutes(12),
    };
}

/// <summary>
/// The address for events from BearFrame Monitor, over real HTTP and with made-up outages. The rules of the intake itself
/// are in IntakeTests, those for the connections in ConnectionTests.
/// </summary>
public sealed class EventTests(Postgres postgres) : IAsyncLifetime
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

    private static Task<ConnectionKey> ConnectAsync(Browser admin, string name = "BearFrame Monitor") => admin.PostAsync<ConnectionKey>(Connections, new CreateConnectionRequest(IntegrationType.Monitor, name));
    private static string Plain(string answer) => Regex.Replace(answer, "\"traceId\":\"[^\"]*\"", "");

    [Fact]
    public async Task Without_a_connection_the_address_does_not_exist()
    {
        // The same answer as for any other unknown address, whatever comes along.
        var unknown = Plain(await _admin.Post("/api/v1/nothing-here", "{}").ShouldFailAsync(404, "not_found"));
        foreach (var key in new[] { null, "nonsense", ConnectionKeys.Create(Guid.NewGuid()).Key })
        {
            using var monitor = new Sender(_lab, key);
            Assert.Equal(unknown, Plain(await monitor.Send(Sender.Opened()).ShouldFailAsync(404, "not_found")));
        }
        Assert.Equal(unknown, Plain(await _admin.Post(Sender.Address, Sender.Opened()).ShouldFailAsync(404, "not_found")));
        Assert.All(await _alex.GetAsync<List<IntegrationInfo>>("/api/v1/integrations"), i => Assert.True(i is { Enabled: false, Configured: false, LimitReachedAt: null }));
        Assert.Empty(await _admin.GetAsync<List<ConnectionDetail>>(Connections));
        Assert.False(await _lab.DbAsync(db => db.AuditEvents.AnyAsync(e => e.Action == "event.receive", Ct)));

        // And again after the last one is gone.
        var made = await ConnectAsync(_admin);
        using var late = new Sender(_lab, made.Key);
        await late.HandInAsync(Sender.Opened());
        (await _admin.SendAsync(HttpMethod.Delete, $"{Connections}/{made.Connection.Id}?version=1")).EnsureSuccessStatusCode();
        Assert.Equal(unknown, Plain(await late.Send(Sender.Resolved()).ShouldFailAsync(404, "not_found")));
    }

    [Fact]
    public async Task An_outage_becomes_one_ticket_and_its_end_an_internal_note()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin, "Monitor on this PC")).Key);
        using var response = await monitor.Send(Sender.Opened());
        Assert.False(response.Headers.Contains("Set-Cookie"));
        var receipt = await response.ReadAsync<EventReceipt>();
        // Exactly this and nothing else about the ticket.
        Assert.Equal($$"""{"outcome":"created","ticketNumber":"TK-1001","ticketId":"{{receipt.TicketId}}","ticketPath":"/?ticket={{receipt.TicketId}}"}""", await response.Content.ReadAsStringAsync(Ct));

        Assert.Equal(receipt with { Outcome = IntakeOutcome.Added }, await monitor.HandInAsync(Sender.Resolved()));
        Assert.Equal(receipt with { Outcome = IntakeOutcome.Repeated }, await monitor.HandInAsync(Sender.Opened()));
        Assert.Equal(receipt with { Outcome = IntakeOutcome.Repeated }, await monitor.HandInAsync(Sender.Resolved()));

        // Still open. A person closes it.
        var ticket = Assert.Single((await _alex.ListAsync()).Items);
        Assert.Equal((receipt.TicketId, "TK-1001", TicketState.Open, TicketPriority.High, TicketSource.Integration, "Monitor on this PC"),
            (ticket.Id, ticket.Number, ticket.State, ticket.Priority, ticket.Source, ticket.Requester.DisplayName));
        var reference = Assert.Single((await _alex.TicketAsync(ticket.Id)).Staff!.References);
        Assert.Equal(("Monitor on this PC", "incident:101", "LAB-WEB-01", Sender.Noon.AddMinutes(12)), (reference.Integration, reference.Reference, reference.AssetReference, reference.LastObservedAt));
        var entries = (await _alex.TimelineAsync(ticket.Id)).Items;
        Assert.Equal([TicketEventKind.IntegrationEvent, TicketEventKind.Created], entries.Select(e => e.Kind));
        Assert.True(entries[0] is { Internal: true, Actor: "Monitor on this PC" });
        Assert.Equal("Resolved: Web shop is down (observed 2026-12-24 12:12 UTC)\nThe check works again. The outage lasted 12 minutes.", entries[0].Body);
    }

    [Fact]
    public async Task Every_wrong_key_gets_the_same_answer_and_the_log_says_why()
    {
        var made = await ConnectAsync(_admin);
        var off = await ConnectAsync(_admin, "Turned off");
        await _admin.PatchAsync<ConnectionDetail>($"{Connections}/{off.Connection.Id}", new UpdateConnectionRequest(1, false));
        var gone = await ConnectAsync(_admin, "Retired");
        (await _admin.SendAsync(HttpMethod.Delete, $"{Connections}/{gone.Connection.Id}?version=1")).EnsureSuccessStatusCode();
        var renewed = await ConnectAsync(_admin, "Renewed");
        var second = await _admin.PostAsync<ConnectionKey>($"{Connections}/{renewed.Connection.Id}/key", new NewKeyRequest(1));

        var wrong = made.Key[..^1] + (made.Key[^1] == 'A' ? 'B' : 'A');
        var answers = new List<string>();
        foreach (var key in new[]
        {
            null, "", "nonsense", wrong, made.Key + "A", made.Key[..^1], made.Key + "%20", "Basic " + made.Key, $"Bearer {made.Key}, Bearer {made.Key}", // Not the key.
            off.Key, gone.Key, renewed.Key, ConnectionKeys.Create(Guid.NewGuid()).Key, // Not any more, or never.
        })
        {
            using var monitor = new Sender(_lab, key);
            using var response = await monitor.Send(Sender.Opened());
            Assert.False(response.Headers.Contains("Set-Cookie"));
            answers.Add(Plain(await Task.FromResult(response).ShouldFailAsync(401, "key_invalid")));
        }
        // People are nobody here, whatever their role is.
        answers.Add(Plain(await _admin.Post(Sender.Address, Sender.Opened()).ShouldFailAsync(401, "key_invalid")));
        answers.Add(Plain(await _alex.Post(Sender.Address, Sender.Opened()).ShouldFailAsync(401, "key_invalid")));
        Assert.Single(answers.Distinct());
        Assert.Equal(0, (await _alex.ListAsync()).Total);

        var log = (await _admin.GetAsync<Page<AuditEntry>>("/api/v1/audit?pageSize=100")).Items.Where(a => a.Action == "event.receive").ToList();
        Assert.Equal(answers.Count, log.Count);
        Assert.All(log, a => Assert.Equal("denied", a.Outcome));
        Assert.Contains(log, a => a.Actor == "Turned off" && a.Details["reason"] == "disabled");
        Assert.Contains(log, a => a.Actor == "Renewed" && a.Details["reason"] == "key");
        Assert.Contains(log, a => a.Actor == "unknown" && a.TargetId is null && a.Details["reason"] == "unknown");

        // The right ones still work, and the name of the scheme may be written in any case.
        using var good = new Sender(_lab, "bearer " + made.Key);
        await good.HandInAsync(Sender.Opened());
        using var newer = new Sender(_lab, second.Key);
        await newer.HandInAsync(Sender.Opened());
    }

    [Fact]
    public async Task A_key_opens_nothing_but_the_one_address()
    {
        var made = await ConnectAsync(_admin);
        using var monitor = new Sender(_lab, made.Key);
        var id = (await monitor.HandInAsync(Sender.Opened())).TicketId;
        foreach (var path in new[] { "tickets", $"tickets/{id}", $"tickets/{id}/events", "tickets/counts", "activity", "integrations", "connections", "users", "audit", "people/requesters" })
            await monitor.SendAsync(HttpMethod.Get, "/api/v1/" + path).ShouldFailAsync(401, "unauthenticated");
        await monitor.SendAsync(HttpMethod.Get, Sender.Address).ShouldFailAsync(404, "not_found"); // There is nothing to read.
        Assert.Null((await (await monitor.SendAsync(HttpMethod.Get, "/api/v1/session")).ReadAsync<SessionInfo>()).User);

        // Not even with a token for changes, which everyone can get.
        using var visitor = _lab.NewBrowser();
        await visitor.RefreshAsync();
        (string, string) key = ("Authorization", "Bearer " + made.Key);
        await visitor.SendAsync(HttpMethod.Post, $"/api/v1/tickets/{id}/comments", new AddCommentRequest("x", false), key).ShouldFailAsync(401, "unauthenticated");
        await visitor.SendAsync(HttpMethod.Patch, $"{Connections}/{made.Connection.Id}", new UpdateConnectionRequest(1, true), key).ShouldFailAsync(401, "unauthenticated");
        // Together with the cookie of a requester, that person's rights decide elsewhere, and the key here.
        using var lena = await _lab.UserAsync(UserRole.Requester, "Lena Park");
        await lena.SendAsync(HttpMethod.Get, Connections, null, key).ShouldFailAsync(403, "forbidden");
        await lena.SendAsync(HttpMethod.Get, $"/api/v1/tickets/{id}", null, key).ShouldFailAsync(404, "not_found");
        Assert.Equal(IntakeOutcome.Repeated, (await (await lena.SendAsync(HttpMethod.Post, Sender.Address, Sender.Opened(), key)).ReadAsync<EventReceipt>()).Outcome);
    }

    [Fact]
    public async Task Other_websites_cannot_use_the_address()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        HttpContent Event() => new StringContent(JsonSerializer.Serialize(Sender.Opened(), Json.Options), new UTF8Encoding(false), "application/json");
        (string, string) origin = ("Origin", "http://127.0.0.1:9999");
        foreach (var site in new[] { "cross-site", "same-site" })
            await monitor.SendAsync(HttpMethod.Post, Sender.Address, Event(), origin, ("Sec-Fetch-Site", site)).ShouldFailAsync(403, "cross_origin");
        // The question that browsers ask first gets no permission, and the answer to a program allows no website to read it.
        using var question = await monitor.SendAsync(HttpMethod.Options, Sender.Address, null, origin, ("Access-Control-Request-Method", "POST"), ("Access-Control-Request-Headers", "authorization"));
        Assert.False(question.IsSuccessStatusCode);
        using var answer = await monitor.SendAsync(HttpMethod.Post, Sender.Address, Event(), origin);
        Assert.True(answer.IsSuccessStatusCode);
        foreach (var r in new[] { question, answer }) Assert.DoesNotContain(r.Headers, h => h.Key.StartsWith("Access-Control", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Trying_keys_is_limited_like_the_sign_in()
    {
        await using var strict = await Lab.StartAsync(postgres, o => (o.SignInsPerMinute, o.SignInsPerMinuteTotal, o.WritesPerMinute) = (3, 5, 20));
        using var admin = await strict.AdminAsync();
        var (one, two) = (await ConnectAsync(admin, "One"), await ConnectAsync(admin, "Two"));
        using Sender good = new(strict, one.Key), other = new(strict, two.Key), wrong = new(strict, one.Key[..^4] + "AAAA"), nobody = new(strict, null);

        // Right ones are not counted.
        for (var i = 0; i < 5; i++) await good.HandInAsync(Sender.Opened(i.ToString()));
        for (var i = 0; i < 3; i++) await wrong.Send(Sender.Opened()).ShouldFailAsync(401, "key_invalid");
        Assert.InRange(await Sender.WaitAsync(wrong.Send(Sender.Opened()), 429, "rate_limited"), 1, 60);
        // Now the right one gets no further either. Otherwise the answer would show when it was found. Other connections go on.
        Assert.InRange(await Sender.WaitAsync(good.Send(Sender.Opened()), 429, "rate_limited"), 1, 60);
        await other.HandInAsync(Sender.Opened());
        // All of them together, whatever connection they name.
        for (var i = 0; i < 2; i++) await nobody.Send(Sender.Opened()).ShouldFailAsync(401, "key_invalid");
        Assert.InRange(await Sender.WaitAsync(nobody.Send(Sender.Opened()), 429, "rate_limited"), 1, 60);
        await other.Send(Sender.Opened("2")).ShouldFailAsync(429, "rate_limited");
        Assert.Equal(5, await strict.DbAsync(db => db.AuditEvents.CountAsync(e => e.Action == "event.receive", Ct))); // So the log does not fill up either.

        // A program that keeps trying does not take away the sign-ins of people.
        for (var i = 0; i < 25; i++) (await nobody.Send(Sender.Opened())).Dispose();
        using var again = await strict.AdminAsync();
    }

    [Fact]
    public async Task One_connection_cannot_use_up_the_requests_of_another()
    {
        await using var strict = await Lab.StartAsync(postgres, o => o.WritesPerMinute = 6);
        using var admin = await strict.AdminAsync();
        using Sender busy = new(strict, (await ConnectAsync(admin, "Busy")).Key), calm = new(strict, (await ConnectAsync(admin, "Calm")).Key);
        for (var i = 0; i < 6; i++) await busy.HandInAsync(Sender.Opened());
        Assert.InRange(await Sender.WaitAsync(busy.Send(Sender.Opened()), 429, "rate_limited"), 1, 60);
        await calm.HandInAsync(Sender.Opened());
    }

    [Fact]
    public async Task Whatever_does_not_fit_is_refused_as_a_whole_with_its_own_reason()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        var json = JsonSerializer.Serialize(Sender.Opened(), Json.Options);
        await monitor.Send(json, "text/plain").ShouldFailAsync(415, "unsupported_media_type");
        await monitor.SendAsync(HttpMethod.Post, Sender.Address).ShouldFailAsync(415, "unsupported_media_type");
        await monitor.Send(json + new string(' ', IntegrationIntake.MaxBytes)).ShouldFailAsync(413, "too_large");
        Assert.Contains("contractVersion 1 only", await monitor.Send("{\"contractVersion\":2,\"somethingNew\":true}").ShouldFailAsync(400, "contract_version_unsupported"));
        // Among them half a character and NUL, which the database could not store.
        foreach (var bad in new[]
        {
            "", "null", "[]", "{", json.Replace("Web shop", "\\ud83d"), json.Replace("Web shop", "\\u0000"), json.Replace("\"contractVersion\":1,", ""),
            json.Replace("\"contractVersion\":1", "\"contractVersion\":1,\"contractVersion\":1"), json.Replace("\"contractVersion\":1", "\"contractVersion\":\"1\""),
        })
        {
            Assert.NotEqual(json, bad);
            await monitor.Send(bad).ShouldFailAsync(400, "event_invalid");
        }
        // Text in another encoding would arrive damaged. Then the bytes of half a character, and of the mark that some programs put in front of UTF-8.
        foreach (var bytes in new[] { json.Replace("shop", "café"), json.Replace("shop", "\xED\xA0\xBD"), "\xEF\xBB\xBF" + json })
        {
            var latin = new ByteArrayContent(Encoding.Latin1.GetBytes(bytes)) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } };
            await monitor.SendAsync(HttpMethod.Post, Sender.Address, latin).ShouldFailAsync(400, "event_invalid");
        }
        Assert.Equal(0, (await _alex.ListAsync()).Total);
        Assert.Equal(0, await _lab.DbAsync(db => db.IntegrationEvents.CountAsync(Ct)));
        Assert.DoesNotContain("Web shop", _lab.Logs.Text);
    }

    /// <summary>The example of the contract, word for word.</summary>
    private const string Example = """
        {
          "contractVersion": 1,
          "eventId": "monitor-7f3a:incident:101:opened",
          "externalReference": "monitor-7f3a:incident:101",
          "subject": "Web shop is down",
          "description": "The check http-status failed three times.",
          "type": "incident",
          "priority": "high",
          "category": "network",
          "observedAt": "2026-12-24T12:00:00Z",
          "assetReference": "LAB-WEB-01",
          "context": { "hostname": "LAB-WEB-01", "check": "http-status" }
        }
        """;

    [Fact]
    public async Task The_example_of_the_contract_gets_through_as_it_is()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        var receipt = await (await monitor.Send(Example)).ReadAsync<EventReceipt>();
        Assert.Equal(IntakeOutcome.Created, receipt.Outcome);
        var ticket = await _alex.TicketAsync(receipt.TicketId);
        Assert.Equal(("Web shop is down", "The check http-status failed three times.", TicketType.Incident, TicketPriority.High, TicketCategory.Network),
            (ticket.Summary.Subject, ticket.Description, ticket.Summary.Type, ticket.Summary.Priority, ticket.Summary.Category));
        var reference = Assert.Single(ticket.Staff!.References);
        Assert.Equal(("monitor-7f3a:incident:101", "LAB-WEB-01", "http-status", Sender.Noon), (reference.Reference, reference.AssetReference, reference.Context["check"], reference.LastObservedAt));
        // The same moment in another time zone is the same event. Line breaks, tabs and characters of two places are fine in a description.
        Assert.Equal(IntakeOutcome.Repeated, (await (await monitor.Send(Example.Replace("12:00:00Z", "13:30:00.000+01:30"))).ReadAsync<EventReceipt>()).Outcome);
        var second = Example.Replace(":101", ":102").Replace("failed three", "failed\\r\\n\\tthree \\ud83d\\ude00");
        Assert.Equal("The check http-status failed\n\tthree \U0001F600 times.", (await _alex.TicketAsync((await (await monitor.Send(second)).ReadAsync<EventReceipt>()).TicketId)).Description);
    }

    /// <summary>Sends the example once for each change and names every answer that is not the expected refusal.</summary>
    private async Task RefusedAsync(string old, params string[] changes)
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        var wrong = new List<string>();
        foreach (var change in changes)
        {
            var json = Example.Replace(old, change);
            Assert.NotEqual(Example, json);
            using var answer = await monitor.Send(json);
            if ((int)answer.StatusCode != 400 || !(await answer.Content.ReadAsStringAsync(Ct)).Contains("\"event_invalid\"")) wrong.Add($"{(int)answer.StatusCode} for {change}");
        }
        Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        Assert.Equal(0, (await _alex.ListAsync()).Total);
    }

    [Theory]
    [InlineData("\"incident\"", "\"incident,request\"", "\"incident, request\"", "\"incident,incident\"", "\"Incident\"", "\"INCIDENT\"", "\" incident\"", "\"incident \"", "\"0\"", "\"\"", "0", "null")]
    [InlineData("\"high\"", "\"high, low\"", "\"High\"", "\"1\"", "1", "\"critical\"", "\"\\ud83d\"")]
    [InlineData("\"network\"", "\"network, software\"", "\"software, workplace\"", "\"Network\"", "\"0\"")]
    public Task Only_one_exact_name_counts(string old, params string[] changes) => RefusedAsync(old, changes);

    [Fact]
    public Task A_time_without_a_time_zone_is_refused() =>
        RefusedAsync("2026-12-24T12:00:00Z", "2026-12-24T12:00:00", "2026-12-24T12:00:00.5", "2026-12-24T12:00", "2026-12-24", "\\ud83d");

    [Theory]
    [InlineData("\"subject\": \"", "Web shop is down")]
    [InlineData("\"description\": \"", "The check http-status failed three times.")]
    [InlineData("\"check\": \"", "http-status")]
    public Task Control_characters_and_half_characters_are_refused(string field, string text) => RefusedAsync(field + text, [..
        from c in new[] { "\\u000b", "\\f", "\\u001b", "\\u0085", "\\u2028", "\\u2029", "\u2028", "\\ud83d", "\\ude00", "\\ude00\\ud83d" }
        from changed in new[] { c + text, text.Insert(4, c), text + c } // Cleaning would cut some of them off at the ends.
        select field + changed]);

    [Fact]
    public Task A_field_in_other_letters_is_unknown() => RefusedAsync("\"subject\"", "\"SUBJECT\"", "\"Subject\"", "\"subject\": \"x\", \"SUBJECT\"");

    [Fact]
    public async Task Long_and_hostile_text_stays_text()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        const string hostile = "'; DROP TABLE tickets; -- <script>alert(1)</script> {0} %s";
        var id = (await monitor.HandInAsync(Sender.Opened() with { Subject = hostile, Description = hostile + "\nhttps://example.test/" })).TicketId;
        var ticket = await _alex.TicketAsync(id);
        Assert.Equal((hostile, hostile + "\nhttps://example.test/"), (ticket.Summary.Subject, ticket.Description));

        // Title and text together are longer than one entry may be. Characters that take two places are where it is cut.
        foreach (var shift in new[] { "", "x" })
        {
            var text = shift + new string('y', 9_830) + string.Concat(Enumerable.Repeat("\U0001F600", 80));
            await monitor.HandInAsync(Sender.Resolved() with { EventId = "long" + shift, Subject = new string('s', 120), Description = text });
            var body = (await _alex.TimelineAsync(id)).Items[0].Body!;
            Assert.InRange(body.Length, TicketRules.TextLength - 1, TicketRules.TextLength);
            Assert.EndsWith("\U0001F600…", body);
        }
    }

    [Fact]
    public async Task The_end_may_come_first_or_late_and_people_may_have_closed_the_ticket()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        // Wrong order: still one ticket, and the entry says that it is about something earlier.
        var first = await monitor.HandInAsync(Sender.Resolved());
        Assert.Equal(first with { Outcome = IntakeOutcome.Added }, await monitor.HandInAsync(Sender.Opened()));
        Assert.StartsWith("Web shop is down (arrived late, observed 2026-12-24 12:00 UTC)\n", (await _alex.TimelineAsync(first.TicketId)).Items[0].Body);
        Assert.Equal(Sender.Noon.AddMinutes(12), Assert.Single((await _alex.TicketAsync(first.TicketId)).Staff!.References).LastObservedAt);

        // Closed by a person, and then the end arrives after two days.
        var id = (await monitor.HandInAsync(Sender.Opened("102"))).TicketId;
        await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Resolved));
        _lab.Clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(IntakeOutcome.Added, (await monitor.HandInAsync(Sender.Resolved("102"))).Outcome);
        using var mira = await _lab.UserAsync(UserRole.Agent, "Mira Chen");
        Assert.Equal(TicketState.Resolved, (await mira.TicketAsync(id)).Summary.State);
        Assert.StartsWith("Resolved: Web shop is down (observed 2026-12-24 12:12 UTC)\n", (await mira.TimelineAsync(id)).Items[0].Body);
        Assert.Equal(2, (await mira.ListAsync()).Total);
    }

    [Fact]
    public async Task Many_events_at_once_make_one_ticket_for_each_incident()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        var same = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => monitor.HandInAsync(Sender.Opened())));
        Assert.Single(same, r => r.Outcome == IntakeOutcome.Created);
        Assert.Equal(9, same.Count(r => r.Outcome == IntakeOutcome.Repeated));
        var pair = await Task.WhenAll(monitor.HandInAsync(Sender.Opened("102")), monitor.HandInAsync(Sender.Resolved("102")));
        Assert.Single(pair.Select(r => r.TicketId).Distinct());
        Assert.Equal([IntakeOutcome.Created, IntakeOutcome.Added], pair.Select(r => r.Outcome).Order());
        Assert.Equal(2, (await _alex.ListAsync()).Total);

        // The same ID with other content is a mistake of the sender. Nothing of it counts.
        await monitor.Send(Sender.Opened() with { Description = "Something else" }).ShouldFailAsync(409, "event_conflict");
        Assert.Single((await _alex.TimelineAsync(same[0].TicketId)).Items);
    }

    [Fact]
    public async Task A_failure_while_writing_leaves_nothing_behind_and_the_event_can_come_again()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        _lab.Gate.FailWhen("INSERT INTO integration_events");
        await monitor.Send(Sender.Opened()).ShouldFailAsync(500, "internal_error");
        _lab.Gate.FailWhen(null);
        Assert.Equal(0, (await _alex.ListAsync()).Total);
        Assert.Equal(IntakeOutcome.Created, (await monitor.HandInAsync(Sender.Opened())).Outcome);
    }

    [Fact]
    public async Task An_event_from_the_future_can_come_again_when_its_time_has_come()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        // As if the clock of this server was 20 minutes behind, for example after the PC was asleep.
        var early = Sender.Opened() with { ObservedAt = _lab.Clock.GetUtcNow().AddMinutes(20) };
        Assert.InRange(await Sender.WaitAsync(monitor.Send(early), 422, "observed_in_future"), 14 * 60, 15 * 60);
        Assert.Equal(3600, await Sender.WaitAsync(monitor.Send(Sender.Opened() with { ObservedAt = DateTimeOffset.MaxValue }), 422, "observed_in_future")); // Once an hour at the least.
        _lab.Clock.Advance(TimeSpan.FromMinutes(16));
        Assert.Equal(IntakeOutcome.Created, (await monitor.HandInAsync(early)).Outcome);
    }

    [Fact]
    public async Task A_flood_has_to_wait_and_nothing_is_lost()
    {
        await using var lab = await Lab.StartAsync(postgres, o => o.ConnectionTicketsPerHour = 3);
        using var admin = await lab.AdminAsync();
        using var alex = await lab.UserAsync(UserRole.Agent, "Alex Morgan");
        using Sender monitor = new(lab, (await ConnectAsync(admin, "Monitor A")).Key), other = new(lab, (await ConnectAsync(admin, "Monitor B")).Key);

        // Ten new incidents at the same moment: exactly three get in.
        var burst = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => monitor.Send(Sender.Opened(i.ToString()))));
        Assert.Equal(3, burst.Count(r => r.IsSuccessStatusCode));
        Assert.All(burst.Where(r => !r.IsSuccessStatusCode), r => Assert.Equal(429, (int)r.StatusCode));
        var (known, waiting) = (Array.FindIndex(burst, r => r.IsSuccessStatusCode).ToString(), Array.FindIndex(burst, r => !r.IsSuccessStatusCode).ToString());
        Assert.InRange(await Sender.WaitAsync(monitor.Send(Sender.Opened(waiting)), 429, "ticket_limit"), 3500, 3600);
        Assert.Equal(3, (await alex.ListAsync()).Total);
        // Everyone on the staff can see it, and the log has it once and not eight times.
        var shown = (await alex.GetAsync<List<IntegrationInfo>>("/api/v1/integrations")).Single(i => i.Name == "Monitor A");
        Assert.InRange(shown.LimitReachedAt!.Value, lab.Clock.GetUtcNow().AddMinutes(-1), lab.Clock.GetUtcNow());
        Assert.Equal(1, await lab.DbAsync(db => db.AuditEvents.CountAsync(e => e.Action == "connection.limit" && e.Actor == "Monitor A", Ct)));

        // News about known incidents still gets through, and another connection has its own count.
        Assert.Equal(IntakeOutcome.Added, (await monitor.HandInAsync(Sender.Resolved(known))).Outcome);
        Assert.Equal(IntakeOutcome.Repeated, (await monitor.HandInAsync(Sender.Opened(known))).Outcome);
        Assert.Equal(IntakeOutcome.Created, (await other.HandInAsync(Sender.Opened())).Outcome);

        // The same event an hour later. Nothing about it was kept, so it is not a repetition.
        lab.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(IntakeOutcome.Created, (await monitor.HandInAsync(Sender.Opened(waiting))).Outcome);
    }

    [Fact]
    public async Task A_flood_that_goes_on_is_in_the_log_once_an_hour()
    {
        _lab.Options.ConnectionTicketsPerHour = 1;
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        var refused = 0;
        for (var i = 0; i < 25; i++) // Every 12 minutes, from 0:00 to 4:48.
        {
            if (i > 0) _lab.Clock.Advance(TimeSpan.FromMinutes(12));
            foreach (var letter in "ab")
            {
                using var answer = await monitor.Send(Sender.Opened($"{i}{letter}"));
                if ((int)answer.StatusCode == 429) refused++;
            }
        }
        Assert.Equal(45, refused); // One gets in every hour.
        Assert.Equal(5, await _lab.DbAsync(db => db.AuditEvents.CountAsync(e => e.Action == "connection.limit" && e.Outcome == "denied", Ct)));
        // The page shows the last time, which is later than the last entry.
        Assert.InRange((await _admin.GetAsync<List<ConnectionDetail>>(Connections)).Single().LimitReachedAt!.Value, _lab.Clock.GetUtcNow().AddMinutes(-1), _lab.Clock.GetUtcNow());
    }

    [Fact]
    public async Task One_ticket_gets_only_so_many_notes_an_hour()
    {
        _lab.Options.ConnectionNotesPerHour = 3;
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        var id = (await monitor.HandInAsync(Sender.Opened())).TicketId;
        await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Resolved)); // Closed ones are no exception.
        IntegrationEventV1 Note(int i) => Sender.Resolved() with { EventId = $"note-{i}", AssetReference = $"LAB-{i}", ObservedAt = Sender.Noon.AddMinutes(i) };

        // Ten at the same moment: exactly three get in, and nothing of the others is kept.
        var burst = await Task.WhenAll(Enumerable.Range(1, 10).Select(i => monitor.Send(Note(i))));
        Assert.Equal(3, burst.Count(r => r.IsSuccessStatusCode));
        var (known, waiting) = (Array.FindIndex(burst, r => r.IsSuccessStatusCode) + 1, Array.FindIndex(burst, r => !r.IsSuccessStatusCode) + 1);
        foreach (var i in new[] { waiting, 99 }) Assert.InRange(await Sender.WaitAsync(monitor.Send(Note(i)), 429, "note_limit"), 3500, 3600);
        Assert.Equal(3, (await _alex.TimelineAsync(id)).Items.Count(e => e.Kind == TicketEventKind.IntegrationEvent));
        Assert.Equal(4, await _lab.DbAsync(db => db.IntegrationEvents.CountAsync(Ct)));
        Assert.NotEqual("LAB-99", Assert.Single((await _alex.TicketAsync(id)).Staff!.References).AssetReference);

        // Everything else goes on: a repetition, another outage and its end.
        Assert.Equal(IntakeOutcome.Repeated, (await monitor.HandInAsync(Note(known))).Outcome);
        Assert.Equal(IntakeOutcome.Created, (await monitor.HandInAsync(Sender.Opened("102"))).Outcome);
        Assert.Equal(IntakeOutcome.Added, (await monitor.HandInAsync(Sender.Resolved("102"))).Outcome);

        // The same event an hour later.
        _lab.Clock.Advance(TimeSpan.FromMinutes(61));
        Assert.Equal(IntakeOutcome.Added, (await monitor.HandInAsync(Note(waiting))).Outcome);
    }

    [Fact]
    public async Task An_event_that_had_to_wait_counts_from_when_it_is_written()
    {
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        using var late = await _lab.Gate.HoldAsync("FROM integrations WHERE id", () => monitor.Send(Sender.Opened()), () =>
        {
            _lab.Clock.Advance(TimeSpan.FromMinutes(10));
            return Task.CompletedTask;
        });
        late.EnsureSuccessStatusCode();
        // Otherwise the limit would forget it too early.
        Assert.InRange(Assert.Single((await _alex.ListAsync()).Items).CreatedAt, _lab.Clock.GetUtcNow().AddMinutes(-1), _lab.Clock.GetUtcNow());
    }

    [Fact]
    public async Task A_restart_changes_neither_the_key_nor_the_count()
    {
        _lab.Options.ConnectionTicketsPerHour = 1;
        var made = await ConnectAsync(_admin);
        using (var monitor = new Sender(_lab, made.Key)) await monitor.HandInAsync(Sender.Opened("1"));
        _lab = await _lab.RestartAsync();
        using var later = new Sender(_lab, made.Key);
        Assert.Equal(IntakeOutcome.Repeated, (await later.HandInAsync(Sender.Opened("1"))).Outcome);
        await later.Send(Sender.Opened("2")).ShouldFailAsync(429, "ticket_limit");
    }

    [Fact]
    public async Task A_clock_that_was_set_back_does_not_lock_a_connection_out()
    {
        _lab.Options.ConnectionTicketsPerHour = 1;
        using var monitor = new Sender(_lab, (await ConnectAsync(_admin)).Key);
        _lab.Clock.Advance(TimeSpan.FromDays(3));
        await monitor.HandInAsync(Sender.Opened("1"));
        Assert.InRange(await Sender.WaitAsync(monitor.Send(Sender.Opened("2")), 429, "ticket_limit"), 3500, 3600);
        _lab.Clock.Advance(TimeSpan.FromDays(-3));
        await monitor.HandInAsync(Sender.Opened("2"));
    }
}
