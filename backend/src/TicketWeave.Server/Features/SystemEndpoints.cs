using System.Reflection;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Features;

public static class SystemEndpoints
{
    private static readonly string Version = typeof(SystemEndpoints).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    public static void Map(WebApplication app, RouteGroupBuilder api)
    {
        app.MapGet("/health/live", () => TypedResults.Text("ok")).AllowAnonymous().WithTags("Health");
        app.MapGet("/health/ready", async (AppDb db, CancellationToken ct) =>
        {
            try { if (await db.ServerState.AnyAsync(ct)) return TypedResults.Text("ready"); }
            catch (Exception e) when (e is not OperationCanceledException) { }
            throw new ApiException(503, "not_ready", "The database is not ready.");
        }).AllowAnonymous().WithTags("Health");
        api.MapGet("/meta", async (AppDb db, CancellationToken ct) => new ServerMeta("v1", Version, await db.ServerState.Select(s => s.DemoData).SingleAsync(ct)))
            .AllowAnonymous().WithTags("Health");
        api.MapGet("/certificate", (IServiceProvider services) => services.GetService<ServerCertificate>() is { } c ? new CertificateInfo(true, c.ExpiresAt, c.RenewalFailed) : new CertificateInfo(false, null, false))
            .RequireAuthorization(Policies.Admin).WithTags("Health");
    }
}
