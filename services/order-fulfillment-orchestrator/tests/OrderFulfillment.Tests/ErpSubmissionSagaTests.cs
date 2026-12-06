using System.Text.Json;
using MeshLoom.Testing.Workers;
using Microsoft.DurableTask;
using Microsoft.Extensions.Logging;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>
/// Milestone 7b, the saga's side of the ERP hand-off (docs/adr/0030): after the Completed status
/// update, one SendSubmitOrderToErp activity and nothing awaited after it; a send that fails its
/// retries is alerted and the saga still finishes Completed; a Failed or Compensated order never
/// reaches the ERP.
/// </summary>
public sealed class ErpSubmissionSagaTests
{
    private static readonly SagaTimeouts Timeouts = new(TimeSpan.FromMinutes(7), TimeSpan.FromMinutes(3));
    private static readonly DateTimeOffset OrderedAt = new(2026, 11, 29, 22, 15, 0, TimeSpan.Zero);

    [Fact]
    public async Task ACompletedOrder_IsSentToTheErp_RightAfterTheCompletedStatus_AndNothingIsAwaitedAfterIt()
    {
        var context = CompletingContext();

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(new FulfillmentOutcome("Completed", null, "FSC1"), outcome);
        Assert.Equal(["status:Completed", "activity:SendSubmitOrderToErp"], context.Journal[^2..]);
        Assert.Equal(3, context.Timers.Count); // the three steps' waits; none for the ERP
        Assert.Equal("Completed", Assert.IsType<SagaProgress>(context.CustomStatuses[^1]).Step);
    }

    [Fact]
    public async Task TheErpSubmission_CarriesTheCompletedOrder_AndNoAddressOrToken()
    {
        var context = CompletingContext();

        await OrderFulfillmentSaga.Run(context);

        var submission = ErpSubmissionOf(context);
        var input = Input();
        Assert.Equal(input.OrderId, submission.OrderId);
        Assert.Equal("customer-1", submission.CustomerId);
        Assert.Equal("Ada Lovelace", submission.CustomerName);
        Assert.Equal(59.97m, submission.TotalAmount);
        Assert.Equal(OrderedAt, submission.OrderedAtUtc);
        Assert.Equal(new DateTimeOffset(context.CurrentUtcDateTime), submission.CompletedAtUtc);
        Assert.Equal(input.Lines, submission.Lines);

        var stored = JsonSerializer.Serialize(submission);
        Assert.DoesNotContain("Analytical Engine", stored);
        Assert.DoesNotContain("ShippingAddress", stored);
        Assert.DoesNotContain("PaymentMethodToken", stored);
    }

    /// <summary>An instance started before 7b has no order date in its input; the saga's own start
    /// stands in (CurrentUtcDateTime when the run began, the same on every replay).</summary>
    [Fact]
    public async Task AnInputFromBefore7b_UsesTheSagasStart_AsTheOrderDate()
    {
        var context = CompletingContext(Input() with { OrderedAtUtc = null });

        await OrderFulfillmentSaga.Run(context);

        Assert.Equal(new DateTimeOffset(context.CurrentUtcDateTime), ErpSubmissionOf(context).OrderedAtUtc);
    }

    [Fact]
    public async Task ASendThatFailsItsRetries_IsAlerted_AndTheSagaStillEndsCompleted()
    {
        var context = CompletingContext();
        context.ActivityResult = (name, _) => name switch
        {
            FulfillmentActivities.UpdateOrderStatus => true,
            FulfillmentActivities.SendSubmitOrderToErp => throw ActivityFailure(name),
            _ => null,
        };

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal("Completed", outcome.Status);
        Assert.Equal(["InventoryReserved", "PaymentCharged", "Shipped", "Completed"], context.StatusUpdates);
        Assert.Equal(["status:Completed", "activity:SendSubmitOrderToErp", "activity:RecordErpSubmissionNotSent"], context.Journal[^3..]);
        Assert.Equal(context.ActivityCalls[^1].Input, Input().OrderId);
        var alert = Assert.Single(context.Logs, e => e.EventId == SagaLogEvents.ErpSubmissionNotSent);
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Contains(Input().OrderId.ToString(), alert.Message);
        Assert.Equal(Input().OrderId, alert.ScopeValue("OrderId"));
        Assert.DoesNotContain(context.Logs, e => e.EventId == SagaLogEvents.CommandNotSent);
    }

    /// <summary>The send is retried by Durable like every activity (the policy is passed); only the
    /// not-sent metric's activity runs without it, being only a metric.</summary>
    [Fact]
    public async Task TheSend_UsesTheActivityRetryPolicy()
    {
        var context = CompletingContext();

        await OrderFulfillmentSaga.Run(context);

        Assert.Same(OrderFulfillmentSaga.ActivityRetry, context.ActivityOptions[FulfillmentActivities.SendSubmitOrderToErp]);
    }

    /// <summary>Orders.Api refused Completed (the order was changed by hand, so it isn't
    /// Completed): nothing goes to the ERP.</summary>
    [Fact]
    public async Task ARejectedCompletedStatus_SendsNothingToTheErp()
    {
        var context = CompletingContext();
        context.ActivityResult = (name, input) => name == FulfillmentActivities.UpdateOrderStatus
            ? ((OrderStatusChange)input!).Status != "Completed"
            : null;

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal("Completed", outcome.Status);
        Assert.DoesNotContain("activity:SendSubmitOrderToErp", context.Journal);
    }

