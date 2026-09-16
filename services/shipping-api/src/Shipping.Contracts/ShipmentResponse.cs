namespace Shipping.Contracts;

public record ShipmentResponse(
    Guid Id,
    Guid OrderId,
    string RecipientName,
    string Address,
    string Status,
    DateTimeOffset CreatedAt);
