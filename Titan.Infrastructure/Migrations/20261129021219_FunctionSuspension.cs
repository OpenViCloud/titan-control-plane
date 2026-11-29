using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Titan.Infrastructure.Migrations
{
    /// <summary>
    /// A function's suspension, the second axis beside its deploy or delete (titan-ops features/ovc-function/design.md#function-lifecycle):
    /// what the tenant wants, what was last sent, and the suspend or resume waiting with its last failure. Every row
    /// starts not suspended and never sent: a function of a tenant Suspended before this runs stays on the public gateway
    /// until the tenant is made Active and suspended again (on 2026-11-29 dev had no Suspended tenant, prd no function).
    /// The lane of the two new kinds is the function lane. core.pending_requests does not read the suspension: it waits on
    /// no status.
    /// </summary>
    public partial class FunctionSuspension : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "suspended",
                schema: "core",
                table: "functions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "suspension_failed_at",
                schema: "core",
                table: "functions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "suspension_failure_detail",
                schema: "core",
                table: "functions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "suspension_failure_reason",
                schema: "core",
                table: "functions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "suspension_request_asked_at",
                schema: "core",
                table: "functions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "suspension_request_id",
                schema: "core",
                table: "functions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "suspension_sent",
                schema: "core",
                table: "functions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // The lane is a stored generated column, which Postgres cannot alter in place: drop it with the index that reads
            // it, and add both again (as the Functions migration did). Dropping the column alone would drop the index silently.
            migrationBuilder.DropIndex(
                name: "IX_provider_commands_tenant_id_lane_leased",
                schema: "core",
                table: "provider_commands");
            migrationBuilder.DropColumn(
                name: "lane",
                schema: "core",
                table: "provider_commands");
            migrationBuilder.AddColumn<string>(
                name: "lane",
                schema: "core",
                table: "provider_commands",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true,
                computedColumnSql: "CASE WHEN kind IN ('vm.backup', 'volume.backup') THEN 'backup' WHEN kind IN ('function.deploy', 'function.delete', 'function.suspend', 'function.resume') THEN 'function' ELSE 'command' END",
                stored: true);
            migrationBuilder.CreateIndex(
                name: "IX_provider_commands_tenant_id_lane_leased",
                schema: "core",
                table: "provider_commands",
                columns: new[] { "tenant_id", "lane" },
                unique: true,
                filter: "status = 'Leased' AND tenant_id IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "suspended",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "suspension_failed_at",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "suspension_failure_detail",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "suspension_failure_reason",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "suspension_request_asked_at",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "suspension_request_id",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "suspension_sent",
                schema: "core",
                table: "functions");

            // The lane is a stored generated column, which Postgres cannot alter in place: drop it with the index that reads
            // it, and add both again (as the Functions migration did). Dropping the column alone would drop the index silently.
            migrationBuilder.DropIndex(
                name: "IX_provider_commands_tenant_id_lane_leased",
                schema: "core",
                table: "provider_commands");
            migrationBuilder.DropColumn(
                name: "lane",
                schema: "core",
                table: "provider_commands");
            migrationBuilder.AddColumn<string>(
                name: "lane",
                schema: "core",
                table: "provider_commands",
                type: "character varying(16)",
                maxLength: 16,
                nullable: true,
                computedColumnSql: "CASE WHEN kind IN ('vm.backup', 'volume.backup') THEN 'backup' WHEN kind IN ('function.deploy', 'function.delete') THEN 'function' ELSE 'command' END",
                stored: true);
            migrationBuilder.CreateIndex(
                name: "IX_provider_commands_tenant_id_lane_leased",
                schema: "core",
                table: "provider_commands",
                columns: new[] { "tenant_id", "lane" },
                unique: true,
                filter: "status = 'Leased' AND tenant_id IS NOT NULL");
        }
    }
}
