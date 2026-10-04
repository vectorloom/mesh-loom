using Shipping.Domain;

namespace Shipping.Domain.Tests;

public class ShipmentCancellationTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Cancel_MarksTheShipmentCancelled_OnceOnly()
    {
        var shipment = new Shipment { Id = Guid.NewGuid(), OrderId = Guid.NewGuid(), RecipientName = "Ada", Address = "1 Way", CreatedAt = Now };

        Assert.True(shipment.Cancel(Now));
        Assert.False(shipment.Cancel(Now.AddMinutes(1)));

        Assert.Equal(ShipmentStatus.Cancelled, shipment.Status);
        Assert.Equal(Now, shipment.CancelledAt);
        Assert.False(shipment.IsTombstone);
    }

    [Fact]
    public void Tombstone_IsACancelledPlaceholderForTheOrder()
    {
        var orderId = Guid.NewGuid();

        var tombstone = Shipment.Tombstone(orderId, Now);

        Assert.Equal(orderId, tombstone.OrderId);
        Assert.Equal(ShipmentStatus.Cancelled, tombstone.Status);
        Assert.True(tombstone.IsTombstone);
        Assert.Equal(Now, tombstone.CancelledAt);
        Assert.False(tombstone.Cancel(Now));
    }
}
