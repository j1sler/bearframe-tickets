using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using TicketWeave.Server.Domain;

namespace TicketWeave.Server.Data;

public sealed partial class AppDb(DbContextOptions<AppDb> options) : IdentityUserContext<AppUser, Guid>(options)
{
    public DbSet<ServerState> ServerState => Set<ServerState>();
    public DbSet<UserSession> Sessions => Set<UserSession>();
    public DbSet<Ticket> Tickets => Set<Ticket>();
    public DbSet<TicketEvent> TicketEvents => Set<TicketEvent>();
    public DbSet<ExternalIdentity> ExternalIdentities => Set<ExternalIdentity>();
    public DbSet<EntraDecision> EntraDecisions => Set<EntraDecision>();
    public DbSet<DirectorySnapshot> DirectorySnapshots => Set<DirectorySnapshot>();
    public DbSet<DirectoryRun> DirectoryRuns => Set<DirectoryRun>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<Integration> Integrations => Set<Integration>();
    public DbSet<TicketReference> TicketReferences => Set<TicketReference>();
    public DbSet<IntegrationEvent> IntegrationEvents => Set<IntegrationEvent>();

    protected override void ConfigureConventions(ModelConfigurationBuilder b)
    {
        base.ConfigureConventions(b);
        b.Properties<Enum>().HaveConversion<string>().HaveMaxLength(32);
        b.Properties<string>().HaveMaxLength(256);
    }

