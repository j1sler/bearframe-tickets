using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TicketWeave.Server.Connector;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;
using static TicketWeave.IntegrationTests.HttpExtensions;

namespace TicketWeave.IntegrationTests;

/// <summary>
/// A made-up directory, handed in with the real database login of the connector and applied by the real server. Reading a
/// real directory is tested by smoke-directory.mjs.
/// </summary>
public sealed class DirectorySyncTests(Postgres postgres) : IAsyncLifetime
{
    private const string Domain = "S-1-5-21-1-2-3";

    private sealed class MadeUp : IDirectorySource
    {
        public Dictionary<int, DirectoryPerson> People { get; } = [];
        public string? Fails { get; set; }
        public string In { get; set; } = Domain;
        public Func<Task>? While { get; set; }
        public async Task<DirectoryContent> ReadAsync(DateTimeOffset now, CancellationToken ct)
        {
            var people = People.Values.ToList();
            if (While is { } wait) await wait();
            return Fails is null ? new DirectoryContent(In, people) : throw new DirectoryException(Fails);
        }
        public void Set(int id, UserRole role = UserRole.Requester, bool enabled = true, string? name = null) =>
            People[id] = new DirectoryPerson(Id(id), $"{In}-{1000 + id}", (name ?? "Person " + id).ToLowerInvariant().Replace(' ', '.'), name ?? "Person " + id, role, enabled);
        public static string Id(int id) => $"00000000-0000-0000-0000-{id:d12}";
    }

    private readonly MadeUp _directory = new();
    private Lab _lab = null!;
    private Browser _admin = null!;

    public async ValueTask InitializeAsync()
    {
        _lab = await Lab.StartAsync(postgres);
        _admin = await _lab.AdminAsync();
    }

    public async ValueTask DisposeAsync()
    {
        _admin.Dispose();
        await _lab.DisposeAsync();
    }

    private SnapshotSender Sender(IDirectorySource? source = null) => new(_lab.Options, source ?? _directory, _lab.Clock, _lab.Logs);
    private async Task ApplyAsync() { while (await _lab.App.Services.GetRequiredService<DirectoryWorker>().StepAsync(Ct)) { } }
    private Task<DirectoryRun> NewestAsync() => _lab.DbAsync(db => db.DirectoryRuns.OrderByDescending(r => r.Sequence).FirstAsync(Ct));

    private async Task<DirectoryRun> RunAsync(bool trial = false)
    {
        await Sender().SendAsync(trial, Ct);
        await ApplyAsync();
        return await NewestAsync();
    }

    private Task<AppUser> UserAsync(int id) => _lab.DbAsync(db => db.ExternalIdentities.Where(i => i.Subject == MadeUp.Id(id)).Select(i => i.User).SingleAsync(Ct));
    private Task<int> BlockedAsync() => _lab.DbAsync(db => db.Users.CountAsync(u => u.Blocked, Ct));
    private Task<DirectoryStatus> StatusAsync() => _admin.GetAsync<DirectoryStatus>("/api/v1/directory");
    private Task<HttpResponseMessage> Approve(Guid run) => _admin.Post($"/api/v1/directory/runs/{run}/approve");

