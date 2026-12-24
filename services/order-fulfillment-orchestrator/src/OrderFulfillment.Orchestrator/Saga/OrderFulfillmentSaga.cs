using Microsoft.Azure.Functions.Worker;
using Microsoft.DurableTask;
using Microsoft.Extensions.Logging;
using Orders.Contracts;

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
/// <item>Milestone 7b: SubmitOrderToErp to erp-queue, fire and forget. Never for a Failed or
/// Compensated order, and nothing waits for it.</item>
/// </list>
/// <para>
/// Deterministic, as an orchestrator must be: no I/O, clock or configuration reads outside
/// activities (timeouts come in the input; Durable timers use context.CurrentUtcDateTime), and
/// logging only through the replay-safe logger.
/// </para>
/// <para>
/// A reply that arrives after its step timed out is safe. Every compensation is keyed by OrderId
/// and idempotent, and a no-op when there's nothing to undo, so the saga can always send it
/// without knowing whether the step happened. A compensation can still be handled before the
/// command it undoes (for example while that command waits in delayed redelivery): it then leaves
/// a tombstone, and the late command is refused (docs/adr/0011). The reply relay drops replies for
/// finished instances, and replies for a step the saga already gave up on are never waited for.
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

        // For the business metrics (Milestone 6), which the final status activity records: the
        // orchestrator itself records nothing. CurrentUtcDateTime is the same on every replay.
        private readonly DateTime _startedAtUtc = context.CurrentUtcDateTime;

        private string? _timedOutStep;

        private bool _finalStatusApplied;

        private Guid OrderId => _input.OrderId;

        public async Task<FulfillmentOutcome> RunAsync()
        {
            using var scope = _log.BeginScope(new Dictionary<string, object?> { ["OrderId"] = OrderId });
            _log.LogInformation(SagaLogEvents.SagaStarted, "SagaStarted: fulfilling order {OrderId} ({TotalAmount}).", OrderId, _input.TotalAmount);

            if (!_input.HasShippingDetails)
            {
                // Only an OrderPlaced from before Milestone 3a can lack these. Nothing was reserved.
                // (The payment method is checked by Workers.Payment, which fetches it just in time.)
                return await FinishAsync(Failed, "Order is missing shipping details.", OrderStatusReasonCodes.ProcessingError);
            }

            // 1. Reserve inventory.
            Progress("ReservingInventory");
            var inventory = await SendAndWaitAsync<InventoryResult>(FulfillmentActivities.SendReserveInventory, _input, SagaEvents.InventoryResult, _input.Timeouts.ForInventory);
            if (inventory is null)
            {
                // The reservation may still happen after the timeout, so release whatever the
                // order holds; with nothing reserved, the release leaves a tombstone that refuses
                // the late reservation. Pending can only go to Failed, not Compensated.
                return await CompensateAsync(Compensation.Release, Failed, "Timed out waiting for the inventory reservation.", OrderStatusReasonCodes.TimedOut);
            }

            if (!inventory.Reserved)
            {
                return await FinishAsync(Failed, inventory.Reason ?? "Inventory could not be reserved.", OrderStatusReasonCodes.InsufficientStock);
            }

            await SetStatusAsync("InventoryReserved", reason: null);

            // 2. Charge payment.
            Progress("ChargingPayment");
            var payment = await SendAndWaitAsync<PaymentResult>(FulfillmentActivities.SendChargePayment, _input, SagaEvents.PaymentResult, _input.Timeouts.ForPayment);
            if (payment is null)
            {
                // A late charge is possible, so refund as well: with nothing charged yet, the
                // refund leaves a Voided tombstone that refuses the late charge (Milestone 4b).
                return await CompensateAsync(Compensation.Refund | Compensation.Release, Compensated, "Timed out waiting for the payment.", OrderStatusReasonCodes.TimedOut);
            }

            if (!payment.Charged)
            {
                return await CompensateAsync(Compensation.Release, Compensated, payment.Reason ?? "Payment declined.", OrderStatusReasonCodes.PaymentDeclined);
            }

            await SetStatusAsync("PaymentCharged", reason: null);

            // 3. Arrange shipment.
            Progress("ArrangingShipment");
            var shipment = await SendAndWaitAsync<ShipmentResult>(FulfillmentActivities.SendArrangeShipment, _input, SagaEvents.ShipmentResult, _input.Timeouts.ForShipment);
            if (shipment is null)
            {
                // The shipment may still be created or booked late: cancel it too (a tombstone at
                // Shipping.Api, and at the carrier, if nothing exists yet).
                return await CompensateAsync(Compensation.All, Compensated, "Timed out waiting for the shipment.", OrderStatusReasonCodes.TimedOut);
            }

            if (!shipment.Arranged)
            {
                return await CompensateAsync(Compensation.All, Compensated, shipment.Reason ?? "The shipment could not be arranged.", OrderStatusReasonCodes.ShippingUnavailable);
            }

            await SetStatusAsync("Shipped", $"Tracking number {shipment.TrackingNumber}.", trackingNumber: shipment.TrackingNumber);

            // 4. Complete. A real system would complete on a delivery confirmation from the
            // carrier (another external event, with a much longer timeout); here it immediately
            // follows Shipped.
            var completed = await FinishAsync(Completed, reason: null, reasonCode: null, shipment.TrackingNumber);

            // 5. Milestone 7b: hand the completed order to the ERP, fire and forget (docs/adr/0030).
            // Only here, so a Failed or Compensated order never reaches it. Appended after the last
            // awaited step, so an instance started before 7b replays its history unchanged and
            // simply calls this when it gets here.
            await SubmitToErpAsync();
            return completed;
        }

        /// <summary>
        /// Sends SubmitOrderToErp to erp-queue and waits for nothing else: the ERP can never delay,
        /// fail or compensate an order. Skipped when Orders.Api refused the Completed status (the
        /// order was changed by hand and isn't Completed). A send that still fails after the
        /// activity's retries is logged as the alertable ErpSubmissionNotSent and the saga finishes
        /// normally; the order stays Completed and the runbook (docs/architecture.md section 10)
        /// has the resend.
        /// </summary>
        private async Task SubmitToErpAsync()
        {
            if (!_finalStatusApplied)
            {
                _log.LogWarning("Not submitting order {OrderId} to the ERP: Orders.Api refused the Completed status.", OrderId);
                return;
            }

            var submission = new ErpSubmission(
                OrderId,
                _input.CustomerId,
                _input.RecipientName!,
                _input.TotalAmount,
                // An instance started before 7b has no order date in its input: its own start, a
                // few seconds after the order was placed, is the closest it knows.
                _input.OrderedAtUtc ?? new DateTimeOffset(DateTime.SpecifyKind(_startedAtUtc, DateTimeKind.Utc)),
                new DateTimeOffset(DateTime.SpecifyKind(context.CurrentUtcDateTime, DateTimeKind.Utc)),
                _input.Lines);
            try
            {
                await context.CallActivityAsync(FulfillmentActivities.SendSubmitOrderToErp, submission, ActivityRetry);
            }
            catch (TaskFailedException ex)
            {
                _log.LogError(
                    SagaLogEvents.ErpSubmissionNotSent,
                    "ErpSubmissionNotSent: SubmitOrderToErp for order {OrderId} could not be sent after its retries ({Error}). The order stays Completed; resend the command by hand (runbook, docs/architecture.md section 10).",
                    OrderId,
                    ex.FailureDetails.ErrorMessage);

                // The metric is recorded in an activity, like every saga metric: the orchestrator
                // function replays and must record nothing itself.
                try
                {
                    await context.CallActivityAsync(FulfillmentActivities.RecordErpSubmissionNotSent, OrderId);
                }
                catch (TaskFailedException)
                {
                    // Only a metric; the alert above is already logged.
                }
            }
        }

        /// <summary>
        /// Sends the step's command, then waits for its reply. Null means no usable reply: the
        /// wait timed out, or the command couldn't be sent at all (the activity failed after its
        /// retries), which the caller treats the same way.
        /// </summary>
        private async Task<T?> SendAndWaitAsync<T>(string sendActivity, object activityInput, string eventName, TimeSpan timeout)
            where T : class
        {
            if (!await TrySendAsync(sendActivity, activityInput))
            {
                return null;
            }

            return await WaitForReplyAsync<T>(eventName, timeout);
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
                _timedOutStep ??= StepOf(eventName);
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
        /// Sends the compensating commands, waits for all their replies, and ends the order in
        /// <paramref name="finalStatus"/>. If a compensation can't be sent or doesn't reply in
        /// time, the order ends Failed with the alertable CompensationFailed log instead. The saga
        /// never retries a compensation in a loop; the runbook in docs/architecture.md section 10
        /// covers what to do.
        /// </summary>
        private async Task<FulfillmentOutcome> CompensateAsync(Compensation compensations, string finalStatus, string reason, string reasonCode)
        {
            Progress("Compensating");

            // Every command goes out first, then the replies are awaited together, so their
            // timeouts run concurrently. A reply that arrives before its wait starts is buffered
            // by Durable Functions and still received.
            var steps = new (Compensation Kind, string Command, string Activity, string Event)[]
            {
                (Compensation.Refund, "RefundPayment", FulfillmentActivities.SendRefundPayment, SagaEvents.RefundResult),
                (Compensation.Release, "ReleaseInventory", FulfillmentActivities.SendReleaseInventory, SagaEvents.ReleaseResult),
                (Compensation.CancelShipment, "CancelShipment", FulfillmentActivities.SendCancelShipment, SagaEvents.CancelResult),
            }.Where(step => compensations.HasFlag(step.Kind)).ToList();

            var sent = new List<(string Command, string Event)>();
            var incomplete = new List<string>();
            foreach (var step in steps)
            {
                if (await TrySendAsync(step.Activity, OrderId))
                {
                    sent.Add((step.Command, step.Event));
                }
                else
                {
                    incomplete.Add(step.Command);
                }
            }

            var waits = sent.Select(step => (step.Command, Reply: WaitForReplyAsync<object>(step.Event, _input.Timeouts.Compensation))).ToList();
            foreach (var (command, reply) in waits)
            {
                if (await reply is null)
                {
                    incomplete.Add(command);
                }
            }

            if (incomplete.Count == 0)
            {
                return await FinishAsync(finalStatus, reason, reasonCode);
            }

            incomplete = steps.Select(step => step.Command).Where(incomplete.Contains).ToList();
            _log.LogError(
                SagaLogEvents.CompensationFailed,
                "CompensationFailed: order {OrderId} could not be compensated ({Incomplete} was not sent or got no reply in time). It is left Failed and may still hold stock, a charge or a shipment. Original reason: {Reason}",
                OrderId,
                string.Join(" and ", incomplete),
                reason);
            var outcome = await FinishAsync(Failed, $"Compensation did not complete. {reason}", OrderStatusReasonCodes.ProcessingError, compensationFailed: true);
            return outcome with { CompensationFailed = true };
        }

        /// <param name="reasonCode">Why a Failed or Compensated order ended so, as an
        /// <see cref="OrderStatusReasonCodes"/> code: Orders.Api turns it into the customer-safe
        /// text, while <paramref name="reason"/> (internal detail) is only logged.</param>
        private async Task<FulfillmentOutcome> FinishAsync(string status, string? reason, string? reasonCode, string? trackingNumber = null, bool compensationFailed = false)
        {
            _finalStatusApplied = await SetStatusAsync(status, reason, reasonCode, final: new SagaEnding(_startedAtUtc, _timedOutStep, compensationFailed));
            Progress(status);
            _log.LogInformation(SagaLogEvents.SagaFinished, "SagaFinished: order {OrderId} ended {Status}. Reason: {Reason}", OrderId, status, reason);
            return new FulfillmentOutcome(status, reason, trackingNumber);
        }

        /// <param name="final">Only with the saga's final status: what the business metrics need.</param>
        /// <returns>False when Orders.Api refused the transition (422).</returns>
        private async Task<bool> SetStatusAsync(string status, string? reason, string? reasonCode = null, string? trackingNumber = null, SagaEnding? final = null)
        {
            bool applied;
            try
            {
                applied = await context.CallActivityAsync<bool>(
                    FulfillmentActivities.UpdateOrderStatus,
                    new OrderStatusChange(
                        OrderId,
                        status,
                        reason,
                        trackingNumber,
                        reasonCode,
                        SagaStartedAtUtc: final?.StartedAtUtc,
                        TimedOutStep: final?.TimedOutStep,
                        CompensationFailed: final?.CompensationFailed ?? false),
                    ActivityRetry);
            }
            catch (TaskFailedException ex)
            {
                // Orders.Api stayed unreachable (or kept failing) through every retry. The
                // orchestration fails with this exception, leaving the order in its last status;
                // the runbook in docs/architecture.md section 10 has the manual recovery.
                _log.LogError(
                    SagaLogEvents.OrderStatusUpdateFailed,
                    "OrderStatusUpdateFailed: could not move order {OrderId} to {TargetStatus} after every retry ({Error}). The saga fails here and the order stays in its last status until someone recovers it.",
                    OrderId,
                    status,
                    ex.FailureDetails.ErrorMessage);
                throw;
            }

            if (!applied)
            {
                _log.LogWarning(
                    SagaLogEvents.StatusUpdateRejected,
                    "StatusUpdateRejected: Orders.Api refused to move order {OrderId} to {Status} (illegal transition); the order was changed outside the saga.",
                    OrderId,
                    status);
            }

            return applied;
        }

        /// <summary>The instance's custom status, shown by the status endpoint while it runs.</summary>
        private void Progress(string step) => context.SetCustomStatus(new SagaProgress(step));

        /// <summary>The step a forward reply belongs to, for saga.step_timeouts; null for the
        /// compensation replies (a compensation that times out is a compensation failure).</summary>
        private static string? StepOf(string eventName) => eventName switch
        {
            SagaEvents.InventoryResult => "inventory",
            SagaEvents.PaymentResult => "payment",
            SagaEvents.ShipmentResult => "shipment",
            _ => null,
        };

        private sealed record SagaEnding(DateTime StartedAtUtc, string? TimedOutStep, bool CompensationFailed);
    }
}

