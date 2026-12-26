using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Connector;

/// <summary>
/// Runs in the server and decides what happens with a list from the connector. The list is a claim by the least trusted
/// part, so it is checked like any other input, and the limits here hold whatever the connector does.
/// </summary>
public sealed partial class DirectoryApply(AppDb db, ServerOptions options, TimeProvider clock)
{
    private const int MostPeople = 20_000;
    private static readonly TimeSpan Keep = TimeSpan.FromDays(30), Day = TimeSpan.FromHours(24);

    /// <summary>A checked list. The hash covers all of it, so equal hashes mean equal lists.</summary>
    private sealed record Checked(string Domain, IReadOnlyList<DirectoryPerson> People, string Hash);

    /// <summary>The newest list nobody has worked on. Older ones are news of yesterday and are closed together with it.</summary>
    public Task<Guid?> NextAsync(CancellationToken ct) => db.DirectorySnapshots.Where(s => s.RunId == null).OrderBy(s => s.Trial).ThenByDescending(s => s.Sequence).Select(s => (Guid?)s.Id).FirstOrDefaultAsync(ct);

    public async Task ApplyAsync(Guid id, CancellationToken ct)
    {
        var snapshot = await db.DirectorySnapshots.SingleAsync(s => s.Id == id, ct);
        var list = Read(snapshot); // Before the lock, because everyone who assigns a ticket would wait for it.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(ct);
        if (!await db.DirectorySnapshots.AnyAsync(s => s.Id == id && s.RunId == null, ct)) return;
        // A list can become visible after a later one, because a transaction took longer. It is too late then.
        var superseded = !snapshot.Trial && snapshot.Sequence <= await db.ServerState.Select(s => s.DirectorySequence).SingleAsync(ct);
        var received = await ReceivedAsync(id, ct);
        var (plan, problem) = superseded ? (null, "superseded") : await PlanAsync(snapshot, list, received, ct);
        var waiting = await NewestAsync(ct) is { Outcome: DirectoryOutcome.Stopped } newest ? newest : null;

        // After a day the question has to be asked anew, whether or not the list that was shown was tidied away already.
        var stillThere = waiting is not null && waiting.ReceivedAt > clock.GetUtcNow() - Day && await db.DirectorySnapshots.AnyAsync(s => s.Id == waiting.SnapshotId && s.PeopleJson != null, ct);
        if (!snapshot.Trial && stillThere && list is not null && plan is not null && waiting!.ListHash == list.Hash && waiting.PlanHash == plan.Hash)
        {
            // Word for word the list that already waits. It only shows that the list is still true.
            (waiting.ReceivedAt, snapshot.RunId, snapshot.PeopleJson) = (received, waiting.Id, null);
        }
        else
        {
            var outcome = plan is null ? DirectoryOutcome.Failed : plan.Stop is not null ? DirectoryOutcome.Stopped : DirectoryOutcome.Done;
            var run = new DirectoryRun
            {
                SnapshotId = id, ReceivedAt = received, FinishedAt = clock.GetUtcNow(), Trial = snapshot.Trial, Outcome = outcome, ErrorCode = problem ?? plan?.Stop, Found = list?.People.Count ?? 0,
                Active = plan?.Active ?? 0, Changes = plan is null ? 0 : plan.Changes.Count - plan.Conflicts, Conflicts = plan?.Conflicts ?? 0, Losses = plan?.Losses ?? 0,
                LostAgents = plan?.LostAgents ?? 0, NewAgents = plan?.NewAgents ?? 0, ActiveChange = plan?.ActiveChange ?? 0,
                ChangesJson = JsonSerializer.Serialize(plan?.Changes ?? [], Json.Options), PlanHash = plan?.Hash ?? "", ListHash = list?.Hash ?? "",
            };
            db.DirectoryRuns.Add(run);
            snapshot.RunId = run.Id;
            if (!snapshot.Trial && outcome == DirectoryOutcome.Done) await WriteAsync(plan!, list!.Domain, received, "limits", ct);
            // Names are only kept while a decision about them is open.
            if (snapshot.Trial || outcome != DirectoryOutcome.Stopped) snapshot.PeopleJson = null;
            if (!snapshot.Trial && waiting is not null && !superseded) await db.DirectorySnapshots.Where(s => s.Id == waiting.SnapshotId).ExecuteUpdateAsync(s => s.SetProperty(x => x.PeopleJson, (string?)null), ct);
        }
        await db.SaveChangesAsync(ct);
        if (!superseded) await CloseOlderAsync(snapshot, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Whatever became of this list, even if it failed: nothing older may be applied after it.</summary>
    private async Task CloseOlderAsync(DirectorySnapshot snapshot, CancellationToken ct)
    {
        if (snapshot.Trial) return;
        await db.ServerState.Where(s => s.DirectorySequence < snapshot.Sequence).ExecuteUpdateAsync(s => s.SetProperty(x => x.DirectorySequence, snapshot.Sequence), ct);
        await db.DirectorySnapshots.Where(s => s.RunId == null && !s.Trial && s.Sequence < snapshot.Sequence).ExecuteUpdateAsync(s => s.SetProperty(x => x.RunId, snapshot.RunId).SetProperty(x => x.PeopleJson, (string?)null), ct);
    }

    /// <summary>Closes exactly this list, so that it does not hold up others.</summary>
    public async Task GiveUpAsync(Guid id, string reason, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(ct);
        if (await db.DirectorySnapshots.SingleOrDefaultAsync(s => s.Id == id && s.RunId == null, ct) is not { } snapshot) return;
        var now = clock.GetUtcNow();
        var run = new DirectoryRun { SnapshotId = id, ReceivedAt = now, FinishedAt = now, Trial = snapshot.Trial, Outcome = DirectoryOutcome.Failed, ErrorCode = reason, ChangesJson = "[]", PlanHash = "", ListHash = "" };
        db.DirectoryRuns.Add(run);
        (snapshot.RunId, snapshot.PeopleJson) = (run.Id, null);
        await db.SaveChangesAsync(ct);
        await CloseOlderAsync(snapshot, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>
    /// For a server without the connector. Without its names a list cannot be applied or approved any more, also not after the
    /// connector was turned on again.
    /// </summary>
    public Task ForgetAsync(CancellationToken ct) => db.DirectorySnapshots.Where(s => s.PeopleJson != null).ExecuteUpdateAsync(s => s.SetProperty(x => x.PeopleJson, (string?)null), ct);

    /// <summary>Applies exactly the list that was reviewed, now. Nothing is approved in advance.</summary>
    public async Task ApproveAsync(Guid runId, Caller caller, Audit audit, CancellationToken ct)
    {
        if (!options.DirectoryEnabled) throw ApiException.Conflict("directory_off", "The directory connector is turned off on this server.");
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await LockAsync(ct);
        var now = clock.GetUtcNow(); // After the wait for the lock.
        await db.StillAllowedAsync(caller, options, now, ct, changesAccounts: true);
        var run = await NewestAsync(ct);
        if (run is not { Outcome: DirectoryOutcome.Stopped } || run.Id != runId) throw Outdated();
        var snapshot = await db.DirectorySnapshots.SingleAsync(s => s.Id == run.SnapshotId, ct);
        var list = Read(snapshot);
        var (plan, _) = await PlanAsync(snapshot, list, run.ReceivedAt, ct);
        // Accounts can have changed here since, for instance a username that is taken now.
        if (plan is null || plan.Hash != run.PlanHash || list!.Hash != run.ListHash) throw Outdated();
        await WriteAsync(plan, list.Domain, run.ReceivedAt, "approval", ct);
        (run.Outcome, run.ApprovedAt, run.ApprovedBy, snapshot.PeopleJson) = (DirectoryOutcome.Done, now, caller.DisplayName, null);
        audit.Add(caller.Actor, "directory.approve", "directory_run", runId);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        static ApiException Outdated() => ApiException.Conflict("run_outdated", "The situation has changed. Look at the newest run.");
    }

    /// <summary>Runs on its own schedule, so that names also disappear when the connector is switched off.</summary>
    public async Task CleanAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var (day, old) = (now - Day, now - Keep);
        await db.DirectorySnapshots.Where(s => s.PeopleJson != null && db.DirectoryRuns.Any(r => r.Id == s.RunId && r.ReceivedAt < day)).ExecuteUpdateAsync(s => s.SetProperty(x => x.PeopleJson, (string?)null), ct);
        await db.DirectorySnapshots.Where(s => s.RunId != null && db.DirectoryRuns.Any(r => r.Id == s.RunId && r.ReceivedAt < old)).ExecuteDeleteAsync(ct);
        await db.DirectoryRuns.Where(r => r.ReceivedAt < old).ExecuteDeleteAsync(ct);
    }

    // The same lock as every account change by an administrator.
    private Task LockAsync(CancellationToken ct) => db.Database.ExecuteSqlAsync($"SELECT pg_advisory_xact_lock(1)", ct);
    private Task<DirectoryRun?> NewestAsync(CancellationToken ct) => db.DirectoryRuns.Where(r => !r.Trial && r.ErrorCode != "superseded").OrderByDescending(r => r.Sequence).FirstOrDefaultAsync(ct);

    /// <summary>By the clock of the server, but as long ago as the database says. A list that waited while the server was off is not a fresh one.</summary>
    private async Task<DateTimeOffset> ReceivedAsync(Guid id, CancellationToken ct)
    {
        var age = await db.Database.SqlQuery<double>($"SELECT extract(epoch FROM clock_timestamp() - received_at)::float8 AS \"Value\" FROM directory_snapshots WHERE id = {id}").SingleAsync(ct);
        return clock.GetUtcNow().AddSeconds(-age);
    }

    private async Task<(DirectoryPlan? Plan, string? Problem)> PlanAsync(DirectorySnapshot snapshot, Checked? list, DateTimeOffset received, CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        if (snapshot.ErrorCode is { } code) return (null, DirectoryException.Codes.Contains(code) ? code : "internal_error");
        if (list is null) return (null, "snapshot_invalid");
        if (received < now - Day || received > now.AddMinutes(5)) return (null, "too_old");
        var domain = await db.ServerState.Select(s => s.DirectoryDomain).SingleAsync(ct);
        if (domain is not null && domain != list.Domain) return (null, "other_domain");

        var known = await db.ExternalIdentities.AsNoTracking().Where(i => i.Provider == IdentityProvider.ActiveDirectory)
            .Select(i => new KnownAccount(i.UserId, i.Subject, i.SecurityId!, i.User.UserName!, i.User.DisplayName, i.User.Role, i.User.DirectoryBlocked)).ToListAsync(ct);
        var usernames = await db.Users.Select(u => u.UserName!).ToListAsync(ct);
        var fromEntra = await db.ExternalIdentities.Where(i => i.Provider == IdentityProvider.EntraId && i.SecurityId != null && i.User.Source == AccountSource.EntraId).Select(i => i.SecurityId!).ToHashSetAsync(ct);
        // What was approved was looked at by a person, so counting starts again from there.
        var approved = await db.DirectoryRuns.MaxAsync(r => r.ApprovedAt, ct);
        var since = approved > now - Day ? approved.Value : now - Day;
        var recent = await db.DirectoryRuns.Where(r => !r.Trial && r.Outcome == DirectoryOutcome.Done && r.ApprovedAt == null && r.FinishedAt > since).GroupBy(_ => 1)
            .Select(g => new RecentChanges(g.Sum(r => r.ActiveChange), g.Sum(r => r.Losses), g.Sum(r => r.LostAgents), g.Sum(r => r.NewAgents))).SingleOrDefaultAsync(ct) ?? RecentChanges.None;
        return (DirectoryPlanner.Create(list.People, known, usernames, recent, new DirectoryLimits(options.DirectoryMaxPercent, options.DirectoryMinimum), fromEntra), null);
    }

    /// <summary>Returns null if anything at all is not as it should be.</summary>
    private static Checked? Read(DirectorySnapshot snapshot)
    {
        List<DirectoryPerson>? people;
        try { people = JsonSerializer.Deserialize<List<DirectoryPerson>>(snapshot.PeopleJson ?? "null", Json.Options); }
        catch (JsonException) { return null; }
        if (people is null || people.Count > MostPeople || snapshot.Domain is not { } domain || !DomainName().IsMatch(domain) || !domain.Split('-')[4..].All(n => uint.TryParse(n, out _))) return null;
        // Permanent IDs in one spelling only. Two spellings of one ID would be two people.
        var valid = people.All(p => p is not null && Guid.TryParseExact(p.Subject, "D", out var id) && id.ToString("D") == p.Subject && p.Role is UserRole.Requester or UserRole.Agent
            && p.SecurityId.StartsWith(domain + "-", StringComparison.Ordinal) && uint.TryParse(p.SecurityId.AsSpan(domain.Length + 1), out var relative) && p.SecurityId == $"{domain}-{relative}"
            && p.Username.Length is > 0 and <= 64 && TicketRules.CleanLine(p.Username) == p.Username && p.Name.Length <= 80 && TicketRules.CleanLine(p.Name) == p.Name);
        if (!valid || people.DistinctBy(p => p.Subject).Count() != people.Count || people.DistinctBy(p => p.SecurityId).Count() != people.Count) return null;
        var sorted = people.OrderBy(p => p.Subject, StringComparer.Ordinal).ToList();
        return new Checked(domain, sorted, Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { domain, sorted }, Json.Options))));
    }

