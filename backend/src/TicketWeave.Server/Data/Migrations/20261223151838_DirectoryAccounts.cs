using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace TicketWeave.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class DirectoryAccounts : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "directory_blocked",
                table: "users",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "source",
                table: "users",
                type: "character varying(32)",
                maxLength: 32,
                nullable: false,
                defaultValue: "Local");

            migrationBuilder.AddColumn<string>(
                name: "directory_domain",
                table: "server_state",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "directory_sequence",
                table: "server_state",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "last_directory_run_at",
                table: "server_state",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "blocked",
                table: "users",
                type: "boolean",
                nullable: false,
                computedColumnSql: "disabled OR directory_blocked",
                stored: true);

            migrationBuilder.CreateTable(
                name: "directory_runs",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    snapshot_id = table.Column<Guid>(type: "uuid", nullable: false),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    finished_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    trial = table.Column<bool>(type: "boolean", nullable: false),
                    outcome = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    error_code = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    found = table.Column<int>(type: "integer", nullable: false),
                    active = table.Column<int>(type: "integer", nullable: false),
                    active_change = table.Column<int>(type: "integer", nullable: false),
                    changes = table.Column<int>(type: "integer", nullable: false),
                    conflicts = table.Column<int>(type: "integer", nullable: false),
                    losses = table.Column<int>(type: "integer", nullable: false),
                    lost_agents = table.Column<int>(type: "integer", nullable: false),
                    new_agents = table.Column<int>(type: "integer", nullable: false),
                    changes_json = table.Column<string>(type: "jsonb", maxLength: -1, nullable: false),
                    plan_hash = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    list_hash = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    approved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    approved_by = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_directory_runs", x => x.id);
                    table.CheckConstraint("ck_directory_runs_outcome", "outcome IN ('Done', 'Stopped', 'Failed')");
                });

            migrationBuilder.CreateTable(
                name: "directory_snapshots",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    sequence = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityAlwaysColumn),
                    received_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false, defaultValueSql: "clock_timestamp()"),
                    trial = table.Column<bool>(type: "boolean", nullable: false),
                    error_code = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    domain = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    people_json = table.Column<string>(type: "jsonb", maxLength: -1, nullable: true),
                    run_id = table.Column<Guid>(type: "uuid", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_directory_snapshots", x => x.id);
                    table.CheckConstraint("ck_directory_snapshots_size", "octet_length(people_json::text) <= 8388608");
                });

            migrationBuilder.CreateTable(
                name: "external_identities",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    provider = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    subject = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    security_id = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: true),
                    user_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_external_identities", x => x.id);
                    table.CheckConstraint("ck_external_identities_provider", "provider IN ('ActiveDirectory', 'EntraId')");
                    table.ForeignKey(
                        name: "FK_external_identities_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_directory",
                table: "users",
                sql: "source = 'Local' OR (role <> 'Admin' AND password_hash IS NULL AND NOT is_service)");

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_source",
                table: "users",
                sql: "source IN ('Local', 'Directory')");

            migrationBuilder.CreateIndex(
                name: "IX_directory_runs_sequence",
                table: "directory_runs",
                column: "sequence",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_directory_snapshots_run_id",
                table: "directory_snapshots",
                column: "run_id");

            migrationBuilder.CreateIndex(
                name: "IX_directory_snapshots_sequence",
                table: "directory_snapshots",
                column: "sequence",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_external_identities_provider_security_id",
                table: "external_identities",
                columns: new[] { "provider", "security_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_external_identities_provider_subject",
                table: "external_identities",
                columns: new[] { "provider", "subject" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_external_identities_provider_user_id",
                table: "external_identities",
                columns: new[] { "provider", "user_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_external_identities_user_id",
                table: "external_identities",
                column: "user_id");

            // The inbox of the connector: one list at a time, a time it cannot choose, and never more than five that wait.
            migrationBuilder.Sql("""
                CREATE FUNCTION public.guard_inbox() RETURNS trigger LANGUAGE plpgsql SET search_path = pg_catalog AS $$
                BEGIN
                    PERFORM pg_advisory_xact_lock(7464);
                    IF (SELECT count(*) FROM public.directory_snapshots WHERE run_id IS NULL) >= 5 THEN
                        RAISE program_limit_exceeded USING MESSAGE = 'Too many lists are waiting.';
                    END IF;
                    NEW.received_at := clock_timestamp();
                    RETURN NEW;
                END $$;
                CREATE TRIGGER guard_inbox BEFORE INSERT ON public.directory_snapshots FOR EACH ROW EXECUTE FUNCTION public.guard_inbox();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER guard_inbox ON public.directory_snapshots; DROP FUNCTION public.guard_inbox();");

            migrationBuilder.DropTable(
                name: "directory_runs");

            migrationBuilder.DropTable(
                name: "directory_snapshots");

            migrationBuilder.DropTable(
                name: "external_identities");

            migrationBuilder.DropCheckConstraint(
                name: "ck_users_directory",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "ck_users_source",
                table: "users");

            migrationBuilder.DropColumn(
                name: "blocked",
                table: "users");

            migrationBuilder.DropColumn(
                name: "directory_blocked",
                table: "users");

            migrationBuilder.DropColumn(
                name: "source",
                table: "users");

            migrationBuilder.DropColumn(
                name: "directory_domain",
                table: "server_state");

            migrationBuilder.DropColumn(
                name: "directory_sequence",
                table: "server_state");

            migrationBuilder.DropColumn(
                name: "last_directory_run_at",
                table: "server_state");
        }
    }
}
