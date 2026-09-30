namespace Orders.Domain;

/// <summary>
/// Thrown by <see cref="Order.TransitionTo"/> for a status change the transition table doesn't
/// allow. A business-rule violation, not a malformed request: Orders.Api maps it to 422.
/// </summary>
public class InvalidOrderStatusTransitionException(Guid orderId, OrderStatus from, OrderStatus to)
    : Exception($"Order {orderId} cannot move from {from} to {to}.")
{
    public Guid OrderId { get; } = orderId;

    public OrderStatus From { get; } = from;

    public OrderStatus To { get; } = to;
}
