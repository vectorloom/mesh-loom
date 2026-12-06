using FluentValidation;
using Integration.EventBus.Events;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;

namespace Orders.Api.Orders;

public enum ReviewDecision
{
    Approve,
    Reject,
}

/// <summary>Returns null when the order doesn't exist (the endpoint maps that to 404).</summary>
public record ReviewOrderCommand(Guid OrderId, ReviewDecision Decision, string? Reason) : IRequest<OrderResponse?>;

public class ReviewOrderCommandValidator : AbstractValidator<ReviewOrderCommand>
{
    public ReviewOrderCommandValidator()
    {
        RuleFor(c => c.Reason).MaximumLength(UpdateOrderStatusCommandValidator.ReasonMaxLength);
    }
}

/// <summary>
/// Releases an order the fraud check held for manual review (Milestone 4; deferred from
/// Milestone 3b, docs/architecture.md section 9).
/// <list type="bullet">
/// <item><b>Approve</b>: PendingReview → Pending, and publishes <see cref="OrderPlaced"/> with
/// RequiresReview = false through both outboxes in the same SaveChangesAsync, so the Service Bus
/// leg routes it to order-placed-trigger and the Order Fulfillment saga starts, and the Event Grid
/// leg notifies the customer that the order was received. Approving an order that is already
/// Pending is a no-op that publishes nothing (it was already approved).</item>
/// <item><b>Reject</b>: PendingReview → Failed. Rejecting an order that is already Failed is a
/// no-op.</item>
/// </list>
/// Anything else (an order that never needed review, or one already being fulfilled) is an
/// InvalidOrderStatusTransitionException, 422. Two reviewers racing: the second save hits the
/// RowVersion check (409), and its outbox rows roll back with it.
/// </summary>
public class ReviewOrderCommandHandler(
    OrdersDbContext db,
    Integration.EventBus.IIntegrationEventBus eventBus,
    ILogger<ReviewOrderCommandHandler> logger)
    : IRequestHandler<ReviewOrderCommand, OrderResponse?>
{
    private static readonly EventId OrderReviewed = new(3002, nameof(OrderReviewed));

    public async Task<OrderResponse?> Handle(ReviewOrderCommand command, CancellationToken cancellationToken)
    {
        var order = await db.Orders
            .Include(o => o.Lines)
            .SingleOrDefaultAsync(o => o.Id == command.OrderId, cancellationToken);
        if (order is null)
        {
            return null;
        }

        var (next, alreadyDone) = command.Decision == ReviewDecision.Approve
            ? (OrderStatus.Pending, OrderStatus.Pending)
            : (OrderStatus.Failed, OrderStatus.Failed);

        if (order.Status == alreadyDone)
        {
            logger.LogInformation(
                "Order {OrderId} is already {Status}; {Decision} treated as an idempotent no-op.",
                order.Id, order.Status, command.Decision);
            return OrderMapping.ToResponse(order);
        }

        if (order.Status != OrderStatus.PendingReview)
        {
            throw new InvalidOrderStatusTransitionException(order.Id, order.Status, next);
        }

        order.TransitionTo(next, command.Decision == ReviewDecision.Reject ? OrderStatusReasonCodes.ReviewRejected : null);

        if (command.Decision == ReviewDecision.Approve)
        {
            await eventBus.PublishAsync(
                new OrderPlaced(
                    Guid.NewGuid(),
                    DateTimeOffset.UtcNow,
                    order.Id,
                    order.CustomerId,
                    order.TotalAmount,
                    order.Lines.Select(line => new OrderPlacedLineItem(line.ProductId, line.Quantity, line.UnitPrice)).ToList(),
                    PaymentMethodToken: null, // fetched just in time by Workers.Payment (Milestone 4b)
                    order.RecipientName,
                    order.ShippingAddress,
                    RequiresReview: false,
                    // The order's own date, not the approval's (Milestone 7b: the ERP record's
                    // order date comes from here).
                    OrderedAtUtc: order.CreatedAt),
                cancellationToken);
        }

        await db.SaveChangesAsync(cancellationToken);

        logger.LogInformation(
            OrderReviewed,
            "OrderReviewed: order {OrderId} {Decision} in review, now {Status}. Reason: {Reason}",
            order.Id,
            command.Decision == ReviewDecision.Approve ? "approved" : "rejected",
            order.Status,
            command.Reason);

        return OrderMapping.ToResponse(order);
    }
}
