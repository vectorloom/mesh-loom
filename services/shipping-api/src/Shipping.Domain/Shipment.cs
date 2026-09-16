using System.ComponentModel.DataAnnotations;

namespace Shipping.Domain;

public enum ShipmentStatus
{
    Created = 0,
}

/// <summary>
/// One shipment per order. Created by the saga once payment is charged; POST /v1/shipments
/// is idempotent, keyed by OrderId, per docs/coding-standards.md ("Idempotent consumers").
/// </summary>
public class Shipment
{
    public Guid Id { get; set; }

    public required Guid OrderId { get; set; }

    public required string RecipientName { get; set; }

    public required string Address { get; set; }

    public ShipmentStatus Status { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    [Timestamp]
    public byte[] RowVersion { get; set; } = [];
}
