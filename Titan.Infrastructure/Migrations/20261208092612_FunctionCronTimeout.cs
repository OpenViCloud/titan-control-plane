using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Titan.Infrastructure.Migrations
{
    /// <summary>
    /// The timeout of a version's cron runs (titan-ops features/ovc-function/design.md#function-limits): every version
    /// before this had one timeout for both triggers, so each takes its own as the cron timeout and a deploy again changes
    /// nothing for its runs. The scaffold's default 0 would leave a 0 for any later row, which is no valid timeout, so it is dropped once the rows are written:
    /// the schema keeps none, as the model.
    /// </summary>
    public partial class FunctionCronTimeout : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "cron_timeout_seconds",
                schema: "core",
                table: "function_versions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.Sql("UPDATE core.function_versions SET cron_timeout_seconds = timeout_seconds;");
            migrationBuilder.Sql("ALTER TABLE core.function_versions ALTER COLUMN cron_timeout_seconds DROP DEFAULT;");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "cron_timeout_seconds",
                schema: "core",
                table: "function_versions");
        }
    }
}
