using System.Diagnostics;
using BuildingBlocks.Observability;

namespace OrderFulfillment.Orchestrator.Messaging;

/// <summary>
/// Keeps a received message's work in the message's trace. The Functions host already restores
/// the parent from Diagnostic-Id for a Service Bus trigger (docs/architecture.md section 2d), so
/// in the running app the invocation is in the message's trace and this does nothing. Anywhere
/// that isn't so (no host, as in the unit tests, or a host that stops doing it), it starts a
/// consumer span with the message's context as its parent. A message with no trace context, or
/// an invalid one, is processed as before, in whatever trace is current.
/// </summary>
public static class MessageTrace
{
    public static Activity? ContinueIfDetached(ReceivedEnvelope envelope, string operation)
    {
        if (envelope.TraceContext is not { } parent
            || (Activity.Current is { } current && current.TraceId == parent.TraceId))
        {
            return null;
        }

        return MeshLoomTelemetry.ActivitySource.StartActivity(operation, ActivityKind.Consumer, parent);
    }
}
