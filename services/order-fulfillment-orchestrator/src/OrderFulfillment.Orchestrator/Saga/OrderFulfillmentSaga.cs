using Microsoft.Azure.Functions.Worker;
using Microsoft.DurableTask;
using Microsoft.Extensions.Logging;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// The Order Fulfillment saga (Milestone 4): the single owner of an order's status from Pending
/// on. Each step is an activity that sends one command to a worker queue, then a wait for that
/// worker's reply as an external event, with a timeout:
/// <list type="number">
/// <item>ReserveInventory → InventoryReserved. A failure ends the order Failed.</item>
/// <item>ChargePayment → PaymentCharged. A decline releases the stock; a timeout also refunds
/// (the charge may land late). Either ends Compensated.</item>
/// <item>ArrangeShipment → Shipped. A failure or timeout refunds and releases; Compensated.</item>
/// <item>Completed.</item>
/// </list>
/// <para>
/// Deterministic, as an orchestrator must be: no I/O, clock or configuration reads outside
/// activities (timeouts come in the input; Durable timers use context.CurrentUtcDateTime), and
/// logging only through the replay-safe logger.
/// </para>
/// <para>
/// A reply that arrives after its step timed out is safe. Every compensation is keyed by OrderId
/// and idempotent, and a no-op when there's nothing to undo, so the saga can always send it
/// without knowing whether the step happened. The commands share their step's queue, so a release
/// sent after a reserve is handled after it. The reply relay drops replies for finished instances,
/// and replies for a step the saga already gave up on are never waited for.
/// </para>
/// </summary>
public static class OrderFulfillmentSaga
{
    public const string Name = "OrderFulfillmentOrchestrator";

    public const string Completed = "Completed";
    public const string Compensated = "Compensated";
    public const string Failed = "Failed";

    /// <summary>Retries for every activity: up to 5 attempts, 2 s doubling to at most 1 min. The
    /// activities' own HTTP and Service Bus clients retry too; this covers a dependency that's
    /// down for a few minutes.</summary>
    public static readonly TaskOptions ActivityRetry = TaskOptions.FromRetryPolicy(new RetryPolicy(
        maxNumberOfAttempts: 5,
        firstRetryInterval: TimeSpan.FromSeconds(2),
        backoffCoefficient: 2,
        maxRetryInterval: TimeSpan.FromMinutes(1)));

    [Function(Name)]
    public static Task<FulfillmentOutcome> Run([OrchestrationTrigger] TaskOrchestrationContext context) =>
        new SagaRun(context).RunAsync();

    private sealed class SagaRun(TaskOrchestrationContext context)
    {
        private readonly FulfillmentInput _input = context.GetInput<FulfillmentInput>()
            ?? throw new InvalidOperationException("The saga needs a FulfillmentInput.");

        private readonly ILogger _log = context.CreateReplaySafeLogger(typeof(OrderFulfillmentSaga));

        private Guid OrderId => _input.OrderId;

        public async Task<FulfillmentOutcome> RunAsync()
        {
            using var scope = _log.BeginScope(new Dictionary<string, object?> { ["OrderId"] = OrderId });
            _log.LogInformation(SagaLogEvents.SagaStarted, "SagaStarted: fulfilling order {OrderId} ({TotalAmount}).", OrderId, _input.TotalAmount);

            if (!_input.HasPaymentAndShippingDetails)
            {
                // Only an OrderPlaced from before Milestone 3a can lack these. Nothing was reserved.
                return await FinishAsync(Failed, "Order is missing payment or shipping details.");
            }

            // 1. Reserve inventory.
            Progress("ReservingInventory");
            var inventory = await SendAndWaitAsync<InventoryResult>(FulfillmentActivities.SendReserveInventory, _input, SagaEvents.InventoryResult);
            if (inventory is null)
            {
                // The reservation may still happen after the timeout, so release whatever the
                // order holds (a no-op if nothing). Pending can only go to Failed, not Compensated.
                return await CompensateAsync(refund: false, release: true, Failed, "Timed out waiting for the inventory reservation.");
            }

            if (!inventory.Reserved)
            {
                return await FinishAsync(Failed, inventory.Reason ?? "Inventory could not be reserved.");
            }

            await SetStatusAsync("InventoryReserved", reason: null);

            // 2. Charge payment.
            Progress("ChargingPayment");
            var payment = await SendAndWaitAsync<PaymentResult>(FulfillmentActivities.SendChargePayment, _input, SagaEvents.PaymentResult);
            if (payment is null)
            {
                // A late approval is possible, so refund as well (a no-op if nothing was charged).
                return await CompensateAsync(refund: true, release: true, Compensated, "Timed out waiting for the payment.");
            }

            if (!payment.Charged)
            {
                return await CompensateAsync(refund: false, release: true, Compensated, payment.Reason ?? "Payment declined.");
            }

            await SetStatusAsync("PaymentCharged", reason: null);

            // 3. Arrange shipment.
            Progress("ArrangingShipment");
            var shipment = await SendAndWaitAsync<ShipmentResult>(FulfillmentActivities.SendArrangeShipment, _input, SagaEvents.ShipmentResult);
            if (shipment is null)
            {
                return await CompensateAsync(refund: true, release: true, Compensated, "Timed out waiting for the shipment.");
            }

            if (!shipment.Arranged)
            {
                return await CompensateAsync(refund: true, release: true, Compensated, shipment.Reason ?? "The shipment could not be arranged.");
            }

            await SetStatusAsync("Shipped", $"Tracking number {shipment.TrackingNumber}.");

            // 4. Complete. A real system would complete on a delivery confirmation from the
            // carrier (another external event, with a much longer timeout); here it immediately
            // follows Shipped.
            return await FinishAsync(Completed, reason: null, shipment.TrackingNumber);
        }

