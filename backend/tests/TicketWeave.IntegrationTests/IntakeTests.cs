using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>
/// The contract for other products, with made-up events only. SimulatedProduct stands for a remote system; nothing here
/// or in the server opens a connection to one.
/// </summary>
public sealed class IntakeTests(Postgres postgres) : IAsyncLifetime
{
    private Lab _lab = null!;
    private Browser _alex = null!;

    public async ValueTask InitializeAsync()
    {
        _lab = await Lab.StartAsync(postgres);
        _alex = await _lab.UserAsync(UserRole.Agent, "Alex Morgan");
    }

    public async ValueTask DisposeAsync()
    {
        _alex.Dispose();
        await _lab.DisposeAsync();
    }

    private static IntegrationEventV1 Alert(string eventId = "evt-1", string reference = "alert:M-42") => new(1, eventId, reference, "Storage volume above 95% capacity", "Free space remained below 5% for ten minutes.",
        TicketType.Incident, TicketPriority.Urgent, TicketCategory.Hardware, new DateTimeOffset(2026, 12, 23, 10, 0, 0, TimeSpan.Zero), "LAB-042", new Dictionary<string, string> { ["hostname"] = "LAB-042", ["check"] = "disk-space" });

    private async Task<Guid> EnableAsync(IntegrationType type) => await _lab.DbAsync(async db =>
    {
        var integration = await db.Integrations.SingleAsync(i => i.Type == type, Ct);
        integration.Enabled = true;
        await db.SaveChangesAsync(Ct);
        return integration.Id;
    });

    private Task<IntakeResult> SendAsync(Guid integration, IntegrationEventV1 e) => SendAsync(integration, JsonSerializer.Serialize(e, Json.Options));
    private async Task<IntakeResult> SendAsync(Guid integration, string payload)
    {
        await using var scope = _lab.App.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<IntegrationIntake>().AcceptAsync(integration, payload, Ct);
    }

    private async Task RefusedAsync(string code, Guid integration, string payload) => Assert.Equal(code, (await Assert.ThrowsAsync<ApiException>(() => SendAsync(integration, payload))).Code);

    [Fact]
    public async Task Everything_is_off_by_default_and_tickets_work_without_it()
    {
        var all = await _alex.GetAsync<List<IntegrationInfo>>("/api/v1/integrations");
        Assert.Equal(4, all.Count);
        Assert.All(all, i => Assert.False(i.Enabled));
        var monitor = await _lab.DbAsync(db => db.Integrations.SingleAsync(i => i.Type == IntegrationType.Monitor, Ct));
        var payload = JsonSerializer.Serialize(Alert(), Json.Options);
        await RefusedAsync("integration_disabled", monitor.Id, payload);
        await RefusedAsync("integration_disabled", Guid.NewGuid(), payload);
        Assert.Equal(0, (await _alex.ListAsync()).Total);
    }

