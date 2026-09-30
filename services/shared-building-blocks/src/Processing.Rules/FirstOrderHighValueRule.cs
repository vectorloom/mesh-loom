using System.Globalization;
using Microsoft.Extensions.Options;

namespace Processing.Rules;

/// <summary>
/// docs/architecture.md section 1 (Processing layer, "Business rules"): orders over the
/// high-value threshold (FraudCheck:HighValueThreshold, default 1000) from a first-time customer
/// are flagged for manual review. "Over" is strictly greater: an order of exactly the threshold
/// passes. Hand-rolled rather than NRules -- see docs/architecture.md section 9.
/// </summary>
public sealed class FirstOrderHighValueRule(IOptionsMonitor<FraudCheckOptions> options) : IFraudCheck
{
    public FraudCheckResult Evaluate(FraudCheckInput input)
    {
        var threshold = options.CurrentValue.HighValueThreshold;
        if (!input.IsFirstOrder || input.TotalAmount <= threshold)
        {
            return FraudCheckResult.Pass;
        }

        return new FraudCheckResult(
            RequiresReview: true,
            Reason: string.Create(
                CultureInfo.InvariantCulture,
                $"First order from this customer totals {input.TotalAmount:0.00}, above the {threshold:0.00} high-value review threshold."));
    }
}
