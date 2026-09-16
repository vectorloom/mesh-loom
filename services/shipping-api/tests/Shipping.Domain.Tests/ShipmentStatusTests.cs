using Shipping.Domain;

namespace Shipping.Domain.Tests;

public class ShipmentStatusTests
{
    [Fact]
    public void Created_HasOrdinalZero()
    {
        Assert.Equal(0, (int)ShipmentStatus.Created);
    }
}
