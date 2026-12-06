using BuildingBlocks.Observability;
using MeshLoom.Testing;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Logging.Abstractions;
using OrderFulfillment.Orchestrator.Clients;
using OrderFulfillment.Orchestrator.Messaging;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>
/// The saga's business metrics (Milestone 6). The orchestrator function records nothing (it
/// replays); it hands its final status update what the metrics need, and the activity records
/// saga.completed, saga.duration, saga.step_timeouts and saga.compensation_failures.
/// </summary>
public sealed class SagaMetricsTests
{
    private static readonly SagaTimeouts Timeouts = new(TimeSpan.FromMinutes(7), TimeSpan.FromMinutes(3));

    [Fact]
    public async Task OnlyTheFinalStatusUpdate_CarriesTheStartTime_AndTheHappyPathNoTimeout()
    {
        var context = Context();
        context.Reply(SagaEvents.InventoryResult, new InventoryResult(Guid.NewGuid(), true, Guid.NewGuid(), null));
        context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), true, Guid.NewGuid(), null));
        context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), true, Guid.NewGuid(), "FSC1", new DateOnly(2026, 10, 7), null));

        await OrderFulfillmentSaga.Run(context);

        var changes = StatusChanges(context);
        Assert.All(changes[..^1], change => Assert.Null(change.SagaStartedAtUtc));
        var final = changes[^1];
        Assert.Equal("Completed", final.Status);
        Assert.Equal(context.CurrentUtcDateTime, final.SagaStartedAtUtc);
        Assert.Null(final.TimedOutStep);
        Assert.False(final.CompensationFailed);
    }

    [Fact]
    public async Task APaymentTimeout_IsNamedOnTheFinalStatusUpdate()
    {
        var context = Context();
        context.Reply(SagaEvents.InventoryResult, new InventoryResult(Guid.NewGuid(), true, Guid.NewGuid(), null));
        context.Reply(SagaEvents.RefundResult, new RefundResult(Guid.NewGuid(), []));
        context.Reply(SagaEvents.ReleaseResult, new ReleaseResult(Guid.NewGuid(), Guid.NewGuid(), true));

        await OrderFulfillmentSaga.Run(context);

        var final = StatusChanges(context)[^1];
        Assert.Equal("Compensated", final.Status);
        Assert.Equal("payment", final.TimedOutStep);
        Assert.False(final.CompensationFailed);
    }

    [Fact]
    public async Task ACompensationThatNeverReplies_IsAFailure_NotAStepTimeout()
    {
        var context = Context();
        context.Reply(SagaEvents.InventoryResult, new InventoryResult(Guid.NewGuid(), true, Guid.NewGuid(), null));
        context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Declined."));

        // No ReleaseResult: the release times out.
        await OrderFulfillmentSaga.Run(context);

        var final = StatusChanges(context)[^1];
        Assert.Equal("Failed", final.Status);
        Assert.True(final.CompensationFailed);
        Assert.Null(final.TimedOutStep);
    }

    [Fact]
    public async Task TheFinalStatusActivity_RecordsTheSagaMetrics()
    {
        using var metrics = new MetricCapture(BusinessMetrics.MeterName);
        var started = new DateTime(2026, 10, 5, 12, 0, 0, DateTimeKind.Utc);
        var clock = new FixedClock(new DateTimeOffset(started.AddSeconds(12.5)));
        var activities = Activities(clock);
        var orderId = Guid.NewGuid();

        await activities.UpdateOrderStatusAsync(new OrderStatusChange(orderId, "PaymentCharged", null), CancellationToken.None);
        Assert.DoesNotContain(metrics.Measurements, m => m.Name.StartsWith("saga.", StringComparison.Ordinal));

        await activities.UpdateOrderStatusAsync(
            new OrderStatusChange(orderId, "Compensated", "Timed out.", StatusReasonCode: "TimedOut", SagaStartedAtUtc: started, TimedOutStep: "payment"),
            CancellationToken.None);
        await activities.UpdateOrderStatusAsync(
            new OrderStatusChange(orderId, "Failed", "Compensation did not complete.", SagaStartedAtUtc: started, CompensationFailed: true),
            CancellationToken.None);

        Assert.Contains((BusinessMetrics.SagaCompletedName, 1.0, "status=Compensated"), metrics.Measurements);
        Assert.Contains((BusinessMetrics.SagaDurationName, 12.5, "status=Compensated"), metrics.Measurements);
        Assert.Contains((BusinessMetrics.SagaStepTimeoutsName, 1.0, "step=payment"), metrics.Measurements);
        Assert.Contains((BusinessMetrics.SagaCompletedName, 1.0, "status=Failed"), metrics.Measurements);
        Assert.Contains((BusinessMetrics.SagaCompensationFailuresName, 1.0, string.Empty), metrics.Measurements);
        // Two completions, two durations, a timeout, a compensation failure. Only the saga.*
        // instruments: the listener is process-wide, and other tests record erp.submissions.
        Assert.Equal(6, metrics.Measurements.Count(m => m.Name.StartsWith("saga.", StringComparison.Ordinal)));
    }

    private static FulfillmentActivities Activities(TimeProvider clock) => new(
        new NoSender(),
        new OrdersApiClient(new HttpClient(new StubApiHandler()) { BaseAddress = new Uri("http://orders-api/") }),
        NullLogger<FulfillmentActivities>.Instance,
        clock);

    private static List<OrderStatusChange> StatusChanges(FakeOrchestrationContext context) =>
        context.ActivityCalls.Where(call => call.Name == FulfillmentActivities.UpdateOrderStatus).Select(call => (OrderStatusChange)call.Input!).ToList();

    private static FakeOrchestrationContext Context() => new(
        new FulfillmentInput(Guid.NewGuid(), "customer-1", 59.97m, [new FulfillmentLine(Guid.NewGuid(), 3)], "Ada Lovelace", "1 Analytical Engine Way", Timeouts),
        new CapturingLoggerProvider());

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed class NoSender : ICommandSender
    {
        public Task SendAsync<T>(string queueName, T command, Guid correlationId, TimeSpan? timeToLive, CancellationToken cancellationToken)
            where T : Integration.EventBus.IIntegrationCommand => Task.CompletedTask;
    }
}
