namespace Integration.EventBus.Commands;

/// <summary>
/// Tells the inventory worker to reserve stock for an order. Sent by the Order Fulfillment saga
/// (Milestone 4) to the named queue "inventory-queue". The worker answers on fulfillment-replies
/// with <see cref="Replies.InventoryReserved"/> or <see cref="Replies.InventoryReservationFailed"/>.
/// The sender sets CorrelationId = OrderId and <see cref="CommandId"/> =
/// <see cref="CommandIds.For{TCommand}"/>. Additive-only versioning, like events.
/// </summary>
public sealed record ReserveInventory(
    Guid CommandId,
    Guid OrderId,
    IReadOnlyList<ReserveInventoryLine> Lines) : IIntegrationCommand
{
    public const string QueueName = "inventory-queue";
}

public sealed record ReserveInventoryLine(Guid ProductId, int Quantity);
