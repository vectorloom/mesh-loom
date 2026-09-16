using Microsoft.EntityFrameworkCore;
using Shipping.Contracts;
using Shipping.Domain;
using Shipping.Infrastructure;

namespace Shipping.Api.Shipments;

public class ShipmentService(ShippingDbContext db)
{
    /// <summary>Idempotent, keyed by OrderId — calling this twice for the same order returns
    /// the original shipment instead of creating a duplicate.</summary>
    public async Task<ShipmentResponse> CreateAsync(CreateShipmentRequest request, CancellationToken cancellationToken = default)
    {
        var existing = await db.Shipments.SingleOrDefaultAsync(s => s.OrderId == request.OrderId, cancellationToken);
        if (existing is not null)
        {
            return existing.ToResponse();
        }

        var shipment = new Shipment
        {
            Id = Guid.NewGuid(),
            OrderId = request.OrderId,
            RecipientName = request.RecipientName,
            Address = request.Address,
            Status = ShipmentStatus.Created,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        db.Shipments.Add(shipment);

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            // Two first-time requests for the same OrderId raced past the lookup above;
            // the unique index caught it. Replay the winner instead of erroring.
            db.ChangeTracker.Clear();
            var winner = await db.Shipments.SingleAsync(s => s.OrderId == request.OrderId, cancellationToken);
            return winner.ToResponse();
        }

        return shipment.ToResponse();
    }
}
