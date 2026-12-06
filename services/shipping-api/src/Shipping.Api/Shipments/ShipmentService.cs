using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Shipping.Contracts;
using Shipping.Domain;
using Shipping.Infrastructure;

namespace Shipping.Api.Shipments;

public class ShipmentService(ShippingDbContext db)
{
    /// <summary>Idempotent, keyed by OrderId — calling this twice for the same order returns
    /// the original shipment instead of creating a duplicate. For an order the saga already
    /// compensated, that is the Cancelled record (or tombstone), and nothing is created.</summary>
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
        catch (DbUpdateException exception) when (IsDuplicateOrderId(exception))
        {
            // Two first-time requests for the same OrderId raced past the lookup above;
            // the unique index caught it. Replay the winner instead of erroring. Milestone 7c:
            // only that violation; any other DbUpdateException (a value too long, another
            // constraint, a deadlock that outlasted the retries) is a real error and propagates.
            db.ChangeTracker.Clear();
            var winner = await db.Shipments.SingleAsync(s => s.OrderId == request.OrderId, cancellationToken);
            return winner.ToResponse();
        }

        return shipment.ToResponse();
    }

    /// <summary>
    /// The saga's shipping compensation, keyed by OrderId (Milestone 4b). An existing shipment is
    /// marked Cancelled; an order with no shipment gets a Cancelled tombstone, so a create that
    /// arrives later (a stuck, redelivered or resubmitted ArrangeShipment) returns the tombstone
    /// instead of creating a shipment for a compensated order. Idempotent. Racing a create for the
    /// same order, the unique index on OrderId picks one winner: if the tombstone loses, this
    /// re-reads and cancels the shipment that won; if the create loses, CreateAsync re-reads and
    /// returns the tombstone.
    /// </summary>
    public async Task<CancelShipmentResponse?> CancelByOrderAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            db.ChangeTracker.Clear();
            var existing = await db.Shipments.SingleOrDefaultAsync(s => s.OrderId == orderId, cancellationToken);
            if (existing is not null)
            {
                if (existing.Cancel(DateTimeOffset.UtcNow))
                {
                    try
                    {
                        await db.SaveChangesAsync(cancellationToken);
                    }
                    catch (DbUpdateConcurrencyException)
                    {
                        continue; // the carrier details were recorded concurrently: re-read
                    }
                }

                return new CancelShipmentResponse(existing.ToResponse(), ShipmentExisted: !existing.IsTombstone);
            }

            var tombstone = Shipment.Tombstone(orderId, DateTimeOffset.UtcNow);
            db.Shipments.Add(tombstone);
            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return new CancelShipmentResponse(tombstone.ToResponse(), ShipmentExisted: false);
            }
            catch (DbUpdateException)
            {
                // A create for this order won the unique index: loop, re-read and cancel it.
                if (!await OrderHasShipmentAsync(orderId, cancellationToken))
                {
                    throw;
                }
            }
        }

        return null;
    }

    /// <summary>EF Core's name for the unique index on Shipments.OrderId (ShippingDbContext;
    /// migration InitialCreate).</summary>
    public const string OrderIdIndexName = "IX_Shipments_OrderId";

    /// <summary>A violation of the unique index on OrderId (SQL Server 2601; 2627 if it ever
    /// becomes a constraint), matched by name so no other key or constraint is mistaken for the
    /// race.</summary>
    private static bool IsDuplicateOrderId(DbUpdateException exception) =>
        exception.InnerException is SqlException { Number: 2627 or 2601 } sql
        && sql.Message.Contains(OrderIdIndexName, StringComparison.Ordinal);

    private async Task<bool> OrderHasShipmentAsync(Guid orderId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        return await db.Shipments.AnyAsync(s => s.OrderId == orderId, cancellationToken);
    }

    /// <summary>
    /// Records the carrier's tracking number and estimated delivery date. Returns null for an
    /// unknown shipment. Idempotent: the same details again write nothing. A concurrent update
    /// surfaces as DbUpdateConcurrencyException, which Program.cs maps to 409.
    /// </summary>
    public async Task<ShipmentResponse?> RecordCarrierDetailsAsync(
        Guid shipmentId,
        RecordCarrierDetailsRequest request,
        CancellationToken cancellationToken = default)
    {
        var shipment = await db.Shipments.SingleOrDefaultAsync(s => s.Id == shipmentId, cancellationToken);
        if (shipment is null)
        {
            return null;
        }

        if (shipment.RecordCarrierDetails(request.TrackingNumber, request.EstimatedDeliveryDate))
        {
            await db.SaveChangesAsync(cancellationToken);
        }

        return shipment.ToResponse();
    }
}
