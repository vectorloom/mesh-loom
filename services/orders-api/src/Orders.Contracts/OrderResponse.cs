namespace Orders.Contracts;

/// <param name="Shipping">Null only for orders placed before Milestone 3a. Deliberately no
/// payment token here, masked or otherwise.</param>
public record OrderResponse(
    Guid OrderId,
    string CustomerId,
    string Status,
    decimal TotalAmount,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderLineItemResponse> Items,
    ShippingDetails? Shipping);

public record OrderLineItemResponse(Guid ProductId, int Quantity, decimal UnitPrice);
