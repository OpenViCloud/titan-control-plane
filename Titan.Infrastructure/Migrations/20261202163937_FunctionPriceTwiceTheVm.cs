using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Titan.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FunctionPriceTwiceTheVm : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // Overwrites the price of a size that an admin set with PATCH /v1/admin/function-sizes/{memoryMiB}/price, as the
            // migration of the whole-dong VM prices did for the VM tiers (titan-ops features/catalog/design.md#whole-vnd-prices).
            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 128,
                column: "price_per_hour",
                value: 21m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 256,
                column: "price_per_hour",
                value: 43m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 512,
                column: "price_per_hour",
                value: 85m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 1024,
                column: "price_per_hour",
                value: 170m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 2048,
                column: "price_per_hour",
                value: 340m);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 128,
                column: "price_per_hour",
                value: 28m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 256,
                column: "price_per_hour",
                value: 39m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 512,
                column: "price_per_hour",
                value: 60m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 1024,
                column: "price_per_hour",
                value: 102m);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 2048,
                column: "price_per_hour",
                value: 187m);
        }
    }
}
