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
            // Already released (or never actually held stock) — releasing again is a no-op.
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
    /// call actually produced.</summary>
    private static ReserveOutcome ToReserveOutcome(StockReservation reservation) =>
        reservation.Status == ReservationStatus.InsufficientStock
            ? new ReserveOutcome.InsufficientStock(ToResult(reservation))
            : new ReserveOutcome.Success(ToResult(reservation));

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
            _ => ReservationOutcome.InsufficientStock,
        };

        var message = reservation.Status switch
        {
            ReservationStatus.Reserved => "Stock reserved.",
            ReservationStatus.Released => "Reservation released.",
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
