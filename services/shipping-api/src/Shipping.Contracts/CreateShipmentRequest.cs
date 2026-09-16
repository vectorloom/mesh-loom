namespace Shipping.Contracts;

public record CreateShipmentRequest(Guid OrderId, string RecipientName, string Address);