    [Fact]
    public async Task One_ticket_per_incident_whatever_is_repeated()
    {
        var monitor = await EnableAsync(IntegrationType.Monitor);
        var first = await SendAsync(monitor, Alert());
        Assert.Equal(IntakeOutcome.Created, first.Outcome);

        // A retry, also with another order of keys, is the same event.
        Assert.Equal(first with { Outcome = IntakeOutcome.Repeated }, await SendAsync(monitor, Alert()));
        var reordered = Alert() with { Context = new Dictionary<string, string> { ["check"] = "disk-space", ["hostname"] = "LAB-042" } };
        Assert.Equal(IntakeOutcome.Repeated, (await SendAsync(monitor, reordered)).Outcome);
        await RefusedAsync("event_conflict", monitor, JsonSerializer.Serialize(Alert() with { Subject = "Something else" }, Json.Options));

        // Ten copies at the same time.
        var burst = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SendAsync(monitor, Alert("evt-2", "alert:M-43"))));
        Assert.Single(burst, r => r.Outcome == IntakeOutcome.Created);
        Assert.Single(burst.Select(r => r.TicketId).Distinct());

        // Ten different events about one new incident.
        burst = await Task.WhenAll(Enumerable.Range(0, 10).Select(i => SendAsync(monitor, Alert($"evt-3-{i}", "alert:M-44"))));
        Assert.Single(burst, r => r.Outcome == IntakeOutcome.Created);
        Assert.Equal(3, (await _alex.ListAsync()).Total);

        // The same reference from another product is another thing.
        var security = await EnableAsync(IntegrationType.Security);
        Assert.Equal(IntakeOutcome.Created, (await SendAsync(security, Alert())).Outcome);
    }

    [Fact]
    public async Task News_about_a_known_incident_never_changes_what_people_decided()
    {
        var monitor = await EnableAsync(IntegrationType.Monitor);
        var id = (await SendAsync(monitor, Alert())).TicketId;
        await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Resolved, TicketPriority.Low, _alex.User.Id));
        var before = await _alex.TicketAsync(id);

        var later = Alert("evt-2") with { ObservedAt = Alert().ObservedAt.AddHours(1), Context = new Dictionary<string, string> { ["severity"] = "critical" } };
        Assert.Equal(new IntakeResult(IntakeOutcome.Added, id), await SendAsync(monitor, later));
        await SendAsync(monitor, Alert("evt-late") with { ObservedAt = Alert().ObservedAt.AddHours(-1) });
        var after = await _alex.TicketAsync(id);
        Assert.Equal((TicketState.Resolved, TicketPriority.Low, before.Staff!.Version), (after.Summary.State, after.Summary.Priority, after.Staff!.Version));
        Assert.Equal("critical", Assert.Single(after.Staff.References).Context["severity"]); // The late one did not replace it.
        Assert.True((await _alex.TimelineAsync(id)).Items[0] is { Kind: TicketEventKind.IntegrationEvent, Internal: true, Actor: "BearFrame Monitor" });
    }

    [Fact]
    public async Task An_event_from_the_future_is_refused_so_it_cannot_block_later_news()
    {
        var monitor = await EnableAsync(IntegrationType.Monitor);
        var id = (await SendAsync(monitor, Alert())).TicketId;
        await RefusedAsync("observed_in_future", monitor, JsonSerializer.Serialize(Alert("evt-2") with { ObservedAt = _lab.Clock.GetUtcNow().AddMinutes(10) }, Json.Options));
        Assert.Equal(IntakeOutcome.Added, (await SendAsync(monitor, Alert("evt-3") with { ObservedAt = _lab.Clock.GetUtcNow().AddMinutes(1), AssetReference = "LAB-NEW" })).Outcome); // Clocks differ a little.
        Assert.Equal("LAB-NEW", Assert.Single((await _alex.TicketAsync(id)).Staff!.References).AssetReference);
    }

    [Theory]
    [InlineData(IntegrationType.Endpoint, "device:8d1f", "Device reports a full disk", "operatingSystem", "Windows 11")]
    [InlineData(IntegrationType.Monitor, "alert:M-42", "Service unavailable", "check", "http-status")]
    [InlineData(IntegrationType.Security, "finding:77", "Outdated component needs an update", "vulnerability", "CVE-0000-0000")]
    [InlineData(IntegrationType.SoftwareCenter, "request:S-17", "Request for Orbit Sketch", "application", "Orbit Sketch")]
    public async Task Each_planned_product_fits_the_contract_and_its_reference_stays_plain_text(IntegrationType type, string reference, string subject, string key, string value)
    {
        var integration = await EnableAsync(type);
        var result = await SendAsync(integration, Alert("evt-9", reference) with { Subject = subject, Context = new Dictionary<string, string> { [key] = value } });
        var ticket = await _alex.TicketAsync(result.TicketId);
        Assert.Equal((TicketSource.Integration, subject), (ticket.Summary.Source, ticket.Summary.Subject));
        var stored = Assert.Single(ticket.Staff!.References);
        Assert.Equal((reference, "LAB-042", value, type, true), (stored.Reference, stored.AssetReference, stored.Context[key], stored.Type, stored.IntegrationEnabled));

        // Resolving it, an approval for instance, is a ticket change and nothing more.
        var events = await _lab.DbAsync(db => db.IntegrationEvents.CountAsync(Ct));
        await _alex.ChangeAsync(result.TicketId, v => new UpdateTicketRequest(v, TicketState.Resolved));
        Assert.Equal(events, await _lab.DbAsync(db => db.IntegrationEvents.CountAsync(Ct)));

        // Requesters see neither the ticket nor the product.
        using var lena = await _lab.UserAsync(UserRole.Requester, "Lena Park");
        await lena.Get($"/api/v1/tickets/{result.TicketId}").ShouldFailAsync(404, "not_found");
    }

    [Fact]
    public async Task Anything_outside_the_contract_is_refused_as_a_whole()
    {
        var monitor = await EnableAsync(IntegrationType.Monitor);
        var good = Alert();
        IntegrationEventV1[] bad =
        [
            good with { EventId = "" }, good with { EventId = new string('a', 129) }, good with { ExternalReference = "https://example.test/alert" },
            good with { AssetReference = "\\\\host\\share" }, good with { Subject = "two\nlines" }, good with { Subject = new string('a', 121) }, good with { Description = " " },
            good with { Context = new Dictionary<string, string> { ["password"] = "x" } }, good with { Context = new Dictionary<string, string> { ["hostname"] = new string('a', 201) } },
        ];
        foreach (var e in bad) await RefusedAsync("event_invalid", monitor, JsonSerializer.Serialize(e, Json.Options));
        var json = JsonSerializer.Serialize(good, Json.Options);
        foreach (var text in new[] { "", "null", "[]", json[..^1] + ",\"callbackUrl\":\"https://example.test\"}", json[..^1] + ",\"integrationId\":\"x\"}", json.Replace("\"urgent\"", "0") })
            await RefusedAsync("event_invalid", monitor, text);
        await RefusedAsync("event_invalid", monitor, json.Replace("Storage", "\ud83d")); // Half a character, and not escaped.
        await RefusedAsync("too_large", monitor, json + new string(' ', IntegrationIntake.MaxBytes));
        // Another version is named as such, also if it has fields that this one does not know.
        await RefusedAsync("contract_version_unsupported", monitor, JsonSerializer.Serialize(good with { ContractVersion = 2 }, Json.Options));
        await RefusedAsync("contract_version_unsupported", monitor, "{\"contractVersion\":2,\"kind\":\"incident\"}");
        Assert.Equal(0, (await _alex.ListAsync()).Total);
        Assert.Equal(0, await _lab.DbAsync(db => db.IntegrationEvents.CountAsync(Ct)));
    }

    /// <summary>A product that can be down. Delivery is its job, so its outage never reaches the ticket server.</summary>
    private sealed class SimulatedProduct(Func<string, Task<IntakeResult>> deliver)
    {
        private readonly Queue<IntegrationEventV1> _outbox = new();
        public bool Available { get; set; } = true;
        public void Observe(IntegrationEventV1 e) => _outbox.Enqueue(e);
        public async Task<int> DeliverAsync()
        {
            if (!Available) throw new HttpRequestException("Simulated outage.");
            var sent = 0;
            for (; _outbox.TryDequeue(out var e); sent++) await deliver(JsonSerializer.Serialize(e, Json.Options));
            return sent;
        }
    }

    [Fact]
    public async Task An_outage_of_a_product_does_not_touch_local_tickets()
    {
        var monitor = await EnableAsync(IntegrationType.Monitor);
        var product = new SimulatedProduct(p => SendAsync(monitor, p)) { Available = false };
        product.Observe(Alert());
        await Assert.ThrowsAsync<HttpRequestException>(product.DeliverAsync);

        using var lena = await _lab.UserAsync(UserRole.Requester, "Lena Park");
        var id = (await lena.CreateAsync()).Summary.Id;
        await _alex.CommentAsync(id, "On it.");
        await _alex.ChangeAsync(id, v => new UpdateTicketRequest(v, TicketState.Resolved));
        Assert.Equal(1, (await _alex.ListAsync()).Total);

        product.Available = true;
        Assert.Equal(1, await product.DeliverAsync());
        Assert.Equal(2, (await _alex.ListAsync()).Total);
    }
}
