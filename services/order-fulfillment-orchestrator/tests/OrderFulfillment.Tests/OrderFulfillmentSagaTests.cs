using Microsoft.DurableTask;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Logging;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Saga;
using Orders.Contracts;

namespace OrderFulfillment.Tests;

/// <summary>
/// The orchestrator as plain code against <see cref="FakeOrchestrationContext"/>: which commands
/// it sends, in which order, which statuses it sets, what it compensates, and what it does when a
/// reply never comes. Each reply is scripted per event name; an unscripted one times out.
/// </summary>
public sealed class OrderFulfillmentSagaTests
{
    private static readonly SagaTimeouts Timeouts = new(TimeSpan.FromMinutes(7), TimeSpan.FromMinutes(3));

    [Fact]
    public async Task HappyPath_ReservesChargesShipsAndCompletes_InThatOrder()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        ReplyShipmentArranged(context, "FSC555000111222");

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(
            [
                "activity:SendReserveInventory", "wait:InventoryResult", "status:InventoryReserved",
                "activity:SendChargePayment", "wait:PaymentResult", "status:PaymentCharged",
                "activity:SendArrangeShipment", "wait:ShipmentResult", "status:Shipped",
                "status:Completed",
                "activity:SendSubmitOrderToErp", // Milestone 7b: fire and forget, nothing awaited after it
            ],
            context.Journal);
        Assert.Equal(new FulfillmentOutcome("Completed", null, "FSC555000111222"), outcome);
        Assert.Contains(context.ActivityCalls, call => call.Input is OrderStatusChange { Status: "Shipped", Reason: "Tracking number FSC555000111222." });
        Assert.DoesNotContain(context.Journal, entry => entry.Contains("Refund") || entry.Contains("Release"));
    }

    [Fact]
    public async Task EveryStep_WaitsWithTheTimeoutsFromTheInput()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), false, null, null, null, "Rejected."));
        ReplyCompensations(context);

        await OrderFulfillmentSaga.Run(context);

        // Three steps with the step timeout, then refund, release and cancel with the compensation one.
        Assert.Equal([Timeouts.Step, Timeouts.Step, Timeouts.Step, Timeouts.Compensation, Timeouts.Compensation, Timeouts.Compensation], context.Timers);
    }

    [Fact]
    public async Task PerStepTimeouts_OverrideTheStepTimeout_ForTheirStepOnly()
    {
        var timeouts = Timeouts with { Payment = TimeSpan.FromSeconds(20) };
        var context = Context(Input() with { Timeouts = timeouts });
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        ReplyShipmentArranged(context, "FSC1");

        await OrderFulfillmentSaga.Run(context);

        Assert.Equal([Timeouts.Step, TimeSpan.FromSeconds(20), Timeouts.Step], context.Timers);
    }

    [Fact]
    public async Task InsufficientStock_FailsTheOrder_WithoutCompensation()
    {
        var context = Context();
        context.Reply(SagaEvents.InventoryResult, new InventoryResult(Guid.NewGuid(), false, null, "Insufficient stock for one or more lines."));

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(["activity:SendReserveInventory", "wait:InventoryResult", "status:Failed"], context.Journal);
        Assert.Equal(new FulfillmentOutcome("Failed", "Insufficient stock for one or more lines."), outcome);
    }

    [Fact]
    public async Task Decline_ReleasesTheReservation_AndEndsCompensated()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Amount 5084.00 USD exceeds the gateway's 5000.00 USD limit."));
        ReplyCompensations(context);

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(
            [
                "activity:SendReserveInventory", "wait:InventoryResult", "status:InventoryReserved",
                "activity:SendChargePayment", "wait:PaymentResult",
                "activity:SendReleaseInventory", "wait:ReleaseResult", "status:Compensated",
            ],
            context.Journal);
        Assert.Equal("Compensated", outcome.Status);
        Assert.Equal("Amount 5084.00 USD exceeds the gateway's 5000.00 USD limit.", outcome.Reason);
        Assert.Contains(context.ActivityCalls, call => call.Name == FulfillmentActivities.SendReleaseInventory && (Guid)call.Input! == OrderId(context));
    }

    [Fact]
    public async Task ShipmentFailure_RefundsReleasesAndCancelsTheShipment_AndEndsCompensated()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), false, null, null, null, "The carrier cannot deliver to this address."));
        ReplyCompensations(context);

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(
            [
                "activity:SendReserveInventory", "wait:InventoryResult", "status:InventoryReserved",
                "activity:SendChargePayment", "wait:PaymentResult", "status:PaymentCharged",
                "activity:SendArrangeShipment", "wait:ShipmentResult",
                "activity:SendRefundPayment", "activity:SendReleaseInventory", "activity:SendCancelShipment",
                "wait:RefundResult", "wait:ReleaseResult", "wait:CancelResult",
                "status:Compensated",
            ],
            context.Journal);
        Assert.Equal(new FulfillmentOutcome("Compensated", "The carrier cannot deliver to this address."), outcome);
        Assert.DoesNotContain("Shipped", context.StatusUpdates);
    }

    [Fact]
    public async Task InventoryTimeout_ReleasesWhateverWasReserved_AndFailsTheOrder()
    {
        // Pending can't go to Compensated, so a compensated first step ends Failed.
        var context = Context();
        ReplyCompensations(context);

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(
            ["activity:SendReserveInventory", "wait:InventoryResult", "activity:SendReleaseInventory", "wait:ReleaseResult", "status:Failed"],
            context.Journal);
        Assert.Equal(new FulfillmentOutcome("Failed", "Timed out waiting for the inventory reservation."), outcome);
        Assert.Contains(context.Logs, e => e.EventId == SagaLogEvents.StepTimedOut);
    }

    [Fact]
    public async Task PaymentTimeout_RefundsAndReleases_BecauseTheChargeMayLandLate()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyCompensations(context);

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(
            [
                "activity:SendReserveInventory", "wait:InventoryResult", "status:InventoryReserved",
                "activity:SendChargePayment", "wait:PaymentResult",
                "activity:SendRefundPayment", "activity:SendReleaseInventory", "wait:RefundResult", "wait:ReleaseResult",
                "status:Compensated",
            ],
            context.Journal);
        Assert.Equal(new FulfillmentOutcome("Compensated", "Timed out waiting for the payment."), outcome);
    }

    [Fact]
    public async Task ShipmentTimeout_RefundsReleasesAndCancelsTheShipment()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        ReplyCompensations(context);

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(new FulfillmentOutcome("Compensated", "Timed out waiting for the shipment."), outcome);
        Assert.Equal(
            ["InventoryReserved", "PaymentCharged", "Compensated"],
            context.StatusUpdates);
        Assert.Contains("activity:SendRefundPayment", context.Journal);
        Assert.Contains("activity:SendReleaseInventory", context.Journal);
        Assert.Contains("activity:SendCancelShipment", context.Journal);
    }

    [Fact]
    public async Task DeclineOrPaymentTimeout_NeverCancelsAShipment()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyCompensations(context);

        await OrderFulfillmentSaga.Run(context);

        Assert.DoesNotContain("activity:SendCancelShipment", context.Journal);
    }

    [Fact]
    public async Task CompensationWithoutReply_EndsFailed_WithTheAlertableCompensationFailedLog()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), false, null, null, null, "Rejected."));
        context.Reply(SagaEvents.RefundResult, new RefundResult(Guid.NewGuid(), [Guid.NewGuid()]));
        context.Reply(SagaEvents.CancelResult, new CancelShipmentResult(Guid.NewGuid(), null, false));
        // No ReleaseResult: the release times out.

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal("Failed", outcome.Status);
        Assert.True(outcome.CompensationFailed);
        Assert.Equal(["InventoryReserved", "PaymentCharged", "Failed"], context.StatusUpdates);
        var alert = Assert.Single(context.Logs, e => e.EventId == SagaLogEvents.CompensationFailed);
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Contains("ReleaseInventory", alert.Message);
        Assert.DoesNotContain("RefundPayment", alert.Message);
        Assert.DoesNotContain("CancelShipment", alert.Message);
        Assert.Contains(OrderId(context).ToString(), alert.Message);
    }

    [Fact]
    public async Task CompensationThatCannotBeSent_EndsFailed_WithoutWaitingForItsReply()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Declined."));
        context.ActivityResult = (name, _) => name switch
        {
            FulfillmentActivities.UpdateOrderStatus => true,
            FulfillmentActivities.SendReleaseInventory => throw ActivityFailure(name),
            _ => null,
        };

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.True(outcome.CompensationFailed);
        Assert.Equal("Failed", outcome.Status);
        Assert.DoesNotContain("wait:ReleaseResult", context.Journal);
        Assert.Contains(context.Logs, e => e.EventId == SagaLogEvents.CommandNotSent);
        Assert.Single(context.Logs, e => e.EventId == SagaLogEvents.CompensationFailed);
    }

    [Fact]
    public async Task ForwardCommandThatCannotBeSent_IsCompensatedLikeATimeout()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyCompensations(context);
        context.ActivityResult = (name, _) => name switch
        {
            FulfillmentActivities.UpdateOrderStatus => true,
            FulfillmentActivities.SendChargePayment => throw ActivityFailure(name),
            _ => null,
        };

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.DoesNotContain("wait:PaymentResult", context.Journal);
        Assert.Equal("Compensated", outcome.Status);
        Assert.Contains("activity:SendRefundPayment", context.Journal);
        Assert.Contains("activity:SendReleaseInventory", context.Journal);
    }

    [Fact]
    public async Task OrderWithoutShippingDetails_FailsWithoutSendingAnything()
    {
        var context = Context(Input() with { ShippingAddress = null });

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal(["status:Failed"], context.Journal);
        Assert.Equal("Order is missing shipping details.", outcome.Reason);
    }

    [Fact]
    public async Task RejectedStatusUpdate_IsLogged_AndTheSagaCarriesOn()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        ReplyShipmentArranged(context, "FSC1");
        context.ActivityResult = (name, input) => name == FulfillmentActivities.UpdateOrderStatus
            ? ((OrderStatusChange)input!).Status != "PaymentCharged"
            : null;

        var outcome = await OrderFulfillmentSaga.Run(context);

        Assert.Equal("Completed", outcome.Status);
        Assert.Contains(context.Logs, e => e.EventId == SagaLogEvents.StatusUpdateRejected && e.Message.Contains("PaymentCharged"));
    }

    [Fact]
    public async Task StatusUpdateFailingAfterItsRetries_LogsTheAlert_ThenFailsTheOrchestration()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        context.ActivityResult = (name, input) => name == FulfillmentActivities.UpdateOrderStatus && ((OrderStatusChange)input!).Status == "PaymentCharged"
            ? throw ActivityFailure(name)
            : name == FulfillmentActivities.UpdateOrderStatus ? true : null;

        await Assert.ThrowsAsync<TaskFailedException>(() => OrderFulfillmentSaga.Run(context));

        var alert = Assert.Single(context.Logs, e => e.EventId == SagaLogEvents.OrderStatusUpdateFailed);
        Assert.Equal(LogLevel.Error, alert.Level);
        Assert.Contains(OrderId(context).ToString(), alert.Message);
        Assert.Contains("PaymentCharged", alert.Message);
        Assert.DoesNotContain("activity:SendArrangeShipment", context.Journal);
    }

    [Fact]
    public async Task CustomStatus_ShowsTheStepInProgress()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        ReplyShipmentArranged(context, "FSC1");

        await OrderFulfillmentSaga.Run(context);

        Assert.Equal(
            ["ReservingInventory", "ChargingPayment", "ArrangingShipment", "Completed"],
            context.CustomStatuses.Cast<SagaProgress>().Select(p => p.Step));
    }

    [Fact]
    public async Task TheSagaLogsWithTheOrderIdInScope()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        ReplyShipmentArranged(context, "FSC1");

        await OrderFulfillmentSaga.Run(context);

        Assert.NotEmpty(context.Logs);
        Assert.All(context.Logs, e => Assert.Equal(OrderId(context), e.ScopeValue("OrderId")));
    }

    /// <summary>
    /// Milestone 4b: the token must not appear in anything the task hub stores. Starting from an
    /// OrderPlaced that still carries one (as a pre-4b message would), serialize the orchestration
    /// input and every activity input and output, on the happy path and on every compensation path,
    /// and look for it.
    /// </summary>
    [Theory]
    [InlineData("completed")]
    [InlineData("declined")]
    [InlineData("shipment-failed")]
    [InlineData("payment-timeout")]
    public async Task ThePaymentToken_IsInNoInputOrOutputTheTaskHubStores(string path)
    {
        const string token = "pm_live_visa_4000056655665556";
        var order = new Integration.EventBus.Events.OrderPlaced(
            Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer-1", 59.97m,
            [new Integration.EventBus.Events.OrderPlacedLineItem(Guid.NewGuid(), 3, 19.99m)],
            PaymentMethodToken: token, RecipientName: "Ada Lovelace", ShippingAddress: "1 Analytical Engine Way");
        var input = FulfillmentInput.From(order, Timeouts);
        var context = Context(input);
        ReplyInventoryReserved(context);
        ReplyCompensations(context);
        if (path != "payment-timeout")
        {
            context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), path != "declined", Guid.NewGuid(), path == "declined" ? "Declined." : null));
        }

        context.Reply(SagaEvents.ShipmentResult, path == "shipment-failed"
            ? new ShipmentResult(Guid.NewGuid(), false, null, null, null, "Rejected.")
            : new ShipmentResult(Guid.NewGuid(), true, Guid.NewGuid(), "FSC1", new DateOnly(2026, 10, 7), null));

        var outcome = await OrderFulfillmentSaga.Run(context);

        var stored = new List<object?> { input, outcome };
        stored.AddRange(context.ActivityCalls.Select(call => call.Input));
        stored.AddRange(context.ActivityCalls.Select(call => context.ActivityResult(call.Name, call.Input)));
        stored.AddRange(context.CustomStatuses);
        var serialized = string.Join("\n", stored.Select(item => System.Text.Json.JsonSerializer.Serialize(item)));
        Assert.Contains(FulfillmentActivities.SendChargePayment, context.ActivityCalls.Select(call => call.Name));
        Assert.DoesNotContain(token, serialized);
        Assert.DoesNotContain(token[..^4], serialized);
    }

    /// <summary>Milestone 5: the Shipped update carries the tracking number for Orders.Api to
    /// persist; no other update does.</summary>
    [Fact]
    public async Task TheShippedStatusUpdate_CarriesTheTrackingNumber_AndNoReasonCode()
    {
        var context = Context();
        ReplyInventoryReserved(context);
        ReplyPaymentCharged(context);
        ReplyShipmentArranged(context, "FSC777");

        await OrderFulfillmentSaga.Run(context);

        var changes = StatusChanges(context);
        Assert.Equal("FSC777", Assert.Single(changes, c => c.Status == "Shipped").TrackingNumber);
        Assert.All(changes.Where(c => c.Status != "Shipped"), c => Assert.Null(c.TrackingNumber));
        Assert.All(changes, c => Assert.Null(c.StatusReasonCode));
    }

    /// <summary>Milestone 5: every Failed or Compensated ending names its reason as a code, which
    /// Orders.Api turns into customer-safe text; the internal reason stays in Reason.</summary>
    [Theory]
    [InlineData("insufficient-stock", "Failed", OrderStatusReasonCodes.InsufficientStock)]
    [InlineData("inventory-timeout", "Failed", OrderStatusReasonCodes.TimedOut)]
    [InlineData("decline", "Compensated", OrderStatusReasonCodes.PaymentDeclined)]
    [InlineData("payment-timeout", "Compensated", OrderStatusReasonCodes.TimedOut)]
    [InlineData("shipment-failure", "Compensated", OrderStatusReasonCodes.ShippingUnavailable)]
    [InlineData("shipment-timeout", "Compensated", OrderStatusReasonCodes.TimedOut)]
    [InlineData("compensation-failed", "Failed", OrderStatusReasonCodes.ProcessingError)]
    [InlineData("no-shipping-details", "Failed", OrderStatusReasonCodes.ProcessingError)]
    public async Task EveryFailedOrCompensatedEnding_SendsItsReasonCode(string path, string finalStatus, string expectedCode)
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
                ReplyInventoryReserved(context);
                context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Declined."));
                ReplyCompensations(context);
                break;
            case "payment-timeout":
                ReplyInventoryReserved(context);
                ReplyCompensations(context);
                break;
            case "shipment-failure":
                ReplyInventoryReserved(context);
                ReplyPaymentCharged(context);
                context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), false, null, null, null, "Rejected."));
                ReplyCompensations(context);
                break;
            case "shipment-timeout":
                ReplyInventoryReserved(context);
                ReplyPaymentCharged(context);
                ReplyCompensations(context);
                break;
            case "compensation-failed":
                ReplyInventoryReserved(context);
                context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), false, null, "Declined."));
                // No ReleaseResult: the release times out.
                break;
        }

        await OrderFulfillmentSaga.Run(context);

        var last = StatusChanges(context)[^1];
        Assert.Equal(finalStatus, last.Status);
        Assert.Equal(expectedCode, last.StatusReasonCode);
        Assert.Contains(last.StatusReasonCode, OrderStatusReasonCodes.All);
    }

    private static List<OrderStatusChange> StatusChanges(FakeOrchestrationContext context) =>
        context.ActivityCalls.Where(call => call.Name == FulfillmentActivities.UpdateOrderStatus).Select(call => (OrderStatusChange)call.Input!).ToList();

    private static FulfillmentInput Input() => new(
        Guid.Parse("7d1c4b52-0d8f-4f31-9a8e-1e6b2f0c9a01"),
        "customer-1",
        59.97m,
        [new FulfillmentLine(Guid.NewGuid(), 3)],
        "Ada Lovelace",
        "1 Analytical Engine Way",
        Timeouts);

    private static FakeOrchestrationContext Context(FulfillmentInput? input = null) => new(input ?? Input(), new CapturingLoggerProvider());

    private static Guid OrderId(FakeOrchestrationContext context) => Guid.Parse(context.InstanceId);

    private static void ReplyInventoryReserved(FakeOrchestrationContext context) =>
        context.Reply(SagaEvents.InventoryResult, new InventoryResult(Guid.NewGuid(), true, Guid.NewGuid(), null));

    private static void ReplyPaymentCharged(FakeOrchestrationContext context) =>
        context.Reply(SagaEvents.PaymentResult, new PaymentResult(Guid.NewGuid(), true, Guid.NewGuid(), null));

    private static void ReplyShipmentArranged(FakeOrchestrationContext context, string trackingNumber) =>
        context.Reply(SagaEvents.ShipmentResult, new ShipmentResult(Guid.NewGuid(), true, Guid.NewGuid(), trackingNumber, new DateOnly(2026, 10, 7), null));

    private static void ReplyCompensations(FakeOrchestrationContext context)
    {
        context.Reply(SagaEvents.RefundResult, new RefundResult(Guid.NewGuid(), []));
        context.Reply(SagaEvents.ReleaseResult, new ReleaseResult(Guid.NewGuid(), Guid.NewGuid(), true));
        context.Reply(SagaEvents.CancelResult, new CancelShipmentResult(Guid.NewGuid(), Guid.NewGuid(), true));
    }

    private static TaskFailedException ActivityFailure(string activity) =>
        new(activity, 1, new TaskFailureDetails("HttpRequestException", "Service Bus unavailable.", null, null, null));
}
