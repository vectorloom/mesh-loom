using System.Collections.Concurrent;
using FakeShippingCarrier.Contracts;

namespace FakeShippingCarrier;

/// <summary>
/// Stands in for a real carrier's API (UPS et al.); in-memory idempotency for the same
/// reason as FakePaymentGateway — this process itself is "the external system."
/// </summary>
public class CarrierShipmentService(ILogger<CarrierShipmentService> logger)
{
    private readonly ConcurrentDictionary<string, CarrierShipmentResult> _byIdempotencyKey = new();

    public CarrierShipmentResult Create(string idempotencyKey, CreateCarrierShipmentRequest request)
    {
        if (_byIdempotencyKey.TryGetValue(idempotencyKey, out var existing))
        {
            logger.LogInformation("Replaying existing carrier shipment {CarrierShipmentId} for Idempotency-Key {IdempotencyKey}.", existing.CarrierShipmentId, idempotencyKey);
            return existing;
        }

        var candidate = new CarrierShipmentResult(
            Guid.NewGuid(),
            request.ShipmentId,
            GenerateTrackingNumber(),
            DateOnly.FromDateTime(DateTime.UtcNow.AddDays(Random.Shared.Next(2, 6))));

        var result = _byIdempotencyKey.GetOrAdd(idempotencyKey, candidate);

        logger.LogInformation(
            "Carrier shipment {CarrierShipmentId} created for shipment {ShipmentId}: tracking {TrackingNumber}, ETA {EstimatedDeliveryDate}.",
            result.CarrierShipmentId,
            result.ShipmentId,
            result.TrackingNumber,
            result.EstimatedDeliveryDate);

        return result;
    }

    private static string GenerateTrackingNumber() => $"FSC{Random.Shared.NextInt64(100_000_000_000, 999_999_999_999)}";
}
