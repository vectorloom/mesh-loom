using Inventory.Contracts;
using Inventory.Domain;
using Inventory.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Api.Reservations;

/// <summary>
/// Owns the reserve/release business logic: idempotency keyed by OrderId, stock
/// availability, and optimistic-concurrency handling on Product.RowVersion. Kept as a
/// plain class (constructed with just a DbContext) so it can be exercised directly in
/// tests without spinning up the full ASP.NET Core pipeline.
/// </summary>
public class ReservationService(InventoryDbContext db)
{
    public async Task<ReserveOutcome> ReserveAsync(ReserveStockRequest request, CancellationToken cancellationToken = default)
    {
        var existing = await db.StockReservations
            .Include(r => r.Lines)
            .SingleOrDefaultAsync(r => r.OrderId == request.OrderId, cancellationToken);

        if (existing is not null)
        {
            return ToReserveOutcome(existing);
        }

        var productIds = request.Lines.Select(l => l.ProductId).ToList();
        var products = await db.Products
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        var shortfalls = request.Lines
            .Where(line => !products.TryGetValue(line.ProductId, out var product) || product.StockLevel < line.Quantity)
            .ToList();

        var reservation = new StockReservation
        {
            Id = Guid.NewGuid(),
            OrderId = request.OrderId,
            CreatedAt = DateTimeOffset.UtcNow,
            Status = shortfalls.Count == 0 ? ReservationStatus.Reserved : ReservationStatus.InsufficientStock,
            Lines = request.Lines.Select(l => new StockReservationLine { Id = Guid.NewGuid(), ProductId = l.ProductId, Quantity = l.Quantity }).ToList(),
        };

        db.StockReservations.Add(reservation);

        if (shortfalls.Count == 0)
        {
            foreach (var line in request.Lines)
            {
                products[line.ProductId].StockLevel -= line.Quantity;
            }
        }

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new ReserveOutcome.Conflict();
        }
        catch (DbUpdateException)
        {
            // Two first-time requests for the same OrderId may have raced past the initial
            // lookup; the unique index catches it as a plain constraint violation (not a
            // concurrency exception, since this is an insert, not a stale update). If so,
            // replay the winner's result instead of erroring.
            if (!await OrderAlreadyReservedAsync(request.OrderId, cancellationToken))
            {
                throw;
            }

            var winner = await db.StockReservations
                .Include(r => r.Lines)
                .SingleAsync(r => r.OrderId == request.OrderId, cancellationToken);
            return ToReserveOutcome(winner);
        }

