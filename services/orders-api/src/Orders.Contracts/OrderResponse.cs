namespace Orders.Contracts;

/// <param name="Shipping">Null only for orders placed before Milestone 3a. Deliberately no
/// payment token here, masked or otherwise.</param>
/// <param name="TrackingNumber">Added in Milestone 5 (additive): the carrier's tracking number,
/// once the order has shipped.</param>
/// <param name="StatusReason">Added in Milestone 5 (additive): a short, customer-safe explanation
/// of a Failed or Compensated order (e.g. "Your payment was declined."), from a closed set of
/// texts Orders.Api owns. Never internal detail or exception text.</param>
public record OrderResponse(
    Guid OrderId,
    string CustomerId,
    string Status,
    decimal TotalAmount,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderLineItemResponse> Items,
    ShippingDetails? Shipping,
    string? TrackingNumber = null,
    string? StatusReason = null);

public record OrderLineItemResponse(Guid ProductId, int Quantity, decimal UnitPrice);

/// <summary>Milestone 5: one page of GET /v1/orders?customerId= (newest first).</summary>
public record OrderListResponse(IReadOnlyList<OrderResponse> Items, int Skip, int Take, int TotalCount);
