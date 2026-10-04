namespace Orders.Contracts;

/// <summary>
/// Body of PUT /v1/internal/orders/{id}/status, called by the fulfillment saga (not partners) as
/// each fulfillment step completes or fails.
/// </summary>
/// <param name="Status">An OrderStatus name, e.g. "InventoryReserved".</param>
/// <param name="Reason">Optional context for the change (e.g. a decline reason), logged only. May
/// hold internal detail, so it never reaches a customer.</param>
/// <param name="TrackingNumber">Added in Milestone 5 (additive). The carrier's tracking number,
/// accepted only with Status "Shipped", and persisted on the order.</param>
/// <param name="StatusReasonCode">Added in Milestone 5 (additive). One of
/// <see cref="OrderStatusReasonCodes"/>: why the order failed or was compensated, in a form
/// Orders.Api turns into customer-safe text (<see cref="OrderResponse.StatusReason"/>).</param>
public record UpdateOrderStatusRequest(
    string Status,
    string? Reason,
    string? TrackingNumber = null,
    string? StatusReasonCode = null);
