using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketWeave.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class MicrosoftSignIn : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_users_source",
                table: "users");

            migrationBuilder.AddColumn<string>(
                name: "provider",
                table: "sessions",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "provider_settings",
                table: "sessions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "entra_decisions",
                columns: table => new
                {
                    key = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    decided_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    role = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: true),
                    seen_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_entra_decisions", x => x.key);
                    table.CheckConstraint("ck_entra_decisions_role", "role IN ('Requester', 'Agent', 'Admin')");
                });

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_source",
                table: "users",
                sql: "source IN ('Local', 'Directory', 'EntraId')");

            migrationBuilder.AddCheckConstraint(
                name: "ck_sessions_provider",
                table: "sessions",
                sql: "provider IN ('ActiveDirectory', 'EntraId')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "entra_decisions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_users_source",
                table: "users");

            migrationBuilder.DropCheckConstraint(
                name: "ck_sessions_provider",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "provider",
                table: "sessions");

            migrationBuilder.DropColumn(
                name: "provider_settings",
                table: "sessions");

            migrationBuilder.AddCheckConstraint(
                name: "ck_users_source",
                table: "users",
                sql: "source IN ('Local', 'Directory')");
        }
    }
}
