using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Titan.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FunctionBilling : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "function_sizes",
                schema: "core",
                columns: table => new
                {
                    memory_mib = table.Column<int>(type: "integer", nullable: false),
                    price_per_hour = table.Column<decimal>(type: "numeric(18,10)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_function_sizes", x => x.memory_mib);
                });

            migrationBuilder.CreateTable(
                name: "function_usage_samples",
                schema: "core",
                columns: table => new
                {
                    function_id = table.Column<Guid>(type: "uuid", nullable: false),
                    memory_mib = table.Column<int>(type: "integer", nullable: false),
                    sampled_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    instances = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_function_usage_samples", x => new { x.function_id, x.memory_mib, x.sampled_at });
                });

            migrationBuilder.InsertData(
                schema: "core",
                table: "function_sizes",
                columns: new[] { "memory_mib", "price_per_hour" },
                values: new object[,]
                {
                    { 128, 28m },
                    { 256, 39m },
                    { 512, 60m },
                    { 1024, 102m },
                    { 2048, 187m }
                });

            migrationBuilder.CreateIndex(
                name: "IX_function_usage_samples_sampled_at",
                schema: "core",
                table: "function_usage_samples",
                column: "sampled_at");

            // Written by hand: the function meter, registered now and never ticked, so /healthz/meters counts its window from
            // this deploy until it first ticks (the name is the IMeter.Name of FunctionMeterService).
            migrationBuilder.Sql("INSERT INTO core.meter_ticks (meter, registered_at) VALUES ('Function', now())");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM core.meter_ticks WHERE meter = 'Function'");

            migrationBuilder.DropTable(
                name: "function_sizes",
                schema: "core");

            migrationBuilder.DropTable(
                name: "function_usage_samples",
                schema: "core");
        }
    }
}
