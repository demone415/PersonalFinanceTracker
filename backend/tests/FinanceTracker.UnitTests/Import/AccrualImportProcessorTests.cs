using System.Text;
using System.Text.Json;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Application.Features.Import;
using FinanceTracker.Application.Features.Receipts;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using FinanceTracker.Infrastructure.Caching;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.UnitTests.Import;

/// <summary>
/// The off-request FNS import decision tree (Story 6.1): owner-scoped dedup by
/// (number, INN, date), accrual + linked receipt + item creation, the JSON summary,
/// idempotency, the terminal bad-file path and the bounded transient-retry path —
/// driven through the real <see cref="AccrualImportProcessor"/> against an in-memory
/// database with a stub parser and a fake object store.
/// </summary>
public class AccrualImportProcessorTests
{
    private static readonly Guid Owner = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Other = Guid.Parse("00000000-0000-0000-0000-0000000000b2");
    private static readonly DateTimeOffset Now = new(2026, 6, 19, 12, 0, 0, TimeSpan.Zero);
    private const string SourceKey = "imports/src/test.xlsx";

    private sealed record StubCurrentUser(Guid? UserId, bool IsAdmin) : ICurrentUserService;

    private sealed class FixedTimeProvider(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class StubParser(Func<FnsParseResult> factory) : IFnsReceiptParser
    {
        public FnsParseResult Parse(Stream excel) => factory();
    }

    private sealed class FakeFileStorage : IFileStorage
    {
        public readonly Dictionary<string, byte[]> Objects = new();
        public int UploadCount { get; private set; }
        public Action? OnUpload { get; set; }

        public async Task UploadAsync(string objectKey, Stream content, string contentType, CancellationToken cancellationToken = default)
        {
            OnUpload?.Invoke();
            using var ms = new MemoryStream();
            await content.CopyToAsync(ms, cancellationToken);
            Objects[objectKey] = ms.ToArray();
            UploadCount++;
        }

        public Task<Stream> OpenReadAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(Objects[objectKey]));

        public Task<bool> ExistsAsync(string objectKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(Objects.ContainsKey(objectKey));

        public Task DeleteAsync(string objectKey, CancellationToken cancellationToken = default)
        {
            Objects.Remove(objectKey);
            return Task.CompletedTask;
        }
    }

    private sealed class Harness
    {
        public AppDbContext Db { get; }
        public FakeFileStorage Storage { get; } = new();
        public Mock<IDashboardCache> Cache { get; } = new();
        public IDashboardCache? CacheOverride { get; set; }
        public Func<IReadOnlyList<ParsedReceipt>> ParseResult { get; set; } = () => [];
        public IReadOnlyList<string> ParseWarnings { get; set; } = [];
        public int ParseRowsFailed { get; set; }

        public Harness(string dbName)
        {
            // Namespace the store name: EF InMemory keys by name on a process-wide
            // static root, so an unprefixed nameof() would collide with same-named
            // tests in other classes (e.g. the export suite) running in parallel.
            var options = new DbContextOptionsBuilder<AppDbContext>()
                .UseInMemoryDatabase($"import-{dbName}")
                .Options;
            Db = new AppDbContext(options, new StubCurrentUser(null, IsAdmin: true));
            // The processor opens the stored source before parsing; the stub parser
            // ignores its content, so any bytes under the key will do.
            Storage.Objects[SourceKey] = "xlsx"u8.ToArray();
        }

        public AccrualImportProcessor Processor() => new(
            Db, new UnitOfWork(Db),
            new StubParser(() => new FnsParseResult(ParseResult(), ParseWarnings, ParseRowsFailed)),
            Storage, CacheOverride ?? Cache.Object, new FixedTimeProvider(Now), NullLogger<AccrualImportProcessor>.Instance);

        public BackgroundTask SeedTask(Guid userId)
        {
            var task = new BackgroundTask(userId, BackgroundTaskType.ImportFns);
            Db.BackgroundTasks.Add(task);
            Db.SaveChanges();
            return task;
        }

        public void SeedExistingReceipt(Guid userId, string number, string inn, DateTimeOffset date)
        {
            Db.Receipts.Add(Receipt.CreateImported(userId, number, 100, date, organization: "x", inn: inn));
            Db.SaveChanges();
        }

        public BackgroundTask Reload(Guid id) =>
            Db.BackgroundTasks.IgnoreQueryFilters().AsNoTracking().Single(t => t.Id == id);

        // The blob is written with web defaults (camelCase) to match the rest of
        // the API, so read it back the same way.
        public ImportSummary ReadSummary(string key) =>
            JsonSerializer.Deserialize<ImportSummary>(
                Encoding.UTF8.GetString(Storage.Objects[key]),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    }

    private static ParsedReceipt MakeReceipt(
        string number, string inn, DateTimeOffset date, decimal total, params ParsedReceiptItem[] items) =>
        new(number, inn, "Магазин", "Адрес", date, total, Category: null, Description: null,
            Items: items.Length == 0 ? [new ParsedReceiptItem("Товар", total, 1, total)] : items);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_InvalidatesOwnerAfterCommit_AndCacheFailureDoesNotRetry(bool failCache)
    {
        var h = new Harness(Guid.NewGuid().ToString());
        h.ParseResult = () => [MakeReceipt("39", "2540167061", Now, 100m)];
        var task = h.SeedTask(Owner);
        h.Cache.Setup(c => c.InvalidateAsync(Owner, It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                Assert.Equal(BackgroundTaskStatus.Done, h.Reload(task.Id).Status);
                Assert.Single(h.Db.Accruals.AsNoTracking());
                return failCache ? Task.FromException(new InvalidOperationException("cache")) : Task.CompletedTask;
            });
        var result = await h.Processor().ProcessAsync(task.Id, SourceKey);
        Assert.Equal(AccrualImportOutcome.Completed, result.Status);
        Assert.Equal(AccrualImportOutcome.Skipped, (await h.Processor().ProcessAsync(task.Id, SourceKey)).Status);
        Assert.Single(h.Db.Accruals.AsNoTracking());
        h.Cache.Verify(c => c.InvalidateAsync(Owner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Import_RemovesOnlyOwnersCachedDashboard()
    {
        var h = new Harness(Guid.NewGuid().ToString());
        var services = new ServiceCollection();
        services.AddFusionCache();
        using var provider = services.BuildServiceProvider();
        var cache = new FusionCacheDashboardCache(provider.GetRequiredService<ZiggyCreatures.Caching.Fusion.IFusionCache>());
        h.CacheOverride = cache;
        h.ParseResult = () => [MakeReceipt("39", "2540167061", Now, 100m)];
        var task = h.SeedTask(Owner);
        await cache.GetOrSetAsync("owner", Owner, _ => Task.FromResult(1));
        await cache.GetOrSetAsync("other", Other, _ => Task.FromResult(2));
        await h.Processor().ProcessAsync(task.Id, SourceKey);
        Assert.Equal(3, await cache.GetOrSetAsync("owner", Owner, _ => Task.FromResult(3)));
        Assert.Equal(2, await cache.GetOrSetAsync("other", Other, _ => Task.FromResult(4)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Import_DuplicateOrEmpty_DoesNotInvalidate(bool duplicate)
    {
        var h = new Harness(Guid.NewGuid().ToString());
        if (duplicate)
        {
            h.SeedExistingReceipt(Owner, "39", "2540167061", Now);
            h.ParseResult = () => [MakeReceipt("39", "2540167061", Now, 100m)];
        }
        var task = h.SeedTask(Owner);
        Assert.Equal(AccrualImportOutcome.Completed, (await h.Processor().ProcessAsync(task.Id, SourceKey)).Status);
        h.Cache.Verify(c => c.InvalidateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Import_CreatesAccrualReceiptItems_AndMarksDone()
    {
        var h = new Harness(nameof(Import_CreatesAccrualReceiptItems_AndMarksDone));
        h.ParseResult = () =>
        [
            MakeReceipt("39", "2540167061", Now.AddDays(-1), 369.98m,
                new ParsedReceiptItem("Креветки", 184.99m, 2, 369.98m),
                new ParsedReceiptItem("Сыр", 169.99m, 1, 169.99m)),
            MakeReceipt("40", "2540167061", Now.AddDays(-2), 1000m),
        ];
        var task = h.SeedTask(Owner);

        var result = await h.Processor().ProcessAsync(task.Id, SourceKey);

        Assert.Equal(AccrualImportOutcome.Completed, result.Status);
        var saved = h.Reload(task.Id);
        Assert.Equal(BackgroundTaskStatus.Done, saved.Status);

        var accruals = h.Db.Accruals.IgnoreQueryFilters().Where(a => a.UserId == Owner).ToList();
        Assert.Equal(2, accruals.Count);
        Assert.All(accruals, a => Assert.Equal(AccrualType.Expense, a.Type));
        Assert.All(accruals, a => Assert.NotNull(a.ReceiptId));
        Assert.Equal(3, h.Db.ReceiptItems.IgnoreQueryFilters().Count()); // 2 + 1

        var summary = h.ReadSummary(saved.ResultObjectKey);
        Assert.Equal(2, summary.ReceiptsImported);
        Assert.Equal(0, summary.ReceiptsSkippedDuplicate);
        Assert.Equal(2, summary.ReceiptsTotal);
    }

    [Fact]
    public async Task Import_Delete_Reimport_ImportsAgain()
    {
        var h = new Harness(nameof(Import_Delete_Reimport_ImportsAgain));
        h.ParseResult = () => [MakeReceipt("39", "2540167061", Now, 100m)];
        var first = h.SeedTask(Owner);
        await h.Processor().ProcessAsync(first.Id, SourceKey);
        var accrualId = h.Db.Accruals.IgnoreQueryFilters().Single().Id;
        var user = new StubCurrentUser(Owner, false);
        var cache = new Mock<IDashboardCache>();
        var service = new AccrualService(h.Db, new UnitOfWork(h.Db), user,
            cache.Object, NullLogger<AccrualService>.Instance);
        await service.DeleteAsync(accrualId);
        var second = h.SeedTask(Owner);
        await h.Processor().ProcessAsync(second.Id, SourceKey);
        var summary = h.ReadSummary(h.Reload(second.Id).ResultObjectKey);
        Assert.Equal(1, summary.ReceiptsImported);
        Assert.Equal(0, summary.ReceiptsSkippedDuplicate);
        Assert.Single(h.Db.Receipts.IgnoreQueryFilters());
        cache.Verify(c => c.InvalidateAsync(Owner, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task DeletePending_QueuedProcessorDoesNotSpendQuotaOrCallProvider()
    {
        var h = new Harness(nameof(DeletePending_QueuedProcessorDoesNotSpendQuotaOrCallProvider));
        var receipt = Receipt.CreateForQrScan(Owner, 100, Now, "qr");
        var accrual = new Accrual(Owner, 1m, Now, AccrualType.Expense);
        accrual.SetReceipt(receipt.Id);
        h.Db.Receipts.Add(receipt);
        h.Db.Accruals.Add(accrual);
        await h.Db.SaveChangesAsync();
        var service = new AccrualService(h.Db, new UnitOfWork(h.Db), new StubCurrentUser(Owner, false),
            Mock.Of<IDashboardCache>(), NullLogger<AccrualService>.Instance);
        await service.DeleteAsync(accrual.Id);
        var provider = new Mock<IReceiptProvider>();
        var limiter = new Mock<IReceiptRateLimiter>();
        var processor = new ReceiptFetchProcessor(h.Db, new UnitOfWork(h.Db), provider.Object,
            limiter.Object, Mock.Of<IReceiptDeadLetterQueue>(),
            Mock.Of<IReceiptFeatureGate>(g => g.IsScanningEnabled), Mock.Of<IDashboardCache>(), TimeProvider.System,
            NullLogger<ReceiptFetchProcessor>.Instance);
        var result = await processor.ProcessAsync(receipt.Id);
        Assert.Equal(ReceiptFetchProcessingStatus.Skipped, result.Status);
        provider.Verify(p => p.GetReceiptAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
        limiter.Verify(l => l.TryAcquireAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Duplicate_ByNumberInnDate_IsSkipped()
    {
        var h = new Harness(nameof(Duplicate_ByNumberInnDate_IsSkipped));
        var dupDate = Now.AddDays(-1);
        h.SeedExistingReceipt(Owner, "39", "2540167061", dupDate);
        h.ParseResult = () =>
        [
            MakeReceipt("39", "2540167061", dupDate, 369.98m),   // already exists → skip
            MakeReceipt("41", "2540167061", Now.AddDays(-3), 500m), // new → import
        ];
        var task = h.SeedTask(Owner);

        await h.Processor().ProcessAsync(task.Id, SourceKey);

        var summary = h.ReadSummary(h.Reload(task.Id).ResultObjectKey);
        Assert.Equal(1, summary.ReceiptsImported);
        Assert.Equal(1, summary.ReceiptsSkippedDuplicate);
        // One pre-existing + one imported = 2 receipts; only one new accrual.
        Assert.Equal(2, h.Db.Receipts.IgnoreQueryFilters().Count(r => r.UserId == Owner));
        Assert.Single(h.Db.Accruals.IgnoreQueryFilters().Where(a => a.UserId == Owner));
    }

    [Fact]
    public async Task Dedup_IsScopedToOwner_NotOtherUsers()
    {
        var h = new Harness(nameof(Dedup_IsScopedToOwner_NotOtherUsers));
        var date = Now.AddDays(-1);
        h.SeedExistingReceipt(Other, "39", "2540167061", date); // same key, different owner
        h.ParseResult = () => [MakeReceipt("39", "2540167061", date, 369.98m)];
        var task = h.SeedTask(Owner);

        await h.Processor().ProcessAsync(task.Id, SourceKey);

        var summary = h.ReadSummary(h.Reload(task.Id).ResultObjectKey);
        Assert.Equal(1, summary.ReceiptsImported);
        Assert.Equal(0, summary.ReceiptsSkippedDuplicate);
    }

    [Fact]
    public async Task BadFile_FailsTerminally_WithoutRetry()
    {
        var h = new Harness(nameof(BadFile_FailsTerminally_WithoutRetry));
        h.ParseResult = () => throw new FnsImportFormatException("bad");
        var task = h.SeedTask(Owner);

        var result = await h.Processor().ProcessAsync(task.Id, SourceKey);

        Assert.Equal(AccrualImportOutcome.Failed, result.Status);
        var saved = h.Reload(task.Id);
        Assert.Equal(BackgroundTaskStatus.Failed, saved.Status);
        Assert.Equal(AccrualImportProcessor.BadFormatMessage, saved.Error);
        Assert.Equal(0, saved.Attempts); // not counted against the transient-retry budget
    }

    [Fact]
    public async Task AlreadyDone_IsIdempotentNoOp()
    {
        var h = new Harness(nameof(AlreadyDone_IsIdempotentNoOp));
        h.ParseResult = () => [MakeReceipt("39", "2540167061", Now, 100m)];
        var task = h.SeedTask(Owner);

        await h.Processor().ProcessAsync(task.Id, SourceKey);
        var second = await h.Processor().ProcessAsync(task.Id, SourceKey);

        Assert.Equal(AccrualImportOutcome.Skipped, second.Status);
        Assert.Single(h.Db.Accruals.IgnoreQueryFilters().Where(a => a.UserId == Owner));
    }

    [Fact]
    public async Task TransientFailure_IsRescheduled_AndKeepsTaskRunning()
    {
        var h = new Harness(nameof(TransientFailure_IsRescheduled_AndKeepsTaskRunning));
        h.ParseResult = () => [MakeReceipt("39", "2540167061", Now, 100m)];
        var task = h.SeedTask(Owner);
        h.Storage.OnUpload = () => throw new InvalidOperationException("storage exploded");

        var result = await h.Processor().ProcessAsync(task.Id, SourceKey);

        Assert.Equal(AccrualImportOutcome.Rescheduled, result.Status);
        Assert.NotNull(result.RetryDelay);
        var saved = h.Reload(task.Id);
        Assert.Equal(BackgroundTaskStatus.Running, saved.Status);
        Assert.Equal(1, saved.Attempts);
        // The summary upload fails after the entities are staged but before the
        // single commit, so nothing is persisted — the retry re-runs with accurate
        // counts instead of seeing its own half-written rows.
        Assert.Empty(h.Db.Accruals.IgnoreQueryFilters().Where(a => a.UserId == Owner));
        Assert.Empty(h.Db.Receipts.IgnoreQueryFilters().Where(r => r.UserId == Owner));
        h.Cache.Verify(c => c.InvalidateAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ParseWarnings_AreSurfacedInSummary()
    {
        var h = new Harness(nameof(ParseWarnings_AreSurfacedInSummary));
        h.ParseResult = () => [MakeReceipt("39", "2540167061", Now, 100m)];
        h.ParseWarnings = ["Строка 5: неразборчивая дата чека — пропущена."];
        h.ParseRowsFailed = 1;
        var task = h.SeedTask(Owner);

        await h.Processor().ProcessAsync(task.Id, SourceKey);

        var summary = h.ReadSummary(h.Reload(task.Id).ResultObjectKey);
        Assert.Equal(1, summary.ReceiptsImported);
        Assert.Equal(1, summary.RowsFailed);
        Assert.Single(summary.Warnings);
    }

    [Fact]
    public async Task ProjectPayload_AssignsOnlyNewRows_AndRetainsLegacyCompatibility()
    {
        var h = new Harness(Guid.NewGuid().ToString());
        var project = new Project(Owner, "Trip");
        h.Db.Projects.Add(project);
        await new UnitOfWork(h.Db).SaveChangesAsync();
        h.SeedExistingReceipt(Owner, "39", "inn", Now);
        h.ParseResult = () => [MakeReceipt("39", "inn", Now, 100m), MakeReceipt("40", "inn", Now, 50m)];
        var task = h.SeedTask(Owner);
        var payload = JsonSerializer.Serialize(new ImportDispatchPayload(SourceKey, project.Id));
        var result = await h.Processor().ProcessAsync(task.Id, payload);
        Assert.Equal(AccrualImportOutcome.Completed, result.Status);
        Assert.Equal(1, result.Summary!.ReceiptsSkippedDuplicate);
        Assert.Equal(project.Id, Assert.Single(h.Db.Accruals).ProjectId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ProjectPayload_RejectsArchivedOrForeignProject(bool archived)
    {
        var h = new Harness(Guid.NewGuid().ToString());
        var project = new Project(archived ? Owner : Other, "Trip");
        if (archived) project.Archive();
        h.Db.Projects.Add(project);
        await new UnitOfWork(h.Db).SaveChangesAsync();
        var task = h.SeedTask(Owner);
        var payload = JsonSerializer.Serialize(new ImportDispatchPayload(SourceKey, project.Id));
        var result = await h.Processor().ProcessAsync(task.Id, payload);
        Assert.Equal(AccrualImportOutcome.Failed, result.Status);
        Assert.Contains("проект", h.Reload(task.Id).Error!, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(h.Db.Accruals);
    }


    [Fact]
    public async Task ProjectPayload_RetryRevalidatesProjectAfterTransientFailure()
    {
        var h = new Harness(Guid.NewGuid().ToString());
        var project = new Project(Owner, "Trip");
        h.Db.Projects.Add(project);
        await new UnitOfWork(h.Db).SaveChangesAsync();
        h.ParseResult = () => [MakeReceipt("40", "inn", Now, 50m)];
        var task = h.SeedTask(Owner);
        var payload = JsonSerializer.Serialize(new ImportDispatchPayload(SourceKey, project.Id));
        h.Storage.OnUpload = () => throw new InvalidOperationException("transient");
        Assert.Equal(AccrualImportOutcome.Rescheduled, (await h.Processor().ProcessAsync(task.Id, payload)).Status);
        h.Storage.OnUpload = null;
        var current = await h.Db.Projects.SingleAsync(p => p.Id == project.Id);
        current.Archive();
        await new UnitOfWork(h.Db).SaveChangesAsync();
        Assert.Equal(AccrualImportOutcome.Failed, (await h.Processor().ProcessAsync(task.Id, payload)).Status);
        Assert.Empty(h.Db.Accruals);
    }
}
