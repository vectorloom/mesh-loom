using FluentValidation;
using MediatR;
using Microsoft.EntityFrameworkCore;
using Orders.Contracts;
using Orders.Domain;
using Orders.Infrastructure;

namespace Orders.Api.Orders;

/// <summary>Returns null when the order doesn't exist (the endpoint maps that to 404).</summary>
public record UpdateOrderStatusCommand(Guid OrderId, UpdateOrderStatusRequest Request) : IRequest<OrderResponse?>;

public class UpdateOrderStatusCommandValidator : AbstractValidator<UpdateOrderStatusCommand>
{
    public const int ReasonMaxLength = 500;

    public UpdateOrderStatusCommandValidator()
    {
        // Names only: Enum.TryParse alone would also accept numeric strings like "3" or "42".
        RuleFor(c => c.Request.Status)
            .NotEmpty()
            .Must(status => TryParseStatus(status, out _))
            .WithMessage($"Status must be one of: {string.Join(", ", Enum.GetNames<OrderStatus>())}.");

        RuleFor(c => c.Request.Reason).MaximumLength(ReasonMaxLength);

        // Milestone 5: a tracking number belongs to the Shipped update only.
        RuleFor(c => c.Request.TrackingNumber)
            .MaximumLength(TrackingNumberMaxLength)
            .Must((command, trackingNumber) => trackingNumber is null || string.Equals(command.Request.Status, nameof(OrderStatus.Shipped), StringComparison.OrdinalIgnoreCase))
            .WithMessage("TrackingNumber is accepted only with Status Shipped.");

        RuleFor(c => c.Request.StatusReasonCode)
            .Must(code => code is null || OrderStatusReasonCodes.All.Contains(code))
            .WithMessage($"StatusReasonCode must be one of: {string.Join(", ", OrderStatusReasonCodes.All)}.");
    }

    public const int TrackingNumberMaxLength = 64;

    public static bool TryParseStatus(string? value, out OrderStatus status)
    {
        status = default;
        return value is not null
            && Enum.GetNames<OrderStatus>().Contains(value, StringComparer.OrdinalIgnoreCase)
            && Enum.TryParse(value, ignoreCase: true, out status);
    }
}

/// <summary>
/// Applies a worker-reported status change through <see cref="Order.TransitionTo"/>, so the
/// domain's transition table is the single authority. A redelivered message asking for the
/// status the order already has is a no-op (nothing is written, RowVersion is unchanged); an
/// illegal transition surfaces as InvalidOrderStatusTransitionException (422) and a concurrent
/// writer as DbUpdateConcurrencyException (409), both mapped in Program.cs.
/// </summary>
public class UpdateOrderStatusCommandHandler(OrdersDbContext db, ILogger<UpdateOrderStatusCommandHandler> logger)
    : IRequestHandler<UpdateOrderStatusCommand, OrderResponse?>
{
    public async Task<OrderResponse?> Handle(UpdateOrderStatusCommand command, CancellationToken cancellationToken)
    {
        var order = await db.Orders
            .Include(o => o.Lines)
            .SingleOrDefaultAsync(o => o.Id == command.OrderId, cancellationToken);
        if (order is null)
        {
            return null;
        }

        UpdateOrderStatusCommandValidator.TryParseStatus(command.Request.Status, out var next);
        var previous = order.Status;

        var changed = order.TransitionTo(next, command.Request.StatusReasonCode);
        if (command.Request.TrackingNumber is { } trackingNumber && order.RecordTrackingNumber(trackingNumber))
        {
            changed = true;
        }

        if (changed)
        {
            await db.SaveChangesAsync(cancellationToken);
            logger.LogInformation(
                "Order {OrderId} moved from {PreviousStatus} to {Status}. Reason: {Reason} ({StatusReasonCode}). Tracking number: {TrackingNumber}",
                order.Id, previous, next, command.Request.Reason, order.StatusReasonCode, order.TrackingNumber);
        }
        else
        {
            logger.LogInformation(
                "Order {OrderId} is already {Status}; status update treated as an idempotent no-op.",
                order.Id, next);
        }

        return OrderMapping.ToResponse(order);
    }
}
