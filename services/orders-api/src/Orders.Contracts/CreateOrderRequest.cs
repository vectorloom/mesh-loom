namespace Orders.Contracts;

public record CreateOrderRequest(string CustomerId, IReadOnlyList<CreateOrderLineItemRequest> Items);

public record CreateOrderLineItemRequest(Guid ProductId, int Quantity, decimal UnitPrice);
