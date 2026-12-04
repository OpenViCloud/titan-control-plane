using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Titan.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class FunctionDropsSize128 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // The 128 MiB size leaves the catalog (titan-ops features/catalog/design.md#function-sizes). A version made at it
            // keeps its memory and keeps running; the meter bills its instances as the smallest size left (BilledSizeOf), so no
            // row is needed for it and none of the usage already billed changes.
            migrationBuilder.DeleteData(
                schema: "core",
                table: "function_sizes",
                keyColumn: "memory_mib",
                keyValue: 128);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Back at the price the seed gave it; a price an admin set for it before Up is not kept.
            migrationBuilder.InsertData(
                schema: "core",
                table: "function_sizes",
                columns: new[] { "memory_mib", "price_per_hour" },
                values: new object[] { 128, 21m });
        }
    }
}
