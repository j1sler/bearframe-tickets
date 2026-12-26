using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Testcontainers.PostgreSql;
using TicketWeave.IntegrationTests;
using TicketWeave.Server;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;

[assembly: AssemblyFixture(typeof(Postgres))]

namespace TicketWeave.IntegrationTests;

/// <summary>One throwaway PostgreSQL container and one set of generated lab files for the whole run.</summary>
public sealed class Postgres : IAsyncLifetime
{
    private PostgreSqlContainer? _container;
    public string LabDirectory { get; } = Path.Combine(Path.GetTempPath(), "ticketweave-tests-" + Guid.NewGuid().ToString("N"));
    public string AdminPassword { get; private set; } = "";
    public int Port { get; private set; }

    public async ValueTask InitializeAsync()
    {
        var files = new LabFiles(LabDirectory);
        AdminPassword = LabBootstrap.Run(files);
        LabBootstrap.PrepareDirectory(files);
        _container = new PostgreSqlBuilder("postgres:17-alpine").WithUsername(ServerOptions.OwnerRole).WithPassword(ServerOptions.ReadPassword(files.OwnerPassword))
            .WithDatabase("postgres").WithEnvironment("POSTGRES_HOST_AUTH_METHOD", "scram-sha-256").Build();
        await _container.StartAsync();
        Port = _container.GetMappedPublicPort(5432);
    }

    public async ValueTask DisposeAsync()
    {
        if (_container is not null) await _container.DisposeAsync();
        if (Directory.Exists(LabDirectory)) Directory.Delete(LabDirectory, recursive: true);
    }
}

public sealed class TestClock : TimeProvider
{
    private TimeSpan _offset;
    public void Advance(TimeSpan by) => _offset += by;
    public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + _offset;
}

/// <summary>The real server on a real socket with its own database. Only the clock is replaced.</summary>
public sealed class Lab : IAsyncDisposable
{
    public const string Password = "synthetic-test-password";
    public required WebApplication App { get; init; }
    public required ServerOptions Options { get; init; }
    public required Postgres Postgres { get; init; }
    public required TestClock Clock { get; init; }
    public required LogCapture Logs { get; init; }
    public required Gate Gate { get; init; }
    public Uri Address { get; private set; } = null!;

    public static ServerOptions NewOptions(Postgres postgres) => new()
    {
        LabDirectory = postgres.LabDirectory, KeyDirectory = Path.Combine(postgres.LabDirectory, "keys-" + Guid.NewGuid().ToString("N")), DbPort = postgres.Port,
        Database = "t_" + Guid.NewGuid().ToString("N"), Port = 0, SignInsPerMinute = 100_000, SignInsPerMinuteTotal = 100_000, RequestsPerMinute = 100_000, WritesPerMinute = 100_000,
        DirectoryPollSeconds = 86_400, // Tests do the steps themselves.
        DirectoryEnabled = true, // As with the overlay of the connector.
        EventsFromThisPc = true, // As with compose.override.yaml. Off for everyone who does not say so.
    };

    public static async Task<Lab> StartAsync(Postgres postgres, Action<ServerOptions>? configure = null)
    {
        var options = NewOptions(postgres);
        configure?.Invoke(options);
        var clock = new TestClock();
        await Migrator.RunAsync(options, clock);
        return await StartServerAsync(postgres, options, clock);
    }

    public static async Task<Lab> StartServerAsync(Postgres postgres, ServerOptions options, TestClock clock)
    {
        var logs = new LogCapture();
        var gate = new Gate();
        var app = ServerApp.Build(options, clock, l => l.ClearProviders().AddProvider(logs), o => o.AddInterceptors(gate));
        await app.PrepareDatabaseAsync();
        await app.StartAsync();
        var address = new Uri(app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());
        return new Lab { App = app, Options = options, Postgres = postgres, Clock = clock, Logs = logs, Gate = gate, Address = new Uri($"{address.Scheme}://127.0.0.1:{address.Port}") };
    }

    /// <summary>Stops the server and starts a new one on the same database and keys, as after a reboot.</summary>
    public async Task<Lab> RestartAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        return await StartServerAsync(Postgres, Options, Clock);
    }

    public Browser NewBrowser() => new(Address);
    public Task<Browser> AdminAsync() => SignInAsync("admin", Postgres.AdminPassword);

    public async Task<Browser> SignInAsync(string username, string password = Password)
    {
        var browser = NewBrowser();
        await browser.SignInAsync(username, password);
        return browser;
    }

    public async Task<Browser> UserAsync(UserRole role, string name, string? username = null)
    {
        using var admin = await AdminAsync();
        username ??= "user-" + Guid.NewGuid().ToString("N")[..8];
        await admin.PostAsync<UserInfo>("/api/v1/users", new CreateUserRequest(username, name, role, Password));
        await KeepPasswordAsync(username);
        return await SignInAsync(username);
    }

    /// <summary>As if this person had chosen the password. HttpsTests covers what happens before that.</summary>
    public Task<int> KeepPasswordAsync(string username) => DbAsync(db => db.Users.Where(u => u.UserName == username).ExecuteUpdateAsync(u => u.SetProperty(x => x.MustChangePassword, false)));

    public async Task<T> DbAsync<T>(Func<AppDb, Task<T>> action, bool asOwner = true)
    {
        await using var db = new AppDb(new DbContextOptionsBuilder<AppDb>().UseNpgsql(Options.ConnectionString(asOwner)).Options);
        return await action(db);
    }

    public async ValueTask DisposeAsync()
    {
        await App.StopAsync();
        await App.DisposeAsync();
        Npgsql.NpgsqlConnection.ClearAllPools(); // Many small databases share one container.
    }
}

