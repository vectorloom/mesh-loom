using System.ComponentModel.DataAnnotations;

namespace Orders.Domain;

/// <summary>
/// An order placed through Orders.Api. Persisted as Pending in the same SaveChangesAsync call
/// that writes both integration-event outboxes (see Orders.Api's CreateOrderCommandHandler) —
/// nothing about placing an order is sent over the network synchronously inside the request.
/// After that, status only moves via <see cref="TransitionTo"/>.
/// </summary>
public class Order
{
    /// <summary>
    /// The only legal status changes. Everything not listed here (including leaving a terminal
    /// state — Completed, Failed, Compensated) is rejected by <see cref="TransitionTo"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<OrderStatus, OrderStatus[]> AllowedTransitions =
        new Dictionary<OrderStatus, OrderStatus[]>
        {
            [OrderStatus.Pending] = [OrderStatus.InventoryReserved, OrderStatus.PendingReview, OrderStatus.Failed],
            [OrderStatus.InventoryReserved] = [OrderStatus.PaymentCharged, OrderStatus.Failed, OrderStatus.Compensated],
            [OrderStatus.PaymentCharged] = [OrderStatus.Shipped, OrderStatus.Failed, OrderStatus.Compensated],
            [OrderStatus.Shipped] = [OrderStatus.Completed],
            [OrderStatus.PendingReview] = [OrderStatus.Pending, OrderStatus.Failed],
        };

    public Guid Id { get; set; }

    public required string CustomerId { get; set; }

    // Init-only publicly, so callers can't bypass the transition table with a plain assignment;
    // TransitionTo is the one place that mutates it after construction. EF Core maps the backing
    // field by convention.
    private OrderStatus _status;

    /// <summary>Set once when the order is created; change it afterward only via
    /// <see cref="TransitionTo"/>.</summary>
    public OrderStatus Status { get => _status; init => _status = value; }

    public decimal TotalAmount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>
    /// A payment-gateway reference (like a Stripe payment-method id), never raw card data. Still
    /// sensitive: it is never returned in an OrderResponse and is only logged masked (last 4).
    /// Null for orders placed before Milestone 3a added it.
    /// </summary>
    public string? PaymentMethodToken { get; set; }

    /// <summary>Null for orders placed before Milestone 3a added it.</summary>
    public string? RecipientName { get; set; }

    /// <summary>Null for orders placed before Milestone 3a added it.</summary>
    public string? ShippingAddress { get; set; }

    /// <summary>Milestone 5: the carrier's tracking number, recorded as the order ships
    /// (<see cref="RecordTrackingNumber"/>). Null before then, and for orders shipped earlier.</summary>
    public string? TrackingNumber { get; private set; }

    /// <summary>Milestone 5: why the order ended Failed or Compensated, as one of
    /// Orders.Contracts' OrderStatusReasonCodes (never free text); the Api layer turns it into
    /// customer-safe text. Set with each status change (<see cref="TransitionTo"/>).</summary>
    public string? StatusReasonCode { get; private set; }

    /// <summary>
    /// Milestone 6b: the partner client (the token's client_id claim) that placed the order. The
    /// partner endpoints return an order only to this client. Null for orders placed before
    /// Milestone 6b, which no partner client can read any more. Never part of an OrderResponse.
    /// </summary>
    public string? CreatedByClientId { get; set; }

    public List<OrderLineItem> Lines { get; set; } = [];

    /// <summary>
    /// EF Core concurrency token (SQL Server ROWVERSION). A status update racing another writer
    /// throws DbUpdateConcurrencyException, which the Api layer maps to 409 Conflict — see
    /// docs/coding-standards.md, "Optimistic concurrency".
    /// </summary>
    [Timestamp]
    public byte[] RowVersion { get; set; } = [];

    /// <summary>
    /// Moves the order to <paramref name="next"/> if the transition table allows it. Moving to
    /// the status the order already has is an idempotent no-op (returns false), because Service
    /// Bus is at-least-once and a redelivered message must not fail. Any other disallowed
    /// transition throws <see cref="InvalidOrderStatusTransitionException"/>.
    /// </summary>
    /// <returns>True if the status actually changed.</returns>
    public bool TransitionTo(OrderStatus next)
    {
        if (next == Status)
        {
            return false;
        }

        if (!CanTransition(Status, next))
        {
            throw new InvalidOrderStatusTransitionException(Id, Status, next);
        }

        _status = next;
        return true;
    }

    /// <summary>
    /// Moves the order to <paramref name="next"/> as <see cref="TransitionTo(OrderStatus)"/> does,
    /// and records <paramref name="reasonCode"/> as the order's status reason. A real change
    /// replaces the reason (null clears it); a same-status repeat only fills in a missing one, so a
    /// redelivered update can't erase it.
    /// </summary>
    /// <returns>True if anything changed.</returns>
    public bool TransitionTo(OrderStatus next, string? reasonCode)
    {
        if (TransitionTo(next))
        {
            StatusReasonCode = reasonCode;
            return true;
        }

        if (reasonCode is not null && StatusReasonCode is null)
        {
            StatusReasonCode = reasonCode;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Records the carrier's tracking number. Only a shipped (or completed) order has one; a
    /// different number replaces the old one, as a re-booking would.
    /// </summary>
    /// <returns>True if it changed.</returns>
    public bool RecordTrackingNumber(string trackingNumber)
    {
        if (Status is not (OrderStatus.Shipped or OrderStatus.Completed))
        {
            throw new InvalidOperationException($"Order {Id} is {Status}; only a shipped order has a tracking number.");
        }

        if (TrackingNumber == trackingNumber)
        {
            return false;
        }

        TrackingNumber = trackingNumber;
        return true;
    }

    public static bool CanTransition(OrderStatus from, OrderStatus to) =>
        AllowedTransitions.TryGetValue(from, out var targets) && targets.Contains(to);
}
