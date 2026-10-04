namespace Inventory.Domain;

public enum ReservationStatus
{
    Reserved = 0,
    Released = 1,
    InsufficientStock = 2,

    /// <summary>
    /// A tombstone (Milestone 4b): the order was compensated before it ever reserved anything, so
    /// release-by-order recorded this instead, with no lines and no stock change. A later
    /// reservation request for the same order replays it and never reserves.
    /// </summary>
    Cancelled = 3,
}
