namespace Integration.EventBus.Replies;

/// <summary>Answers <see cref="Commands.ReserveInventory"/>: the stock is held.</summary>
public sealed record InventoryReserved(Guid OrderId, Guid CommandId, Guid ReservationId) : IFulfillmentReply;

/// <summary>Answers <see cref="Commands.ReserveInventory"/>: nothing was reserved (for example
/// insufficient stock). <paramref name="Reason"/> is fit for the order's status reason.</summary>
public sealed record InventoryReservationFailed(Guid OrderId, Guid CommandId, string Reason) : IFulfillmentReply;

/// <summary>
/// Answers <see cref="Commands.ReleaseInventory"/>. Always a success: <see cref="ReservationId"/>
/// is null when the order never had a reservation. <see cref="StockReturned"/> is true when the
/// order's stock had been held and is now back (released by this command or an earlier one), and
/// false when nothing was ever held (no reservation, or it was short of stock).
/// </summary>
public sealed record InventoryReleased(Guid OrderId, Guid CommandId, Guid? ReservationId, bool StockReturned) : IFulfillmentReply;
