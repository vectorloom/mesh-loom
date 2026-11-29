using BuildingBlocks.Observability;
using Integration.EventBus.Events;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Orders.Api.Pricing;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;
using Processing.Rules;

namespace Orders.Api.Orders;

public class CreateOrderCommandHandler(
    OrdersDbContext db,
    Integration.EventBus.IIntegrationEventBus eventBus,
    IFraudCheck fraudCheck,
    InventoryApiClient inventory,
    ILogger<CreateOrderCommandHandler> logger)
    : IRequestHandler<CreateOrderCommand, OrderResponse>
{
    private static readonly EventId OrderFlaggedForReview = new(3001, nameof(OrderFlaggedForReview));

    public async Task<OrderResponse> Handle(CreateOrderCommand command, CancellationToken cancellationToken)
    {
        var request = command.Request;

        // Milestone 6b: priced from Inventory.Api before anything else, so nothing is written and
        // no outbox row is created for an order that is refused: an unknown product is a 422, a
        // price that isn't the current one a 409 (OrderPricing has the comparison rule), and an
        // unreachable Inventory.Api a 503, after the client's retries. Never priced from the
        // caller's numbers. The fraud rule and the saga see Inventory.Api's prices and total.
        var products = await inventory.GetProductsAsync(request.Items.Select(i => i.ProductId).Distinct().ToList(), cancellationToken);
        var currentPrices = OrderPricing.CurrentPrices(request.Items, products);

        // Checked before this order is added, so it can't count itself. Not serialized: two
        // concurrent first orders from the same customer can both see "no previous order" and
        // both count as first. Acceptable for this rule -- the worst case is an extra manual
        // review, never a skipped one.
        var isFirstOrder = !await db.Orders.AnyAsync(o => o.CustomerId == request.CustomerId, cancellationToken);

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerId = request.CustomerId,
            CreatedByClientId = command.CreatedByClientId,
            Status = OrderStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            PaymentMethodToken = request.PaymentMethodToken,
            RecipientName = request.Shipping.RecipientName,
            ShippingAddress = request.Shipping.Address,
            Lines = request.Items.Select((item, index) => new OrderLineItem
            {
                Id = Guid.NewGuid(),
                ProductId = item.ProductId,
                Quantity = item.Quantity,
                UnitPrice = currentPrices[index],
            }).ToList(),
        };
        order.TotalAmount = order.Lines.Sum(line => line.Quantity * line.UnitPrice);

        // From here the order has its id: on the request span (order.id) and on every log line.
        using var orderScope = logger.BeginOrderScope(order.Id);

        var fraudCheckResult = fraudCheck.Evaluate(order.ToFraudCheckInput(isFirstOrder));
        if (fraudCheckResult.RequiresReview)
        {
            // Pending -> PendingReview is an allowed edge, so the order is inserted as
            // PendingReview and doesn't start fulfillment (see RequiresReview on OrderPlaced
            // below) until a reviewer approves it (ReviewOrderCommandHandler, Milestone 4).
            order.TransitionTo(OrderStatus.PendingReview);
            logger.LogWarning(
                OrderFlaggedForReview,
                "OrderFlaggedForReview: order {OrderId} for customer {CustomerId} ({TotalAmount}) held as PendingReview. Reason: {Reason}",
                order.Id,
                order.CustomerId,
                order.TotalAmount,
                fraudCheckResult.Reason);
        }

        db.Orders.Add(order);

        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            order.Id,
            order.CustomerId,
            order.TotalAmount,
            order.Lines.Select(line => new OrderPlacedLineItem(line.ProductId, line.Quantity, line.UnitPrice)).ToList(),
            // Not the token (Milestone 4b): it stays in OrdersDb, and Workers.Payment fetches it
            // just in time, so it's in no message, outbox row or saga history.
            PaymentMethodToken: null,
            order.RecipientName,
            order.ShippingAddress,
            RequiresReview: fraudCheckResult.RequiresReview);

        // Enqueues into both outboxes (MassTransit's for Service Bus, EventGridOutboxMessages for
        // Event Grid) without touching the network -- the single SaveChangesAsync below commits
        // the Order row and both outbox rows in one transaction. See docs/coding-standards.md,
        // "Transactional outbox, not a bare dual write". A flagged order routes to no Service Bus
        // queue, so only the Event Grid row is written for it.
        await eventBus.PublishAsync(orderPlaced, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);
        BusinessMetrics.OrderPlaced(fraudCheckResult.RequiresReview);

        logger.LogInformation(
            "Order {OrderId} placed for customer {CustomerId}: {TotalAmount}, status {Status}, payment method {MaskedPaymentMethodToken}.",
            order.Id,
            order.CustomerId,
            order.TotalAmount,
            order.Status,
            PaymentMethodTokenMasking.Mask(order.PaymentMethodToken));

        return OrderMapping.ToResponse(order);
    }
}
