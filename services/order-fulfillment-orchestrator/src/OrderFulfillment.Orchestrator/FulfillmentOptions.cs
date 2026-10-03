using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Orchestrator;

/// <summary>The saga's settings (section "Fulfillment"). Read by the starter and copied into
/// each instance's input (<see cref="SagaTimeouts"/>), never by the orchestrator itself.</summary>
public sealed class FulfillmentOptions
{
    public const string SectionName = "Fulfillment";

    /// <summary>
    /// How long a forward step waits for its reply. Longer than a worker's whole retry window (the
    /// in-process retries plus delayed redeliveries of 30 s, 2 min and 5 min, about 8 minutes), so
    /// a step doesn't time out while its command is still being retried: by then the command has
    /// either been handled or dead-lettered. A dead-lettered command must not be resubmitted for an
    /// order whose saga already finished (docs/architecture.md section 13).
    /// </summary>
    public TimeSpan StepTimeout { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>How long a compensation waits for its reply. Same reasoning as
    /// <see cref="StepTimeout"/>.</summary>
    public TimeSpan CompensationTimeout { get; set; } = TimeSpan.FromMinutes(10);

    public SagaTimeouts ToTimeouts() => new(StepTimeout, CompensationTimeout);
}
