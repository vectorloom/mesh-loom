namespace Orders.Domain;

public enum OrderStatus
{
    Pending,
    PendingReview,
    InventoryReserved,
    PaymentCharged,
    Shipped,
    Completed,
    Failed,
    Compensated,
}
