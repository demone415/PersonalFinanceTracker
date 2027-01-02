using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Testcontainers.PostgreSql;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class ProjectMigrationPostgresTests
{
    private sealed record MigrationUser : ICurrentUserService
    {
        public Guid? UserId => null;
        public bool IsAdmin => true;
    }

    [Fact]
    public async Task UpgradeAndDowngrade_PreserveLegacyAccrualAndGroup()
    {
        const string previous = "20270101103212_ArchiveMonthlyBudgets";
        const string projects = "20270101103602_AddProjects";
        await using var postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
        await postgres.StartAsync();
        await using var db = new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(postgres.GetConnectionString()).Options,
            new MigrationUser());
        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA auth; CREATE TABLE auth.users (id uuid PRIMARY KEY);");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(previous);

        var id = Guid.NewGuid();
        var owner = Guid.NewGuid();
        var group = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO public.accruals ("Id", "UserId", "Amount", "Date", "Type", "Currency", "IncludeInStats", "GroupId", "CreatedAt")
            VALUES ({id}, {owner}, {123.45m}, {DateTimeOffset.UtcNow}, {3}, {"RUB"}, {true}, {group}, {DateTimeOffset.UtcNow})
            """);

        await migrator.MigrateAsync(projects);
        await using var connection = new NpgsqlConnection(postgres.GetConnectionString());
        await connection.OpenAsync();
        await using (var command = new NpgsqlCommand("SELECT \"UserId\", \"Amount\", \"GroupId\", \"ProjectId\" FROM public.accruals WHERE \"Id\" = @id", connection))
        {
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(owner, reader.GetGuid(0));
            Assert.Equal(123.45m, reader.GetDecimal(1));
            Assert.Equal(group, reader.GetGuid(2));
            Assert.True(reader.IsDBNull(3));
            Assert.False(await reader.ReadAsync());
        }

        await migrator.MigrateAsync(previous);
        await using (var command = new NpgsqlCommand("SELECT \"UserId\", \"Amount\", \"GroupId\" FROM public.accruals WHERE \"Id\" = @id", connection))
        {
            command.Parameters.AddWithValue("id", id);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(owner, reader.GetGuid(0));
            Assert.Equal(123.45m, reader.GetDecimal(1));
            Assert.Equal(group, reader.GetGuid(2));
            Assert.False(await reader.ReadAsync());
        }
        await using var column = new NpgsqlCommand("SELECT count(*) FROM information_schema.columns WHERE table_schema = 'public' AND table_name = 'accruals' AND column_name = 'ProjectId'", connection);
        Assert.Equal(0L, (long)(await column.ExecuteScalarAsync())!);
    }
}
