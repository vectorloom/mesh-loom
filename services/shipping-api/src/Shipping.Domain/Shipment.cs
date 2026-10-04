using System.ComponentModel.DataAnnotations;

namespace Shipping.Domain;

public enum ShipmentStatus
{
    Created = 0,

    /// <summary>Cancelled by the saga's compensation (Milestone 4b). Terminal.</summary>
    Cancelled = 1,
}

/// <summary>
/// One shipment per order. Created by the shipping step once payment is charged; POST
/// /v1/shipments is idempotent, keyed by OrderId, per docs/coding-standards.md ("Idempotent
/// consumers").
/// </summary>
public class Shipment
{
    public const int TrackingNumberMaxLength = 64;

    public Guid Id { get; set; }

    public required Guid OrderId { get; set; }

    public required string RecipientName { get; set; }

    public required string Address { get; set; }

    public ShipmentStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>The carrier's tracking number, once a carrier shipment is booked (Milestone 3d).
    /// Null until then, and for shipments created before 3d.</summary>
    public string? TrackingNumber { get; private set; }

    /// <summary>The carrier's estimated delivery date, recorded with <see cref="TrackingNumber"/>.</summary>
    public DateOnly? EstimatedDeliveryDate { get; private set; }

    /// <summary>When the saga's compensation cancelled it (Milestone 4b).</summary>
    public DateTimeOffset? CancelledAt { get; private set; }

    /// <summary>
    /// True for a tombstone: a cancellation recorded for an order that had no shipment yet
    /// (Milestone 4b). It reserves the OrderId, so a later create for that order (a stuck or
    /// resubmitted ArrangeShipment) returns this cancelled record instead of a new shipment.
    /// </summary>
    public bool IsTombstone { get; private set; }

    [Timestamp]
    public byte[] RowVersion { get; set; } = [];

    /// <summary>A cancelled placeholder for an order that never had a shipment.</summary>
    public static Shipment Tombstone(Guid orderId, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        OrderId = orderId,
        RecipientName = string.Empty,
        Address = string.Empty,
        Status = ShipmentStatus.Cancelled,
        CreatedAt = now,
        CancelledAt = now,
        IsTombstone = true,
    };

    /// <summary>Marks the shipment cancelled. Idempotent: false (nothing to write) if it already
    /// was.</summary>
    public bool Cancel(DateTimeOffset now)
    {
        if (Status == ShipmentStatus.Cancelled)
        {
            return false;
        }

        Status = ShipmentStatus.Cancelled;
        CancelledAt = now;
        return true;
    }

    /// <summary>
    /// Records the carrier booking. Idempotent: recording the same details again changes nothing
    /// and returns false, so a redelivered worker message writes nothing and leaves RowVersion
    /// unchanged. Different details replace the old ones (a PUT, last writer wins); that happens
    /// only if the carrier booked the shipment again, for example because FakeShippingCarrier
    /// lost its in-memory idempotency on a restart.
    /// </summary>
    public bool RecordCarrierDetails(string trackingNumber, DateOnly estimatedDeliveryDate)
    {
        if (TrackingNumber == trackingNumber && EstimatedDeliveryDate == estimatedDeliveryDate)
        {
            return false;
        }

        TrackingNumber = trackingNumber;
        EstimatedDeliveryDate = estimatedDeliveryDate;
        return true;
    }
}
