using System.Diagnostics;
using Integration.EventBus.EventGrid;
using MeshLoom.Testing;
using Orders.Infrastructure.Outbox;

namespace Orders.Api.Tests;

/// <summary>The Event Grid publish span and the CloudEvent's trace extension, without
/// containers (Milestone 6).</summary>
public sealed class EventGridPublishTraceTests : IDisposable
{
    private readonly ActivityCapture _listening = new("MeshLoom");

    public void Dispose() => _listening.Dispose();

    [Fact]
    public void ThePublishSpan_IsAChildOfTheRowsCapturedContext_AndTaggedWithTheOrder()
    {
        var captured = new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.Recorded);
        var orderId = Guid.NewGuid();
        var row = Row(orderId, $"00-{captured.TraceId}-{captured.SpanId}-01");

        using var publish = EventGridOutboxDispatcher.StartPublishActivity(row, "order-events")!;

        Assert.Equal(ActivityKind.Producer, publish.Kind);
        Assert.Equal("order-events publish", publish.DisplayName);
        Assert.Equal(captured.TraceId, publish.TraceId);
        Assert.Equal(captured.SpanId, publish.ParentSpanId);
        Assert.Equal(orderId.ToString(), publish.GetTagItem("order.id"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("garbage")]
    public void ARowWithoutUsableContext_GetsATraceOfItsOwn(string? traceParent)
    {
        Activity.Current = null;

        using var publish = EventGridOutboxDispatcher.StartPublishActivity(Row(Guid.NewGuid(), traceParent), "order-events")!;

        Assert.NotNull(publish);
        Assert.Equal(default, publish.ParentSpanId);
    }

    [Fact]
    public void TheCloudEvent_CarriesTraceparent_OnlyWhenGivenOne()
    {
        var notification = new EventGridNotification(Guid.NewGuid(), "MeshLoom.Orders.OrderPlaced.v1", "orders/x", DateTimeOffset.UtcNow, "{}");
        var traceParent = $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-01";

        Assert.Equal(traceParent, EventGridOutboxDispatcher.ToCloudEvent(notification, traceParent).ExtensionAttributes["traceparent"]);
        Assert.Empty(EventGridOutboxDispatcher.ToCloudEvent(notification).ExtensionAttributes);
    }

    private static EventGridOutboxMessage Row(Guid orderId, string? traceParent) => new()
    {
        EventId = Guid.NewGuid(),
        EventType = "MeshLoom.Orders.OrderPlaced.v1",
        Subject = $"orders/{orderId}",
        PayloadJson = "{}",
        OccurredAtUtc = DateTimeOffset.UtcNow,
        TraceParent = traceParent,
    };
}
