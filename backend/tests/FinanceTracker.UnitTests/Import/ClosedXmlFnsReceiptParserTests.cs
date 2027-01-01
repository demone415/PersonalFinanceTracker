using ClosedXML.Excel;
using FinanceTracker.Application.Features.Import;
using FinanceTracker.Infrastructure.Persistence.Import;

namespace FinanceTracker.UnitTests.Import;

/// <summary>
/// The FNS «Налоги ФЛ» Excel parser (Story 6.1): grouping the flat one-row-per-item
/// sheet into receipts by «Номер чека», splitting the seller INN out of the
/// organisation cell, locating columns by header (order-independent), and parsing
/// dates/decimals. Driven against real workbooks built in-memory with ClosedXML.
/// </summary>
public class ClosedXmlFnsReceiptParserTests
{
    private static readonly string[] Headers =
    [
        "Дата и время чека", "Итого по чеку", "ИНН продавца", "Место расчета",
        "Номер чека", "Описание", "Категория", "Товар", "Цена", "Количество", "Сумма по товару",
    ];

    private static Stream BuildWorkbook(params string[][] rows)
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Receipts");
        for (var c = 0; c < Headers.Length; c++)
            ws.Cell(1, c + 1).Value = Headers[c];
        for (var r = 0; r < rows.Length; r++)
            for (var c = 0; c < rows[r].Length; c++)
                ws.Cell(r + 2, c + 1).Value = rows[r][c];

