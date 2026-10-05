using System.Diagnostics;
using OpenTelemetry;

namespace BuildingBlocks.Observability;

/// <summary>
/// Drops a span that is an outgoing call (<see cref="ActivityKind.Client"/>) with no parent: a
/// database query or HTTP call made outside any request, message or job. In this system those
/// are only background chatter: MassTransit's outbox delivery and the Event Grid outbox dispatcher
/// polling their tables, the health check publisher's probes, Workers.Notification's Event Grid
/// long-poll. Kept, each would be a one-span trace every few seconds that buries the order
/// traces. Real work always has a server, consumer or internal span above its calls, so nothing
/// an order does is dropped. Registered before the exporters: clearing the Recorded flag in
/// OnEnd keeps a span from being exported.
/// </summary>
public sealed class BackgroundClientSpanFilter : BaseProcessor<Activity>
{
    public override void OnEnd(Activity data)
    {
        if (data.Kind == ActivityKind.Client && data.ParentSpanId == default && data.Parent is null)
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}

/// <summary>
/// The span-side telemetry hygiene rules (docs/architecture.md, "As-built: Milestone 6"), applied
/// to every span before any exporter sees it. Database statement text is removed: the EF Core
/// instrumentation (1.18.0-beta.1) has no switch for it any more and always records the SQL.
/// </summary>
public sealed class TelemetryHygieneProcessor : BaseProcessor<Activity>
{
    /// <summary>The statement-text attributes: the current semantic convention and the old one.</summary>
    public static readonly IReadOnlyList<string> DbStatementTags = ["db.query.text", "db.statement"];

    public override void OnEnd(Activity data)
    {
        foreach (var tag in DbStatementTags)
        {
            if (data.GetTagItem(tag) is not null)
            {
                data.SetTag(tag, null);
            }
        }
    }
}
