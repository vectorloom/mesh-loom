using System.Globalization;
using FluentValidation;
using LegacyErp.Contracts;

namespace LegacyErp.Adapter;

/// <summary>The ERP's field rules (<see cref="OrderRecordFormat"/>), enforced at its boundary, so a
/// mapping that drifts from them is a 400 here rather than a malformed record in the file.</summary>
public class SubmitOrderRecordRequestValidator : AbstractValidator<SubmitOrderRecordRequest>
{
    public SubmitOrderRecordRequestValidator()
    {
        RuleFor(x => x.ORDR_ID).NotEmpty().MaximumLength(OrderRecordFormat.OrderIdMaxLength);
        RuleFor(x => x.CUST_NM).NotEmpty().MaximumLength(OrderRecordFormat.CustomerNameMaxLength);
        RuleFor(x => x.TOT_AMT)
            .GreaterThanOrEqualTo(0)
            .PrecisionScale(OrderRecordFormat.AmountPrecision, OrderRecordFormat.AmountScale, ignoreTrailingZeros: true);
        RuleFor(x => x.ORDR_DT)
            .NotEmpty()
            .Must(date => DateTime.TryParseExact(date, OrderRecordFormat.DateFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _))
            .WithMessage($"ORDR_DT must be a date in the form {OrderRecordFormat.DateFormat}.");
        RuleFor(x => x.STAT_CD).NotEmpty().MaximumLength(OrderRecordFormat.StatusCodeMaxLength);
    }
}
