using TicketWeave.Server;
using TicketWeave.Server.Connector;
using TicketWeave.Server.Infrastructure;

// The same number and date formats everywhere, whatever language the PC uses.
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
var options = configuration.GetSection("TicketWeave").Get<ServerOptions>() ?? new ServerOptions();

try
{
    switch (args.FirstOrDefault() ?? "serve")
    {
        case "bootstrap":
            try
            {
                LabBootstrap.Run(options.Files, (password, kept) =>
                {
                    if (LabBootstrap.Explain(options.Files, kept) is { } explanation) Console.WriteLine(explanation);
                    Console.WriteLine("First administrator: admin");
                    Console.WriteLine($"Password (shown once, not stored): {password}");
                    if (kept.Count > 0) Console.WriteLine("Have you already signed in to this installation? Then go on with your own password, not with this one. If not, only this one counts, and not one that was shown before.");
                });
            }
            catch (IOException e) when (e is not (FileNotFoundException or DirectoryNotFoundException))
            {
                throw new InvalidOperationException($"Setup did not come to its end, because a file could not be written in {options.LabDirectory}. A password shown above does not count. Run setup again.");
            }
            Console.WriteLine($"Setup is complete. Lab files are in {options.LabDirectory}");
            return 0;

        case "migrate":
            await Migrator.RunAsync(options, TimeProvider.System);
            Console.WriteLine("Database ready.");
            return 0;

        case "directory-setup":
            LabBootstrap.PrepareDirectory(options.Files);
            Console.WriteLine("Ready for the connector. Run migrate again to create its database account.");
            return 0;

        case "directory-sync":
            return await RunDirectoryAsync(options, args.ElementAtOrDefault(1));

        case "seed":
            Console.WriteLine("Loaded 24 fictional tickets. Accounts (passwords shown once, not stored):");
            foreach (var (username, secret) in await DemoSeed.RunAsync(options, TimeProvider.System)) Console.WriteLine($"  {username,-14} {secret}");
            return 0;

        case "serve":
            var app = ServerApp.Build(options);
            await app.PrepareDatabaseAsync();
            await app.RunAsync();
            return 0;

        // For the container's health check. The image has no curl.
        case "health":
            if (args.ElementAtOrDefault(1) == "door") return await Door.IsOpenAsync(options.Port) ? 0 : 1;
            // The server asks itself, inside its own container. Nothing secret is sent, so the certificate is not checked here.
            using (var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, SslOptions = { RemoteCertificateValidationCallback = (_, _, _, _) => true } }) { Timeout = TimeSpan.FromSeconds(3) })
            using (var question = new HttpRequestMessage(HttpMethod.Get, $"{(options.Https ? "https" : "http")}://127.0.0.1:{options.Port}/health/ready") { Headers = { Host = options.AllowedHosts.Split(';')[0].Trim() } })
                try { return (await http.SendAsync(question)).IsSuccessStatusCode ? 0 : 1; }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return 1; }

        case "door" when args is [_, var host, var port] && ushort.TryParse(port, out var target):
            using (var stop = new CancellationTokenSource())
            using (System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); }))
                await Door.RunAsync(options.Port, host, target, stop.Token);
            return 0;

        // Meant for lab/new-certificate.ps1.
        case "lab-certificate" when args is [_, var name, var authority, var server]:
            Console.WriteLine($"New certificate for {name}, valid until {LabCertificates.Issue(name, authority, server, TimeProvider.System):yyyy-MM-dd}.");
            return 0;

        default:
            Console.Error.WriteLine("Commands: bootstrap, migrate, seed, serve, health, directory-setup, directory-sync [once|try], door <host> <port>, lab-certificate <name> <CA folder> <server folder>");
            return 2;
    }
}
catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException or UnauthorizedAccessException)
{
    Console.Error.WriteLine($"Cannot read the lab files in {options.LabDirectory}. Run setup first, as described in README.md.");
    return 1;
}
catch (InvalidOperationException e)
{
    Console.Error.WriteLine(e.Message);
    return 1;
}

static async Task<int> RunDirectoryAsync(ServerOptions options, string? mode)
{
    if (mode is not (null or "once" or "try")) throw new InvalidOperationException("Use directory-sync, directory-sync once or directory-sync try.");
    options.Directory.Validate();
    using var logging = LoggerFactory.Create(l => l.AddSimpleConsole(c => (c.SingleLine, c.TimestampFormat) = (true, "u ")));
    using var stop = new CancellationTokenSource();
    using var terminate = System.Runtime.InteropServices.PosixSignalRegistration.Create(System.Runtime.InteropServices.PosixSignal.SIGTERM, c => { c.Cancel = true; stop.Cancel(); });
    using var source = new LdapSource(options.Directory, options.Files);
    var log = logging.CreateLogger("Directory");
    var sender = new SnapshotSender(options, source, TimeProvider.System, log);
    try
    {
        while (true)
        {
            try
            {
                var result = await sender.ResultAsync(await sender.SendAsync(trial: mode == "try", stop.Token), TimeSpan.FromSeconds(60), stop.Token);
                if (mode is not null) return result?.Outcome == nameof(TicketWeave.Server.Domain.DirectoryOutcome.Done) ? 0 : 3;
            }
            // Without the database nothing can be handed in. The next round tries again.
            catch (Npgsql.NpgsqlException e) when (mode is null) { log.LogError("Directory list not handed in: {Type}", e.GetType().Name); }
            await Task.Delay(TimeSpan.FromMinutes(options.Directory.IntervalMinutes), stop.Token);
        }
    }
    catch (OperationCanceledException) { return 0; }
}
