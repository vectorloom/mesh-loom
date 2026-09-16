using FluentValidation;
using LegacyErp.Contracts;

namespace LegacyErp.Adapter;

public class SubmitOrderRecordRequestValidator : AbstractValidator<SubmitOrderRecordRequest>
{
    public SubmitOrderRecordRequestValidator()
    {
        RuleFor(x => x.ORDR_ID).NotEmpty();
        RuleFor(x => x.CUST_NM).NotEmpty();
        RuleFor(x => x.TOT_AMT).GreaterThanOrEqualTo(0);
        RuleFor(x => x.ORDR_DT).NotEmpty();
        RuleFor(x => x.STAT_CD).NotEmpty();
    }
}
