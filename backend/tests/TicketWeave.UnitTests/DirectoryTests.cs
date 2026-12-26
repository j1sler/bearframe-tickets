using TicketWeave.Server.Connector;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.UnitTests;

public sealed class DirectoryTests
{
    private static DirectoryPerson Person(string id, UserRole role = UserRole.Requester, bool enabled = true, string? username = null) => new(id, "S-1-5-21-1-2-3-" + id, username ?? "user" + id, "User " + id, role, enabled);
    private static KnownAccount Known(string id, UserRole role = UserRole.Requester, bool blocked = false) => new(Guid.Parse(id.PadLeft(32, '0')), id, "S-1-5-21-1-2-3-" + id, "user" + id, "User " + id, role, blocked);
    private static DirectoryPlan Plan(DirectoryPerson[] found, KnownAccount[] known, params string[] others) => Plan(RecentChanges.None, found, known, others);
    private static DirectoryPlan Plan(RecentChanges recent, DirectoryPerson[] found, KnownAccount[] known, params string[] others) =>
        DirectoryPlanner.Create(found, known, known.Select(k => k.Username).Concat(others), recent, new DirectoryLimits(20, 3));
    private static string[] Ids(int count) => [.. Enumerable.Range(1, count).Select(i => i.ToString())];

    [Fact]
    public void Nothing_new_means_nothing_to_do()
    {
        var plan = Plan([Person("1"), Person("2", UserRole.Agent)], [Known("1"), Known("2", UserRole.Agent)]);
        Assert.Empty(plan.Updates);
        Assert.Empty(plan.Creates);
        Assert.Empty(plan.Changes);
    }

    [Fact]
    public void People_are_created_renamed_moved_blocked_and_unblocked()
    {
        var plan = Plan(
            [Person("1", username: "married.name"), Person("2", UserRole.Agent), Person("3", enabled: false), Person("4"), Person("6"), Person("7", enabled: false)],
            [Known("1"), Known("2"), Known("3"), Known("4", blocked: true), Known("5")]);
        Assert.Equal(["6"], plan.Creates.Select(p => p.Subject)); // Someone who is disabled gets no account in the first place.
        Assert.Equal([DirectoryChangeKind.Block, DirectoryChangeKind.Block, DirectoryChangeKind.Role, DirectoryChangeKind.Rename, DirectoryChangeKind.Unblock, DirectoryChangeKind.Create], plan.Changes.Select(c => c.Kind)); // What needs a look comes first.
        Assert.Equal((2, 0, 1), (plan.Losses, plan.LostAgents, plan.NewAgents));
        Assert.Equal("married.name", plan.Updates[0].Username);
        Assert.Equal([false, true, true, true, true], plan.Updates.Select(u => u.EndsSessions)); // A new name does not sign anyone out.
        Assert.Null(plan.Stop);
    }

    [Fact]
    public void A_name_that_exists_here_is_a_conflict_and_never_a_link()
    {
        var plan = Plan([Person("1", username: "ADMIN"), Person("2", username: "admin"), Person("3")], [Known("3")], "admin");
        Assert.Empty(plan.Creates);
        Assert.Equal(2, plan.Conflicts);
        // A rename to a taken name keeps the old one and still applies the rest.
        plan = Plan([Person("3", UserRole.Agent, username: "admin")], [Known("3")], "admin");
        Assert.Equal(("user3", UserRole.Agent, 1), (plan.Updates.Single().Username, plan.Updates.Single().Role, plan.Conflicts));
    }

    [Fact]
    public void A_reused_name_gets_a_new_account()
    {
        var plan = Plan([Person("2", username: "user1")], [Known("1")]);
        Assert.Equal(1, plan.Conflicts); // The old account keeps its name, so nobody inherits its tickets.
        Assert.Empty(plan.Creates);
        Assert.True(plan.Updates.Single().Blocked);
    }

    [Fact]
    public void Usernames_can_move_on_in_one_run_and_a_swap_stays_a_conflict()
    {
        KnownAccount[] known = [Known("1"), Known("2"), Known("3")];
        var plan = Plan([Person("1", username: "user2"), Person("2", username: "user3"), Person("3", username: "new")], known);
        Assert.Equal((0, "user2", "user3", "new"), (plan.Conflicts, plan.Updates[0].Username, plan.Updates[1].Username, plan.Updates[2].Username));
        plan = Plan([Person("1", username: "user2"), Person("2", username: "user1"), Person("3")], known);
        Assert.Equal((2, 0), (plan.Conflicts, plan.Updates.Count));
        // Upper case and two ways to write the same letter are the same name.
        Assert.Equal(DirectoryPlanner.Key("zoe\u0308"), DirectoryPlanner.Key("ZO\u00cb"));
        Assert.Equal(1, Plan([Person("9", username: "zo\u00eb")], [], "Zoe\u0308").Conflicts);
        Assert.Equal("USER1", Assert.Single(Plan([Person("1", username: "USER1")], [Known("1")]).Updates).Username);
    }

