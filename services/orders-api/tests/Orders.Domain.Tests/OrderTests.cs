using Orders.Domain;

namespace Orders.Domain.Tests;

public class OrderTests
{
    public static TheoryData<OrderStatus, OrderStatus> AllowedTransitions => new()
    {
        { OrderStatus.Pending, OrderStatus.InventoryReserved },
        { OrderStatus.Pending, OrderStatus.PendingReview },
        { OrderStatus.Pending, OrderStatus.Failed },
        { OrderStatus.InventoryReserved, OrderStatus.PaymentCharged },
        { OrderStatus.InventoryReserved, OrderStatus.Failed },
        { OrderStatus.InventoryReserved, OrderStatus.Compensated },
        { OrderStatus.PaymentCharged, OrderStatus.Shipped },
        { OrderStatus.PaymentCharged, OrderStatus.Failed },
        { OrderStatus.PaymentCharged, OrderStatus.Compensated },
        { OrderStatus.Shipped, OrderStatus.Completed },
        { OrderStatus.PendingReview, OrderStatus.Pending },
        { OrderStatus.PendingReview, OrderStatus.Failed },
    };

    public static TheoryData<OrderStatus, OrderStatus> IllegalTransitions => new()
    {
        { OrderStatus.Pending, OrderStatus.Shipped },
        { OrderStatus.Pending, OrderStatus.PaymentCharged },
        { OrderStatus.Pending, OrderStatus.Completed },
        { OrderStatus.Pending, OrderStatus.Compensated },
        { OrderStatus.InventoryReserved, OrderStatus.Pending },
        { OrderStatus.InventoryReserved, OrderStatus.Shipped },
        { OrderStatus.PaymentCharged, OrderStatus.InventoryReserved },
        { OrderStatus.Shipped, OrderStatus.Failed },
        { OrderStatus.Shipped, OrderStatus.Compensated },
        { OrderStatus.PendingReview, OrderStatus.InventoryReserved },
        { OrderStatus.Completed, OrderStatus.Pending },
        { OrderStatus.Failed, OrderStatus.Pending },
        { OrderStatus.Compensated, OrderStatus.Failed },
    };

    [Theory]
    [MemberData(nameof(AllowedTransitions))]
    public void TransitionTo_AllowedEdge_ChangesStatus(OrderStatus from, OrderStatus to)
    {
        var order = NewOrder(from);

        var changed = order.TransitionTo(to);

        Assert.True(changed);
        Assert.Equal(to, order.Status);
    }

    [Theory]
    [MemberData(nameof(IllegalTransitions))]
    public void TransitionTo_IllegalEdge_Throws_AndLeavesStatusUnchanged(OrderStatus from, OrderStatus to)
    {
        var order = NewOrder(from);

        var ex = Assert.Throws<InvalidOrderStatusTransitionException>(() => order.TransitionTo(to));

        Assert.Equal(from, ex.From);
        Assert.Equal(to, ex.To);
        Assert.Equal(order.Id, ex.OrderId);
        Assert.Equal(from, order.Status);
    }

    [Theory]
    [MemberData(nameof(EveryStatus))]
    public void TransitionTo_CurrentStatus_IsIdempotentNoOp(OrderStatus status)
    {
        // Includes terminal states: a redelivered "Completed"/"Failed" message must not throw.
        var order = NewOrder(status);

        var changed = order.TransitionTo(status);

        Assert.False(changed);
        Assert.Equal(status, order.Status);
    }

    [Fact]
    public void TransitionTable_HasExactlyTheDocumentedEdges()
    {
        var expected = AllowedTransitions.Select(row => ((OrderStatus)row[0], (OrderStatus)row[1])).ToHashSet();

        var actual = Enum.GetValues<OrderStatus>()
            .SelectMany(from => Enum.GetValues<OrderStatus>().Select(to => (from, to)))
            .Where(edge => Order.CanTransition(edge.from, edge.to))
            .ToHashSet();

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void NewOrder_DefaultsToPendingWithEmptyLinesAndRowVersion()
    {
        var order = new Order { Id = Guid.NewGuid(), CustomerId = "customer-1" };

        Assert.Equal(OrderStatus.Pending, order.Status);
        Assert.Empty(order.Lines);
        Assert.Empty(order.RowVersion);
    }

    public static TheoryData<OrderStatus> EveryStatus => new(Enum.GetValues<OrderStatus>());

    private static Order NewOrder(OrderStatus status) =>
        new() { Id = Guid.NewGuid(), CustomerId = "customer-1", Status = status };
}
