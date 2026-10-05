using System.Diagnostics;
using OpenTelemetry;

namespace OrderFulfillment.Orchestrator;

/// <summary>
/// Drops two kinds of worker spans that are Functions plumbing rather than an order's work:
/// <list type="bullet">
/// <item>The health functions' invocation spans. Compose polls /health/ready every 15 s; the
/// shared ASP.NET Core filter keeps those requests out of the traces on every other host, but here
/// the Functions host hands the worker a "function HealthReady" invocation span of its own. (The
/// host's own request span is outside our control and still appears.)</item>
/// <item>The worker's gRPC calls to the host's Durable sidecar (/TaskHubSidecarService/...,
/// over loopback): their parent is a gRPC client activity nothing records, so each would show up
/// as an orphan in the order's trace. The Durable spans that matter (create_orchestration,
/// orchestration_event, the host's orchestration and activity spans) are kept.</item>
/// </list>
/// </summary>
public sealed class FunctionsPlumbingSpanFilter : BaseProcessor<Activity>
{
    public const string DurableSidecarPath = "/TaskHubSidecarService/";

    public override void OnEnd(Activity data)
    {
        if (data.DisplayName is "function " + Functions.HealthFunctions.LiveFunction or "function " + Functions.HealthFunctions.ReadyFunction
            || (data.Kind == ActivityKind.Client && data.GetTagItem("url.full") is string url && url.Contains(DurableSidecarPath, StringComparison.Ordinal)))
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
        }
    }
}