    [Theory]
    [InlineData(3, 3, true)] // Everyone gone is always suspicious.
    [InlineData(4, 3, false)] // Up to three are normal in a small group.
    [InlineData(10, 4, true)]
    [InlineData(100, 20, false)]
    [InlineData(100, 21, true)]
    public void A_list_that_takes_rights_from_many_needs_an_approval(int accounts, int gone, bool stops)
    {
        var known = Ids(accounts).Select(i => Known(i, UserRole.Agent)).ToArray();
        Assert.Equal(stops ? "too_many_losses" : null, Plan([.. Ids(accounts).Skip(gone).Select(i => Person(i, UserRole.Agent))], known).Stop);
        // Losing the agent role counts the same. An empty agent group is the likelier mistake.
        if (gone < accounts) Assert.Equal(stops ? "too_many_losses" : null, Plan([.. Ids(accounts).Select((i, n) => Person(i, n < gone ? UserRole.Requester : UserRole.Agent))], known).Stop);
    }

    [Fact]
    public void Lost_agents_do_not_hide_among_many_requesters()
    {
        var known = Ids(1000).Select((i, n) => Known(i, n < 10 ? UserRole.Agent : UserRole.Requester)).ToArray();
        Assert.Equal("too_many_losses", Plan([.. Ids(1000).Select((i, n) => Person(i, n < 5 ? UserRole.Agent : UserRole.Requester))], known).Stop);
        Assert.Null(Plan([.. Ids(1000).Select((i, n) => Person(i, n < 7 ? UserRole.Agent : UserRole.Requester))], known).Stop);
    }

    [Fact]
    public void Small_steps_add_up_and_new_people_do_not_dilute_them()
    {
        var known = Ids(20).Select(i => Known(i)).ToArray();
        DirectoryPerson[] without3 = [.. Ids(20).Skip(3).Select(i => Person(i))];
        Assert.Null(Plan(without3, known).Stop);
        Assert.Equal("too_many_losses", Plan(new RecentChanges(0, 3, 0, 0), without3, known).Stop);
        // 1,000 requesters were added today. Measured against yesterday's 20, four are still a fifth.
        var many = Ids(1020).Select(i => Known(i)).ToArray();
        DirectoryPerson[] without4 = [.. Ids(1020).Skip(5).Select(i => Person(i))];
        Assert.Null(Plan(without4, many).Stop);
        Assert.Equal("too_many_losses", Plan(new RecentChanges(1000, 0, 0, 0), without4, many).Stop);
        // Demotions do not make the group larger, so they do not make room for more.
        Assert.Equal("too_many_losses", Plan(new RecentChanges(0, 4, 0, 0), [.. Ids(20).Skip(1).Select(i => Person(i))], known).Stop);
    }

    [Fact]
    public void Many_new_agents_need_an_approval_however_they_come_about()
    {
        // Agents see every ticket, so this also holds for the very first list.
        Assert.Null(Plan([.. Ids(3).Select(i => Person(i, UserRole.Agent))], []).Stop);
        Assert.Equal("too_many_agents", Plan([.. Ids(4).Select(i => Person(i, UserRole.Agent))], []).Stop);
        Assert.Equal("too_many_agents", Plan(new RecentChanges(2, 0, 0, 2), [.. Ids(2).Select(i => Person(i, UserRole.Agent))], []).Stop);
        Assert.Equal("too_many_agents", Plan([.. Ids(4).Select(i => Person(i, UserRole.Agent))], [.. Ids(4).Select(i => Known(i))]).Stop);
        Assert.Equal("too_many_agents", Plan([.. Ids(4).Select(i => Person(i, UserRole.Agent))], [.. Ids(4).Select(i => Known(i, UserRole.Agent, blocked: true))]).Stop);
        Assert.Null(Plan([.. Ids(500).Select(i => Person(i))], []).Stop); // Requesters see only their own tickets.
    }

    [Fact]
    public void Nothing_to_lose_needs_no_approval()
    {
        Assert.Null(Plan([], []).Stop);
        Assert.Null(Plan([], [Known("1", blocked: true)]).Stop);
    }

