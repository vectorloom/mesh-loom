using System.Collections.Concurrent;
using FakeShippingCarrier.Contracts;

namespace FakeShippingCarrier;

/// <summary>
/// Stands in for a real carrier's API (UPS et al.); in-memory idempotency for the same
/// reason as FakePaymentGateway — this process itself is "the external system."
/// <para>
/// Since Milestone 4b a booking can be cancelled by ShipmentId, and a cancellation that arrives
/// first leaves a tombstone: <see cref="_byShipmentId"/> holds one record per shipment, the stand-in
/// for a unique constraint, and <see cref="_lock"/> makes each side's update atomic the way one
/// database transaction would. Whichever of a booking and a cancellation comes first wins; the
/// other reads it.
/// </para>
/// </summary>
public class CarrierShipmentService(ILogger<CarrierShipmentService> logger)
{
    private readonly ConcurrentDictionary<string, CarrierShipmentResult> _byIdempotencyKey = new();
    private readonly Dictionary<Guid, CarrierShipmentResult> _byShipmentId = [];
    private readonly object _lock = new();

    public CarrierShipmentResult Create(string idempotencyKey, CreateCarrierShipmentRequest request)
    {
        lock (_lock)
        {
            if (_byShipmentId.TryGetValue(request.ShipmentId, out var forShipment) && forShipment.Status == CarrierShipmentStatus.Cancelled)
            {
                logger.LogWarning("Refused booking for shipment {ShipmentId}: it was cancelled.", request.ShipmentId);
                return forShipment;
            }

            if (_byIdempotencyKey.TryGetValue(idempotencyKey, out var existing))
            {
                logger.LogInformation("Replaying existing carrier shipment {CarrierShipmentId} for Idempotency-Key {IdempotencyKey}.", existing.CarrierShipmentId, idempotencyKey);
                return existing;
            }

            var result = new CarrierShipmentResult(
                Guid.NewGuid(),
                request.ShipmentId,
                GenerateTrackingNumber(),
                DateOnly.FromDateTime(DateTime.UtcNow.AddDays(Random.Shared.Next(2, 6))));

            _byIdempotencyKey[idempotencyKey] = result;
            _byShipmentId.TryAdd(request.ShipmentId, result);

            logger.LogInformation(
                "Carrier shipment {CarrierShipmentId} created for shipment {ShipmentId}: tracking {TrackingNumber}, ETA {EstimatedDeliveryDate}.",
                result.CarrierShipmentId,
                result.ShipmentId,
                result.TrackingNumber,
                result.EstimatedDeliveryDate);

            return result;
        }
    }

    /// <summary>
    /// Cancels the booking for <paramref name="shipmentId"/> (Milestone 4b). Idempotent. A shipment
    /// the carrier never booked gets a Cancelled tombstone, so a booking that arrives later for it
    /// is refused.
    /// </summary>
    public CarrierShipmentResult Cancel(Guid shipmentId)
    {
        lock (_lock)
        {
            if (!_byShipmentId.TryGetValue(shipmentId, out var existing))
            {
                var tombstone = new CarrierShipmentResult(Guid.NewGuid(), shipmentId, string.Empty, default, CarrierShipmentStatus.Cancelled);
                _byShipmentId[shipmentId] = tombstone;
                logger.LogInformation("Shipment {ShipmentId} was never booked; recorded a cancellation tombstone.", shipmentId);
                return tombstone;
            }

            if (existing.Status == CarrierShipmentStatus.Cancelled)
            {
                return existing;
            }

            var cancelled = existing with { Status = CarrierShipmentStatus.Cancelled };
            _byShipmentId[shipmentId] = cancelled;
            foreach (var (key, booking) in _byIdempotencyKey)
            {
                if (booking.ShipmentId == shipmentId)
                {
                    _byIdempotencyKey[key] = cancelled;
                }
            }

            logger.LogInformation("Cancelled carrier shipment {CarrierShipmentId} (tracking {TrackingNumber}) for shipment {ShipmentId}.", existing.CarrierShipmentId, existing.TrackingNumber, shipmentId);
            return cancelled;
        }
    }

    private static string GenerateTrackingNumber() => $"FSC{Random.Shared.NextInt64(100_000_000_000, 999_999_999_999)}";
}
