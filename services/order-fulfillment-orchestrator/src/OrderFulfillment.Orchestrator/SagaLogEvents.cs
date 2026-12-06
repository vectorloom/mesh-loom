using Microsoft.Extensions.Logging;

namespace OrderFulfillment.Orchestrator;

/// <summary>Stable EventIds for the orchestrator, so alerts and Seq queries can match on the name.
/// 4200-4299 (the workers use 4001-4199).</summary>
public static class SagaLogEvents
{
    public static readonly EventId SagaStarted = new(4200, nameof(SagaStarted));

    /// <summary>
    /// A compensation step failed or never replied: the order is left Failed and may still hold
    /// stock or a charge. The alertable event; someone has to look at it (docs/architecture.md
    /// section 13 has the runbook).
    /// </summary>
    public static readonly EventId CompensationFailed = new(4201, nameof(CompensationFailed));

    public static readonly EventId DuplicateStartIgnored = new(4202, nameof(DuplicateStartIgnored));

    public static readonly EventId FlaggedOrderIgnored = new(4203, nameof(FlaggedOrderIgnored));

    /// <summary>A reply for an instance that doesn't exist or has finished: logged and dropped.</summary>
    public static readonly EventId ReplyDropped = new(4204, nameof(ReplyDropped));

    public static readonly EventId StepTimedOut = new(4205, nameof(StepTimedOut));

    /// <summary>Orders.Api answered 422 to a status the saga set. The saga is the only writer, so
    /// this means someone changed the order by hand; the saga carries on.</summary>
    public static readonly EventId StatusUpdateRejected = new(4206, nameof(StatusUpdateRejected));

    public static readonly EventId SagaFinished = new(4207, nameof(SagaFinished));

    /// <summary>A command couldn't be sent even after the activity's retries. Treated like a reply
    /// timeout for that step.</summary>
    public static readonly EventId CommandNotSent = new(4208, nameof(CommandNotSent));

    /// <summary>
    /// The status-update activity failed after all its retries (Milestone 4b): the orchestration
    /// fails right after this and the order stays in its last status. Alertable; the runbook in
    /// docs/architecture.md section 10 has the recovery steps.
    /// </summary>
    public static readonly EventId OrderStatusUpdateFailed = new(4209, nameof(OrderStatusUpdateFailed));

    /// <summary>The hourly purge of finished instances' history ran (Milestone 4b).</summary>
    public static readonly EventId SagaHistoryPurged = new(4210, nameof(SagaHistoryPurged));

    /// <summary>
    /// Milestone 7b: SubmitOrderToErp couldn't be sent even after the activity's retries. The saga
    /// still finishes normally and the order stays Completed, but the ERP won't hear of it until
    /// someone resends the command (docs/architecture.md section 10, the DLQ runbook). Alertable.
    /// </summary>
    public static readonly EventId ErpSubmissionNotSent = new(4211, nameof(ErpSubmissionNotSent));
}
