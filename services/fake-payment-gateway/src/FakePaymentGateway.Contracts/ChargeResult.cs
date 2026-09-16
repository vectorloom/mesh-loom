namespace FakePaymentGateway.Contracts;

public enum ChargeStatus
{
    Approved,
    Declined,
    Refunded,
}

public record ChargeResult(
    Guid ChargeId,
    Guid OrderId,
    ChargeStatus Status,
    decimal Amount,
    string MaskedCardToken,
    string? DeclineReason);
