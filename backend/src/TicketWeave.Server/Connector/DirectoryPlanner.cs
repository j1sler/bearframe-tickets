using System.Security.Cryptography;
using System.Text.Json;
using TicketWeave.Server.Domain;
using TicketWeave.Server.Features;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.Server.Connector;

/// <summary>Someone in a mapped group, as the directory describes them now.</summary>
public sealed record DirectoryPerson(string Subject, string SecurityId, string Username, string Name, UserRole Role, bool Enabled);

/// <summary>An account that came from the directory, as it is stored here.</summary>
public sealed record KnownAccount(Guid UserId, string Subject, string SecurityId, string Username, string Name, UserRole Role, bool Blocked);

public sealed record AccountUpdate(KnownAccount Account, string Username, string Name, UserRole Role, bool Blocked)
{
    public bool EndsSessions => Blocked != Account.Blocked || Role != Account.Role;
}

/// <summary>
/// What runs did without an approval during the last day, so that many small steps count like a large one. ActiveChange is
/// how many more people have rights now than before.
/// </summary>
public sealed record RecentChanges(int ActiveChange, int Losses, int LostAgents, int NewAgents)
{
    public static readonly RecentChanges None = new(0, 0, 0, 0);
}

public sealed record DirectoryLimits(int Percent, int Minimum)
{
    public bool Exceeds(int count, int of) => count > Minimum && count * 100L > (long)of * Percent;
}

/// <summary>Stop is null, or the reason why someone has to approve this first.</summary>
public sealed record DirectoryPlan(IReadOnlyList<DirectoryPerson> Creates, IReadOnlyList<AccountUpdate> Updates, IReadOnlyList<DirectoryChange> Changes,
    int Active, int ActiveChange, int Losses, int LostAgents, int NewAgents, string? Stop)
{
    public int Conflicts => Changes.Count(c => c.Kind == DirectoryChangeKind.Conflict);

    /// <summary>Two plans with the same hash do exactly the same to the same people.</summary>
    public string Hash => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new { Creates, Updates, Changes }, Json.Options)));
}

/// <summary>Compares both sides and decides. Reads nothing and writes nothing.</summary>
public static class DirectoryPlanner
{
    /// <summary>The one form in which usernames are compared, also by the unique index in the database.</summary>
    public static string Key(string username) => username.Normalize().ToUpperInvariant();

    public static DirectoryPlan Create(IReadOnlyList<DirectoryPerson> found, IReadOnlyList<KnownAccount> known, IEnumerable<string> allUsernames, RecentChanges recent, DirectoryLimits limits, IReadOnlySet<string>? fromEntra = null)
    {
        var taken = allUsernames.Select(Key).ToHashSet(StringComparer.Ordinal);
        var people = found.ToDictionary(p => p.Subject, StringComparer.Ordinal);
        var names = Rename(known, people, taken);
        var owners = known.ToDictionary(k => k.SecurityId, k => k.Subject, StringComparer.Ordinal);
        List<DirectoryPerson> creates = [];
        List<AccountUpdate> updates = [];
        List<DirectoryChange> changes = [];

        foreach (var account in known.OrderBy(k => k.Username, StringComparer.Ordinal))
        {
            // Gone from the groups or from the directory: blocked, but the name and all tickets stay.
            if (!people.TryGetValue(account.Subject, out var person))
            {
                if (account.Blocked) continue;
                updates.Add(new AccountUpdate(account, account.Username, account.Name, account.Role, true));
                changes.Add(new DirectoryChange(DirectoryChangeKind.Block, account.Username, account.Name, "missing"));
                continue;
            }
            // Never happens within one domain. This ID will decide who signs in, so it is not replaced, and until someone has
            // found out what is going on, the account gets no access.
            if (person.SecurityId != account.SecurityId)
            {
                changes.Add(new DirectoryChange(DirectoryChangeKind.Conflict, account.Username, account.Name, "security_id_changed"));
                if (!account.Blocked) updates.Add(new AccountUpdate(account, account.Username, account.Name, account.Role, true));
                continue;
            }
            var username = names.GetValueOrDefault(account.UserId, account.Username);
            if (Key(username) != Key(person.Username)) changes.Add(new DirectoryChange(DirectoryChangeKind.Conflict, person.Username, person.Name, "username_taken"));
            var update = new AccountUpdate(account, username, person.Name, person.Role, !person.Enabled);
            if (username != account.Username || person.Name != account.Name) changes.Add(new DirectoryChange(DirectoryChangeKind.Rename, username, person.Name, account.Name));
            if (person.Role != account.Role) changes.Add(new DirectoryChange(DirectoryChangeKind.Role, username, person.Name, person.Role.ToString()));
            if (update.Blocked != account.Blocked)
                changes.Add(new DirectoryChange(update.Blocked ? DirectoryChangeKind.Block : DirectoryChangeKind.Unblock, username, person.Name, update.Blocked ? "disabled" : person.Role.ToString()));
            if (update != new AccountUpdate(account, account.Username, account.Name, account.Role, account.Blocked)) updates.Add(update);
        }

        var subjects = known.Select(k => k.Subject).ToHashSet(StringComparer.Ordinal);
        foreach (var person in found.Where(p => p.Enabled && !subjects.Contains(p.Subject)).OrderBy(p => p.Username, StringComparer.Ordinal))
        {
            // Came through Entra ID before the connector was there. Someone has to decide which of the two accounts goes on.
            if (fromEntra?.Contains(person.SecurityId) == true)
            {
                changes.Add(new DirectoryChange(DirectoryChangeKind.Conflict, person.Username, person.Name, "microsoft_account"));
                continue;
            }
            if (owners.ContainsKey(person.SecurityId))
            {
                changes.Add(new DirectoryChange(DirectoryChangeKind.Conflict, person.Username, person.Name, "security_id_taken"));
                continue;
            }
            // Never joined by name: whoever controls a name in the directory would otherwise get the account here.
            if (!taken.Add(Key(person.Username)))
            {
                changes.Add(new DirectoryChange(DirectoryChangeKind.Conflict, person.Username, person.Name, "username_taken"));
                continue;
            }
            creates.Add(person);
            changes.Add(new DirectoryChange(DirectoryChangeKind.Create, person.Username, person.Name, person.Role.ToString()));
        }

        // 0 no access, 1 requester, 2 agent.
        static int Before(AccountUpdate u) => u.Account.Blocked ? 0 : u.Account.Role == UserRole.Agent ? 2 : 1;
        static int After(AccountUpdate u) => u.Blocked ? 0 : u.Role == UserRole.Agent ? 2 : 1;
        var losses = updates.Count(u => After(u) < Before(u));
        var lostAgents = updates.Count(u => Before(u) == 2 && After(u) < 2);
        var newAgents = updates.Count(u => Before(u) < 2 && After(u) == 2) + creates.Count(p => p.Role == UserRole.Agent);
        var active = known.Count(k => !k.Blocked);
        var gone = updates.Count(u => Before(u) > 0 && After(u) == 0);
        var activeChange = creates.Count + updates.Count(u => Before(u) == 0 && After(u) > 0) - gone;
        var stop = Stop(active, known.Count(k => !k.Blocked && k.Role == UserRole.Agent), gone, losses, lostAgents, newAgents, recent, limits);
        return new DirectoryPlan(creates, updates, Sort(changes), active, activeChange, losses, lostAgents, newAgents, stop);
    }

