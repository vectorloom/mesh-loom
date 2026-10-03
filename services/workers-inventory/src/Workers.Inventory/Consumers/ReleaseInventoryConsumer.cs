using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using Inventory.Contracts;
using MassTransit;
using Workers.Inventory.Clients;

namespace Workers.Inventory.Consumers;

/// <summary>
/// The saga's inventory compensation (Milestone 4): release whatever stock is reserved for the
/// order and answer <see cref="InventoryReleased"/> on fulfillment-replies.
/// <para>
/// Keyed by OrderId: the reservation is found with GET /v1/reservations?orderId=, never by
/// re-POSTing a reservation (that would reserve stock for an order that never had any). An order
/// with no reservation, an already released one, or one that was short of stock is a successful
/// no-op reply, so the command is safe to repeat and safe to send when the saga doesn't know
/// whether the reserve step ever ran.
/// </para>
/// </summary>
public sealed class ReleaseInventoryConsumer(
    InventoryApiClient inventoryApi,
    ILogger<ReleaseInventoryConsumer> logger) : IConsumer<ReleaseInventory>
{
    public async Task Consume(ConsumeContext<ReleaseInventory> context)
    {
        var command = context.Message;
        var cancellationToken = context.CancellationToken;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var reservation = await inventoryApi.FindByOrderAsync(command.OrderId, cancellationToken);
        if (reservation is null)
        {
            await context.SendFulfillmentReply(new InventoryReleased(command.OrderId, command.CommandId, ReservationId: null, StockReturned: false));
            logger.LogInformation("Order {OrderId} has no reservation; nothing to release. Replied InventoryReleased.", command.OrderId);
            return;
        }

        if (reservation.Outcome == ReservationOutcome.Reserved)
        {
            reservation = await inventoryApi.ReleaseAsync(reservation.ReservationId, cancellationToken);
        }

        var stockReturned = reservation.Outcome == ReservationOutcome.Released;
        await context.SendFulfillmentReply(new InventoryReleased(command.OrderId, command.CommandId, reservation.ReservationId, stockReturned));
        logger.LogInformation(
            "Released reservation {ReservationId} for order {OrderId} (stock returned: {StockReturned}); replied InventoryReleased.",
            reservation.ReservationId,
            command.OrderId,
            stockReturned);
    }
}
