namespace FakePaymentGateway.Contracts;

public record RefundRequest(decimal? Amount = null);

public record RefundResult(Guid RefundId, Guid ChargeId, decimal Amount, ChargeStatus Status);