    private static string? Stop(int active, int agents, int gone, int losses, int lostAgents, int newAgents, RecentChanges recent, DirectoryLimits limits)
    {
        // Compared with a day ago. Otherwise losses could be spread over runs, or hidden behind many new requesters.
        var activeBefore = active - recent.ActiveChange;
        var agentsBefore = agents - recent.NewAgents + recent.LostAgents;
        if (losses > 0 && ((active > 0 && gone == active) || limits.Exceeds(recent.Losses + losses, activeBefore > 0 ? activeBefore : active))) return "too_many_losses";
        // Agents on their own: losing most of them hardly shows among a thousand requesters.
        if (lostAgents > 0 && limits.Exceeds(recent.LostAgents + lostAgents, agentsBefore > 0 ? agentsBefore : agents)) return "too_many_losses";
        // Agents see every ticket, so a group that is too large is worse than one that is empty.
        if (newAgents > 0 && limits.Exceeds(recent.NewAgents + newAgents, Math.Max(0, agentsBefore))) return "too_many_agents";
        return null;
    }

    /// <summary>New usernames that are free, also when one person takes the name another one gives up in the same run.</summary>
    private static Dictionary<Guid, string> Rename(IReadOnlyList<KnownAccount> known, Dictionary<string, DirectoryPerson> people, HashSet<string> taken)
    {
        var open = known.Where(k => people.TryGetValue(k.Subject, out var p) && p.SecurityId == k.SecurityId && p.Username != k.Username).OrderBy(k => k.Username, StringComparer.Ordinal).ToList();
        var names = new Dictionary<Guid, string>();
        for (var again = true; again;)
        {
            again = false;
            foreach (var account in open.ToList())
            {
                var wanted = people[account.Subject].Username;
                if (Key(wanted) != Key(account.Username) && taken.Contains(Key(wanted))) continue;
                taken.Remove(Key(account.Username));
                taken.Add(Key(wanted));
                names[account.UserId] = wanted;
                open.Remove(account);
                again = true;
            }
        }
        return names;
    }

    /// <summary>What someone has to look at comes first.</summary>
    private static List<DirectoryChange> Sort(List<DirectoryChange> changes) =>
    [
        .. changes.OrderBy(c => c.Kind switch
        {
            DirectoryChangeKind.Conflict => 0,
            DirectoryChangeKind.Block => 1,
            DirectoryChangeKind.Role => 2,
            _ when c.Detail == nameof(UserRole.Agent) => 3,
            _ => 4,
        }),
    ];
}
