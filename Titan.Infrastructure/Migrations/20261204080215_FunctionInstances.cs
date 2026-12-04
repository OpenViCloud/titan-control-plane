using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Titan.Infrastructure.Migrations
{
    /// <summary>
    /// The instances a version keeps running and the ceiling it grows to (titan-ops features/ovc-function/design.md#function-limits):
    /// every version before this had none kept and a ceiling of ten, the one value the worker applied. The scaffold gave
    /// both columns the default 0, which would have read as a ceiling of zero, so max_instances is written by hand with
    /// 10; both defaults stay in the schema.
    /// </summary>
    public partial class FunctionInstances : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "max_instances",
                schema: "core",
                table: "function_versions",
                type: "integer",
                nullable: false,
                defaultValue: 10);

            migrationBuilder.AddColumn<int>(
                name: "min_instances",
                schema: "core",
                table: "function_versions",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "max_instances",
                schema: "core",
                table: "function_versions");

            migrationBuilder.DropColumn(
                name: "min_instances",
                schema: "core",
                table: "function_versions");
        }
    }
}
