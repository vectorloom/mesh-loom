using System.ComponentModel.DataAnnotations;

namespace Orders.Domain;

/// <summary>
/// An order placed through Orders.Api. Persisted as Pending in the same SaveChangesAsync call
/// that writes both integration-event outboxes (see Orders.Api's CreateOrderCommandHandler) —
/// nothing about placing an order is sent over the network synchronously inside the request.
/// </summary>
public class Order
{
    public Guid Id { get; set; }

    public required string CustomerId { get; set; }

    public OrderStatus Status { get; set; }

    public decimal TotalAmount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public List<OrderLineItem> Lines { get; set; } = [];

    /// <summary>
    /// EF Core concurrency token (SQL Server ROWVERSION). A future status update (the saga,
    /// Milestone 4) racing another writer throws DbUpdateConcurrencyException, which the Api
    /// layer maps to 409 Conflict — see docs/coding-standards.md, "Optimistic concurrency".
    /// </summary>
    [Timestamp]
    public byte[] RowVersion { get; set; } = [];

    /// <summary>Advances the order to <paramref name="newStatus"/>. Plain field assignment today
    /// — the saga (Milestone 4) is expected to add real state-transition validation once there
    /// are actual transitions to guard against.</summary>
    public void UpdateStatus(OrderStatus newStatus) => Status = newStatus;
}
