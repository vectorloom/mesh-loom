namespace Inventory.Contracts;

public enum ReservationOutcome
{
    Reserved,
    InsufficientStock,
    Released,
}

public record ReservationResult(
    Guid ReservationId,
    Guid OrderId,
    ReservationOutcome Outcome,
    string Message,
    IReadOnlyList<ReservationLineRequest> Lines);
