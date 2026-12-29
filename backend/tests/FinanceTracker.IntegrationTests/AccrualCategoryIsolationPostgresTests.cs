using FinanceTracker.Application.Common.Exceptions;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Application.Features.Export;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.IntegrationTests;

[Trait("Category", "Integration")]
public sealed class AccrualCategoryIsolationPostgresTests(AccrualPostgresFixture fixture) : IClassFixture<AccrualPostgresFixture>
{
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Other = Guid.NewGuid();
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;
    private sealed class Cache : IDashboardCache
    {
        public Task<T> GetOrSetAsync<T>(string key, Guid userId, Func<CancellationToken, Task<T>> factory, CancellationToken cancellationToken = default) => factory(cancellationToken);
        public Task InvalidateAsync(Guid userId, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }
    private AppDbContext Context(User user) => fixture.Context(user);
    private static AccrualService Service(AppDbContext db) => new(db, new UnitOfWork(db), db.CurrentUser, new Cache(), NullLogger<AccrualService>.Instance);
    private static CreateAccrualRequest Create(Guid? category) => new(100m, DateTimeOffset.UtcNow, AccrualType.Expense, "RUB", category, null, true, null, null, []);
    private static UpdateAccrualRequest Update(Guid? category) => new(200m, DateTimeOffset.UtcNow, AccrualType.Expense, "RUB", category, null, true, null, null, []);

    [Fact]
    public async Task WritesAndExport_EnforceCategoryOwnership_InPostgres()
    {
        var own = new Category(Owner, "own category", "icon", "#123456");
        var foreign = new Category(Other, "foreign secret", "icon", "#123456");
        var shared = Category.CreateSystem(Guid.NewGuid(), "shared category", "icon", "#123456");
        var legacy = new Accrual(Owner, 10m, DateTimeOffset.UtcNow, AccrualType.Expense, categoryId: foreign.Id, description: "legacy row");
        var task = new BackgroundTask(Owner, BackgroundTaskType.ExportCsv);
        await using (var seed = Context(new User(Owner, true)))
        {
            await seed.Database.ExecuteSqlAsync($"INSERT INTO auth.users (id) VALUES ({Owner}), ({Other});");
            seed.Categories.AddRange(own, foreign, shared);
            seed.Accruals.Add(legacy);
            seed.BackgroundTasks.Add(task);
            await new UnitOfWork(seed).SaveChangesAsync();
        }
        await using (var userDb = Context(new User(Owner, false)))
        {
            var service = Service(userDb);
            await Assert.ThrowsAsync<NotFoundException>(() => service.CreateAsync(Create(foreign.Id)));
            await Assert.ThrowsAsync<NotFoundException>(() => service.UpdateAsync(legacy.Id, Update(foreign.Id)));
            Assert.Equal(own.Id, (await service.CreateAsync(Create(own.Id))).CategoryId);
            Assert.Equal(shared.Id, (await service.CreateAsync(Create(shared.Id))).CategoryId);
        }
        await using (var adminDb = Context(new User(Other, true)))
        {
            var service = Service(adminDb);
            await Assert.ThrowsAsync<NotFoundException>(() => service.CreateAsync(Create(own.Id)));
            await Assert.ThrowsAsync<NotFoundException>(() => service.UpdateAsync(legacy.Id, Update(foreign.Id)));
            await Assert.ThrowsAsync<NotFoundException>(() => service.UpdateAsync(legacy.Id, Update(Guid.NewGuid())));
            var unchanged = await adminDb.Accruals.AsNoTracking().SingleAsync(a => a.Id == legacy.Id);
            Assert.Equal(10m, unchanged.Amount);
        }

        await using var exportDb = Context(new User(null, false));
        var storage = new Mock<IFileStorage>();
        byte[]? csv = null;
        storage.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns<string, Stream, string, CancellationToken>(async (_, stream, _, ct) => { using var copy = new MemoryStream(); await stream.CopyToAsync(copy, ct); csv = copy.ToArray(); });
        var processor = new AccrualExportProcessor(exportDb, new UnitOfWork(exportDb), new CsvAccrualExporter(), storage.Object, TimeProvider.System, NullLogger<AccrualExportProcessor>.Instance);
        var result = await processor.ProcessAsync(task.Id, new AccrualExportFilter());
        Assert.Equal(AccrualExportOutcome.Completed, result.Status);
        var text = System.Text.Encoding.UTF8.GetString(Assert.IsType<byte[]>(csv));
        Assert.Contains("legacy row", text);
        var legacyLine = Assert.Single(text.Split("\r\n"), line => line.Contains("legacy row"));
        Assert.Equal(string.Empty, legacyLine.Split(',')[6]);
        Assert.DoesNotContain("foreign secret", text);
        Assert.Contains("own category", text);
        Assert.Contains("shared category", text);
    }
}
