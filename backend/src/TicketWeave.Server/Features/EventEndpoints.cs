using System.Text;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.OpenApi;
using TicketWeave.Server.Data;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

/// <summary>
/// The address where another product hands in its events. The key of its connection allows this and nothing else, and the
/// answer says no more than which ticket it became.
/// </summary>
public static class EventEndpoints
{
    private static readonly UTF8Encoding Utf8 = new(false, throwOnInvalidBytes: true);

    public static void Map(RouteGroupBuilder api) => api.MapPost("/events", ReceiveAsync).WithTags("Events").RequireAuthorization(Policies.Events)
        .WithMetadata(new ForEvents(), new RequestSizeLimitAttribute(IntegrationIntake.MaxBytes))
        .AddOpenApiOperationTransformer(async (operation, context, ct) =>
        {
            // The event is read as text, because the answer to a wrong one is part of the contract. So it is described here.
            context.Document!.AddComponent(nameof(IntegrationEventV1), await context.GetOrCreateSchemaAsync(typeof(IntegrationEventV1), null, ct));
            operation.RequestBody = new OpenApiRequestBody
            {
                Required = true,
                Content = new Dictionary<string, OpenApiMediaType> { ["application/json"] = new() { Schema = new OpenApiSchemaReference(nameof(IntegrationEventV1), context.Document) } },
            };
        });

    private static async Task<EventReceipt> ReceiveAsync(HttpContext context, AppDb db, IntegrationIntake intake, CancellationToken ct)
    {
        if (!context.Request.HasJsonContentType()) throw new ApiException(415, "unsupported_media_type", "Send the event as application/json.");
        using var body = new MemoryStream();
        await context.Request.Body.CopyToAsync(body, ct);
        string payload;
        try { payload = Utf8.GetString(body.GetBuffer(), 0, (int)body.Length); }
        catch (DecoderFallbackException) { throw IntegrationIntake.Invalid(); }

        var connection = context.User.ConnectedOrNull()!;
        IntakeResult result;
        try { result = await intake.AcceptAsync(connection.Id, payload, ct, connection.KeyHash); }
        // Turned off, retired or given another key since the start of this request.
        catch (ApiException e) when (e.Code == "integration_disabled") { throw ConnectionKeys.Refused(); }
        var number = await db.Tickets.Where(t => t.Id == result.TicketId).Select(t => t.DisplayNumber).SingleAsync(ct);
        return new EventReceipt(result.Outcome, number, result.TicketId, $"/?ticket={result.TicketId}");
    }
}
