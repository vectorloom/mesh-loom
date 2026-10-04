namespace Inventory.Contracts;

public enum ReservationOutcome
{
    Reserved,
    InsufficientStock,
    Released,

    /// <summary>
    /// Added in Milestone 4b (additive). The order was compensated: either a release-by-order came
    /// first and left a tombstone, or this is a reservation request replayed against a released
    /// reservation. Nothing is (or will be) reserved for this order.
    /// </summary>
    AlreadyCancelled,
}

public record ReservationResult(
    Guid ReservationId,
    Guid OrderId,
    ReservationOutcome Outcome,
    string Message,
    IReadOnlyList<ReservationLineRequest> Lines);
