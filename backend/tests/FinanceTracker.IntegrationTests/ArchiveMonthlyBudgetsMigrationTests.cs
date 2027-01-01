using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class ArchiveMonthlyBudgetsMigrationTests
{
    private sealed record Admin : ICurrentUserService
    {
        public Guid? UserId => null;
        public bool IsAdmin => true;
    }

    [Fact]
    public async Task ArchivePreservesRowsAndHistory_AndRollbackRequiresExistingCategory()
    {
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(postgres.GetConnectionString()).Options, new Admin());
        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA auth; CREATE TABLE auth.users (id uuid PRIMARY KEY);");
        var migrations = db.GetService<IMigrationsAssembly>().Migrations.Keys.ToList();
        var archive = migrations.Single(x => x.EndsWith("_ArchiveMonthlyBudgets"));
        var previous = migrations[migrations.IndexOf(archive) - 1];
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);

        var owner = Guid.NewGuid();
        var other = Guid.NewGuid();
        var category = Guid.NewGuid();
        var budget = Guid.NewGuid();
        var otherBudget = Guid.NewGuid();
        var history = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({owner}), ({other})");
        await db.Database.ExecuteSqlAsync($"INSERT INTO public.categories (\"Id\", \"Name\", \"Icon\", \"Color\", \"IsSystem\") VALUES ({category}, {"x"}, {"x"}, {"#123456"}, {true})");
        await db.Database.ExecuteSqlAsync($"INSERT INTO public.monthly_budgets (\"Id\", \"UserId\", \"CategoryId\", \"Year\", \"Month\", \"LimitAmount\", \"Currency\") VALUES ({budget}, {owner}, {category}, {2026}, {6}, {123.45m}, {"RUB"}), ({otherBudget}, {other}, {category}, {2026}, {6}, {50m}, {"RUB"})");
        await db.Database.ExecuteSqlAsync($"INSERT INTO public.change_logs (\"Id\", \"UserId\", \"EntityType\", \"EntityId\", \"Action\", \"Timestamp\") VALUES ({history}, {owner}, {"MonthlyBudget"}, {budget}, {"Create"}, {DateTimeOffset.UtcNow})");

        await migrator.MigrateAsync(archive);
        await db.Database.ExecuteSqlAsync($"DELETE FROM public.categories WHERE \"Id\" = {category}");
        await db.Database.ExecuteSqlAsync($"DELETE FROM auth.users WHERE id = {other}");
        Assert.Equal(1L, await CountAsync(db, "SELECT count(*) FROM public.monthly_budgets_archive WHERE \"LimitAmount\" = 123.45"));
        Assert.Equal(1L, await CountAsync(db, "SELECT count(*) FROM public.change_logs WHERE \"EntityType\" = 'MonthlyBudget'"));
        await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(previous));
        Assert.Equal(1L, await CountAsync(db, "SELECT count(*) FROM public.monthly_budgets_archive"));

        await db.Database.ExecuteSqlAsync($"INSERT INTO public.categories (\"Id\", \"Name\", \"Icon\", \"Color\", \"IsSystem\") VALUES ({category}, {"x"}, {"x"}, {"#123456"}, {true})");
        await migrator.MigrateAsync(previous);
        Assert.Equal(1L, await CountAsync(db, "SELECT count(*) FROM public.monthly_budgets WHERE \"LimitAmount\" = 123.45"));
    }

    private static async Task<long> CountAsync(AppDbContext db, string sql)
    {
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = sql;
        return (long)(await command.ExecuteScalarAsync())!;
    }
}
