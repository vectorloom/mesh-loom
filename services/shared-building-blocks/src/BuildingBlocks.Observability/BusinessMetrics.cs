using System.Diagnostics.Metrics;

namespace BuildingBlocks.Observability;

/// <summary>
/// The business meters (Milestone 6), defined once here and recorded where each event happens.
/// The meter is "MeshLoom.Business", which every host's meter provider listens to ("MeshLoom.*").
/// <list type="table">
/// <item><term>orders.placed</term><description>{order}, tags requires_review and (Milestone 7) fraud_check (enabled, disabled or missing: the FraudCheck flag's state for that order). Orders.Api, when an order is persisted.</description></item>
/// <item><term>saga.completed</term><description>{saga}, tag status (Completed, Compensated or Failed). The orchestrator's final status update activity.</description></item>
/// <item><term>saga.duration</term><description>seconds from the saga's start to its final status, tag status. Same place.</description></item>
/// <item><term>saga.step_timeouts</term><description>{timeout}, tag step (inventory, payment, shipment). Recorded with the final status of a saga that gave up waiting on a step.</description></item>
/// <item><term>saga.compensation_failures</term><description>{saga}. A saga that ended Failed because a compensation didn't complete.</description></item>
/// <item><term>messages.dead_lettered</term><description>{message}, tag queue. Next to the MessageDeadLettered alert.</description></item>
/// <item><term>erp.submissions</term><description>{submission}, tag outcome (sent or not_sent). Milestone 7b: the saga's SubmitOrderToErp send for a completed order, recorded by its activities.</description></item>
/// </list>
/// The orchestrator records from activities, never from the orchestrator function, which replays
/// and must stay deterministic. No tag ever carries an order id, customer or payment data: tag
/// values are a small closed set, so each instrument has a handful of series at most.
/// </summary>
public static class BusinessMetrics
{
    public const string MeterName = MeshLoomTelemetry.Name + ".Business";

    public const string OrdersPlacedName = "orders.placed";
    public const string SagaCompletedName = "saga.completed";
    public const string SagaDurationName = "saga.duration";
    public const string SagaStepTimeoutsName = "saga.step_timeouts";
    public const string SagaCompensationFailuresName = "saga.compensation_failures";
    public const string MessagesDeadLetteredName = "messages.dead_lettered";
    public const string ErpSubmissionsName = "erp.submissions";

    public const string RequiresReviewTag = "requires_review";
    public const string FraudCheckTag = "fraud_check";
    public const string StatusTag = "status";
    public const string StepTag = "step";
    public const string QueueTag = "queue";
    public const string OutcomeTag = "outcome";

    /// <summary>erp.submissions' outcome tag values (Milestone 7b).</summary>
    public const string ErpSent = "sent";
    public const string ErpNotSent = "not_sent";

    /// <summary>The terminal statuses saga.completed and saga.duration are tagged with.</summary>
    public static readonly IReadOnlySet<string> TerminalStatuses = new HashSet<string>(StringComparer.Ordinal) { "Completed", "Compensated", "Failed" };

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> OrdersPlaced = Meter.CreateCounter<long>(OrdersPlacedName, "{order}", "Orders accepted by Orders.Api.");
    private static readonly Counter<long> SagaCompleted = Meter.CreateCounter<long>(SagaCompletedName, "{saga}", "Fulfillment sagas that reached a final status.");
    private static readonly Histogram<double> SagaDuration = Meter.CreateHistogram<double>(SagaDurationName, "s", "From a saga's start to its final status.");
    private static readonly Counter<long> SagaStepTimeouts = Meter.CreateCounter<long>(SagaStepTimeoutsName, "{timeout}", "Saga steps whose reply didn't arrive in time.");
    private static readonly Counter<long> SagaCompensationFailures = Meter.CreateCounter<long>(SagaCompensationFailuresName, "{saga}", "Sagas left Failed because a compensation didn't complete.");
    private static readonly Counter<long> MessagesDeadLettered = Meter.CreateCounter<long>(MessagesDeadLetteredName, "{message}", "Messages a worker moved to its dead-letter queue.");
    private static readonly Counter<long> ErpSubmissions = Meter.CreateCounter<long>(ErpSubmissionsName, "{submission}", "Completed orders the saga sent (or failed to send) to the ERP.");

    /// <summary>The fraud_check tag's values (Milestone 7): whether the FraudCheck flag was on, off,
    /// or not defined (which runs the rule: the flag fails closed).</summary>
    public const string FraudCheckEnabled = "enabled";
    public const string FraudCheckDisabled = "disabled";
    public const string FraudCheckMissing = "missing";

    public static void OrderPlaced(bool requiresReview, string fraudCheck) =>
        OrdersPlaced.Add(
            1,
            new KeyValuePair<string, object?>(RequiresReviewTag, requiresReview),
            new KeyValuePair<string, object?>(FraudCheckTag, fraudCheck));

    /// <summary>A saga's final status, with how long it took when the start is known. Statuses
    /// outside <see cref="TerminalStatuses"/> are ignored, so a caller can pass every status.</summary>
    public static void SagaFinished(string status, TimeSpan? duration)
    {
        if (!TerminalStatuses.Contains(status))
        {
            return;
        }

        var tag = new KeyValuePair<string, object?>(StatusTag, status);
        SagaCompleted.Add(1, tag);
        if (duration is { } elapsed && elapsed >= TimeSpan.Zero)
        {
            SagaDuration.Record(elapsed.TotalSeconds, tag);
        }
    }

    public static void SagaStepTimedOut(string step) =>
        SagaStepTimeouts.Add(1, new KeyValuePair<string, object?>(StepTag, step));

    public static void SagaCompensationFailed() => SagaCompensationFailures.Add(1);

    public static void MessageDeadLettered(string queue) =>
        MessagesDeadLettered.Add(1, new KeyValuePair<string, object?>(QueueTag, queue));

    /// <summary>Milestone 7b: the saga's SubmitOrderToErp for a completed order was sent, or wasn't
    /// even after the activity's retries.</summary>
    public static void ErpSubmission(bool sent) =>
        ErpSubmissions.Add(1, new KeyValuePair<string, object?>(OutcomeTag, sent ? ErpSent : ErpNotSent));
}
