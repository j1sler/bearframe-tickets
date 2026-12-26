using Microsoft.EntityFrameworkCore;
using Npgsql;
using TicketWeave.Server.Data;
using TicketWeave.Server.Domain;

namespace TicketWeave.Server.Infrastructure;

/// <summary>Runs as the owner role from the "migrate" command. The web server never holds these rights.</summary>
public static class Migrator
{
    public static readonly IReadOnlyDictionary<IntegrationType, string> KnownIntegrations = new Dictionary<IntegrationType, string>
    {
        [IntegrationType.Endpoint] = "BearFrame Endpoint", [IntegrationType.Monitor] = "BearFrame Monitor",
        [IntegrationType.Security] = "BearFrame Security", [IntegrationType.SoftwareCenter] = "Software Center",
    };

    /// <summary>What the family of apps was called before. Only databases from the lab still have it.</summary>
    public const string OldFamily = "Nodeframe", Family = "BearFrame";

    public static AppDb OwnerDb(ServerOptions options) => new(new DbContextOptionsBuilder<AppDb>().UseNpgsql(options.ConnectionString(asOwner: true)).Options);

    public static async Task RunAsync(ServerOptions options, TimeProvider clock, CancellationToken ct = default)
    {
        // Held until everything below is committed, so two migrations at once run one after the other.
        await using var admin = new NpgsqlConnection(options.ConnectionString(asOwner: true, database: "postgres") + ";Pooling=false");
        await admin.OpenAsync(ct);
        await new NpgsqlCommand("SELECT pg_advisory_lock(7463)", admin).ExecuteNonQueryAsync(ct);

        await using var db = OwnerDb(options);
        if ((await db.Database.GetAppliedMigrationsAsync(ct)).Except(db.Database.GetMigrations()).Any())
            throw new InvalidOperationException("This database was made by a different version. See the reset steps in backend/README.md.");
        await db.Database.MigrateAsync(ct);
        await EnsureRoleAsync(admin, ServerOptions.AppRole, options.Files.AppPassword, options.ConnectionString(asOwner: false), options, ct);
        await GrantAsync(db, ct);
        if (File.Exists(options.Files.DirectoryDbPassword))
        {
            await EnsureRoleAsync(admin, ServerOptions.DirectoryRole, options.Files.DirectoryDbPassword, options.DirectoryConnectionString(), options, ct);
            await GrantDirectoryAsync(db, ct);
        }

        var now = clock.GetUtcNow();
        if (!await db.ServerState.AnyAsync(ct)) db.ServerState.Add(new ServerState());
        if (!await db.Users.AnyAsync(u => !u.IsService, ct))
            db.Users.Add(NewUser("admin", "Administrator", UserRole.Admin, (await File.ReadAllTextAsync(options.Files.AdminHash, ct)).Trim(), now));
        var existing = await db.Integrations.Select(i => i.Type).ToListAsync(ct);
        foreach (var (type, name) in KnownIntegrations.Where(k => !existing.Contains(k.Key)))
        {
            var service = NewUser("service-" + type.ToString().ToLowerInvariant(), name, UserRole.Requester, null, now, service: true);
            db.Users.Add(service);
            db.Integrations.Add(new Integration { Type = type, Name = name, ServiceUserId = service.Id });
        }
        await db.SaveChangesAsync(ct);
        foreach (var name in KnownIntegrations.Values.Where(n => n.StartsWith(Family, StringComparison.Ordinal))) await RenameAsync(db, OldFamily + name[Family.Length..], name, ct);
    }

    /// <summary>
    /// Only the names this program gave or suggested itself. Another name was chosen by a person. A connection keeps its old
    /// one if the new one is in use. Timeline and security log stay as they were written.
    /// </summary>
    private static Task RenameAsync(AppDb db, string old, string name, CancellationToken ct) => db.Database.ExecuteSqlAsync($"""
        WITH renamed AS (
            UPDATE integrations SET name = {name}
            WHERE name = {old} AND (key_hash IS NULL OR NOT EXISTS (SELECT 1 FROM integrations o WHERE o.name = {name} AND o.key_hash IS NOT NULL))
            RETURNING service_user_id)
        UPDATE users SET display_name = {name} FROM renamed WHERE users.id = renamed.service_user_id AND users.display_name = {old}
        """, ct);

    public static AppUser NewUser(string username, string displayName, UserRole role, string? passwordHash, DateTimeOffset now, bool service = false, AccountSource source = AccountSource.Local) => new()
    {
        Id = Guid.NewGuid(), UserName = username, NormalizedUserName = username.ToUpperInvariant(), DisplayName = displayName, Role = role,
        PasswordHash = passwordHash, IsService = service, Source = source, LockoutEnabled = true, SecurityStamp = Guid.NewGuid().ToString("N"), CreatedAt = now,
    };

