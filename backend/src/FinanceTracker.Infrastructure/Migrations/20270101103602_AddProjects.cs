using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace FinanceTracker.Infrastructure.Migrations;

/// <inheritdoc />
public partial class _20270101103602_AddProjects : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "ProjectId",
            schema: "public",
            table: "accruals",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "projects",
            schema: "public",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                Name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                Description = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                Color = table.Column<string>(type: "character varying(7)", maxLength: 7, nullable: true),
                Icon = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                StartDate = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                EndDate = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                DefaultCurrency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                DefaultExchangeRate = table.Column<decimal>(type: "numeric(18,6)", precision: 18, scale: 6, nullable: true),
                IsArchived = table.Column<bool>(type: "boolean", nullable: false),
                ArchivedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_projects", x => x.Id);
                table.UniqueConstraint("AK_projects_UserId_Id", x => new { x.UserId, x.Id });
            });

        migrationBuilder.CreateIndex(
            name: "IX_accruals_ProjectId_Date",
            schema: "public",
            table: "accruals",
            columns: new[] { "ProjectId", "Date" });

        migrationBuilder.CreateIndex(
            name: "IX_accruals_UserId_ProjectId_Date",
            schema: "public",
            table: "accruals",
            columns: new[] { "UserId", "ProjectId", "Date" });

        migrationBuilder.CreateIndex(
            name: "IX_projects_UserId_IsArchived",
            schema: "public",
            table: "projects",
            columns: new[] { "UserId", "IsArchived" });

        // xmin is a PostgreSQL system column and must not be created by migration.
        // GoTrue owns auth.users, which is intentionally outside the EF model.
        migrationBuilder.Sql("""
            ALTER TABLE public.projects ADD CONSTRAINT "FK_projects_auth_users_UserId"
                FOREIGN KEY ("UserId") REFERENCES auth.users (id) ON DELETE CASCADE;
            ALTER TABLE public.accruals ADD CONSTRAINT "FK_accruals_projects_UserId_ProjectId"
                FOREIGN KEY ("UserId", "ProjectId") REFERENCES public.projects ("UserId", "Id")
                ON DELETE SET NULL ("ProjectId");

            CREATE FUNCTION public.check_accrual_project_active() RETURNS trigger
            LANGUAGE plpgsql AS $function$
            DECLARE project_archived boolean;
            BEGIN
                IF NEW."ProjectId" IS NULL THEN RETURN NEW; END IF;
                IF TG_OP = 'UPDATE' THEN
                    IF NEW."ProjectId" IS NOT DISTINCT FROM OLD."ProjectId" THEN RETURN NEW; END IF;
                END IF;

                -- FOR SHARE serializes assignment with archive/restore and delete.
                -- Missing or mismatched owners are handled by the composite FK.
                SELECT p."IsArchived" INTO project_archived
                FROM public.projects AS p
                WHERE p."UserId" = NEW."UserId" AND p."Id" = NEW."ProjectId"
                FOR SHARE;
                IF project_archived THEN
                    RAISE EXCEPTION USING ERRCODE = '23514',
                        CONSTRAINT = 'CK_accruals_project_active',
                        MESSAGE = 'Cannot assign an archived project.';
                END IF;
                RETURN NEW;
            END;
            $function$;
            CREATE TRIGGER trg_accrual_project_active
                BEFORE INSERT OR UPDATE OF "ProjectId" ON public.accruals
                FOR EACH ROW EXECUTE FUNCTION public.check_accrual_project_active();
            """);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TRIGGER IF EXISTS trg_accrual_project_active ON public.accruals;
            DROP FUNCTION IF EXISTS public.check_accrual_project_active();
            """);
        migrationBuilder.DropForeignKey(
            name: "FK_accruals_projects_UserId_ProjectId",
            schema: "public",
            table: "accruals");

        migrationBuilder.DropTable(
            name: "projects",
            schema: "public");

        migrationBuilder.DropIndex(
            name: "IX_accruals_ProjectId_Date",
            schema: "public",
            table: "accruals");

        migrationBuilder.DropIndex(
            name: "IX_accruals_UserId_ProjectId_Date",
            schema: "public",
            table: "accruals");

        migrationBuilder.DropColumn(
            name: "ProjectId",
            schema: "public",
            table: "accruals");
    }
}
