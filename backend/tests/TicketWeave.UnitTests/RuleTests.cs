using Microsoft.Extensions.Configuration;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.UnitTests;

public sealed class RuleTests
{
    [Fact]
    public void Every_state_change_is_decided_and_a_resolved_ticket_can_only_be_reopened()
    {
        foreach (var from in Enum.GetValues<TicketState>())
            foreach (var to in Enum.GetValues<TicketState>())
            {
                var expected = from != to && (from != TicketState.Resolved || to == TicketState.Open);
                Assert.True(expected == TicketRules.CanMove(from, to), $"{from} to {to}");
                Assert.Equal(expected, TicketRules.Next(from).Contains(to));
            }
    }

    [Fact]
    public void Only_listed_kinds_of_events_are_public()
    {
        TicketEventKind[] expected = [TicketEventKind.Created, TicketEventKind.PublicReply, TicketEventKind.StateChanged, TicketEventKind.AssigneeChanged, TicketEventKind.PriorityChanged];
        Assert.Equal(expected.Order(), Enum.GetValues<TicketEventKind>().Where(TicketRules.IsPublic).Order());
    }

    [Theory]
    [InlineData("  VPN down ", "VPN down")]
    [InlineData("   ", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    [InlineData("two\nlines", null)]
    [InlineData("bell\a", null)]
    [InlineData("<b>kept as text</b>", "<b>kept as text</b>")]
    public void Titles_are_one_line_of_plain_text(string? input, string? expected) => Assert.Equal(expected, TicketRules.CleanLine(input));

    [Theory]
    [InlineData(" a\r\nb\tc ", "a\nb\tc")]
    [InlineData("\n\n", null)]
    [InlineData("escape \u001b[31m", null)]
    public void Descriptions_keep_line_breaks_but_no_control_codes(string input, string? expected) => Assert.Equal(expected, TicketRules.CleanText(input));

    [Theory]
    [InlineData("LAB-420", true)]
    [InlineData("alert:M-42.1#2", true)]
    [InlineData("https://example.test/x", false)]
    [InlineData("//host/share", false)]
    [InlineData("-starts-with-dash", false)]
    [InlineData("has space", false)]
    [InlineData("line\n", false)]
    [InlineData("", false)]
    public void References_are_names_and_never_addresses(string input, bool valid) => Assert.Equal(valid, TicketRules.IsReference(input));

    [Fact]
    public void References_have_a_length_limit()
    {
        Assert.True(TicketRules.IsReference(new string('a', 128)));
        Assert.False(TicketRules.IsReference(new string('a', 129)));
    }

    [Fact]
    public void Search_treats_wildcards_as_ordinary_characters()
    {
        Assert.Equal(@"%100\%\_a\\b%", TicketQueries.Pattern(@" 100%_a\b "));
        Assert.Null(TicketQueries.Pattern("  "));
        Assert.Throws<ApiException>(() => TicketQueries.Pattern(new string('a', 121)));
    }

    [Fact]
    public void Plain_http_is_never_offered_to_the_network()
    {
        Assert.Throws<InvalidOperationException>(() => new ServerOptions { ListenOnAllInterfaces = true }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServerOptions { CertificatePath = "only-one.pem" }.Validate());
        Assert.Throws<InvalidOperationException>(() => new ServerOptions { AllowedHosts = "*" }.Validate());
        foreach (var bad in new[] { -1, 0, 1001 }) Assert.Throws<InvalidOperationException>(() => new ServerOptions { RequestsAtOnce = bad }.Validate());
        foreach (var good in new[] { 1, 1000 }) new ServerOptions { RequestsAtOnce = good }.Validate();
        foreach (var bad in new[] { 0, 1001 })
        {
            Assert.Throws<InvalidOperationException>(() => new ServerOptions { ConnectionTicketsPerHour = bad }.Validate());
            Assert.Throws<InvalidOperationException>(() => new ServerOptions { ConnectionNotesPerHour = bad }.Validate());
        }
        new ServerOptions().Validate();
        new ServerOptions { ListenOnAllInterfaces = true, PublishedOnLoopbackOnly = true }.Validate();
        new ServerOptions { ListenOnAllInterfaces = true, CertificatePath = "a", CertificateKeyPath = "b" }.Validate();
    }

    /// <summary>Read as in Program.cs. Null: the server does not start.</summary>
    private static bool? EventsAllowed(string name, string? value)
    {
        var settings = new ConfigurationBuilder().AddInMemoryCollection([KeyValuePair.Create("TicketWeave:" + name, value), KeyValuePair.Create("TicketWeave:Port", (string?)"7463")]).Build();
        try { return settings.GetSection("TicketWeave").Get<ServerOptions>()!.EventsFromThisPc; }
        catch (InvalidOperationException) { return null; }
    }

    [Fact]
    public void Events_need_a_setting_that_says_exactly_true()
    {
        Assert.True(EventsAllowed("EventsFromThisPc", "true"));
        Assert.False(new ServerOptions().EventsFromThisPc);
        foreach (var (name, value) in new[] { ("Nothing", "true"), ("EventsFromThisPC_", "true"), ("EventFromThisPc", "true"), ("PublishedOnLoopbackOnly", "true"), ("EventsFromThisPc", "false") })
            Assert.False(EventsAllowed(name, value), name);
        foreach (var value in new[] { "ture", "yes", "1", "loopback" }) Assert.Null(EventsAllowed("EventsFromThisPc", value));
        Assert.NotEqual(true, EventsAllowed("EventsFromThisPc", ""));
    }

    [Fact]
    public void Only_the_setup_for_this_pc_allows_events()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "TicketWeave.slnx"))) directory = directory.Parent;
        string Read(string name) => File.ReadAllText(Path.Combine(directory.FullName, name));
        // Docker reads this file by itself only as long as nobody names files.
        Assert.Contains("TicketWeave__EventsFromThisPc: \"true\"", Read("compose.override.yaml"));
        foreach (var file in directory.GetFiles("compose*.yaml").Where(f => f.Name != "compose.override.yaml"))
            Assert.DoesNotContain("EventsFromThisPc: \"true\"", File.ReadAllText(file.FullName));
        Assert.DoesNotContain("EventsFromThisPc", Read("Dockerfile"), StringComparison.OrdinalIgnoreCase); // An image would take it along everywhere.
    }

    [Fact]
    public void Only_a_setup_with_the_connector_takes_lists_from_a_directory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "TicketWeave.slnx"))) directory = directory.Parent;
        Assert.False(new ServerOptions().DirectoryEnabled);
        var found = 0;
        foreach (var file in directory.GetFiles("compose*.yaml"))
        {
            var text = File.ReadAllText(file.FullName);
            var connector = text.Contains("command: [\"directory-sync\"]");
            Assert.True(connector == text.Contains("TicketWeave__DirectoryEnabled: \"true\""), file.Name);
            if (connector) found++;
        }
        Assert.True(found > 0);
    }

    [Fact]
    public void Setup_goes_on_after_an_interruption_at_any_point_and_keeps_what_a_database_may_use()
    {
        // Stopped after each file, in the middle of a file, and after the password was made but before setup was complete.
        foreach (var stop in new[] { "first file", "half of the second", "second file", "password shown" })
        {
            var files = new LabFiles(Path.Combine(Path.GetTempPath(), "ticketweave-setup-" + Guid.NewGuid().ToString("N")));
            try
            {
                string? early = null;
                Assert.Throws<TimeoutException>(() => LabBootstrap.Run(files, (password, _) => { early = password; throw new TimeoutException(); }));
                Assert.False(File.Exists(files.AdminHash), stop);
                if (stop is "first file" or "half of the second") File.Delete(files.AppPassword);
                if (stop == "half of the second") File.WriteAllText(files.AppPassword + ".new", "half");
                Directory.CreateDirectory(files.AdminHash); // Somebody started the server in between, so the database has these passwords.
                var before = new[] { files.OwnerPassword, files.AppPassword }.Where(File.Exists).ToDictionary(f => f, File.ReadAllText);

                IReadOnlyList<string> kept = [];
                var shown = LabBootstrap.Run(files, (_, there) => kept = there);
                Assert.Equal(before.Keys.Select(Path.GetFileName).Order(), kept.Order());
                // It says only of files that were there that they stay, and it does not claim to know what happened.
                var says = LabBootstrap.Explain(files, kept)!;
                Assert.Contains("or admin.hash was lost", says);
                Assert.Contains($"stay as they are: {string.Join(", ", kept)}.", says);
                Assert.Equal(stop is "first file" or "half of the second", says.Contains("New: db-app.pass. If this installation was in use before"));
                Assert.NotEqual(early, shown);
                foreach (var (path, content) in before) Assert.Equal(content, File.ReadAllText(path));
                Assert.Equal(files.All.Order(), Directory.GetFiles(files.Directory).Order()); // Complete, and nothing half.
                foreach (var path in new[] { files.OwnerPassword, files.AppPassword }) Assert.NotEmpty(ServerOptions.ReadPassword(path));
                var check = new Microsoft.AspNetCore.Identity.PasswordHasher<Server.Data.AppUser>();
                Assert.NotEqual(Microsoft.AspNetCore.Identity.PasswordVerificationResult.Failed, check.VerifyHashedPassword(null!, File.ReadAllText(files.AdminHash), shown));
            }
            finally { Directory.Delete(files.Directory, recursive: true); }
        }
    }

    [Fact]
    public void Setup_does_not_touch_an_installation_that_lost_a_file()
    {
        var files = new LabFiles(Path.Combine(Path.GetTempPath(), "ticketweave-setup-" + Guid.NewGuid().ToString("N")));
        try
        {
            LabBootstrap.Run(files);
            File.Delete(files.AppPassword);
            var says = Assert.Throws<InvalidOperationException>(() => LabBootstrap.Run(files, (_, _) => Assert.Fail("Showed a password.")));
            Assert.Contains("has no db-app.pass any more", says.Message);
            Assert.False(File.Exists(files.AppPassword));

            File.Move(files.OwnerPassword, files.AppPassword); // The two that are missing now cannot be from an interruption.
            File.Delete(files.AdminHash);
            Assert.Contains("no db-owner.pass and no admin.hash", Assert.Throws<InvalidOperationException>(() => LabBootstrap.Run(files)).Message);
        }
        finally { Directory.Delete(files.Directory, recursive: true); }
    }

    [Fact]
    public void Setup_works_after_a_start_that_came_too_early_and_never_replaces_files()
    {
        var files = new LabFiles(Path.Combine(Path.GetTempPath(), "ticketweave-setup-" + Guid.NewGuid().ToString("N")));
        try
        {
            foreach (var path in files.All) Directory.CreateDirectory(path); // What Docker does when a secret is missing.
            Assert.NotEmpty(LabBootstrap.Run(files, (_, kept) => Assert.Null(LabBootstrap.Explain(files, kept))));
            var made = files.All.Select(File.ReadAllText).ToList();
            Assert.Throws<InvalidOperationException>(() => LabBootstrap.Run(files));
            Assert.Equal(made, files.All.Select(File.ReadAllText));
        }
        finally { Directory.Delete(files.Directory, recursive: true); }
    }

    [Fact]
    public void The_server_has_the_version_from_package_json()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(directory!.FullName, "TicketWeave.slnx"))) directory = directory.Parent;
        using var package = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(directory.Parent!.FullName, "package.json")));
        var built = System.Reflection.CustomAttributeExtensions.GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>(typeof(ServerOptions).Assembly)!.InformationalVersion;
        Assert.Equal(package.RootElement.GetProperty("version").GetString(), built.Split('+')[0]);
    }
}
