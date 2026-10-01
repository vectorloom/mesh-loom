using Shipping.Domain;

namespace Shipping.Domain.Tests;

public class ShipmentCarrierDetailsTests
{
    private static readonly DateOnly Eta = new(2026, 10, 5);

    [Fact]
    public void RecordCarrierDetails_SetsBothFields_AndReportsAChange()
    {
        var shipment = NewShipment();

        Assert.True(shipment.RecordCarrierDetails("FSC1", Eta));

        Assert.Equal("FSC1", shipment.TrackingNumber);
        Assert.Equal(Eta, shipment.EstimatedDeliveryDate);
    }

    [Fact]
    public void RecordingTheSameDetailsAgain_ReportsNoChange()
    {
        var shipment = NewShipment();
        shipment.RecordCarrierDetails("FSC1", Eta);

        Assert.False(shipment.RecordCarrierDetails("FSC1", Eta));
    }

    [Fact]
    public void RecordingDifferentDetails_ReplacesThem()
    {
        var shipment = NewShipment();
        shipment.RecordCarrierDetails("FSC1", Eta);

        Assert.True(shipment.RecordCarrierDetails("FSC2", Eta.AddDays(1)));

        Assert.Equal("FSC2", shipment.TrackingNumber);
        Assert.Equal(Eta.AddDays(1), shipment.EstimatedDeliveryDate);
    }

    private static Shipment NewShipment() => new()
    {
        Id = Guid.NewGuid(),
        OrderId = Guid.NewGuid(),
        RecipientName = "Ada Lovelace",
        Address = "1 Analytical Engine Way",
    };
}
