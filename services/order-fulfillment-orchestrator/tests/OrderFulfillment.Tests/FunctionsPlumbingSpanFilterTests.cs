using System.Diagnostics;
using OrderFulfillment.Orchestrator;

namespace OrderFulfillment.Tests;

/// <summary>The orchestrator drops its health invocations and the worker's gRPC calls to the
/// Durable sidecar, and keeps everything else.</summary>
public sealed class FunctionsPlumbingSpanFilterTests
{
    [Theory]
    [InlineData("function Health", ActivityKind.Internal, null, false)]
    [InlineData("function HealthReady", ActivityKind.Internal, null, false)]
    [InlineData("POST", ActivityKind.Client, "http://127.0.0.1:42449/TaskHubSidecarService/RaiseEvent", false)]
    [InlineData("function StartFulfillment", ActivityKind.Internal, null, true)]
    [InlineData("PUT", ActivityKind.Client, "http://orders-api:8080/v1/internal/orders/1/status", true)]
    [InlineData("create_orchestration:OrderFulfillmentOrchestrator", ActivityKind.Producer, null, true)]
    public void KeepsOnlyTheOrdersWork(string name, ActivityKind kind, string? url, bool kept)
    {
        using var span = new Activity(name);
        span.ActivityTraceFlags = ActivityTraceFlags.Recorded;
        span.DisplayName = name;
        typeof(Activity).GetProperty(nameof(Activity.Kind))!.SetValue(span, kind);
        span.Start();
        if (url is not null)
        {
            span.SetTag("url.full", url);
        }

        span.Stop();
        new FunctionsPlumbingSpanFilter().OnEnd(span);

        Assert.Equal(kept, span.Recorded);
    }
}
