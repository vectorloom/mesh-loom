namespace FakePaymentGateway.Contracts;

public record RefundRequest(decimal? Amount = null);

public record RefundResult(Guid RefundId, Guid ChargeId, decimal Amount, ChargeStatus Status);

/// <summary>
/// Result of POST /v1/charges/by-order/{orderId}/refund (Milestone 4b): every charge of the order
/// that is now refunded, or <paramref name="Voided"/> when the order had never been charged and a
/// tombstone was recorded instead.
/// </summary>
public record OrderRefundResult(Guid OrderId, bool Voided, IReadOnlyList<Guid> RefundedChargeIds);
