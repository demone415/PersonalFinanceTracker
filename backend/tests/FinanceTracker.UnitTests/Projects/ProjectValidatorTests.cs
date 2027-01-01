using FinanceTracker.Application.Features.Projects;
using Xunit;

namespace FinanceTracker.UnitTests.Projects;

public sealed class ProjectValidatorTests
{
    private static CreateProjectRequest Request(string name = "Trip", string? currency = null, decimal? rate = null,
        DateTimeOffset? start = null, DateTimeOffset? end = null) => new(name, null, null, null, start, end, currency, rate, null);

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_RejectsEmptyName(string name) => Assert.False(new CreateProjectRequestValidator().Validate(Request(name)).IsValid);

    [Fact]
    public void Create_ValidatesBoundsAndHints()
    {
        var validator = new CreateProjectRequestValidator();
        Assert.False(validator.Validate(Request(new string('x', 151))).IsValid);
        Assert.False(validator.Validate(Request(currency: "12$")).IsValid);
        Assert.False(validator.Validate(Request(rate: 0)).IsValid);
        Assert.False(validator.Validate(Request(start: DateTimeOffset.UtcNow, end: DateTimeOffset.UtcNow.AddDays(-1))).IsValid);
        Assert.True(validator.Validate(Request(currency: "jpy", rate: 0.6m)).IsValid);
        Assert.True(validator.Validate(Request()).IsValid);
    }

    [Fact]
    public void Update_AllowsClearingHintsAndRejectsInvalidRate()
    {
        var validator = new UpdateProjectRequestValidator();
        Assert.True(validator.Validate(new UpdateProjectRequest("Trip", null, null, null, null, null, null, null)).IsValid);
        Assert.False(validator.Validate(new UpdateProjectRequest("Trip", null, null, null, null, null, "RUB", -1)).IsValid);
    }
    [Theory]
    [InlineData("RUB")]
    [InlineData("USD")]
    [InlineData("EUR")]
    [InlineData("GBP")]
    [InlineData("CNY")]
    [InlineData("KZT")]
    [InlineData("TRY")]
    [InlineData("GEL")]
    [InlineData("AMD")]
    [InlineData("AED")]
    [InlineData("JPY")]
    [InlineData("jpy")]
    public void Currency_AcceptsCurrenciesUsedByApplication(string code) =>
        Assert.True(new CreateProjectRequestValidator().Validate(Request(currency: code)).IsValid);

    [Theory]
    [InlineData("ZZZ")]
    [InlineData("XXX")]
    [InlineData("USD\n")]
    [InlineData("US")]
    [InlineData("")]
    public void Currency_RejectsUnsupportedOrMalformedCodes(string code) =>
        Assert.False(new CreateProjectRequestValidator().Validate(Request(currency: code)).IsValid);}