    private async Task WriteAsync(DirectoryPlan plan, string domain, DateTimeOffset received, string reason, CancellationToken ct)
    {
        // Two steps, because a name may only be taken after its former owner has given it up, whatever the order of the rows.
        var renamed = plan.Updates.Where(u => DirectoryPlanner.Key(u.Username) != DirectoryPlanner.Key(u.Account.Username)).Select(u => u.Account.UserId).ToArray();
        if (renamed.Length > 0) await db.Database.ExecuteSqlAsync($"UPDATE users SET normalized_user_name = '~' || id WHERE id = ANY({renamed}) AND source = 'Directory'", ct);
        if (plan.Updates.Count > 0)
        {
            Guid[] ids = [.. plan.Updates.Select(u => u.Account.UserId)];
            string[] usernames = [.. plan.Updates.Select(u => u.Username)], keys = [.. usernames.Select(DirectoryPlanner.Key)], names = [.. plan.Updates.Select(u => u.Name)], roles = [.. plan.Updates.Select(u => u.Role.ToString())];
            bool[] blocked = [.. plan.Updates.Select(u => u.Blocked)];
            string?[] stamps = [.. plan.Updates.Select(u => u.EndsSessions ? Guid.NewGuid().ToString("N") : null)];
            var count = await db.Database.ExecuteSqlAsync($"""
                UPDATE users u SET user_name = n.user_name, normalized_user_name = n.key, display_name = n.name, role = n.role, directory_blocked = n.blocked,
                    security_stamp = coalesce(n.stamp, u.security_stamp), concurrency_stamp = gen_random_uuid()::text, version = u.version + 1
                FROM unnest({ids}, {usernames}, {keys}, {names}, {roles}, {blocked}, {stamps}) AS n(id, user_name, key, name, role, blocked, stamp)
                WHERE u.id = n.id AND u.source = 'Directory'
                """, ct);
            if (count != ids.Length) throw new InvalidOperationException("Not every planned account was changed.");
        }
        foreach (var update in plan.Updates) Log("directory.update", update.Account.UserId, update.Role, update.Blocked);
        foreach (var person in plan.Creates)
        {
            var user = Migrator.NewUser(person.Username, person.Name, person.Role, null, clock.GetUtcNow(), source: AccountSource.Directory);
            user.NormalizedUserName = DirectoryPlanner.Key(person.Username);
            db.Users.Add(user);
            db.ExternalIdentities.Add(new ExternalIdentity { Provider = IdentityProvider.ActiveDirectory, Subject = person.Subject, SecurityId = person.SecurityId, UserId = user.Id });
            Log("directory.create", user.Id, person.Role, false);
        }
        await db.ServerState.ExecuteUpdateAsync(s => s.SetProperty(x => x.LastDirectoryRunAt, received).SetProperty(x => x.DirectoryDomain, domain), ct);

        void Log(string action, Guid user, UserRole role, bool blocked) => db.AuditEvents.Add(new AuditEvent
        {
            At = clock.GetUtcNow(), Actor = "Directory", Action = action, TargetType = "user", TargetId = user.ToString(), Outcome = "success",
            DetailsJson = JsonSerializer.Serialize(new Dictionary<string, string> { ["role"] = role.ToString().ToLowerInvariant(), ["disabled"] = blocked.ToString(), ["reason"] = reason }),
        });
    }