/// <summary>Behaves like the web page: keeps cookies and sends the token from the session response with every write.</summary>
public sealed class Browser(Uri address, HttpMessageHandler? custom = null) : IDisposable
{
    public CookieContainer Cookies { get; } = new();
    public string? Token { get; set; }
    public CurrentUser User { get; private set; } = null!;
    public Guid? Session { get; private set; }
    public HttpClient Http => field ??= new HttpClient(Handler()) { BaseAddress = address };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private HttpMessageHandler Handler()
    {
        var handler = custom as SocketsHttpHandler ?? new SocketsHttpHandler();
        (handler.UseProxy, handler.AllowAutoRedirect, handler.CookieContainer) = (false, false, Cookies);
        return handler;
    }

    public async Task SignInAsync(string username, string password)
    {
        await RefreshAsync();
        Accept(await PostAsync<SessionInfo>("/api/v1/session", new SignInRequest(username, password)));
    }

    public async Task<SessionInfo> RefreshAsync()
    {
        var info = await GetAsync<SessionInfo>("/api/v1/session");
        Accept(info);
        return info;
    }

    public void Accept(SessionInfo info) => (Token, User, Session) = (info.CsrfToken, info.User!, info.SessionId);

    public Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body = null, params (string Name, string Value)[] headers)
    {
        var request = new HttpRequestMessage(method, path);
        foreach (var (name, value) in headers) request.Headers.Add(name, value);
        if (Token is not null) request.Headers.Add("X-CSRF-Token", Token);
        if (body is string json) request.Content = new StringContent(json, Encoding.UTF8, "application/json");
        else if (body is not null) request.Content = JsonContent.Create(body, body.GetType(), options: Json.Options);
        return Http.SendAsync(request, Ct);
    }

    public Task<HttpResponseMessage> Get(string path) => SendAsync(HttpMethod.Get, path);
    public Task<HttpResponseMessage> Post(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);
    public Task<HttpResponseMessage> Patch(string path, object body) => SendAsync(HttpMethod.Patch, path, body);
    public async Task<T> GetAsync<T>(string path) => await (await Get(path)).ReadAsync<T>();
    public async Task<T> PostAsync<T>(string path, object body) => await (await Post(path, body)).ReadAsync<T>();
    public async Task<T> PatchAsync<T>(string path, object body) => await (await Patch(path, body)).ReadAsync<T>();

    // Shorthand for the ticket workflow.
    public Task<TicketDetail> CreateAsync(string subject = "Printer on fire", string description = "It smokes.") =>
        PostAsync<TicketDetail>("/api/v1/tickets", new CreateTicketRequest(subject, description, TicketType.Incident, TicketCategory.Hardware));
    public Task<TicketDetail> TicketAsync(Guid id) => GetAsync<TicketDetail>($"/api/v1/tickets/{id}");
    public Task<Page<TicketSummary>> ListAsync(string query = "") => GetAsync<Page<TicketSummary>>("/api/v1/tickets?" + query);
    public Task<Timeline> TimelineAsync(Guid id) => GetAsync<Timeline>($"/api/v1/tickets/{id}/events");
    public Task<TimelineEntry> CommentAsync(Guid id, string body, bool note = false) => PostAsync<TimelineEntry>($"/api/v1/tickets/{id}/comments", new AddCommentRequest(body, note));
    public async Task<TicketDetail> ChangeAsync(Guid id, Func<int, UpdateTicketRequest> change) =>
        await PatchAsync<TicketDetail>($"/api/v1/tickets/{id}", change((await TicketAsync(id)).Staff!.Version));

    public void Dispose() => Http.Dispose();
}

public sealed class LogCapture : ILoggerProvider, ILogger
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
    public string Text => string.Join('\n', _lines);
    public ILogger CreateLogger(string categoryName) => this;
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => _lines.Enqueue(formatter(state, exception) + exception);
    public void Dispose() { }
}

public static class HttpExtensions
{
    public static CancellationToken Ct => TestContext.Current.CancellationToken;

    public static async Task<T> ReadAsync<T>(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode}: {text}");
        return JsonSerializer.Deserialize<T>(text, Json.Options)!;
    }

    /// <summary>Asserts both the status and the stable error code. Returns the whole answer.</summary>
    public static async Task<string> ShouldFailAsync(this Task<HttpResponseMessage> request, int status, string code)
    {
        using var response = await request;
        var text = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(status == (int)response.StatusCode, $"Expected {status} {code}, got {(int)response.StatusCode}: {text}");
        using var json = JsonDocument.Parse(text);
        Assert.Equal(code, json.RootElement.GetProperty("code").GetString());
        return text;
    }
}
