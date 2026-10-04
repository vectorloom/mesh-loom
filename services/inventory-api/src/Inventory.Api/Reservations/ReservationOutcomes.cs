using Inventory.Contracts;

namespace Inventory.Api.Reservations;

/// <summary>Discriminates how the reservation endpoint should respond.</summary>
public abstract record ReserveOutcome
{
    /// <summary>Stock was available (or this replays an earlier reservation for the same order).</summary>
    public sealed record Success(ReservationResult Result) : ReserveOutcome;

    /// <summary>Not enough stock for one or more lines. Still persisted, so a retry with the
    /// same OrderId replays this same outcome instead of re-checking current stock.</summary>
    public sealed record InsufficientStock(ReservationResult Result) : ReserveOutcome;

    /// <summary>The order was already compensated (its reservation is Released or a Cancelled
    /// tombstone), so nothing was reserved (Milestone 4b).</summary>
    public sealed record AlreadyCancelled(ReservationResult Result) : ReserveOutcome;

    /// <summary>A concurrent reservation changed the same product(s) between the stock check
    /// and the save. The caller should retry the request.</summary>
    public sealed record Conflict : ReserveOutcome;
}

public abstract record ReleaseOutcome
{
    public sealed record Success(ReservationResult Result) : ReleaseOutcome;

    public sealed record NotFound : ReleaseOutcome;

    public sealed record Conflict : ReleaseOutcome;
}
