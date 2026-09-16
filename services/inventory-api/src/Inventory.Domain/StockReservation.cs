using System.ComponentModel.DataAnnotations;

namespace Inventory.Domain;

/// <summary>
/// Records the outcome of a single reservation request for an order. Persisted even when
/// stock was insufficient, so a retried call with the same OrderId (idempotency key)
/// replays the original outcome instead of re-evaluating current stock.
/// </summary>
public class StockReservation
{
    public Guid Id { get; set; }

    /// <summary>Idempotency key — one reservation per order.</summary>
    public required Guid OrderId { get; set; }

    public ReservationStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? ReleasedAt { get; set; }

    public List<StockReservationLine> Lines { get; set; } = [];

    [Timestamp]
    public byte[] RowVersion { get; set; } = [];
}

public class StockReservationLine
{
    public Guid Id { get; set; }

    public Guid StockReservationId { get; set; }

    public Guid ProductId { get; set; }

    public int Quantity { get; set; }
}
