using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Titan.Infrastructure.Migrations
{
    /// <summary>
    /// The key that locks a function's URL (titan-ops features/ovc-function/design.md#function-url): core.functions gains the
    /// generation and hash the cluster holds, the highest generation asked, and the change a waiting deploy carries (a
    /// function that never had a key reads as generation 0, no hash); core.function_versions and core.function_runtimes
    /// gain whether the runtime checks a key (false for every version and runtime before). The python3.15 and nodejs26
    /// runtimes move to the images titan-function-runtimes published with the check, and say so; a cluster row of either stays
    /// as it was, so the runtime reads available in a cluster until the reconciler finds the new image missing, as after
    /// FunctionConfig.
    /// </summary>
    public partial class FunctionKey : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "deploying_key_generation",
                schema: "core",
                table: "functions",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "deploying_key_sha256",
                schema: "core",
                table: "functions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "key_generation",
                schema: "core",
                table: "functions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "key_generation_asked",
                schema: "core",
                table: "functions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "key_sha256",
                schema: "core",
                table: "functions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "runtime_checks_key",
                schema: "core",
                table: "function_versions",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "checks_key",
                schema: "core",
                table: "function_runtimes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_runtimes",
                keyColumn: "id",
                keyValue: new Guid("f0de0000-0000-4000-8000-000000000001"),
                columns: new[] { "checks_key", "image" },
                values: new object[] { true, "ghcr.io/openvicloud/titan-function-runtimes/python3.15@sha256:33dc05c56dd5e71c0985c21d2962b495efddac900b305d191270779c22efdf2c" });

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_runtimes",
                keyColumn: "id",
                keyValue: new Guid("f0de0000-0000-4000-8000-000000000002"),
                columns: new[] { "checks_key", "image" },
                values: new object[] { true, "ghcr.io/openvicloud/titan-function-runtimes/nodejs26@sha256:6f057c773e61c586fea3c4968a93ff1e874e1608eb793c6b02d15241ea5c195b" });

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_runtimes",
                keyColumn: "id",
                keyValue: new Guid("f0de0000-0000-4000-8000-000000000003"),
                column: "checks_key",
                value: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "deploying_key_generation",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "deploying_key_sha256",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "key_generation",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "key_generation_asked",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "key_sha256",
                schema: "core",
                table: "functions");

            migrationBuilder.DropColumn(
                name: "runtime_checks_key",
                schema: "core",
                table: "function_versions");

            migrationBuilder.DropColumn(
                name: "checks_key",
                schema: "core",
                table: "function_runtimes");

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_runtimes",
                keyColumn: "id",
                keyValue: new Guid("f0de0000-0000-4000-8000-000000000001"),
                column: "image",
                value: "ghcr.io/openvicloud/titan-function-runtimes/python3.15@sha256:5479dbe0d05ec82ba2ba0e6995a95619b231019639a7bf9aeb393a19d61c5a0b");

            migrationBuilder.UpdateData(
                schema: "core",
                table: "function_runtimes",
                keyColumn: "id",
                keyValue: new Guid("f0de0000-0000-4000-8000-000000000002"),
                column: "image",
                value: "ghcr.io/openvicloud/titan-function-runtimes/nodejs26@sha256:9f06d060020e71de5e31fa6a8bfcd6b85cca5491282df2b28abeec4b1e386c3c");
        }
    }
}
