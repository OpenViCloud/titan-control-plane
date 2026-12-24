using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Titan.Infrastructure.Migrations
{
    /// <summary>
    /// A function's custom hostnames (titan-ops features/ovc-function/design.md#function-custom-domain): one row each, kept
    /// after its remove as Deleted, and a hostname unique over every tenant until then. The two new kinds are in the
    /// function lane, and core.pending_requests reads a hostname's waiting add or remove.
    /// </summary>
    public partial class FunctionHostnames : Migration
    {
        // core.pending_requests as the Functions migration left it, and with the hostnames' branch, keyed as
        // ProviderCommandQueue.FunctionHostnameCreateKey and FunctionHostnameDeleteKey.
        private const string ViewWithoutHostnamesSql = @"
CREATE VIEW core.pending_requests AS
SELECT 'vm' AS resource, id, tenant_id, pending_request_id AS request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Starting' THEN 'Start'
                   WHEN 'Stopping' THEN 'Stop' WHEN 'Deleting' THEN 'Delete' END AS kind,
       pending_request_asked_at AS asked_at, NULL::text AS cluster_id
FROM core.vms
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'volume', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Attaching' THEN 'Attach'
                   WHEN 'Detaching' THEN 'Detach' WHEN 'Deleting' THEN 'Delete' END,
       pending_request_asked_at, NULL::text
FROM core.volumes
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'volume-snapshot', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.volume_snapshots
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'network', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.networks
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'firewall-rule', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.firewall_rules
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'vm-snapshot', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Reverting' THEN 'Revert' WHEN 'Deleting' THEN 'Delete' END,
       pending_request_asked_at, NULL::text
FROM core.vm_snapshots
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'load-balancer', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Updating' THEN 'Update' WHEN 'Deleting' THEN 'Delete' END,
       pending_request_asked_at, NULL::text
FROM core.load_balancers
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'template', template_id, NULL::uuid, pending_request_id,
       CASE status WHEN 'Syncing' THEN 'Sync' END, pending_request_asked_at, cluster_id
FROM core.vm_template_clusters
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'vm-key-addition', id, tenant_id, pending_request_id,
       CASE status WHEN 'Adding' THEN 'Create' END, pending_request_asked_at, NULL::text
FROM core.vm_key_additions
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'function-runtime', runtime_id, NULL::uuid, pending_request_id,
       CASE status WHEN 'Syncing' THEN 'Sync' END, pending_request_asked_at, cluster_id
FROM core.function_runtime_clusters
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'function', id, tenant_id, pending_request_id,
       CASE status WHEN 'Deploying' THEN 'Deploy' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.functions
WHERE pending_request_id IS NOT NULL;";

        private const string ViewWithHostnamesSql = @"
CREATE VIEW core.pending_requests AS
SELECT 'vm' AS resource, id, tenant_id, pending_request_id AS request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Starting' THEN 'Start'
                   WHEN 'Stopping' THEN 'Stop' WHEN 'Deleting' THEN 'Delete' END AS kind,
       pending_request_asked_at AS asked_at, NULL::text AS cluster_id
FROM core.vms
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'volume', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Attaching' THEN 'Attach'
                   WHEN 'Detaching' THEN 'Detach' WHEN 'Deleting' THEN 'Delete' END,
       pending_request_asked_at, NULL::text
FROM core.volumes
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'volume-snapshot', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.volume_snapshots
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'network', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.networks
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'firewall-rule', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.firewall_rules
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'vm-snapshot', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Reverting' THEN 'Revert' WHEN 'Deleting' THEN 'Delete' END,
       pending_request_asked_at, NULL::text
FROM core.vm_snapshots
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'load-balancer', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Updating' THEN 'Update' WHEN 'Deleting' THEN 'Delete' END,
       pending_request_asked_at, NULL::text
FROM core.load_balancers
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'template', template_id, NULL::uuid, pending_request_id,
       CASE status WHEN 'Syncing' THEN 'Sync' END, pending_request_asked_at, cluster_id
FROM core.vm_template_clusters
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'vm-key-addition', id, tenant_id, pending_request_id,
       CASE status WHEN 'Adding' THEN 'Create' END, pending_request_asked_at, NULL::text
FROM core.vm_key_additions
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'function-runtime', runtime_id, NULL::uuid, pending_request_id,
       CASE status WHEN 'Syncing' THEN 'Sync' END, pending_request_asked_at, cluster_id
FROM core.function_runtime_clusters
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'function', id, tenant_id, pending_request_id,
       CASE status WHEN 'Deploying' THEN 'Deploy' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.functions
WHERE pending_request_id IS NOT NULL
UNION ALL
SELECT 'function-hostname', id, tenant_id, pending_request_id,
       CASE status WHEN 'Creating' THEN 'Create' WHEN 'Deleting' THEN 'Delete' END, pending_request_asked_at, NULL::text
FROM core.function_hostnames
WHERE pending_request_id IS NOT NULL;
";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The lane is a stored generated column, which Postgres cannot alter in place: drop it with the index that reads
            // it, and add both again (as the FunctionSuspension migration did). Dropping the column alone would drop the index
            // silently.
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
                computedColumnSql: "CASE WHEN kind IN ('vm.backup', 'volume.backup') THEN 'backup' WHEN kind IN ('function.deploy', 'function.delete', 'function.suspend', 'function.resume', 'function.hostname-create', 'function.hostname-delete') THEN 'function' ELSE 'command' END",
                stored: true);
            migrationBuilder.CreateIndex(
                name: "IX_provider_commands_tenant_id_lane_leased",
                schema: "core",
                table: "provider_commands",
                columns: new[] { "tenant_id", "lane" },
                unique: true,
                filter: "status = 'Leased' AND tenant_id IS NOT NULL");


            migrationBuilder.Sql("DROP VIEW core.pending_requests;");

            migrationBuilder.CreateTable(
                name: "function_hostnames",
                schema: "core",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    function_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    hostname = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    status = table.Column<string>(type: "text", nullable: false),
                    pending_request_id = table.Column<Guid>(type: "uuid", nullable: true),
                    pending_request_asked_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    request_failure_reason = table.Column<string>(type: "text", nullable: true),
                    request_failure_detail = table.Column<string>(type: "text", nullable: true),
                    request_failed_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    observed_state = table.Column<string>(type: "text", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    activated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_function_hostnames", x => x.id);
                    table.ForeignKey(
                        name: "FK_function_hostnames_functions_function_id",
                        column: x => x.function_id,
                        principalSchema: "core",
                        principalTable: "functions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_function_hostnames_function_id",
                schema: "core",
                table: "function_hostnames",
                column: "function_id");

            migrationBuilder.CreateIndex(
                name: "IX_function_hostnames_hostname",
                schema: "core",
                table: "function_hostnames",
                column: "hostname",
                unique: true,
                filter: "status <> 'Deleted'");

            migrationBuilder.CreateIndex(
                name: "IX_function_hostnames_tenant_id",
                schema: "core",
                table: "function_hostnames",
                column: "tenant_id");

            migrationBuilder.Sql(ViewWithHostnamesSql);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP VIEW core.pending_requests;");
            migrationBuilder.DropTable(
                name: "function_hostnames",
                schema: "core");
            migrationBuilder.Sql(ViewWithoutHostnamesSql);

            // The lane is a stored generated column, which Postgres cannot alter in place: drop it with the index that reads
            // it, and add both again (as the FunctionSuspension migration did). Dropping the column alone would drop the index
            // silently.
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
    }
}
