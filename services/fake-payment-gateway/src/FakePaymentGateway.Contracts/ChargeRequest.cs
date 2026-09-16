namespace FakePaymentGateway.Contracts;

public record ChargeRequest(Guid OrderId, decimal Amount, string CardToken);