public sealed record SagaProgress(string Step);

/// <summary>The compensating commands a failed step needs.</summary>
[Flags]
public enum Compensation
{
    Refund = 1,
    Release = 2,
    CancelShipment = 4,
    All = Refund | Release | CancelShipment,
}

/// <param name="TrackingNumber">Milestone 5: sent with Shipped only.</param>
/// <param name="StatusReasonCode">Milestone 5: an Orders.Contracts OrderStatusReasonCodes code with
/// a Failed or Compensated status. Optional, so history recorded before it still deserializes.</param>
/// <param name="SagaStartedAtUtc">Milestone 6, with the final status only: when the saga started,
/// for saga.duration. Like the next two, optional so older history still deserializes.</param>
/// <param name="TimedOutStep">Milestone 6, final status only: the step whose reply timed out
/// (inventory, payment or shipment), if one did, for saga.step_timeouts.</param>
/// <param name="CompensationFailed">Milestone 6, final status only: a compensation didn't complete.</param>
public sealed record OrderStatusChange(
    Guid OrderId,
    string Status,
    string? Reason,
    string? TrackingNumber = null,
    string? StatusReasonCode = null,
    DateTime? SagaStartedAtUtc = null,
    string? TimedOutStep = null,
    bool CompensationFailed = false);

/// <summary>
/// The SendSubmitOrderToErp activity's input (Milestone 7b): only what the ERP command carries, so
/// the activity's history entry holds no shipping address and no payment token.
/// </summary>
/// <param name="CustomerName">The order's recipient name.</param>
/// <param name="OrderedAtUtc">From the input; the saga's start time for an instance started before 7b.</param>
/// <param name="CompletedAtUtc">The orchestration's time right after the Completed status update.</param>
public sealed record ErpSubmission(
    Guid OrderId,
    string CustomerId,
    string CustomerName,
    decimal TotalAmount,
    DateTimeOffset OrderedAtUtc,
    DateTimeOffset CompletedAtUtc,
    IReadOnlyList<FulfillmentLine> Lines);
