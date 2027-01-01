using ClosedXML.Excel;
using FinanceTracker.Application.Common.Interfaces;
using FinanceTracker.Application.Features.Import;
using FinanceTracker.Domain.Entities;
using FinanceTracker.Domain.Enums;
using FinanceTracker.Infrastructure.Persistence;
using FinanceTracker.Infrastructure.Persistence.Import;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace FinanceTracker.UnitTests.Import;

public class FnsImportInvalidTotalTests
{
    private sealed record User(Guid? UserId, bool IsAdmin) : ICurrentUserService;

    private static byte[] Workbook(string total)
    {
        using var wb = new XLWorkbook();
        var sheet = wb.AddWorksheet("Receipts");
        string[] headers = ["Дата и время чека", "Итого по чеку", "ИНН продавца", "Номер чека", "Товар", "Цена", "Количество", "Сумма по товару"];
        string[] row = ["01.04.2026 10:00", total, "Магазин 7700000001", "123", "Товар", "100", "1", "100"];
        for (var i = 0; i < headers.Length; i++)
        {
            sheet.Cell(1, i + 1).Value = headers[i];
            sheet.Cell(2, i + 1).Value = row[i];
        }
        using var stream = new MemoryStream();
        wb.SaveAs(stream);
        return stream.ToArray();
    }

    [Fact]
    public async Task CorrectedWorkbook_CanImportPreviouslyRejectedReceipt()
    {
        var owner = Guid.NewGuid();
        var options = new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options;
        await using var db = new AppDbContext(options, new User(null, true));
        var file = Workbook("ошибка");
        var storage = new Mock<IFileStorage>();
        storage.Setup(s => s.OpenReadAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new MemoryStream(file));
        storage.Setup(s => s.UploadAsync(It.IsAny<string>(), It.IsAny<Stream>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);
        var processor = new AccrualImportProcessor(db, new UnitOfWork(db), new ClosedXmlFnsReceiptParser(),
            storage.Object, Mock.Of<IDashboardCache>(), TimeProvider.System, NullLogger<AccrualImportProcessor>.Instance);
        var first = new BackgroundTask(owner, BackgroundTaskType.ImportFns);
        db.BackgroundTasks.Add(first);
        await db.SaveChangesAsync();

        var rejected = await processor.ProcessAsync(first.Id, "source");
        Assert.Equal(AccrualImportOutcome.Completed, rejected.Status);
        Assert.Equal(1, rejected.Summary!.RowsFailed);
        Assert.Empty(db.Receipts.IgnoreQueryFilters());
        Assert.Empty(db.Accruals.IgnoreQueryFilters());

        file = Workbook("100");
        var second = new BackgroundTask(owner, BackgroundTaskType.ImportFns);
        db.BackgroundTasks.Add(second);
        await db.SaveChangesAsync();
        var imported = await processor.ProcessAsync(second.Id, "source");
        Assert.Equal(AccrualImportOutcome.Completed, imported.Status);
        Assert.Equal(1, imported.Summary!.ReceiptsImported);
        Assert.Equal(0, imported.Summary.ReceiptsSkippedDuplicate);
        Assert.Equal(100m, Assert.Single(db.Accruals.IgnoreQueryFilters()).Amount);
        Assert.Equal(10000, Assert.Single(db.Receipts.IgnoreQueryFilters()).AmountInKopecks);
    }
}
