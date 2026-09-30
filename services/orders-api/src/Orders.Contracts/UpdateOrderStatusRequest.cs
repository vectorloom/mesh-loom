namespace Orders.Contracts;

/// <summary>
/// Body of PUT /v1/internal/orders/{id}/status, called by the Processing-layer workers (not
/// partners) as each fulfillment step completes or fails.
/// </summary>
/// <param name="Status">An OrderStatus name, e.g. "InventoryReserved".</param>
/// <param name="Reason">Optional context for the change (e.g. a decline reason), logged only.</param>
public record UpdateOrderStatusRequest(string Status, string? Reason);