    protected override void OnModelCreating(ModelBuilder m)
    {
        base.OnModelCreating(m);
        m.HasPostgresExtension("pg_trgm");
        m.HasSequence<int>("ticket_number").StartsAt(1001);

        m.Entity<ServerState>(e => { e.ToTable("server_state"); e.Property(x => x.Id).ValueGeneratedNever(); });
        m.Entity<AppUser>(e =>
        {
            e.ToTable("users");
            e.Property(x => x.DisplayName).HasMaxLength(80);
            e.HasIndex(x => x.DisplayName);
            e.Property(x => x.Version).HasDefaultValue(1);
            e.Property(x => x.Source).HasDefaultValue(AccountSource.Local);
            e.Property(x => x.Blocked).HasComputedColumnSql("disabled OR directory_blocked", stored: true);
            Check<UserRole>(e, "Role");
            Check<AccountSource>(e, "Source");
            // Holds for everyone, also for administrators here and for the owner of the database.
            e.ToTable(t => t.HasCheckConstraint("ck_users_directory", "source = 'Local' OR (role <> 'Admin' AND password_hash IS NULL AND NOT is_service)"));
        });
        // Identity brings these along. Nothing uses them and the server's database role has no rights on them.
        m.Entity<IdentityUserClaim<Guid>>().ToTable("identity_user_claims");
        m.Entity<IdentityUserLogin<Guid>>().ToTable("identity_user_logins");
        m.Entity<IdentityUserToken<Guid>>().ToTable("identity_user_tokens");

        m.Entity<UserSession>(e =>
        {
            e.ToTable("sessions");
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId);
            e.HasIndex(x => x.ExpiresAt);
            Check<IdentityProvider>(e, "Provider");
        });
        m.Entity<Ticket>(e =>
        {
            e.ToTable("tickets");
            e.Property(x => x.Number).HasDefaultValueSql("nextval('ticket_number')");
            e.HasIndex(x => x.Number).IsUnique();
            e.Property(x => x.DisplayNumber).HasMaxLength(16).HasComputedColumnSql("'TK-' || number::text", stored: true);
            e.Property(x => x.Subject).HasMaxLength(TicketRules.SubjectLength);
            e.Property(x => x.Description).HasMaxLength(TicketRules.TextLength);
            e.Property(x => x.DeviceReference).HasMaxLength(TicketRules.ReferenceLength);
            e.Property(x => x.Version).IsConcurrencyToken();
            e.HasOne(x => x.Requester).WithMany().HasForeignKey(x => x.RequesterId);
            e.HasOne(x => x.Assignee).WithMany().HasForeignKey(x => x.AssigneeId);
            e.HasIndex(x => new { x.RequesterId, x.PublicUpdatedAt });
            e.HasIndex(x => new { x.AssigneeId, x.State });
            e.HasIndex(x => new { x.State, x.UpdatedAt });
            e.HasIndex(x => x.Priority);
            e.HasIndex(x => x.Type);
            e.HasIndex(x => x.UpdatedAt);
            e.HasIndex(x => x.Subject).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_tickets_subject_trgm");
            e.HasIndex(x => x.DisplayNumber).HasMethod("gin").HasOperators("gin_trgm_ops").HasDatabaseName("ix_tickets_number_trgm");
            Check<TicketState>(e, "State");
            Check<TicketPriority>(e, "Priority");
            Check<TicketType>(e, "Type");
            Check<TicketCategory>(e, "Category");
            Check<TicketSource>(e, "Source");
        });
        m.Entity<TicketEvent>(e =>
        {
            e.ToTable("ticket_events", t => t.HasCheckConstraint("ck_ticket_events_visibility",
                $"NOT is_public OR kind IN ({List(Enum.GetValues<TicketEventKind>().Where(TicketRules.IsPublic))})"));
            // The key on purpose: EF inserts new rows in key order. With the random ID as key, the entries of one change
            // would be numbered in random order.
            e.HasKey(x => x.Sequence);
            e.Property(x => x.Sequence).UseIdentityAlwaysColumn();
            e.HasIndex(x => x.Id).IsUnique();
            e.HasIndex(x => new { x.TicketId, x.Sequence });
            e.HasOne(x => x.Ticket).WithMany().HasForeignKey(x => x.TicketId);
            e.HasOne<AppUser>().WithMany().HasForeignKey(x => x.ActorId);
            e.Property(x => x.Body).HasMaxLength(TicketRules.TextLength);
            Check<TicketEventKind>(e, "Kind");
        });
        m.Entity<ExternalIdentity>(e =>
        {
            e.ToTable("external_identities");
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId);
            e.HasIndex(x => new { x.Provider, x.Subject }).IsUnique();
            e.HasIndex(x => new { x.Provider, x.UserId }).IsUnique();
            e.HasIndex(x => new { x.Provider, x.SecurityId }).IsUnique();
            Check<IdentityProvider>(e, "Provider");
        });
        m.Entity<EntraDecision>(e =>
        {
            e.ToTable("entra_decisions");
            e.HasKey(x => x.Key);
            Check<UserRole>(e, "Role");
        });
        m.Entity<DirectorySnapshot>(e =>
        {
            e.ToTable("directory_snapshots", t => t.HasCheckConstraint("ck_directory_snapshots_size", "octet_length(people_json::text) <= 8388608"));
            e.Property(x => x.Sequence).UseIdentityAlwaysColumn();
            e.HasIndex(x => x.Sequence).IsUnique();
            e.HasIndex(x => x.RunId);
            e.Property(x => x.ReceivedAt).HasDefaultValueSql("clock_timestamp()");
            e.Property(x => x.PeopleJson).HasColumnType("jsonb").HasMaxLength(-1);
        });
        m.Entity<DirectoryRun>(e =>
        {
            e.ToTable("directory_runs");
            e.Property(x => x.Sequence).UseIdentityAlwaysColumn();
            e.HasIndex(x => x.Sequence).IsUnique();
            e.Property(x => x.ChangesJson).HasColumnType("jsonb").HasMaxLength(-1);
            Check<DirectoryOutcome>(e, "Outcome");
        });
        m.Entity<AuditEvent>(e =>
        {
            e.ToTable("audit_events");
            e.Property(x => x.Id).UseIdentityAlwaysColumn();
            e.Property(x => x.DetailsJson).HasColumnType("jsonb").HasMaxLength(-1);
        });
        m.Entity<Integration>(e =>
        {
            e.ToTable("integrations", t => t.HasCheckConstraint("ck_integrations_key", "key_hash IS NULL OR (octet_length(key_hash) = 32 AND key_created_at IS NOT NULL AND retired_at IS NULL)"));
            // Among the connections in use. A name is free again when its connection is retired.
            e.HasIndex(x => x.Name).IsUnique().HasFilter("key_hash IS NOT NULL");
            e.Property(x => x.Version).HasDefaultValue(1);
            e.HasOne(x => x.ServiceUser).WithMany().HasForeignKey(x => x.ServiceUserId);
            Check<IntegrationType>(e, "Type");
        });
        m.Entity<TicketReference>(e =>
        {
            e.ToTable("ticket_references");
            e.HasOne<Ticket>().WithMany(x => x.References).HasForeignKey(x => x.TicketId);
            e.HasOne(x => x.Integration).WithMany().HasForeignKey(x => x.IntegrationId);
            // One ticket per external item, guaranteed by the database.
            e.HasIndex(x => new { x.IntegrationId, x.ExternalReference }).IsUnique();
            e.Property(x => x.ContextJson).HasColumnType("jsonb").HasMaxLength(-1);
        });
        m.Entity<IntegrationEvent>(e =>
        {
            e.ToTable("integration_events");
            e.HasOne<Integration>().WithMany().HasForeignKey(x => x.IntegrationId);
            e.HasOne<Ticket>().WithMany().HasForeignKey(x => x.TicketId);
            e.HasIndex(x => new { x.IntegrationId, x.EventId }).IsUnique();
            e.HasIndex(x => new { x.IntegrationId, x.ReceivedAt });
        });

        foreach (var type in m.Model.GetEntityTypes())
        {
            // Deleting a parent row must never take history with it.
            foreach (var key in type.GetForeignKeys()) key.DeleteBehavior = DeleteBehavior.Restrict;
            foreach (var property in type.GetProperties()) property.SetColumnName(Snake(property.Name));
        }
    }

    private static string List<T>(IEnumerable<T> values) => string.Join(", ", values.Select(v => $"'{v}'"));

    private static void Check<T>(Microsoft.EntityFrameworkCore.Metadata.Builders.EntityTypeBuilder e, string property) where T : struct, Enum
    {
        var table = e.Metadata.GetTableName();
        var column = Snake(property);
        e.ToTable(t => t.HasCheckConstraint($"ck_{table}_{column}", $"{column} IN ({List(Enum.GetValues<T>())})"));
    }

    private static string Snake(string name) => WordStart().Replace(name, "_$1").ToLowerInvariant();
    [GeneratedRegex("(?<=[a-z0-9])([A-Z])")] private static partial Regex WordStart();
}

/// <summary>Used only by "dotnet ef migrations". It never connects.</summary>
public sealed class DesignTimeFactory : IDesignTimeDbContextFactory<AppDb>
{
    public AppDb CreateDbContext(string[] args) => new(new DbContextOptionsBuilder<AppDb>().UseNpgsql("Host=design-time-only").Options);
}