    private static async Task EnsureRoleAsync(NpgsqlConnection admin, string role, string passwordFile, string connection, ServerOptions options, CancellationToken ct)
    {
        var exists = (bool)(await new NpgsqlCommand($"SELECT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{role}')", admin).ExecuteScalarAsync(ct))!;
        if (!exists || options.RotateAppPassword)
        {
            // CREATE ROLE cannot take parameters. ReadPassword only returns characters that are safe inside quotes.
            var password = ServerOptions.ReadPassword(passwordFile);
            await new NpgsqlCommand($"{(exists ? "ALTER" : "CREATE")} ROLE {role} LOGIN NOSUPERUSER NOCREATEDB NOCREATEROLE PASSWORD '{password}'", admin).ExecuteNonQueryAsync(ct);
        }
        await new NpgsqlCommand($"GRANT CONNECT ON DATABASE \"{options.Database}\" TO {role}", admin).ExecuteNonQueryAsync(ct);
        // A wrong password has to fail, and ours has to work.
        if (await CanLogInAsync(connection, LabBootstrap.NewSecret(), ct)) throw new InvalidOperationException("The database server does not check passwords. This is not supported.");
        if (!await CanLogInAsync(connection, null, ct))
            throw new InvalidOperationException($"The database already uses a different password for {role}. Use the matching lab files, or set TicketWeave__RotateAppPassword=true to replace it.");
    }

    private static async Task<bool> CanLogInAsync(string connectionString, string? password, CancellationToken ct)
    {
        var settings = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        if (password is not null) settings.Password = password;
        await using var connection = new NpgsqlConnection(settings.ConnectionString);
        try { await connection.OpenAsync(ct); return true; }
        catch (PostgresException e) when (e.SqlState is PostgresErrorCodes.InvalidPassword or PostgresErrorCodes.InvalidAuthorizationSpecification) { return false; }
    }

    /// <summary>
    /// The connector can hand in a list and see what became of it. It can neither read nor change accounts, times, runs or
    /// the log. Temporary tables are off for everyone but the owner, because their names could hide real ones.
    /// </summary>
    private static Task GrantDirectoryAsync(AppDb db, CancellationToken ct)
    {
        const string role = ServerOptions.DirectoryRole;
        const string sql = $"""
            GRANT USAGE ON SCHEMA public TO {role};
            REVOKE ALL ON ALL TABLES IN SCHEMA public FROM {role};
            GRANT INSERT (id, trial, error_code, domain, people_json) ON directory_snapshots TO {role};
            GRANT SELECT (id, run_id) ON directory_snapshots TO {role};
            GRANT SELECT (id, outcome, error_code, found, changes, conflicts) ON directory_runs TO {role};
            """;
        return db.Database.ExecuteSqlRawAsync(sql, ct);
    }

    /// <summary>
    /// Lists exactly the rights the server uses. A new table is unusable until it is added here. The server can delete only
    /// sessions. It cannot change or delete timeline and audit entries. Of a connection it can change the key and whether it is
    /// on, but not whose tickets it writes, and it cannot delete one.
    /// </summary>
    private static Task GrantAsync(AppDb db, CancellationToken ct)
    {
        const string app = ServerOptions.AppRole;
        const string sql = $"""
            REVOKE ALL ON SCHEMA public FROM PUBLIC;
            DO $$ BEGIN EXECUTE format('REVOKE ALL ON DATABASE %I FROM PUBLIC', current_database()); END $$;
            GRANT USAGE ON SCHEMA public TO {app};
            REVOKE ALL ON ALL TABLES IN SCHEMA public FROM {app};
            REVOKE ALL ON ALL SEQUENCES IN SCHEMA public FROM {app};
            GRANT SELECT ON "__EFMigrationsHistory", server_state, users, sessions, tickets, ticket_events, audit_events, integrations, ticket_references, integration_events, external_identities, directory_runs, directory_snapshots TO {app};
            GRANT INSERT ON users, sessions, tickets, ticket_events, audit_events, integrations, ticket_references, integration_events, external_identities, directory_runs TO {app};
            GRANT UPDATE ON users, sessions TO {app};
            GRANT UPDATE (assignee_id, state, priority, device_reference, updated_at, public_updated_at, version) ON tickets TO {app};
            GRANT UPDATE (enabled, key_hash, key_created_at, retired_at, limit_reached_at, version) ON integrations TO {app};
            GRANT UPDATE (asset_reference, context_json, last_observed_at) ON ticket_references TO {app};
            GRANT UPDATE (security_id) ON external_identities TO {app};
            GRANT UPDATE (run_id, people_json) ON directory_snapshots TO {app};
            GRANT UPDATE (received_at, outcome, approved_at, approved_by) ON directory_runs TO {app};
            GRANT UPDATE (last_directory_run_at, directory_domain, directory_sequence) ON server_state TO {app};
            GRANT SELECT, INSERT, UPDATE, DELETE ON entra_decisions TO {app};
            GRANT DELETE ON sessions, directory_snapshots, directory_runs TO {app};
            GRANT USAGE ON SEQUENCE ticket_number TO {app};
            """;
        return db.Database.ExecuteSqlRawAsync(sql, ct);
    }
}
