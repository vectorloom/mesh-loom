namespace Processing.Rules;

/// <summary>
/// What a fraud check needs to know about an order, as a plain record the caller maps to.
/// This is a shared project, so it must not reference any service's Domain (e.g. Orders.Domain,
/// which is private to Orders.Api).
/// </summary>
public sealed record FraudCheckInput(decimal TotalAmount, bool IsFirstOrder);

/// <param name="Reason">Why the order needs review; null when it doesn't.</param>
public sealed record FraudCheckResult(bool RequiresReview, string? Reason)
{
    public static readonly FraudCheckResult Pass = new(false, null);
}

/// <summary>A business rule that can flag an order for manual review before fulfillment.</summary>
public interface IFraudCheck
{
    FraudCheckResult Evaluate(FraudCheckInput input);
}

public sealed class FraudCheckOptions
{
    public const string SectionName = "FraudCheck";

    /// <summary>A first order must be strictly greater than this to be flagged.</summary>
    public decimal HighValueThreshold { get; set; } = 1000m;
}