    [Fact]
    public void The_hash_covers_who_and_what()
    {
        KnownAccount[] known = [Known("1", UserRole.Agent), Known("2", UserRole.Agent)];
        var blocked = Plan([Person("2", UserRole.Agent)], known);
        Assert.Equal(blocked.Hash, Plan([Person("2", UserRole.Agent)], known).Hash);
        Assert.NotEqual(blocked.Hash, Plan([Person("1", UserRole.Requester), Person("2", UserRole.Agent)], known).Hash); // Same person, smaller loss.
        Assert.NotEqual(blocked.Hash, Plan([Person("1", UserRole.Agent)], known).Hash); // Same loss, other person.
    }

    [Fact]
    public void A_security_id_is_never_replaced_or_shared()
    {
        var plan = Plan([Person("1") with { SecurityId = "S-1-5-21-1-2-3-99" }, Person("2") with { SecurityId = "S-1-5-21-1-2-3-3" }], [Known("1"), Known("3")]);
        Assert.Equal(["security_id_changed", "security_id_taken"], plan.Changes.Where(c => c.Kind == DirectoryChangeKind.Conflict).Select(c => c.Detail));
        Assert.Empty(plan.Creates);
    }

    [Theory]
    [InlineData("ldaps://lab.example/CN=Configuration,DC=lab,DC=example", true)]
    [InlineData("ldaps://DomainDnsZones.lab.example/DC=DomainDnsZones,DC=lab,DC=example", true)]
    [InlineData("ldaps://child.lab.example/DC=child,DC=lab,DC=example", false)]
    [InlineData("ldaps://lab.example/", false)]
    public void A_second_domain_is_noticed(string reference, bool harmless) => Assert.Equal(harmless, LdapSource.IsHarmless(new Uri(reference)));

    [Fact]
    public void Text_cannot_change_the_meaning_of_a_search() =>
        Assert.Equal(@"CN=a\2a\29\28b\5c,OU=Zürich", LdapSource.Escape(@"CN=a*)(b\,OU=Zürich"));

    [Fact]
    public void Security_ids_are_read_from_their_binary_form()
    {
        Assert.Equal("S-1-5-21-1504108694-987693849-2939228607-500", LdapSource.SecurityId(Convert.FromBase64String("AQUAAAAAAAUVAAAAluCmWRkD3zq/ETGv9AEAAA==")));
        Assert.Equal("S-1-5-32-544", LdapSource.SecurityId([1, 2, 0, 0, 0, 0, 0, 5, 32, 0, 0, 0, 32, 2, 0, 0]));
        foreach (var broken in new byte[][] { [], [1, 5, 0, 0], [1, 2, 0, 0, 0, 0, 0, 5, 32, 0, 0, 0] }) Assert.Throws<DirectoryException>(() => LdapSource.SecurityId(broken));
    }

    [Fact]
    public void Expiry_dates_know_two_ways_to_say_never()
    {
        var now = new DateTimeOffset(2026, 12, 23, 12, 0, 0, TimeSpan.Zero);
        foreach (var never in new[] { "0", "9223372036854775807" }) Assert.False(LdapSource.IsExpired(never, now));
        foreach (var unclear in new[] { "", "nonsense", "-1" }) Assert.Throws<DirectoryException>(() => LdapSource.IsExpired(unclear, now)); // Not the same as "never".
        Assert.True(LdapSource.IsExpired(now.AddMinutes(-1).ToFileTime().ToString(), now));
        Assert.False(LdapSource.IsExpired(now.AddMinutes(1).ToFileTime().ToString(), now));
    }

    [Fact]
    public void Settings_that_weaken_the_connection_are_refused()
    {
        DirectoryOptions Good() => new() { Host = "dc1.lab.example", User = "reader@lab.example", RequesterGroup = "CN=a", AgentGroup = "CN=b" };
        Good().Validate();
        foreach (var change in new Action<DirectoryOptions>[] { o => o.Host = "ldap://dc1.lab.example", o => o.Port = 389, o => o.AgentGroup = " ", o => o.IntervalMinutes = 0 })
        {
            var options = Good();
            change(options);
            Assert.Throws<InvalidOperationException>(options.Validate);
        }
        foreach (var name in new[] { "LDAPTLS_REQCERT", "SSL_CERT_DIR", "OPENSSL_CONF" })
        {
            Environment.SetEnvironmentVariable(name, "x");
            try { Assert.Throws<InvalidOperationException>(Good().Validate); }
            finally { Environment.SetEnvironmentVariable(name, null); }
        }
    }
}
