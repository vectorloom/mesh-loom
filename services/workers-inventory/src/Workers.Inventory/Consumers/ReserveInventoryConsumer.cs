using BuildingBlocks.Messaging.Workers;
using Integration.EventBus.Commands;
using Integration.EventBus.Replies;
using Inventory.Contracts;
using MassTransit;
using Workers.Inventory.Clients;

namespace Workers.Inventory.Consumers;

/// <summary>
/// The saga's reserve step (Milestone 4): reserve stock in Inventory.Api and answer on
/// fulfillment-replies. A pure task executor: it doesn't touch the order's status (the saga owns
/// it) and doesn't start the next step.
/// <para>
/// Insufficient stock is a business outcome, so it is an <see cref="InventoryReservationFailed"/>
/// reply, not an exception; only technical failures go through the retries, delayed redelivery
/// and the dead-letter queue. The reservation is idempotent by OrderId, so a redelivery replays
/// the first outcome and sends the same reply again (the saga ignores a reply it no longer waits
/// for). The reply goes through the endpoint's in-memory outbox, so it only leaves if this method
/// completes.
/// </para>
/// </summary>
public sealed class ReserveInventoryConsumer(
    InventoryApiClient inventoryApi,
    ILogger<ReserveInventoryConsumer> logger) : IConsumer<ReserveInventory>
{
    public async Task Consume(ConsumeContext<ReserveInventory> context)
    {
        var command = context.Message;

        using var scope = logger.BeginScope(new Dictionary<string, object?>
        {
            ["OrderId"] = command.OrderId,
            ["CorrelationId"] = context.CorrelationId,
        });

        var reservation = await inventoryApi.ReserveAsync(
            new ReserveStockRequest(
                command.OrderId,
                command.Lines.Select(line => new ReservationLineRequest(line.ProductId, line.Quantity)).ToList()),
            context.CancellationToken);

        switch (reservation.Outcome)
        {
            case ReservationOutcome.Reserved:
                await context.SendFulfillmentReply(new InventoryReserved(command.OrderId, command.CommandId, reservation.ReservationId));
                logger.LogInformation(
                    "Reserved stock for order {OrderId} (reservation {ReservationId}); replied InventoryReserved.",
                    command.OrderId,
                    reservation.ReservationId);
                break;

            case ReservationOutcome.InsufficientStock:
                await context.SendFulfillmentReply(new InventoryReservationFailed(command.OrderId, command.CommandId, reservation.Message));
                logger.LogWarning(
                    "Could not reserve stock for order {OrderId} ({Reason}); replied InventoryReservationFailed.",
                    command.OrderId,
                    reservation.Message);
                break;

            case ReservationOutcome.AlreadyCancelled or ReservationOutcome.Released:
                // The order was already compensated: this reserve arrived after its release (or
                // after a release that left a tombstone), so Inventory.Api refused it rather than
                // hold stock for a dead order (Milestone 4b).
                await context.SendFulfillmentReply(new InventoryReservationFailed(
                    command.OrderId,
                    command.CommandId,
                    FulfillmentReplies.AlreadyCompensated));
                logger.LogWarning(
                    "Reservation request for order {OrderId} refused: the order was already compensated (reservation {ReservationId}); replied InventoryReservationFailed ({Reason}).",
                    command.OrderId,
                    reservation.ReservationId,
                    FulfillmentReplies.AlreadyCompensated);
                break;

            default:
                throw new NonTransientDownstreamException(
                    $"Inventory.Api returned unexpected reservation outcome {reservation.Outcome}.");
        }
    }
}
