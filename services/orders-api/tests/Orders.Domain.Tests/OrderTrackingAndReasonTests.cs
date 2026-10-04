using Orders.Domain;

namespace Orders.Domain.Tests;

/// <summary>Milestone 5: the status reason code and the tracking number on Order.</summary>
public class OrderTrackingAndReasonTests
{
    [Fact]
    public void ARealTransition_RecordsTheReasonCode()
    {
        var order = NewOrder(OrderStatus.InventoryReserved);

        Assert.True(order.TransitionTo(OrderStatus.Compensated, "PaymentDeclined"));

        Assert.Equal(OrderStatus.Compensated, order.Status);
        Assert.Equal("PaymentDeclined", order.StatusReasonCode);
    }

    [Fact]
    public void ARealTransition_WithoutACode_ClearsAnOldOne()
    {
        var order = NewOrder(OrderStatus.Pending);
        order.TransitionTo(OrderStatus.PendingReview, "Something");

        Assert.True(order.TransitionTo(OrderStatus.Pending, reasonCode: null));

        Assert.Null(order.StatusReasonCode);
    }

    [Fact]
    public void ARepeatedStatus_FillsAMissingCode_ButNeverReplacesOne()
    {
        var order = NewOrder(OrderStatus.Failed);

        Assert.True(order.TransitionTo(OrderStatus.Failed, "TimedOut"));
        Assert.False(order.TransitionTo(OrderStatus.Failed, "ProcessingError"));
        Assert.False(order.TransitionTo(OrderStatus.Failed, reasonCode: null));

        Assert.Equal("TimedOut", order.StatusReasonCode);
    }

    [Fact]
    public void AnIllegalTransition_StillThrows_AndRecordsNothing()
    {
        var order = NewOrder(OrderStatus.Pending);

        Assert.Throws<InvalidOrderStatusTransitionException>(() => order.TransitionTo(OrderStatus.Compensated, "PaymentDeclined"));

        Assert.Null(order.StatusReasonCode);
    }

    [Theory]
    [InlineData(OrderStatus.Shipped)]
    [InlineData(OrderStatus.Completed)]
    public void AShippedOrCompletedOrder_RecordsATrackingNumber_Once(OrderStatus status)
    {
        var order = NewOrder(status);

        Assert.True(order.RecordTrackingNumber("FSC1"));
        Assert.False(order.RecordTrackingNumber("FSC1"));
        Assert.True(order.RecordTrackingNumber("FSC2"));

        Assert.Equal("FSC2", order.TrackingNumber);
    }

    [Theory]
    [InlineData(OrderStatus.Pending)]
    [InlineData(OrderStatus.PaymentCharged)]
    [InlineData(OrderStatus.Compensated)]
    public void AnOrderThatHasNotShipped_RefusesATrackingNumber(OrderStatus status)
    {
        var order = NewOrder(status);

        Assert.Throws<InvalidOperationException>(() => order.RecordTrackingNumber("FSC1"));
        Assert.Null(order.TrackingNumber);
    }

    private static Order NewOrder(OrderStatus status) =>
        new() { Id = Guid.NewGuid(), CustomerId = "customer-1", Status = status };
}
