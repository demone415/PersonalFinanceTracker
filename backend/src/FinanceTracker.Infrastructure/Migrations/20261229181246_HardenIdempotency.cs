using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinanceTracker.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261229181246_HardenIdempotency : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_idempotency_records_Key_UserId_RequestPath",
            schema: "public",
            table: "idempotency_records");

        migrationBuilder.AddColumn<bool>(
            name: "Completed",
            schema: "public",
            table: "idempotency_records",
            type: "boolean",
            nullable: false,
            defaultValue: false);

        migrationBuilder.AddColumn<string>(
            name: "RequestFingerprint",
            schema: "public",
            table: "idempotency_records",
            type: "character varying(64)",
            maxLength: 64,
            nullable: false,
            defaultValue: "");

        migrationBuilder.AddColumn<string>(
            name: "ResponseLocation",
            schema: "public",
            table: "idempotency_records",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_idempotency_records_Key_UserId_RequestMethod_RequestPath",
            schema: "public",
            table: "idempotency_records",
            columns: new[] { "Key", "UserId", "RequestMethod", "RequestPath" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_idempotency_records_Key_UserId_RequestMethod_RequestPath",
            schema: "public",
            table: "idempotency_records");

        migrationBuilder.DropColumn(
            name: "Completed",
            schema: "public",
            table: "idempotency_records");

        migrationBuilder.DropColumn(
            name: "RequestFingerprint",
            schema: "public",
            table: "idempotency_records");

        migrationBuilder.DropColumn(
            name: "ResponseLocation",
            schema: "public",
            table: "idempotency_records");

        migrationBuilder.CreateIndex(
            name: "IX_idempotency_records_Key_UserId_RequestPath",
            schema: "public",
            table: "idempotency_records",
            columns: new[] { "Key", "UserId", "RequestPath" },
            unique: true);
    }
}
