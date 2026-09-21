namespace Orders.Contracts;

public record OrderResponse(
    Guid OrderId,
    string CustomerId,
    string Status,
    decimal TotalAmount,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderLineItemResponse> Items);

public record OrderLineItemResponse(Guid ProductId, int Quantity, decimal UnitPrice);
