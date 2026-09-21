using Orders.Domain;

namespace Orders.Domain.Tests;

/// <summary>
/// OrderStatus is persisted as its underlying int (no HasConversion&lt;string&gt; is configured
/// on OrdersDbContext), so accidentally reordering these values would silently corrupt the
/// meaning of every already-stored Order row. Pin the ordinals down explicitly.
/// </summary>
public class OrderStatusTests
{
    [Theory]
    [InlineData(OrderStatus.Pending, 0)]
    [InlineData(OrderStatus.PendingReview, 1)]
    [InlineData(OrderStatus.InventoryReserved, 2)]
    [InlineData(OrderStatus.PaymentCharged, 3)]
    [InlineData(OrderStatus.Shipped, 4)]
    [InlineData(OrderStatus.Completed, 5)]
    [InlineData(OrderStatus.Failed, 6)]
    [InlineData(OrderStatus.Compensated, 7)]
    public void Ordinals_AreStable(OrderStatus status, int expected)
    {
        Assert.Equal(expected, (int)status);
    }
}
