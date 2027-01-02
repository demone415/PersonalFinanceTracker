using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using FinanceTracker.Infrastructure.Persistence.Interceptors;
using Microsoft.EntityFrameworkCore;

namespace FinanceTracker.UnitTests.ChangeLog;

/// <summary>
/// The <see cref="ChangeLogInterceptor"/> attributes entries to the entity owner.
/// </summary>
public class ChangeLogInterceptorTests
{
    private static readonly Guid Owner = Guid.Parse("00000000-0000-0000-0000-0000000000a1");

    private sealed record StubCurrentUser(Guid? UserId, bool IsAdmin) : ICurrentUserService;

    private static AppDbContext NewContext(string name, ICurrentUserService caller)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"changelog-{name}")
            .AddInterceptors(new ChangeLogInterceptor(caller))
            .Options;
        // The query filter resolves the caller from the context; admin bypass keeps
        // the post-save read visible regardless of who the interceptor attributed to.
        return new AppDbContext(options, new StubCurrentUser(null, IsAdmin: true));
    }

    [Fact]
    public async Task BackgroundCreate_WithoutHttpUser_LogsUnderEntityOwner()
    {
        await using var db = NewContext(nameof(BackgroundCreate_WithoutHttpUser_LogsUnderEntityOwner),
            new StubCurrentUser(UserId: null, IsAdmin: false));

        db.Accruals.Add(new Accrual(
            Owner, 100m, DateTimeOffset.UtcNow, AccrualType.Expense,
            currency: "RUB", description: "Импорт ФНС", includeInStats: true));
        await db.SaveChangesAsync();

        var log = await db.ChangeLogs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(Owner, log.UserId);
        Assert.Equal("Accrual", log.EntityType);
        Assert.Equal("Create", log.Action);
    }

    [Fact]
    public async Task HttpCreate_LogsUnderEntityOwner()
    {
        var caller = Guid.Parse("00000000-0000-0000-0000-0000000000c3");
        await using var db = NewContext(nameof(HttpCreate_LogsUnderEntityOwner),
            new StubCurrentUser(UserId: caller, IsAdmin: false));

        db.Accruals.Add(new Accrual(
            Owner, 100m, DateTimeOffset.UtcNow, AccrualType.Expense,
            currency: "RUB", description: "x", includeInStats: true));
        await db.SaveChangesAsync();

        var log = await db.ChangeLogs.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(Owner, log.UserId);
    }

    [Fact]
    public async Task ReceiptFetch_FoldsAddedItems_IntoLinkedAccrualEntry()
    {
        await using var db = NewContext(nameof(ReceiptFetch_FoldsAddedItems_IntoLinkedAccrualEntry),
            new StubCurrentUser(UserId: null, IsAdmin: false));

        // A QR-scanned accrual already exists, linked to a pending (item-less) receipt.
        var receipt = Receipt.CreateForQrScan(Owner, 0, DateTimeOffset.UtcNow, qrRaw: "t=...");
        var accrual = new Accrual(
            Owner, 0m, DateTimeOffset.UtcNow, AccrualType.Expense,
            currency: "RUB", description: Accrual.PendingReceiptDescription, includeInStats: true);
        accrual.SetReceipt(receipt.Id);
        db.Receipts.Add(receipt);
        db.Accruals.Add(accrual);
        await db.SaveChangesAsync();

        // The fetch arrives: items appear on the receipt and the accrual is refreshed.
        receipt.AddItem(new ReceiptItem(receipt.Id, "Хлеб", 50m, 1m, 50m));
        receipt.AddItem(new ReceiptItem(receipt.Id, "Молоко", 80m, 1m, 80m));
        accrual.ApplyFetchedReceipt("Пятёрочка", 130m);
        await db.SaveChangesAsync();

        var update = await db.ChangeLogs.IgnoreQueryFilters()
            .Where(l => l.Action == "Update")
            .SingleAsync();
        var after = System.Text.Json.Nodes.JsonNode.Parse(update.ValuesAfter!)!.AsObject();
        var items = after["Items"]!.AsArray();
        Assert.Equal(2, items.Count);
        Assert.Contains(items, n => (string?)n!["Name"] == "Хлеб");
        Assert.Contains(items, n => (string?)n!["Name"] == "Молоко");
    }

    [Fact]
    public async Task TagsOnly_RecordsBeforeAndAfterOnce()
    {
        await using var db = NewContext(nameof(TagsOnly_RecordsBeforeAndAfterOnce), new StubCurrentUser(Owner, false));
        var accrual = new Accrual(Owner, 10m, DateTimeOffset.UtcNow, AccrualType.Expense);
        accrual.SetTags(["old", "shared"]);
        db.Accruals.Add(accrual);
        await db.SaveChangesAsync();
        accrual.SetTags(["new", "shared"]);
        await db.SaveChangesAsync();
        var log = await db.ChangeLogs.SingleAsync(l => l.Action == "Update");
        Assert.Contains("old", log.ValuesBefore);
        Assert.Contains("new", log.ValuesAfter);
        Assert.Contains("shared", log.ValuesBefore);
        Assert.Contains("shared", log.ValuesAfter);
    }

    [Fact]
    public async Task ReceiptItemsOnly_AddEditDelete_AreLoggedOnceEach()
    {
        await using var db = NewContext(nameof(ReceiptItemsOnly_AddEditDelete_AreLoggedOnceEach), new StubCurrentUser(Owner, false));
        var receipt = Receipt.CreateManual(Owner, 1000, DateTimeOffset.UtcNow);
        var accrual = new Accrual(Owner, 10m, DateTimeOffset.UtcNow, AccrualType.Expense);
        accrual.SetReceipt(receipt.Id);
        db.Receipts.Add(receipt); db.Accruals.Add(accrual);
        await db.SaveChangesAsync();
        var item = new ReceiptItem(receipt.Id, "old", 10m, 1m, 10m);
        receipt.AddItem(item); await db.SaveChangesAsync();
        item.Update("new", 12m, 1m, 12m); await db.SaveChangesAsync();
        receipt.RemoveItem(item); await db.SaveChangesAsync();
        var logs = await db.ChangeLogs.Where(l => l.Action == "Update").ToListAsync();
        Assert.Equal(3, logs.Count);
        Assert.Contains("old", logs[0].ValuesAfter);
        Assert.Contains("old", logs[1].ValuesBefore);
        Assert.Contains("new", logs[1].ValuesAfter);
        Assert.Contains("new", logs[2].ValuesBefore);
    }

    [Fact]
    public async Task TagsAndItemsChangedTogether_ProduceOneEntryWithoutLeakingOtherReceipt()
    {
        await using var db = NewContext(nameof(TagsAndItemsChangedTogether_ProduceOneEntryWithoutLeakingOtherReceipt), new StubCurrentUser(Owner, true));
        var other = Guid.NewGuid();
        var receipt = Receipt.CreateManual(Owner, 1000, DateTimeOffset.UtcNow);
        var foreign = Receipt.CreateManual(other, 1000, DateTimeOffset.UtcNow);
        var accrual = new Accrual(Owner, 10m, DateTimeOffset.UtcNow, AccrualType.Expense);
        accrual.SetReceipt(receipt.Id); accrual.SetTags(["before"]);
        var legacy = new Accrual(Owner, 1m, DateTimeOffset.UtcNow, AccrualType.Expense);
        legacy.SetReceipt(foreign.Id);
        db.Receipts.AddRange(receipt, foreign); db.Accruals.AddRange(accrual, legacy);
        await db.SaveChangesAsync();
        accrual.SetTags(["after"]);
        receipt.AddItem(new ReceiptItem(receipt.Id, "own item", 1m, 1m, 1m));
        foreign.AddItem(new ReceiptItem(foreign.Id, "foreign secret", 1m, 1m, 1m));
        await db.SaveChangesAsync();
        var log = await db.ChangeLogs.SingleAsync(l => l.Action == "Update");
        Assert.Contains("before", log.ValuesBefore);
        Assert.Contains("after", log.ValuesAfter);
        Assert.Contains("own item", log.ValuesAfter);
        Assert.DoesNotContain("foreign secret", log.ValuesAfter);
    }

    [Fact]
    public async Task ProjectsAndAssignments_AreLoggedForOwnerWithoutNavigations()
    {
        await using var db = NewContext(Guid.NewGuid().ToString(), new StubCurrentUser(Guid.NewGuid(), true));
        var project = new Project(Owner, "Trip");
        var accrual = new Accrual(Owner, 10m, DateTimeOffset.UtcNow, AccrualType.Expense);
        var unitOfWork = new UnitOfWork(db);
        db.Projects.Add(project);
        db.Accruals.Add(accrual);
        await unitOfWork.SaveChangesAsync();
        accrual.AssignProject(project);
        await unitOfWork.SaveChangesAsync();
        project.Archive();
        await unitOfWork.SaveChangesAsync();
        project.Restore();
        await unitOfWork.SaveChangesAsync();
        accrual.RemoveProject();
        await unitOfWork.SaveChangesAsync();
        db.Projects.Remove(project);
        await unitOfWork.SaveChangesAsync();
        var logs = await db.ChangeLogs.ToListAsync();
        Assert.All(logs, log => Assert.Equal(Owner, log.UserId));
        Assert.Equal(4, logs.Count(l => l.EntityType == "Project"));
        var updates = logs.Where(l => l.EntityType == "Accrual" && l.Action == "Update").ToList();
        Assert.Equal(2, updates.Count);
        Assert.Contains(updates, log => log.ValuesAfter!.Contains(project.Id.ToString())
            && !log.ValuesBefore!.Contains(project.Id.ToString()));
        Assert.Contains(updates, log => log.ValuesBefore!.Contains(project.Id.ToString())
            && !log.ValuesAfter!.Contains(project.Id.ToString()));
        Assert.All(logs, log =>
        {
            Assert.DoesNotContain("xmin", log.ValuesBefore ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("xmin", log.ValuesAfter ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        });
    }

}
