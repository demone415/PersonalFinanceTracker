using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinanceTracker.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20261230080455_PersistJobDispatchAndReceiptTiming : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "FirstFetchAttemptAt",
            schema: "public",
            table: "receipts",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "DispatchPayload",
            schema: "public",
            table: "background_tasks",
            type: "text",
            nullable: true);

        migrationBuilder.CreateIndex(
            name: "IX_background_tasks_CreatedAt",
            schema: "public",
            table: "background_tasks",
            column: "CreatedAt",
            filter: "\"DispatchPayload\" IS NOT NULL");
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropIndex(
            name: "IX_background_tasks_CreatedAt",
            schema: "public",
            table: "background_tasks");

        migrationBuilder.DropColumn(
            name: "FirstFetchAttemptAt",
            schema: "public",
            table: "receipts");

        migrationBuilder.DropColumn(
            name: "DispatchPayload",
            schema: "public",
            table: "background_tasks");
    }
}
