using System.Net;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.HostFiltering;
using Microsoft.EntityFrameworkCore;
using TicketWeave.Server.Data;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server;

public static class ServerApp
{
    public static WebApplication Build(ServerOptions options, TimeProvider? clock = null, Action<ILoggingBuilder>? logging = null, Action<DbContextOptionsBuilder>? database = null)
    {
        options.Validate();
        // The web files sit next to the program, wherever it is started from.
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        var services = builder.Services;

        // SQL text and parameters stay out of the logs.
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Update", LogLevel.None); // Its errors quote stored values.
        builder.Logging.AddFilter("Microsoft.EntityFrameworkCore.Query", LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        builder.Logging.AddFilter("Microsoft.AspNetCore.Antiforgery", LogLevel.None);
        // These can quote tokens and error texts from outside. EntraSignIn logs what is needed.
        builder.Logging.AddFilter("Microsoft.AspNetCore.Authentication.OpenIdConnect", LogLevel.None);
        builder.Logging.AddFilter("System.Net.Http.HttpClient", LogLevel.None);
        builder.Logging.AddFilter("Microsoft.AspNetCore.DataProtection", LogLevel.Error);
        logging?.Invoke(builder.Logging);

        builder.WebHost.ConfigureKestrel(kestrel =>
        {
            kestrel.AddServerHeader = false;
            kestrel.Limits.MaxRequestBodySize = 64 * 1024;
            kestrel.Listen(options.ListenOnAllInterfaces ? IPAddress.Any : IPAddress.Loopback, options.Port, listen =>
            {
                if (!options.Https) return;
                var certificate = kestrel.ApplicationServices.GetRequiredService<ServerCertificate>();
                listen.UseHttps(new TlsHandshakeCallbackOptions { OnConnection = _ => ValueTask.FromResult(certificate.ForConnection()) });
            });
        });

        services.AddSingleton(options);
        services.AddSingleton(clock ?? TimeProvider.System);
        services.AddDbContextFactory<AppDb>(o =>
        {
            o.UseNpgsql(options.ConnectionString(asOwner: false));
            database?.Invoke(o);
        });
        services.AddScoped<Audit>();
        services.AddScoped<IntegrationIntake>();
        services.AddScoped<Connector.DirectoryApply>();
        services.AddSingleton<Connector.DirectoryWorker>();
        services.AddHostedService(p => p.GetRequiredService<Connector.DirectoryWorker>());
        services.AddTicketWeaveAuth(options);
        if (options.Https)
        {
            services.AddSingleton<ServerCertificate>();
            services.AddHostedService(p => p.GetRequiredService<ServerCertificate>());
        }
        // Stops other websites from reaching this server through a domain name that points to 127.0.0.1.
        services.PostConfigure<HostFilteringOptions>(o =>
        {
            o.AllowedHosts = options.AllowedHosts.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            o.AllowEmptyHosts = false;
            o.IncludeFailureMessage = false;
        });
        services.AddExceptionHandler<ApiExceptionHandler>();
        services.AddProblemDetails(o => o.CustomizeProblemDetails = c =>
        {
            c.ProblemDetails.Extensions.TryAdd("code", ApiExceptionHandler.DefaultCode(c.ProblemDetails.Status));
            c.ProblemDetails.Instance = null;
        });
        services.AddValidation();
        services.Configure<RouteHandlerOptions>(o => o.ThrowOnBadRequest = true);
        services.ConfigureHttpJsonOptions(o => Json.Configure(o.SerializerOptions));
        services.AddRateLimiter(o => RateLimits.Configure(o, options));
        services.AddOpenApi("v1", OpenApiSetup.Configure);

        var app = builder.Build();
        app.UseSecurityHeaders(options);
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.UseDefaultFiles();
        app.UseStaticFiles();
        app.UseSameOriginOnly(); // First, so that other websites take nobody's place.
        if (options.Entra.Enabled) app.UseRateLimiter(RateLimits.Trips(options));
        app.UseRateLimiter(RateLimits.AtOnce(options)); // Before routing: this one is not about endpoints.
        app.UseRouting();
        app.UseAuthentication();
        // Before the limits: a request without a valid token must not use up the attempts of real people.
        app.UseCsrfProtection();
        app.UseRateLimiter();
        app.UseAuthorization();

        app.MapOpenApi().AllowAnonymous();
        var api = app.MapGroup("/api/v1").AddEndpointFilter(LastLook.InvokeAsync).AddEndpointFilter(TextFilter.InvokeAsync);
        SystemEndpoints.Map(app, api);
        SessionEndpoints.Map(api);
        UserEndpoints.Map(api);
        TicketEndpoints.Map(api);
        Connector.DirectoryEndpoints.Map(api);
        ConnectionEndpoints.Map(api);
        EventEndpoints.Map(api);
        EntraEndpoints.Map(app, options);
        // Without this, an unknown address would count as an endpoint without a policy and be answered with "forbidden".
        app.MapFallback("{*path}", IResult () => throw ApiException.NotFound("Address")).AllowAnonymous().ExcludeFromDescription();
        return app;
    }

    public static async Task PrepareDatabaseAsync(this WebApplication app)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDb>();
        if ((await db.Database.GetPendingMigrationsAsync()).Any()) throw new InvalidOperationException("The database is not up to date. Run the migrate command.");
        await EntraSignIn.EndSessionsOfOtherSettingsAsync(db, scope.ServiceProvider.GetRequiredService<ServerOptions>(), scope.ServiceProvider.GetRequiredService<TimeProvider>().GetUtcNow());
    }
}
