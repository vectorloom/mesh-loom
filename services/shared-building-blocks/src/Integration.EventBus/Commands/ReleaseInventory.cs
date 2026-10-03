namespace Integration.EventBus.Commands;

/// <summary>
/// Compensation: release whatever stock is reserved for an order. Keyed by OrderId alone, so the
/// saga never needs the reservation's id, and releasing a reservation that never existed (or was
/// already released, or never held stock) is a successful no-op. Sent to "inventory-queue"; the
/// worker answers with <see cref="Replies.InventoryReleased"/>.
/// </summary>
public sealed record ReleaseInventory(Guid CommandId, Guid OrderId) : IIntegrationCommand
{
    public const string QueueName = ReserveInventory.QueueName;
}