        /// <summary>
        /// Sends the step's command, then waits for its reply. Null means no usable reply: the
        /// wait timed out, or the command couldn't be sent at all (the activity failed after its
        /// retries), which the caller treats the same way.
        /// </summary>
        private async Task<T?> SendAndWaitAsync<T>(string sendActivity, object activityInput, string eventName)
            where T : class
        {
            if (!await TrySendAsync(sendActivity, activityInput))
            {
                return null;
            }

            return await WaitForReplyAsync<T>(eventName, _input.Timeouts.Step);
        }

        private async Task<bool> TrySendAsync(string sendActivity, object activityInput)
        {
            try
            {
                await context.CallActivityAsync(sendActivity, activityInput, ActivityRetry);
                return true;
            }
            catch (TaskFailedException ex)
            {
                _log.LogError(
                    SagaLogEvents.CommandNotSent,
                    "CommandNotSent: {Activity} for order {OrderId} failed after its retries ({Error}).",
                    sendActivity,
                    OrderId,
                    ex.FailureDetails.ErrorMessage);
                return false;
            }
        }

        private async Task<T?> WaitForReplyAsync<T>(string eventName, TimeSpan timeout)
            where T : class
        {
            try
            {
                return await context.WaitForExternalEvent<T>(eventName, timeout);
            }
            catch (TaskCanceledException)
            {
                _log.LogWarning(
                    SagaLogEvents.StepTimedOut,
                    "StepTimedOut: no {EventName} for order {OrderId} within {Timeout}.",
                    eventName,
                    OrderId,
                    timeout);
                return null;
            }
        }

        /// <summary>
        /// Sends the compensating commands, waits for both replies, and ends the order in
        /// <paramref name="finalStatus"/>. If a compensation can't be sent or doesn't reply in
        /// time, the order ends Failed with the alertable CompensationFailed log instead. The saga
        /// never retries a compensation in a loop; the runbook in docs/architecture.md section 13
        /// covers what to do.
        /// </summary>
        private async Task<FulfillmentOutcome> CompensateAsync(bool refund, bool release, string finalStatus, string reason)
        {
            Progress("Compensating");

            // Both commands go out first, then both replies are awaited together, so the two
            // timeouts run concurrently. A reply that arrives before its wait starts is buffered
            // by Durable Functions and still received.
            var refundSent = refund && await TrySendAsync(FulfillmentActivities.SendRefundPayment, OrderId);
            var releaseSent = release && await TrySendAsync(FulfillmentActivities.SendReleaseInventory, OrderId);
            var refundWait = refundSent ? WaitForReplyAsync<RefundResult>(SagaEvents.RefundResult, _input.Timeouts.Compensation) : null;
            var releaseWait = releaseSent ? WaitForReplyAsync<ReleaseResult>(SagaEvents.ReleaseResult, _input.Timeouts.Compensation) : null;
            var refunded = !refund || (refundWait is not null && await refundWait is not null);
            var released = !release || (releaseWait is not null && await releaseWait is not null);

            if (refunded && released)
            {
                return await FinishAsync(finalStatus, reason);
            }

            var incomplete = string.Join(" and ", new[] { refunded ? null : "RefundPayment", released ? null : "ReleaseInventory" }.OfType<string>());
            _log.LogError(
                SagaLogEvents.CompensationFailed,
                "CompensationFailed: order {OrderId} could not be compensated ({Incomplete} was not sent or got no reply in time). It is left Failed and may still hold stock or a charge. Original reason: {Reason}",
                OrderId,
                incomplete,
                reason);
            var outcome = await FinishAsync(Failed, $"Compensation did not complete. {reason}");
            return outcome with { CompensationFailed = true };
        }

        private async Task<FulfillmentOutcome> FinishAsync(string status, string? reason, string? trackingNumber = null)
        {
            await SetStatusAsync(status, reason);
            Progress(status);
            _log.LogInformation(SagaLogEvents.SagaFinished, "SagaFinished: order {OrderId} ended {Status}. Reason: {Reason}", OrderId, status, reason);
            return new FulfillmentOutcome(status, reason, trackingNumber);
        }

        private async Task SetStatusAsync(string status, string? reason)
        {
            var applied = await context.CallActivityAsync<bool>(
                FulfillmentActivities.UpdateOrderStatus,
                new OrderStatusChange(OrderId, status, reason),
                ActivityRetry);
            if (!applied)
            {
                _log.LogWarning(
                    SagaLogEvents.StatusUpdateRejected,
                    "StatusUpdateRejected: Orders.Api refused to move order {OrderId} to {Status} (illegal transition); the order was changed outside the saga.",
                    OrderId,
                    status);
            }
        }

        /// <summary>The instance's custom status, shown by the status endpoint while it runs.</summary>
        private void Progress(string step) => context.SetCustomStatus(new SagaProgress(step));
    }
}

public sealed record SagaProgress(string Step);

public sealed record OrderStatusChange(Guid OrderId, string Status, string? Reason);
