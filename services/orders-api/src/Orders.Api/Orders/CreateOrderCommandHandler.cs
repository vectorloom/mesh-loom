using Integration.EventBus.Events;
using MediatR;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;

namespace Orders.Api.Orders;

public class CreateOrderCommandHandler(
    OrdersDbContext db,
    Integration.EventBus.IIntegrationEventBus eventBus,
    ILogger<CreateOrderCommandHandler> logger)
    : IRequestHandler<CreateOrderCommand, OrderResponse>
{
    public async Task<OrderResponse> Handle(CreateOrderCommand command, CancellationToken cancellationToken)
    {
        var request = command.Request;

        var order = new Order
        {
            Id = Guid.NewGuid(),
            CustomerId = request.CustomerId,
            Status = OrderStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
            PaymentMethodToken = request.PaymentMethodToken,
            RecipientName = request.Shipping.RecipientName,
            ShippingAddress = request.Shipping.Address,
            Lines = request.Items.Select(item => new OrderLineItem
            {
                Id = Guid.NewGuid(),
                ProductId = item.ProductId,
                Quantity = item.Quantity,
                UnitPrice = item.UnitPrice,
            }).ToList(),
        };
        order.TotalAmount = order.Lines.Sum(line => line.Quantity * line.UnitPrice);

        db.Orders.Add(order);

        var orderPlaced = new OrderPlaced(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            order.Id,
            order.CustomerId,
            order.TotalAmount,
            order.Lines.Select(line => new OrderPlacedLineItem(line.ProductId, line.Quantity, line.UnitPrice)).ToList(),
            order.PaymentMethodToken,
            order.RecipientName,
            order.ShippingAddress);

        // Enqueues into both outboxes (MassTransit's for Service Bus, EventGridOutboxMessages for
        // Event Grid) without touching the network -- the single SaveChangesAsync below commits
        // the Order row and both outbox rows in one transaction. See docs/coding-standards.md,
        // "Transactional outbox, not a bare dual write".
        await eventBus.PublishAsync(orderPlaced, cancellationToken);

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            "Order {OrderId} placed for customer {CustomerId}: {TotalAmount}, payment method {MaskedPaymentMethodToken}.",
            order.Id,
            order.CustomerId,
            order.TotalAmount,
            PaymentMethodTokenMasking.Mask(order.PaymentMethodToken));

        return OrderMapping.ToResponse(order);
    }
}
