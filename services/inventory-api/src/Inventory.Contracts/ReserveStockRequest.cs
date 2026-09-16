namespace Inventory.Contracts;

public record ReserveStockRequest(Guid OrderId, IReadOnlyList<ReservationLineRequest> Lines);

public record ReservationLineRequest(Guid ProductId, int Quantity);
