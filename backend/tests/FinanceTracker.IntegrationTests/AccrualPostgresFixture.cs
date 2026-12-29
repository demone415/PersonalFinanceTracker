using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;

namespace FinanceTracker.IntegrationTests;

/// <summary>One migrated database per test class. Each test uses distinct owners.</summary>
public sealed class AccrualPostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:16-alpine").Build();
    private sealed record MigrationUser : ICurrentUserService
    {
        public Guid? UserId => null;
        public bool IsAdmin => true;
    }

    public AppDbContext Context(ICurrentUserService user) => new(
        new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(postgres.GetConnectionString()).Options, user);

    public async Task InitializeAsync()
    {
        await postgres.StartAsync();
        await using var db = Context(new MigrationUser());
        await db.Database.ExecuteSqlRawAsync("CREATE SCHEMA auth; CREATE TABLE auth.users (id uuid PRIMARY KEY);");
        await db.Database.MigrateAsync();
    }

    public Task DisposeAsync() => postgres.DisposeAsync().AsTask();
}