        return shortfalls.Count == 0
            ? new ReserveOutcome.Success(ToResult(reservation))
            : new ReserveOutcome.InsufficientStock(ToResult(reservation));
    }

    /// <summary>
    /// The reservation recorded for an order, whatever its status, or null when that order never
    /// asked for one. Read-only, so the saga's compensation can find a reservation by OrderId
    /// without POSTing a reservation request, which would create one if none existed.
    /// </summary>
    public async Task<ReservationResult?> FindByOrderAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        var reservation = await db.StockReservations
            .AsNoTracking()
            .Include(r => r.Lines)
            .SingleOrDefaultAsync(r => r.OrderId == orderId, cancellationToken);
        return reservation is null ? null : ToResult(reservation);
    }

    /// <summary>
    /// The saga's inventory compensation, keyed by OrderId (Milestone 4b). A held reservation is
    /// released (stock back); an already released or short one is a no-op; and when the order has
    /// no reservation at all, a Cancelled tombstone is recorded, so a reservation request that
    /// arrives later (stuck, redelivered, or resubmitted from a dead-letter queue) is refused
    /// instead of holding stock for a dead order.
    /// <para>
    /// Racing a reservation for the same order, the unique index on OrderId picks one winner.
    /// If the tombstone loses, this re-reads and releases the reservation that won; if the
    /// reservation loses, ReserveAsync re-reads and replays the tombstone. Either way the order
    /// ends with nothing reserved.
    /// </para>
    /// </summary>
    public async Task<ReleaseOutcome> ReleaseByOrderAsync(Guid orderId, CancellationToken cancellationToken = default)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            db.ChangeTracker.Clear();
            var existing = await db.StockReservations
                .AsNoTracking()
                .SingleOrDefaultAsync(r => r.OrderId == orderId, cancellationToken);

            if (existing is not null)
            {
                var outcome = await ReleaseAsync(existing.Id, cancellationToken);
                if (outcome is ReleaseOutcome.Conflict)
                {
                    continue;
                }

                return outcome;
            }

            var tombstone = new StockReservation
            {
                Id = Guid.NewGuid(),
                OrderId = orderId,
                CreatedAt = DateTimeOffset.UtcNow,
                ReleasedAt = DateTimeOffset.UtcNow,
                Status = ReservationStatus.Cancelled,
            };
            db.StockReservations.Add(tombstone);

            try
            {
                await db.SaveChangesAsync(cancellationToken);
                return new ReleaseOutcome.Success(ToResult(tombstone));
            }
            catch (DbUpdateException)
            {
                // A reservation for this order won the unique index: loop, re-read and release it.
                if (!await OrderAlreadyReservedAsync(orderId, cancellationToken))
                {
                    throw;
                }
            }
        }

        return new ReleaseOutcome.Conflict();
    }

    public async Task<ReleaseOutcome> ReleaseAsync(Guid reservationId, CancellationToken cancellationToken = default)
    {
        var reservation = await db.StockReservations
            .Include(r => r.Lines)
            .SingleOrDefaultAsync(r => r.Id == reservationId, cancellationToken);

        if (reservation is null)
        {
            return new ReleaseOutcome.NotFound();
        }

        if (reservation.Status != ReservationStatus.Reserved)
        {
            // Already released, cancelled, or never actually held stock — releasing again is a no-op.
            return new ReleaseOutcome.Success(ToResult(reservation));
        }

        var productIds = reservation.Lines.Select(l => l.ProductId).ToList();
        var products = await db.Products
            .Where(p => productIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, cancellationToken);

        foreach (var line in reservation.Lines)
        {
            if (products.TryGetValue(line.ProductId, out var product))
            {
                product.StockLevel += line.Quantity;
            }
        }

        reservation.Status = ReservationStatus.Released;
        reservation.ReleasedAt = DateTimeOffset.UtcNow;

        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            return new ReleaseOutcome.Conflict();
        }

        return new ReleaseOutcome.Success(ToResult(reservation));
    }

    /// <summary>Replays a previously-persisted reservation's outcome verbatim — including a
    /// prior failure — so a retried call never reports a different result than the first
    /// call actually produced. A released or cancelled (tombstoned) reservation replays as
    /// AlreadyCancelled: the order was compensated, and a late request must not reserve again.</summary>
    private static ReserveOutcome ToReserveOutcome(StockReservation reservation) => reservation.Status switch
    {
        ReservationStatus.InsufficientStock => new ReserveOutcome.InsufficientStock(ToResult(reservation)),
        ReservationStatus.Released or ReservationStatus.Cancelled => new ReserveOutcome.AlreadyCancelled(ToResult(reservation) with
        {
            Outcome = ReservationOutcome.AlreadyCancelled,
            Message = "The order was already compensated; nothing was reserved.",
        }),
        _ => new ReserveOutcome.Success(ToResult(reservation)),
    };

    private async Task<bool> OrderAlreadyReservedAsync(Guid orderId, CancellationToken cancellationToken)
    {
        db.ChangeTracker.Clear();
        return await db.StockReservations.AnyAsync(r => r.OrderId == orderId, cancellationToken);
    }

    private static ReservationResult ToResult(StockReservation reservation)
    {
        var outcome = reservation.Status switch
        {
            ReservationStatus.Reserved => ReservationOutcome.Reserved,
            ReservationStatus.Released => ReservationOutcome.Released,
            ReservationStatus.Cancelled => ReservationOutcome.AlreadyCancelled,
            _ => ReservationOutcome.InsufficientStock,
        };

        var message = reservation.Status switch
        {
            ReservationStatus.Reserved => "Stock reserved.",
            ReservationStatus.Released => "Reservation released.",
            ReservationStatus.Cancelled => "Cancelled before anything was reserved (compensation tombstone).",
            _ => "Insufficient stock for one or more lines.",
        };

        return new ReservationResult(
            reservation.Id,
            reservation.OrderId,
            outcome,
            message,
            reservation.Lines.Select(l => new ReservationLineRequest(l.ProductId, l.Quantity)).ToList());
    }
}
