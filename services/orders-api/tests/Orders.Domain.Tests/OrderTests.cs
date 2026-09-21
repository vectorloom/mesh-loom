using Orders.Domain;

namespace Orders.Domain.Tests;

public class OrderTests
{
    [Fact]
    public void UpdateStatus_ChangesStatus()
    {
        var order = new Order { Id = Guid.NewGuid(), CustomerId = "customer-1", Status = OrderStatus.Pending };

        order.UpdateStatus(OrderStatus.InventoryReserved);

        Assert.Equal(OrderStatus.InventoryReserved, order.Status);
    }

    [Fact]
    public void NewOrder_DefaultsToEmptyLinesAndRowVersion()
    {
        var order = new Order { Id = Guid.NewGuid(), CustomerId = "customer-1" };

        Assert.Empty(order.Lines);
        Assert.Empty(order.RowVersion);
    }
}
