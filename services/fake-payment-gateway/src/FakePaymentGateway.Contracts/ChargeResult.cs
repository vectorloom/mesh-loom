namespace FakePaymentGateway.Contracts;

public enum ChargeStatus
{
    Approved,
    Declined,
    Refunded,

    /// <summary>
    /// Added in Milestone 4b (additive). A tombstone: the order was refunded-by-order before it was
    /// ever charged, so any later charge for it is refused with this status instead of charging.
    /// </summary>
    Voided,
}

public record ChargeResult(
    Guid ChargeId,
    Guid OrderId,
    ChargeStatus Status,
    decimal Amount,
    string MaskedCardToken,
    string? DeclineReason);