    [GeneratedRegex(@"\AS-1-5-21(-(0|[1-9]\d{0,9})){3}\z")] private static partial Regex DomainName();
}

/// <summary>Looks for new lists and tidies up. The connector and the server share only the database.</summary>
public sealed class DirectoryWorker(IServiceScopeFactory scopes, ServerOptions options, TimeProvider clock, ILogger<DirectoryWorker> log) : BackgroundService
{
    private const int MostTries = 5;
    private (Guid? Id, int Count) _tries;
    private DateTimeOffset _cleaned;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.DirectoryPollSeconds));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken)) await StepAsync(stoppingToken);
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>One list at most, so that a flood of them cannot keep the server busy. Returns whether there was one.</summary>
    public async Task<bool> StepAsync(CancellationToken ct)
    {
        Guid? id = null;
        try
        {
            if (clock.GetUtcNow() - _cleaned > TimeSpan.FromHours(1))
            {
                await UseAsync(async a => { await a.CleanAsync(ct); return true; });
                _cleaned = clock.GetUtcNow();
            }
            if ((id = await UseAsync(a => a.NextAsync(ct))) is null)
            {
                if (!options.DirectoryEnabled) await UseAsync(async a => { await a.ForgetAsync(ct); return true; });
                return false;
            }
            if (!options.DirectoryEnabled) await UseAsync(async a => { await a.GiveUpAsync(id.Value, "directory_off", ct); return true; });
            else await UseAsync(async a => { await a.ApplyAsync(id.Value, ct); return true; });
            return true;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogError("Directory list not applied: {Type}\n{Stack}", e.GetType().Name, e.StackTrace);
            if (id is null) return false;
            _tries = _tries.Id == id ? (id, _tries.Count + 1) : (id, 1);
            // A busy or restarting database says nothing about the list, so it gets more chances.
            if ((e as NpgsqlException ?? e.InnerException as NpgsqlException) is { } database && MayPass(database) && _tries.Count < MostTries) return false;
        }
        try { await UseAsync(async a => { await a.GiveUpAsync(id.Value, options.DirectoryEnabled ? "internal_error" : "directory_off", ct); return true; }); }
        catch (Exception e) when (e is not OperationCanceledException) { log.LogError("Directory list not closed: {Type}", e.GetType().Name); }
        return true;
    }

    private static bool MayPass(NpgsqlException e) => e.IsTransient || e is not PostgresException p || p.SqlState is PostgresErrorCodes.QueryCanceled or PostgresErrorCodes.LockNotAvailable;

    private async Task<T> UseAsync<T>(Func<DirectoryApply, Task<T>> action)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await action(scope.ServiceProvider.GetRequiredService<DirectoryApply>());
    }
}