    /// <summary>People from the directory cannot sign in yet. This is a session as step 2 will create it.</summary>
    private async Task<(Browser Browser, UserSession Session)> PretendSignInAsync(int id)
    {
        var user = await UserAsync(id);
        var now = _lab.Clock.GetUtcNow();
        var session = new UserSession { UserId = user.Id, SecurityStamp = user.SecurityStamp!, CreatedAt = now, ExpiresAt = now.AddDays(9) };
        await _lab.DbAsync(async db => { db.Sessions.Add(session); return await db.SaveChangesAsync(Ct); });
        await using var scope = _lab.App.Services.CreateAsyncScope();
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider };
        context.Request.Scheme = "http";
        await context.SignInAsync(Auth.Scheme, Auth.Principal(session, user), new AuthenticationProperties { ExpiresUtc = now.AddDays(9) });
        var browser = _lab.NewBrowser();
        browser.Cookies.SetCookies(_lab.Address, context.Response.Headers.SetCookie.Single()!.Split(';')[0]);
        await browser.RefreshAsync();
        return (browser, session);
    }

    private async Task<bool> HasAccessAsync(int id)
    {
        var (browser, _) = await PretendSignInAsync(id);
        using (browser)
        using (var response = await browser.Get("/api/v1/tickets")) return response.IsSuccessStatusCode;
    }

    [Fact]
    public async Task People_come_change_and_go_with_the_directory()
    {
        _directory.Set(1, name: "Lena Park");
        _directory.Set(2, UserRole.Agent, name: "Alex Morgan");
        var run = await RunAsync();
        Assert.Equal((DirectoryOutcome.Done, 2, 2, 0), (run.Outcome, run.Found, run.Changes, run.Conflicts));
        var (lena, alex) = (await UserAsync(1), await UserAsync(2));
        Assert.Equal((AccountSource.Directory, UserRole.Agent, "alex.morgan", null, false), (alex.Source, alex.Role, alex.UserName, alex.PasswordHash, alex.Blocked));
        Assert.Contains(await _admin.GetAsync<List<Person>>("/api/v1/people/assignable"), p => p.DisplayName == "Alex Morgan");

        // A ticket for Lena outlives everything that happens to her account.
        await _admin.PostAsync<TicketDetail>("/api/v1/tickets", new CreateTicketRequest("For Lena", "Text", TicketType.Request, TicketCategory.Access, RequesterId: lena.Id));
        Assert.Equal(0, (await RunAsync()).Changes);
        _directory.Set(1, UserRole.Agent, name: "Lena Reed");
        _directory.People.Remove(2);
        Assert.Equal(3, (await RunAsync()).Changes);
        (lena, var gone) = (await UserAsync(1), await UserAsync(2));
        Assert.Equal(("lena.reed", "Lena Reed", UserRole.Agent), (lena.UserName, lena.DisplayName, lena.Role));
        Assert.Equal((true, false, true), (gone.Blocked, gone.Disabled, gone.DirectoryBlocked));
        Assert.NotEqual(alex.SecurityStamp, gone.SecurityStamp); // Ends open sessions.
        Assert.DoesNotContain(await _admin.GetAsync<List<Person>>("/api/v1/people/assignable"), p => p.DisplayName == "Alex Morgan");
        Assert.Equal("Lena Reed", (await _admin.ListAsync("q=reed")).Items.Single().Requester.DisplayName);

        _directory.Set(2, UserRole.Agent, name: "Alex Morgan");
        await RunAsync();
        Assert.False((await UserAsync(2)).Blocked);
        Assert.Contains((await _admin.GetAsync<Page<AuditEntry>>("/api/v1/audit")).Items, a => a is { Action: "directory.create", Actor: "Directory" });
        Assert.DoesNotContain("Lena", _lab.Logs.Text);
        Assert.Equal(0, await _lab.DbAsync(db => db.DirectorySnapshots.CountAsync(s => s.PeopleJson != null, Ct))); // Lists are not kept.
    }

    [Fact]
    public async Task Someone_who_came_through_Microsoft_first_does_not_get_a_second_account()
    {
        await _lab.DbAsync(db =>
        {
            var early = Migrator.NewUser("early@lab.example", "Early Bird", UserRole.Requester, null, _lab.Clock.GetUtcNow(), source: AccountSource.EntraId);
            db.Users.Add(early);
            db.ExternalIdentities.Add(new ExternalIdentity { Provider = IdentityProvider.EntraId, Subject = "tenant/person", SecurityId = Domain + "-1001", UserId = early.Id });
            return db.SaveChangesAsync(Ct);
        });
        _directory.Set(1);
        _directory.Set(2);
        var run = await RunAsync();
        Assert.Equal((DirectoryOutcome.Done, 1), (run.Outcome, run.Conflicts));
        Assert.Contains("microsoft_account", run.ChangesJson);
        Assert.Equal(1, await _lab.DbAsync(db => db.Users.CountAsync(u => u.Source == AccountSource.Directory, Ct)));
        Assert.False((await _admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=person.2")).Items.Single().CanSignIn); // Microsoft is off here.
    }

    [Fact]
    public async Task A_block_wins_whoever_made_it()
    {
        _directory.Set(1);
        _directory.Set(2);
        await RunAsync();
        Assert.True(await HasAccessAsync(1));
        var user = await UserAsync(1);
        var path = $"/api/v1/users/{user.Id}";
        await _admin.PatchAsync<UserInfo>(path, new UpdateUserRequest(1, Disabled: true));
        Assert.False(await HasAccessAsync(1));
        await RunAsync(); // The directory still says "enabled" and must not lift it.
        Assert.False(await HasAccessAsync(1));
        _directory.Set(1, enabled: false);
        await RunAsync();
        var info = (await _admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=person.1")).Items.Single();
        await _admin.PatchAsync<UserInfo>(path, new UpdateUserRequest(info.Version, Disabled: false));
        Assert.False(await HasAccessAsync(1)); // And the administrator cannot lift the one of the directory.
        _directory.Set(1);
        await RunAsync();
        Assert.True(await HasAccessAsync(1));

        info = (await _admin.GetAsync<Page<UserInfo>>("/api/v1/users?q=person.1")).Items.Single();
        foreach (var change in new[] { new UpdateUserRequest(info.Version, "Other"), new UpdateUserRequest(info.Version, Role: UserRole.Agent), new UpdateUserRequest(info.Version, Role: UserRole.Admin) })
            await _admin.Patch(path, change).ShouldFailAsync(422, "directory_account");
        await _admin.Post(path + "/password", new SetPasswordRequest(info.Version, Lab.Password)).ShouldFailAsync(422, "directory_account");
        using var b = _lab.NewBrowser();
        await b.RefreshAsync();
        await b.Post("/api/v1/session", new SignInRequest("person.1", "anything-at-all")).ShouldFailAsync(401, "sign_in_failed");
    }

    [Fact]
    public async Task Rights_from_the_directory_run_out_everywhere_and_local_ones_do_not()
    {
        _directory.Set(1, UserRole.Agent);
        _directory.Set(2);
        await RunAsync();
        var (agent, _) = await PretendSignInAsync(1);
        using var _1 = agent;
        var ticket = await _admin.PostAsync<TicketDetail>("/api/v1/tickets", new CreateTicketRequest("Any", "Text", TicketType.Request, TicketCategory.Access, RequesterId: _admin.User.Id));
        var assign = new UpdateTicketRequest(1, AssigneeId: (await UserAsync(1)).Id);

        _directory.Fails = "unreachable_or_untrusted";
        _lab.Clock.Advance(TimeSpan.FromHours(23));
        Assert.Equal((DirectoryOutcome.Failed, "unreachable_or_untrusted"), ((await RunAsync()).Outcome, (await RunAsync()).ErrorCode));
        await agent.ListAsync(); // A short outage is nobody's problem.

        // The time runs out in the middle of a change.
        using (var late = await _lab.Gate.HoldAsync("FROM tickets", () => agent.Post($"/api/v1/tickets/{ticket.Summary.Id}/comments", new AddCommentRequest("late", false)), () =>
        {
            _lab.Clock.Advance(TimeSpan.FromHours(2));
            return Task.CompletedTask;
        })) await Task.FromResult(late).ShouldFailAsync(401, "unauthenticated");
        await agent.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
        using var admin = await _lab.AdminAsync();
        await admin.Patch($"/api/v1/tickets/{ticket.Summary.Id}", assign).ShouldFailAsync(422, "assignee_invalid");
        Assert.DoesNotContain(await admin.GetAsync<List<Person>>("/api/v1/people/assignable"), p => p.DisplayName == "Person 1");
        Assert.DoesNotContain(await admin.GetAsync<List<Person>>("/api/v1/people/requesters"), p => p.DisplayName == "Person 2");
        var expired = await admin.GetAsync<DirectoryStatus>("/api/v1/directory");
        Assert.True(expired.ExpiresAt < _lab.Clock.GetUtcNow() && expired.Active == 0);

        _directory.Fails = null;
        await RunAsync();
        await agent.ListAsync();
        await admin.PatchAsync<TicketDetail>($"/api/v1/tickets/{ticket.Summary.Id}", assign);

        // A clock that ran far ahead once must not leave rights that never run out.
        _lab.Clock.Advance(TimeSpan.FromDays(-3));
        await agent.Get("/api/v1/tickets").ShouldFailAsync(401, "unauthenticated");
    }

    [Fact]
    public async Task Many_losses_wait_for_an_approval_that_applies_exactly_what_was_shown()
    {
        for (var i = 1; i <= 3; i++) _directory.Set(i, UserRole.Agent);
        for (var i = 4; i <= 250; i++) _directory.Set(i);
        await RunAsync();
        var all = _directory.People.ToDictionary();
        for (var i = 1; i <= 240; i++) _directory.People.Remove(i);
        var stopped = await RunAsync();
        Assert.Equal((DirectoryOutcome.Stopped, "too_many_losses", 240, 3), (stopped.Outcome, stopped.ErrorCode, stopped.Losses, stopped.LostAgents));
        Assert.Equal(0, await BlockedAsync());

        // The same list again is the same question, and a trial is none at all.
        Assert.Equal(stopped.Id, (await RunAsync()).Id);
        for (var i = 0; i < 11; i++) await RunAsync(trial: true);
        var status = await StatusAsync();
        Assert.Equal((stopped.Id, 240, 250, 250, 0), (status.Waiting!.Id, status.Waiting.Losses, status.Waiting.Active, status.Active, status.Blocked));
        var path = $"/api/v1/directory/runs/{stopped.Id}/changes";
        var pages = await Task.WhenAll(Enumerable.Range(1, 3).Select(n => _admin.GetAsync<Page<DirectoryChange>>($"{path}?pageSize=100&page={n}")));
        Assert.Equal((240, 240), (pages[0].Total, pages.SelectMany(p => p.Items).Select(c => c.Username).Distinct().Count())); // Everyone can be looked at.

        // A list that differs anywhere is another list, also when it would do the same.
        _directory.Set(999, enabled: false);
        var other = await RunAsync();
        Assert.Equal((240, false), (other.Losses, other.Id == stopped.Id));
        await Approve(stopped.Id).ShouldFailAsync(409, "run_outdated");
        // Other people, fewer people, or another kind of loss: each is a new question, and the old one can no longer be answered.
        _directory.People[1] = all[1];
        var fewer = await RunAsync();
        Assert.NotEqual(stopped.Id, fewer.Id);
        await Approve(stopped.Id).ShouldFailAsync(409, "run_outdated");
        _directory.People[1] = all[1] with { Role = UserRole.Requester };
        var weaker = await RunAsync();
        Assert.Equal(240, weaker.Losses);
        await Approve(fewer.Id).ShouldFailAsync(409, "run_outdated");

        // Approving applies the list that was shown, now. What the directory says meanwhile plays no part.
        _directory.People.Clear();
        (await Approve(weaker.Id)).EnsureSuccessStatusCode();
        Assert.Equal(239, await BlockedAsync());
        Assert.Equal((false, UserRole.Requester), ((await UserAsync(1)).Blocked, (await UserAsync(1)).Role));
        await Approve(weaker.Id).ShouldFailAsync(409, "run_outdated");
        Assert.Null((await StatusAsync()).Waiting);
        Assert.Equal(DirectoryOutcome.Stopped, (await RunAsync()).Outcome); // An approval is for one list only.
        Assert.Equal(11, (await StatusAsync()).Active);
        Assert.Contains((await _admin.GetAsync<Page<AuditEntry>>("/api/v1/audit?pageSize=1")).Items, a => a is { Action: "directory.approve", Actor: "Administrator" });
    }

    [Fact]
    public async Task A_username_can_be_handed_over_and_a_swap_changes_nothing()
    {
        for (var i = 1; i <= 3; i++) _directory.Set(i);
        await RunAsync();
        foreach (var (id, name) in new[] { (1, "person.2"), (2, "person.3"), (3, "someone.new") }) _directory.People[id] = _directory.People[id] with { Username = name };
        Assert.Equal((DirectoryOutcome.Done, 0), ((await RunAsync()).Outcome, (await RunAsync()).Conflicts));
        Assert.Equal(("person.2", "PERSON.3", "someone.new"), ((await UserAsync(1)).UserName, (await UserAsync(2)).NormalizedUserName, (await UserAsync(3)).UserName));
        (_directory.People[1], _directory.People[2]) = (_directory.People[1] with { Username = "person.3" }, _directory.People[2] with { Username = "person.2" });
        Assert.Equal(2, (await RunAsync()).Conflicts);
        Assert.Equal("person.2", (await UserAsync(1)).UserName);
    }

    [Fact]
    public async Task The_security_id_that_will_decide_a_sign_in_is_never_replaced()
    {
        _directory.Set(1);
        _directory.Set(3);
        await RunAsync();
        _directory.People[1] = _directory.People[1] with { SecurityId = Domain + "-500" };
        _directory.Set(2);
        _directory.People[2] = _directory.People[2] with { SecurityId = Domain + "-1001" }; // The one of Person 1.
        var run = await RunAsync();
        Assert.Equal((DirectoryOutcome.Done, 2), (run.Outcome, run.Conflicts));
        Assert.True((await UserAsync(1)).Blocked); // No access until someone knows what happened.
        Assert.Equal([Domain + "-1001", Domain + "-1003"], await _lab.DbAsync(db => db.ExternalIdentities.OrderBy(i => i.Subject).Select(i => i.SecurityId!).ToListAsync(Ct)));
    }

    [Fact]
    public async Task Small_steps_add_up_over_a_day()
    {
        for (var i = 1; i <= 20; i++) _directory.Set(i);
        await RunAsync();
        _lab.Clock.Advance(TimeSpan.FromHours(23)); // The first list counts as today's until a day has passed.
        await RunAsync();
        _lab.Clock.Advance(TimeSpan.FromHours(2));
        for (var i = 1; i <= 3; i++) _directory.People.Remove(i);
        Assert.Equal(DirectoryOutcome.Done, (await RunAsync()).Outcome);
        _directory.People.Remove(4);
        Assert.Equal(DirectoryOutcome.Done, (await RunAsync()).Outcome); // Four of 20 are exactly the limit.
        _directory.People.Remove(5);
        Assert.Equal((DirectoryOutcome.Stopped, 4), ((await RunAsync()).Outcome, await BlockedAsync()));
        // Putting people back and taking others does not reset the count.
        for (var i = 1; i <= 5; i++) _directory.Set(i);
        await RunAsync();
        _directory.People.Remove(6);
        Assert.Equal(DirectoryOutcome.Stopped, (await RunAsync()).Outcome);
        _lab.Clock.Advance(TimeSpan.FromHours(20));
        _directory.Set(6);
        await RunAsync();
        _lab.Clock.Advance(TimeSpan.FromHours(5));
        _directory.People.Remove(6);
        Assert.Equal(DirectoryOutcome.Done, (await RunAsync()).Outcome);
    }

    [Fact]
    public async Task Many_new_agents_wait_for_an_approval()
    {
        for (var i = 1; i <= 5; i++) _directory.Set(i);
        await RunAsync();
        for (var i = 1; i <= 5; i++) _directory.Set(i, UserRole.Agent);
        var run = await RunAsync();
        Assert.Equal((DirectoryOutcome.Stopped, "too_many_agents", 5), (run.Outcome, run.ErrorCode, run.NewAgents));
        Assert.Equal(UserRole.Requester, (await UserAsync(1)).Role);
        (await Approve(run.Id)).EnsureSuccessStatusCode();
        Assert.Equal(UserRole.Agent, (await UserAsync(1)).Role);
    }

    [Fact]
    public async Task A_trial_shows_everything_and_changes_nothing()
    {
        _directory.Set(1, name: "Admin");
        _directory.Set(2, UserRole.Agent);
        var run = await RunAsync(trial: true);
        Assert.Equal((true, 1, 1), (run.Trial, run.Changes, run.Conflicts));
        var status = await StatusAsync();
        Assert.Equal((0, null, null), (status.Active, status.LastGoodRunAt, status.Waiting));
        var changes = await _admin.GetAsync<Page<DirectoryChange>>($"/api/v1/directory/runs/{run.Id}/changes");
        Assert.Equal([DirectoryChangeKind.Conflict, DirectoryChangeKind.Create], changes.Items.Select(d => d.Kind));
        await RunAsync();
        var admin = await _lab.DbAsync(db => db.Users.SingleAsync(u => u.UserName == "admin", Ct));
        Assert.Equal((UserRole.Admin, AccountSource.Local, "Administrator"), (admin.Role, admin.Source, admin.DisplayName));
        await _admin.Get($"/api/v1/directory/runs/{Guid.NewGuid()}/changes").ShouldFailAsync(404, "not_found");
    }

    [Fact]
    public async Task Another_domain_is_refused_once_one_is_known()
    {
        _directory.Set(1);
        await RunAsync();
        _directory.In = "S-1-5-21-9-9-9";
        _directory.People.Clear();
        _directory.Set(1, UserRole.Agent);
        Assert.Equal((DirectoryOutcome.Failed, "other_domain"), ((await RunAsync()).Outcome, (await RunAsync()).ErrorCode));
        Assert.Equal(UserRole.Requester, (await UserAsync(1)).Role);
    }

    [Fact]
    public async Task Of_two_connectors_the_later_reading_wins()
    {
        _directory.Set(1);
        await RunAsync();
        // The first one starts to read, sees Person 1 as a requester, and is slow.
        var slow = new MadeUp();
        slow.Set(1);
        var (reading, go) = (new TaskCompletionSource(), new TaskCompletionSource());
        slow.While = async () => { reading.SetResult(); await go.Task; };
        var first = Sender(slow).SendAsync(false, Ct);
        await reading.Task;
        _directory.Set(1, UserRole.Agent);
        var second = Sender().SendAsync(false, Ct);
        await Task.Delay(300, Ct);
        Assert.False(second.IsCompleted); // Waits its turn, so that it also reads later.
        go.SetResult();
        await Task.WhenAll(first, second);
        await ApplyAsync();
        Assert.Equal(UserRole.Agent, (await UserAsync(1)).Role);
    }

    [Fact]
    public async Task Only_the_newest_list_counts_whatever_arrives_late()
    {
        _directory.Set(1);
        await Sender().SendAsync(false, Ct);
        _directory.Set(1, UserRole.Agent);
        var newest = await Sender().SendAsync(false, Ct);
        Assert.True(await _lab.App.Services.GetRequiredService<DirectoryWorker>().StepAsync(Ct));
        Assert.False(await _lab.App.Services.GetRequiredService<DirectoryWorker>().StepAsync(Ct)); // The older one was closed with it.
        Assert.Equal(UserRole.Agent, (await UserAsync(1)).Role);
        Assert.Equal(newest, (await NewestAsync()).SnapshotId);

        // Handed in before, but visible only now.
        await _lab.DbAsync(db => db.Database.ExecuteSqlRawAsync($$"""
            INSERT INTO directory_snapshots (id, trial, domain, people_json, sequence) OVERRIDING SYSTEM VALUE VALUES (gen_random_uuid(), false, '{{Domain}}', '[]', 0)
            """, Ct));
        await ApplyAsync();
        Assert.Equal("superseded", (await NewestAsync()).ErrorCode);
        Assert.False((await UserAsync(1)).Blocked);
    }

    [Fact]
    public async Task An_older_list_does_not_step_in_when_the_newest_fails()
    {
        _directory.Set(1);
        await RunAsync();
        _directory.Set(1, UserRole.Agent);
        await Sender().SendAsync(false, Ct); // Older, with more rights.
        _directory.Set(1);
        await Sender().SendAsync(false, Ct);
        _lab.Gate.FailWhen("FROM external_identities");
        await _lab.App.Services.GetRequiredService<DirectoryWorker>().StepAsync(Ct);
        _lab.Gate.FailWhen(null);
        await ApplyAsync();
        Assert.Equal((DirectoryOutcome.Failed, "internal_error"), ((await NewestAsync()).Outcome, (await NewestAsync()).ErrorCode));
        Assert.Equal(UserRole.Requester, (await UserAsync(1)).Role);
    }

    [Fact]
    public async Task The_inbox_is_small()
    {
        for (var i = 0; i < 5; i++) await AsConnectorAsync("INSERT INTO directory_snapshots (id, trial) VALUES (gen_random_uuid(), true)");
        Assert.Equal(PostgresErrorCodes.ProgramLimitExceeded, (await Assert.ThrowsAsync<PostgresException>(() => AsConnectorAsync("INSERT INTO directory_snapshots (id, trial) VALUES (gen_random_uuid(), true)"))).SqlState);
        await ApplyAsync();
        await AsConnectorAsync("INSERT INTO directory_snapshots (id, trial) VALUES (gen_random_uuid(), true)");
        var large = await Assert.ThrowsAsync<PostgresException>(() => AsConnectorAsync("INSERT INTO directory_snapshots (id, trial, people_json) VALUES (gen_random_uuid(), true, to_jsonb(repeat('x', 9000000)))"));
        Assert.Equal("ck_directory_snapshots_size", large.ConstraintName);
    }

    [Fact]
    public async Task A_busy_database_does_not_cost_a_list()
    {
        _directory.Set(1);
        await Sender().SendAsync(false, Ct);
        var worker = _lab.App.Services.GetRequiredService<DirectoryWorker>();
        _lab.Gate.FailWhen("pg_advisory_xact_lock(1)", new PostgresException("canceled", "ERROR", "ERROR", PostgresErrorCodes.QueryCanceled));
        for (var i = 0; i < 3; i++) Assert.False(await worker.StepAsync(Ct));
        _lab.Gate.FailWhen(null);
        Assert.True(await worker.StepAsync(Ct));
        Assert.Equal(DirectoryOutcome.Done, (await NewestAsync()).Outcome);
    }

    [Fact]
    public async Task Names_disappear_also_when_the_connector_is_gone()
    {
        for (var i = 1; i <= 10; i++) _directory.Set(i);
        await RunAsync();
        for (var i = 1; i <= 5; i++) _directory.People.Remove(i);
        var waiting = await RunAsync();
        Assert.Equal(1, await _lab.DbAsync(db => db.DirectorySnapshots.CountAsync(s => s.PeopleJson != null, Ct)));
        _lab.Clock.Advance(TimeSpan.FromHours(25));
        await ApplyAsync();
        Assert.Equal(0, await _lab.DbAsync(db => db.DirectorySnapshots.CountAsync(s => s.PeopleJson != null, Ct)));
        using var admin = await _lab.AdminAsync();
        Assert.Null((await admin.GetAsync<DirectoryStatus>("/api/v1/directory")).Waiting);
        // The same list again after that is a question that can be answered.
        var again = await RunAsync();
        Assert.NotEqual(waiting.Id, again.Id);
        Assert.Equal(again.Id, (await admin.GetAsync<DirectoryStatus>("/api/v1/directory")).Waiting!.Id);
        (await admin.Post($"/api/v1/directory/runs/{again.Id}/approve")).EnsureSuccessStatusCode();
        Assert.Equal(5, await BlockedAsync());
        await admin.Post($"/api/v1/directory/runs/{waiting.Id}/approve").ShouldFailAsync(409, "run_outdated"); // A day old is too old to act on.
        _lab.Clock.Advance(TimeSpan.FromDays(30));
        await ApplyAsync();
        Assert.Equal((0, 0), (await _lab.DbAsync(db => db.DirectoryRuns.CountAsync(Ct)), await _lab.DbAsync(db => db.DirectorySnapshots.CountAsync(Ct))));
    }

    [Fact]
    public async Task An_expired_question_does_not_come_back_under_its_old_number()
    {
        for (var i = 1; i <= 10; i++) _directory.Set(i);
        await RunAsync();
        for (var i = 1; i <= 5; i++) _directory.People.Remove(i);
        _lab.Clock.Advance(TimeSpan.FromMinutes(61));
        var waiting = await RunAsync(); // Tidies up as well, and then not again for an hour.
        _lab.Clock.Advance(TimeSpan.FromHours(23.5));
        await ApplyAsync();
        _lab.Clock.Advance(TimeSpan.FromMinutes(40));
        var again = await RunAsync();
        Assert.Equal((DirectoryOutcome.Stopped, false), (again.Outcome, again.Id == waiting.Id));
        using var admin = await _lab.AdminAsync(); // The first sign-in is long over.
        await admin.Post($"/api/v1/directory/runs/{waiting.Id}/approve").ShouldFailAsync(409, "run_outdated");
    }

    [Fact]
    public async Task After_the_connector_was_turned_off_nothing_that_was_handed_in_changes_an_account()
    {
        for (var i = 1; i <= 10; i++) _directory.Set(i);
        await RunAsync();
        // One list waits for an approval, and a promotion was handed in just before.
        for (var i = 1; i <= 5; i++) _directory.People.Remove(i);
        var waiting = await RunAsync();
        Assert.Equal(waiting.Id, (await StatusAsync()).Waiting!.Id);
        for (var i = 1; i <= 5; i++) _directory.Set(i);
        _directory.Set(6, UserRole.Agent);
        await Sender().SendAsync(false, Ct);

        _lab.Options.DirectoryEnabled = false;
        await using var off = await _lab.RestartAsync();
        var worker = off.App.Services.GetRequiredService<DirectoryWorker>();
        using var admin = await off.AdminAsync();
        Assert.Null((await admin.GetAsync<DirectoryStatus>("/api/v1/directory")).Waiting);
        await admin.Post($"/api/v1/directory/runs/{waiting.Id}/approve").ShouldFailAsync(409, "directory_off");
        while (await worker.StepAsync(Ct)) { }
        Assert.Equal((DirectoryOutcome.Failed, "directory_off"), ((await NewestAsync()).Outcome, (await NewestAsync()).ErrorCode));
        Assert.Equal((UserRole.Requester, 0), ((await UserAsync(6)).Role, await BlockedAsync()));
        Assert.Equal(0, await off.DbAsync(db => db.DirectorySnapshots.CountAsync(s => s.PeopleJson != null, Ct))); // Nobody needs the names any more.

        // Turning it on again does not bring them back either. Only a new list counts.
        off.Options.DirectoryEnabled = true;
        while (await worker.StepAsync(Ct)) { }
        await admin.Post($"/api/v1/directory/runs/{waiting.Id}/approve").ShouldFailAsync(409, "run_outdated");
        Assert.Equal((UserRole.Requester, 0), ((await UserAsync(6)).Role, await BlockedAsync()));
        await Sender().SendAsync(false, Ct);
        while (await worker.StepAsync(Ct)) { }
        Assert.Equal(UserRole.Agent, (await UserAsync(6)).Role);
    }

    [Fact]
    public async Task A_waiting_list_that_lost_its_names_is_not_offered_for_approval()
    {
        for (var i = 1; i <= 10; i++) _directory.Set(i);
        await RunAsync();
        for (var i = 1; i <= 5; i++) _directory.People.Remove(i);
        var waiting = await RunAsync();
        Assert.Equal(waiting.Id, (await StatusAsync()).Waiting!.Id);

        // Off and on again on the same day, and nothing new was handed in.
        _lab.Options.DirectoryEnabled = false;
        await using var again = await _lab.RestartAsync();
        while (await again.App.Services.GetRequiredService<DirectoryWorker>().StepAsync(Ct)) { }
        again.Options.DirectoryEnabled = true;
        using var admin = await again.AdminAsync();
        var status = await admin.GetAsync<DirectoryStatus>("/api/v1/directory");
        Assert.Equal((waiting.Id, DirectoryOutcome.Stopped), (status.Runs[0].Id, status.Runs[0].Outcome)); // Still the newest run.
        Assert.Null(status.Waiting);
        await admin.Post($"/api/v1/directory/runs/{waiting.Id}/approve").ShouldFailAsync(409, "run_outdated");
    }

    [Fact]
    public async Task Without_the_connector_rights_from_the_directory_end_after_a_day()
    {
        _directory.Set(1);
        await RunAsync();
        _lab.Options.DirectoryEnabled = false;
        await ApplyAsync();
        _lab.Clock.Advance(TimeSpan.FromHours(23));
        Assert.True(await HasAccessAsync(1));
        _lab.Clock.Advance(TimeSpan.FromHours(2));
        Assert.False(await HasAccessAsync(1));
    }

    private async Task<int> AsConnectorAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_lab.Options.DirectoryConnectionString());
        await connection.OpenAsync(Ct);
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteNonQueryAsync(Ct);
    }

    [Theory]
    [InlineData("SELECT id FROM users")]
    [InlineData("UPDATE users SET role = 'Agent'")]
    [InlineData("INSERT INTO users (id) VALUES (gen_random_uuid())")]
    [InlineData("SELECT * FROM tickets")]
    [InlineData("SELECT * FROM sessions")]
    [InlineData("SELECT * FROM external_identities")]
    [InlineData("INSERT INTO external_identities (id, provider, subject, user_id) VALUES (gen_random_uuid(), 'ActiveDirectory', 'x', gen_random_uuid())")]
    [InlineData("INSERT INTO audit_events (at, actor, action, target_type, outcome, details_json) VALUES (now(), 'x', 'x', 'x', 'x', '{}')")]
    [InlineData("UPDATE server_state SET last_directory_run_at = now()")]
    [InlineData("SELECT * FROM server_state")]
    [InlineData("INSERT INTO directory_runs (id) VALUES (gen_random_uuid())")]
    [InlineData("UPDATE directory_runs SET approved_at = now()")]
    [InlineData("DELETE FROM directory_runs")]
    [InlineData("SELECT changes_json FROM directory_runs")]
    [InlineData("SELECT people_json FROM directory_snapshots")]
    [InlineData("UPDATE directory_snapshots SET people_json = '[]'")]
    [InlineData("DELETE FROM directory_snapshots")]
    [InlineData("INSERT INTO directory_snapshots (id, trial, received_at) VALUES (gen_random_uuid(), false, now() + interval '1 year')")]
    [InlineData("INSERT INTO directory_snapshots (id, trial, sequence) OVERRIDING SYSTEM VALUE VALUES (gen_random_uuid(), false, 1)")]
    [InlineData("INSERT INTO directory_snapshots (id, trial, run_id) VALUES (gen_random_uuid(), false, gen_random_uuid())")]
    [InlineData("CREATE TEMPORARY TABLE users (id int)")]
    [InlineData("CREATE TABLE extra (id int)")]
    public async Task The_connectors_database_login_can_only_hand_in_a_list(string sql) =>
        Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, (await Assert.ThrowsAsync<PostgresException>(() => AsConnectorAsync(sql))).SqlState);

    [Fact]
    public async Task A_forged_list_is_refused_as_a_whole_and_does_not_hold_up_the_next()
    {
        _directory.Set(1);
        await RunAsync();
        string Person(string id, string more = "\"role\":\"agent\"", string sid = Domain + "-7", string name = "x") => $$"""{"subject":"{{id}}","securityId":"{{sid}}","username":"{{name}}","name":"X","enabled":true,{{more}}}""";
        var good = Person(MadeUp.Id(7));
        string[] bad =
        [
            "null", "{}", "[null]", $"[{good},{good}]", $"[{Person(MadeUp.Id(7), "\"role\":\"admin\"")}]", $"[{Person(MadeUp.Id(7), "\"role\":\"agent\",\"password\":\"x\"")}]", $"[{Person("not-a-guid")}]",
            $"[{Person(MadeUp.Id(7), sid: "S-1-5-21-9-9-9-7")}]", $"[{Person(MadeUp.Id(7), sid: Domain + "-7-7")}]", $"[{Person(MadeUp.Id(7), sid: Domain + "-07")}]", $"[{Person("ABCDEF00-0000-0000-0000-000000000007")}]", $"[{Person(MadeUp.Id(7), name: new string('x', 65))}]", $"[{Person(MadeUp.Id(7), name: "a\\nb")}]", $"[{Person(MadeUp.Id(7), name: "")}]",
        ];
        foreach (var people in bad)
        {
            await AsConnectorAsync($"INSERT INTO directory_snapshots (id, trial, domain, people_json) VALUES (gen_random_uuid(), false, '{Domain}', '{people}')");
            await ApplyAsync();
            var run = await NewestAsync();
            Assert.True((DirectoryOutcome.Failed, "snapshot_invalid") == (run.Outcome, run.ErrorCode), people);
        }
        // An error code is shown to administrators, so it cannot carry any text the connector likes.
        foreach (var code in new[] { "Call 555-0100 now", "superseded", "too_many_losses" })
        {
            await AsConnectorAsync($"INSERT INTO directory_snapshots (id, trial, error_code) VALUES (gen_random_uuid(), false, '{code}')");
            await ApplyAsync();
            Assert.Equal("internal_error", (await NewestAsync()).ErrorCode);
        }
        await AsConnectorAsync("INSERT INTO directory_snapshots (id, trial, domain, people_json) VALUES (gen_random_uuid(), false, 'S-1-5-21-1-2-9999999999', '[]')");
        await ApplyAsync();
        Assert.Equal("snapshot_invalid", (await NewestAsync()).ErrorCode);
        // And a server that fails on one list goes on with the next.
        await Sender().SendAsync(false, Ct);
        _lab.Gate.FailWhen("FROM external_identities");
        await _lab.App.Services.GetRequiredService<DirectoryWorker>().StepAsync(Ct);
        _lab.Gate.FailWhen(null);
        Assert.Equal((DirectoryOutcome.Failed, "internal_error"), ((await NewestAsync()).Outcome, (await NewestAsync()).ErrorCode));
        Assert.Equal(DirectoryOutcome.Done, (await RunAsync()).Outcome);
        Assert.Equal(1, await _lab.DbAsync(db => db.Users.CountAsync(u => u.Source == AccountSource.Directory, Ct)));
    }

    [Fact]
    public async Task A_list_that_waited_too_long_is_not_news()
    {
        _directory.Set(1);
        await RunAsync();
        var before = (await StatusAsync()).LastGoodRunAt;
        await Sender().SendAsync(false, Ct);
        await _lab.DbAsync(db => db.DirectorySnapshots.Where(s => s.RunId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.ReceivedAt, DateTimeOffset.UtcNow.AddHours(-25)), Ct));
        await ApplyAsync();
        Assert.Equal("too_old", (await NewestAsync()).ErrorCode);
        await Sender().SendAsync(false, Ct);
        await _lab.DbAsync(db => db.DirectorySnapshots.Where(s => s.RunId == null).ExecuteUpdateAsync(s => s.SetProperty(x => x.ReceivedAt, DateTimeOffset.UtcNow.AddHours(-5)), Ct));
        await ApplyAsync();
        Assert.True((await StatusAsync()).LastGoodRunAt < before!.Value.AddHours(-4)); // Counts from when it was handed in.
    }

    [Fact]
    public async Task Nobody_can_make_a_directory_account_an_administrator_or_give_it_a_password()
    {
        _directory.Set(1);
        await RunAsync();
        foreach (var sql in new[] { "UPDATE users SET role = 'Admin' WHERE source = 'Directory'", "UPDATE users SET password_hash = 'x' WHERE source = 'Directory'" })
            Assert.Equal("ck_users_directory", (await Assert.ThrowsAsync<PostgresException>(() => _lab.DbAsync(db => db.Database.ExecuteSqlRawAsync(sql, Ct)))).ConstraintName);
    }
}