        var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;
        return ms;
    }

    private static string[] Row(
        string date, string total, string seller, string place, string number,
        string goods, string price, string qty, string sum) =>
        [date, total, seller, place, number, "", "", goods, price, qty, sum];

    [Fact]
    public void GroupsRowsByReceiptNumber_AndParsesItems()
    {
        using var stream = BuildWorkbook(
            Row("25.09.2025 17:18", "369.98", "ИП ИП Иванов 7728029110", "Москва", "49",
                "AGAMA Креветки 400г", "184.99", "2", "369.98"),
            Row("25.09.2025 17:18", "369.98", "ИП ИП Иванов 7728029110", "Москва", "49",
                "Сыр 48% 210г", "169.99", "1", "169.99"),
            Row("29.01.2023 20:49", "24999", "ООО \"ДНС Ритейл\" 2540167061", "ТЦ Водный", "39",
                "Электронная книга ONYX", "24999.00", "1", "24999.00"));

        var receipts = new ClosedXmlFnsReceiptParser().Parse(stream).Receipts;

        Assert.Equal(2, receipts.Count);

        var r49 = receipts.Single(r => r.ExternalNumber == "49");
        Assert.Equal("7728029110", r49.Inn);
        Assert.Equal("ИП ИП Иванов", r49.Organization);
        Assert.Equal(new DateTimeOffset(2025, 9, 25, 17, 18, 0, TimeSpan.Zero), r49.Date);
        Assert.Equal(2, r49.Items.Count);
        Assert.Equal(184.99m, r49.Items[0].Price);
        Assert.Equal(2m, r49.Items[0].Quantity);
        Assert.Equal(369.98m, r49.Total);

        var r39 = receipts.Single(r => r.ExternalNumber == "39");
        Assert.Equal("2540167061", r39.Inn);
        Assert.Equal("ООО \"ДНС Ритейл\"", r39.Organization);
        Assert.Single(r39.Items);
    }

    [Fact]
    public void SameNumber_DifferentSeller_AreSeparateReceipts()
    {
        using var stream = BuildWorkbook(
            Row("01.04.2026 10:00", "100", "Магнит 7700000001", "А", "1", "Хлеб", "100", "1", "100"),
            Row("02.05.2026 11:00", "200", "Пятёрочка 7700000002", "Б", "1", "Молоко", "200", "1", "200"));

        var receipts = new ClosedXmlFnsReceiptParser().Parse(stream).Receipts;

        Assert.Equal(2, receipts.Count);
        Assert.All(receipts, r => Assert.Equal("1", r.ExternalNumber));
        Assert.Equal(["7700000001", "7700000002"], receipts.Select(r => r.Inn).Order());
    }

    [Fact]
    public void UnparseableDateRow_IsSkipped_AndWarned()
    {
        using var stream = BuildWorkbook(
            Row("не дата", "100", "Магнит 7700000001", "А", "1", "Хлеб", "100", "1", "100"),
            Row("02.05.2026 11:00", "200", "Пятёрочка 7700000002", "Б", "2", "Молоко", "200", "1", "200"));

        var result = new ClosedXmlFnsReceiptParser().Parse(stream);

        // The bad-date row is dropped, the good one survives, and the problem is reported.
        Assert.Single(result.Receipts);
        Assert.Equal("2", result.Receipts[0].ExternalNumber);
        Assert.Equal(1, result.RowsFailed);
        Assert.Single(result.Warnings);
        Assert.Contains("дата", result.Warnings[0]);
    }

    [Theory]
    [InlineData("")]
    [InlineData("сто")]
    [InlineData("0")]
    [InlineData("-10")]
    [InlineData("0.001")]
    [InlineData("100000000000000")]
    [InlineData("999999999999999999999999999999999999999")]
    [InlineData("1,234.56")]
    public void InvalidTotal_SkipsWholeReceipt_AndKeepsOtherReceipts(string total)
    {
        using var stream = BuildWorkbook(
            Row("01.04.2026 10:00", "100", "Магнит 7700000001", "А", "1", "Хлеб", "100", "1", "100"),
            Row("01.04.2026 10:00", total, "Магнит 7700000001", "А", "1", "Сыр", "0", "1", "-1"),
            Row("01.04.2026 10:00", "200", "Магнит 7700000001", "А", "2", "Молоко", "0", "1", "-1"));

        var result = new ClosedXmlFnsReceiptParser().Parse(stream);

        Assert.Single(result.Receipts);
        Assert.Equal("2", result.Receipts[0].ExternalNumber);
        Assert.Equal(-1m, result.Receipts[0].Items[0].Sum);
        Assert.Equal(2, result.RowsFailed);
        Assert.Contains(result.Warnings, w => w.Contains("итог чека") && w.Contains("1"));
    }

    [Fact]
    public void ConflictingTotals_SkipReceipt_AndEquivalentFormatsAreAccepted()
    {
        using var stream = BuildWorkbook(
            Row("01.04.2026", "100", "Магнит 7700000001", "А", "1", "A", "0", "1", "0"),
            Row("01.04.2026", "101", "Магнит 7700000001", "А", "1", "B", "0", "1", "0"),
            Row("01.04.2026", "1 234,50", "Магнит 7700000001", "А", "2", "A", "0", "1", "0"),
            Row("01.04.2026", "1234.50", "Магнит 7700000001", "А", "2", "B", "0", "1", "0"));

        var result = new ClosedXmlFnsReceiptParser().Parse(stream);

        Assert.Equal(2, result.RowsFailed);
        Assert.Equal(1234.50m, Assert.Single(result.Receipts).Total);
        Assert.Contains(result.Warnings, w => w.Contains("противоречивый"));
    }

    [Fact]
    public void NumericCells_OutOfRangeAreRejected_AndNormalAmountsAreAccepted()
    {
        using var source = BuildWorkbook(
            Row("01.04.2026", "1", "Магнит 7700000001", "А", "1", "A", "0", "1", "0"),
            Row("01.04.2026", "1", "Магнит 7700000001", "А", "2", "B", "0", "1", "0"));
        using var wb = new XLWorkbook(source);
        wb.Worksheet(1).Cell(2, 2).Value = 1e100;
        wb.Worksheet(1).Cell(3, 2).Value = 123.45;
        using var stream = new MemoryStream();
        wb.SaveAs(stream);
        stream.Position = 0;

        var result = new ClosedXmlFnsReceiptParser().Parse(stream);

        Assert.Equal(1, result.RowsFailed);
        Assert.Equal(123.45m, Assert.Single(result.Receipts).Total);
    }

    [Fact]
    public void ItemRowWithoutReceiptNumber_IsSkipped_AndWarned()
    {
        using var stream = BuildWorkbook(
            Row("01.04.2026 10:00", "100", "Магнит 7700000001", "А", "", "Сиротливый товар", "100", "1", "100"));

        var result = new ClosedXmlFnsReceiptParser().Parse(stream);

        Assert.Empty(result.Receipts);
        Assert.Equal(1, result.RowsFailed);
        Assert.Single(result.Warnings);
    }

    [Fact]
    public void MissingRequiredColumn_Throws()
    {
        using var wb = new XLWorkbook();
        var ws = wb.AddWorksheet("Receipts");
        ws.Cell(1, 1).Value = "Дата и время чека"; // no «Номер чека» / «Товар» / …
        ws.Cell(2, 1).Value = "01.01.2026 00:00";
        var ms = new MemoryStream();
        wb.SaveAs(ms);
        ms.Position = 0;

        Assert.Throws<FnsImportFormatException>(() => new ClosedXmlFnsReceiptParser().Parse(ms));
    }

    [Fact]
    public void NonXlsxStream_ThrowsFormatException()
    {
        using var garbage = new MemoryStream("this is not a workbook"u8.ToArray());
        Assert.Throws<FnsImportFormatException>(() => new ClosedXmlFnsReceiptParser().Parse(garbage));
    }
}
