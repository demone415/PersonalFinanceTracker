using System.Globalization;
using FluentValidation;

namespace FinanceTracker.Application.Features.Projects;

public abstract class ProjectRequestValidator<T> : AbstractValidator<T> where T : IProjectFields
{
    protected ProjectRequestValidator()
    {
        RuleFor(x => x.Name).NotEmpty().MaximumLength(150);
        RuleFor(x => x.Description).MaximumLength(1000);
        RuleFor(x => x.Color).MaximumLength(7);
        RuleFor(x => x.Icon).MaximumLength(64);
        RuleFor(x => x.DefaultCurrency).Must(ProjectCurrencyCodes.IsValid).WithMessage("Currency must be a supported ISO 4217 currency code.").When(x => x.DefaultCurrency is not null);
        RuleFor(x => x.DefaultExchangeRate).GreaterThan(0).LessThanOrEqualTo(999999999999.999999m)
            .PrecisionScale(18, 6, false).When(x => x.DefaultExchangeRate.HasValue);
        RuleFor(x => x.EndDate).Must((x, end) => !x.StartDate.HasValue || !end.HasValue || end >= x.StartDate)
            .WithMessage("End date must not precede start date.");
    }
}

public sealed class CreateProjectRequestValidator : ProjectRequestValidator<CreateProjectRequest>;
public sealed class UpdateProjectRequestValidator : ProjectRequestValidator<UpdateProjectRequest>;

internal static class ProjectCurrencyCodes
{
    // Runtime region data identifies currencies actually in use; exclude ISO's
    // special no-currency code even if supplied by a platform region.
    private static readonly HashSet<string> Codes = BuildCodes();

    private static HashSet<string> BuildCodes()
    {
        var codes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var culture in CultureInfo.GetCultures(CultureTypes.SpecificCultures))
        {
            try
            {
                var code = new RegionInfo(culture.Name).ISOCurrencySymbol;
                if (code.Length == 3 && code != "XXX") codes.Add(code);
            }
            catch (ArgumentException) { /* A culture need not identify a region. */ }
        }
        return codes;
    }

    public static bool IsValid(string? code) => code is { Length: 3 } && Codes.Contains(code);
}