    /// <summary>Only Completed orders reach the ERP: every Failed or Compensated ending, and a
    /// status update that fails the orchestration, sends nothing.</summary>
    [Theory]
    [InlineData("insufficient-stock")]
    [InlineData("inventory-timeout")]
    [InlineData("decline")]
    [InlineData("payment-timeout")]
    [InlineData("shipment-failure")]
    [InlineData("shipment-timeout")]
    [InlineData("compensation-failed")]
    [InlineData("compensation-not-sent")]
    [InlineData("forward-command-not-sent")]
    [InlineData("no-shipping-details")]
    public async Task AFailedOrCompensatedOrder_NeverReachesTheErp(string path)
    {
        var context = path == "no-shipping-details" ? Context(Input() with { ShippingAddress = null }) : Context();
        switch (path)
        {
            case "insufficient-stock":
                context.Reply(SagaEvents.InventoryResult, new InventoryResult(Guid.NewGuid(), false, null, "Insufficient stock."));
                break;
            case "inventory-timeout":
                ReplyCompensations(context);
                break;
            case "decline":
                ReplyReserved(context);
                context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Declined."));
                ReplyCompensations(context);
                break;
            case "payment-timeout":
                ReplyReserved(context);
                ReplyCompensations(context);
                break;
            case "shipment-failure":
                ReplyReserved(context);
                ReplyCharged(context);
                context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), false, null, null, null, "Rejected."));
                ReplyCompensations(context);
                break;
            case "shipment-timeout":
                ReplyReserved(context);
                ReplyCharged(context);
                ReplyCompensations(context);
                break;
            case "compensation-failed":
                ReplyReserved(context);
                context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Declined."));
                break; // no ReleaseResult: the release times out
            case "compensation-not-sent":
                ReplyReserved(context);
                context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Declined."));
                context.ActivityResult = (name, _) => name switch
                {
                    FulfillmentActivities.UpdateOrderStatus => true,
                    FulfillmentActivities.SendReleaseInventory => throw ActivityFailure(name),
                    _ => null,
                };
                break;
            case "forward-command-not-sent":
                ReplyReserved(context);
                ReplyCompensations(context);
                context.ActivityResult = (name, _) => name switch
                {
                    FulfillmentActivities.UpdateOrderStatus => true,
                    FulfillmentActivities.SendChargePayment => throw ActivityFailure(name),
                    _ => null,
                };
                break;
        }

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.NotEqual("Completed", outcome.Status);
        Assert.DoesNotContain(context.Journal, entry => entry.Contains("Erp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AStatusUpdateThatFailsTheOrchestration_SendsNothingToTheErp()
    {
        var context = CompletingContext();
        context.ActivityResult = (name, input) => name == FulfillmentActivities.UpdateOrderStatus && ((OrderStatusChange)input!).Status == "Completed"
            ? throw ActivityFailure(name)
            : name == FulfillmentActivities.UpdateOrderStatus ? true : null;

        await Assert.ThrowsAsync<TaskFailedException>(() => OrderFulfillmentSaga.Run(context));

        Assert.DoesNotContain("activity:SendSubmitOrderToErp", context.Journal);
    }

    private static ErpSubmission ErpSubmissionOf(FakeOrchestrationContext context) =>
        (ErpSubmission)Assert.Single(context.ActivityCalls, call => call.Name == FulfillmentActivities.SendSubmitOrderToErp).Input!;

    private static FakeOrchestrationContext CompletingContext(FulfillmentInput? input = null)
    {
        var context = Context(input);
        ReplyReserved(context);
        ReplyCharged(context);
        context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), true, Guid.NewGuid(), "FSC1", new DateOnly(2026, 12, 3), null));
        return context;
    }

    private static void ReplyReserved(FakeOrchestrationContext context) =>
        context.Reply(SagaEvents.InventoryResult, new InventoryResult(Guid.NewGuid(), true, Guid.NewGuid(), null));

    private static void ReplyCharged(FakeOrchestrationContext context) =>
        context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), true, Guid.NewGuid(), null));

    private static void ReplyCompensations(FakeOrchestrationContext context)
    {
        context.Reply(SagaEvents.ReleaseResult, new ReleaseResult(Guid.NewGuid(), Guid.NewGuid(), true));
        context.Reply(SagaEvents.RefundResult, new RefundResult(Guid.NewGuid(), []));
        context.Reply(SagaEvents.CancelResult, new CancelShipmentResult(Guid.NewGuid(), null, false));
    }

    private static TaskFailedException ActivityFailure(string name) =>
        new(name, 0, new TaskFailureDetails("HttpRequestException", "Connection refused", null, null, null));

    private static FulfillmentInput Input() => new(
        Guid.Parse("4f0b7a3c-2d9e-4c1b-8a6f-5e3d2c1b0a99"),
        "customer-1",
        59.97m,
        [new FulfillmentLine(Guid.Parse("11111111-2222-3333-4444-555555555555"), 3, 19.99m)],
        "Ada Lovelace",
        "1 Analytical Engine Way",
        Timeouts,
        OrderedAt);

    private static FakeOrchestrationContext Context(FulfillmentInput? input = null) => new(input ?? Input(), new CapturingLoggerProvider());
}
