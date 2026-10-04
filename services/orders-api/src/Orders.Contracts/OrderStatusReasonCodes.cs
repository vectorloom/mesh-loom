namespace Orders.Contracts;

/// <summary>
/// Milestone 5: the closed set of reasons an order can end Failed or Compensated, as codes. The
/// saga (and the review endpoint) send a code, never free text, and Orders.Api alone turns it into
/// the customer-safe <see cref="OrderResponse.StatusReason"/>. A code outside this set is a 400.
/// Additive only: a new reason is a new constant.
/// </summary>
public static class OrderStatusReasonCodes
{
    public const string InsufficientStock = nameof(InsufficientStock);
    public const string PaymentDeclined = nameof(PaymentDeclined);
    public const string ShippingUnavailable = nameof(ShippingUnavailable);
    public const string TimedOut = nameof(TimedOut);
    public const string ProcessingError = nameof(ProcessingError);
    public const string ReviewRejected = nameof(ReviewRejected);

    public static readonly IReadOnlyList<string> All =
        [InsufficientStock, PaymentDeclined, ShippingUnavailable, TimedOut, ProcessingError, ReviewRejected];
}
