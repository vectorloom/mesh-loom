using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using Inventory.Contracts;
using MassTransit;
using Workers.Inventory.Clients;

namespace Workers.Inventory.Consumers;

/// <summary>
/// The saga's inventory compensation: release whatever stock is reserved for the order and answer
/// <see cref="InventoryReleased"/> on fulfillment-replies.
/// <para>
/// Keyed by OrderId, in one call (POST /v1/reservations/by-order/{orderId}/release, Milestone 4b).
/// An order with no reservation gets a Cancelled tombstone, so a ReserveInventory that arrives
/// later (stuck, redelivered or resubmitted from the DLQ) is refused instead of holding stock for
/// a compensated order. Never re-POSTs a reservation to learn its id. Safe to repeat, and safe to
/// send when the saga doesn't know whether the reserve step ever ran.
/// </para>
/// </summary>
public sealed class ReleaseInventoryConsumer(
    InventoryApiClient inventoryApi,
    ILogger<ReleaseInventoryConsumer> logger) : IConsumer<ReleaseInventory>
{
    public async Task Consume(ConsumeContext<ReleaseInventory> context)
    {
        var command = context.Message;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var reservation = await inventoryApi.ReleaseByOrderAsync(command.OrderId, context.CancellationToken);
        var tombstone = reservation.Outcome == ReservationOutcome.AlreadyCancelled;
        var stockReturned = reservation.Outcome == ReservationOutcome.Released;

        await context.SendFulfillmentReply(new InventoryReleased(
            command.OrderId,
            command.CommandId,
            tombstone ? null : reservation.ReservationId,
            stockReturned));

        if (tombstone)
        {
            logger.LogInformation(
                "Order {OrderId} had no reservation; recorded a cancellation tombstone ({ReservationId}). Replied InventoryReleased.",
                command.OrderId,
                reservation.ReservationId);
        }
        else
        {
            logger.LogInformation(
                "Released reservation {ReservationId} for order {OrderId} (stock returned: {StockReturned}); replied InventoryReleased.",
                reservation.ReservationId,
                command.OrderId,
                stockReturned);
        }
    }
}
