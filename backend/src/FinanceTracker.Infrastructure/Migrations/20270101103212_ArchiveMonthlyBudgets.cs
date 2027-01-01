using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinanceTracker.Infrastructure.Migrations;

public partial class _20270101103212_ArchiveMonthlyBudgets : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_monthly_budgets_categories_CategoryId", schema: "public", table: "monthly_budgets");
        migrationBuilder.RenameTable(name: "monthly_budgets", schema: "public", newName: "monthly_budgets_archive", newSchema: "public");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        // Reinstating the original constraints fails atomically if categories
        // were removed after archival. Restore those referenced rows before rollback.
        migrationBuilder.RenameTable(name: "monthly_budgets_archive", schema: "public", newName: "monthly_budgets", newSchema: "public");
        migrationBuilder.AddForeignKey(
            name: "FK_monthly_budgets_categories_CategoryId", schema: "public", table: "monthly_budgets",
            column: "CategoryId", principalSchema: "public", principalTable: "categories", principalColumn: "Id",
            onDelete: ReferentialAction.Cascade);
    }
}
