using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TicketWeave.Server.Data.Migrations
{
    /// <inheritdoc />
    public partial class Connections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_integrations_name",
                table: "integrations");

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "key_created_at",
                table: "integrations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<byte[]>(
                name: "key_hash",
                table: "integrations",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "limit_reached_at",
                table: "integrations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "retired_at",
                table: "integrations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "version",
                table: "integrations",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.CreateIndex(
                name: "IX_integrations_name",
                table: "integrations",
                column: "name",
                unique: true,
                filter: "key_hash IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "ck_integrations_key",
                table: "integrations",
                sql: "key_hash IS NULL OR (octet_length(key_hash) = 32 AND key_created_at IS NOT NULL AND retired_at IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_integration_events_integration_id_received_at",
                table: "integration_events",
                columns: new[] { "integration_id", "received_at" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_integrations_name",
                table: "integrations");

            migrationBuilder.DropCheckConstraint(
                name: "ck_integrations_key",
                table: "integrations");

            migrationBuilder.DropIndex(
                name: "IX_integration_events_integration_id_received_at",
                table: "integration_events");

            migrationBuilder.DropColumn(
                name: "key_created_at",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "key_hash",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "limit_reached_at",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "retired_at",
                table: "integrations");

            migrationBuilder.DropColumn(
                name: "version",
                table: "integrations");

            migrationBuilder.CreateIndex(
                name: "IX_integrations_name",
                table: "integrations",
                column: "name",
                unique: true);
        }
    }
}
