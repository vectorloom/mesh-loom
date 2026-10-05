using System.Diagnostics;
using Azure.Messaging;
using BuildingBlocks.Observability;

namespace Workers.Notification.EventGrid;

/// <summary>
/// The span for handling one notification (Milestone 6): a consumer span whose parent is the
/// trace context the event carries in its CloudEvents "traceparent" extension, which Orders.Api's
/// outbox dispatcher sets to its publish span. So the notification joins the order's trace, best
/// effort: the event may arrive without one (published before Milestone 6, or by another
/// publisher), or with one that doesn't parse, and is then handled in a trace of its own.
/// </summary>
public static class NotificationTrace
{
    public const string TraceParentAttribute = "traceparent";

    public static Activity? StartProcessActivity(CloudEvent cloudEvent, Guid? orderId)
    {
        var parent = cloudEvent.ExtensionAttributes.TryGetValue(TraceParentAttribute, out var value)
            && ActivityContext.TryParse(value as string, null, isRemote: true, out var context)
                ? context
                : default;

        var activity = MeshLoomTelemetry.ActivitySource.StartActivity($"{cloudEvent.Type} process", ActivityKind.Consumer, parent);
        if (activity is not null)
        {
            activity.SetTag("messaging.system", "eventgrid");
            activity.SetTag("messaging.operation.type", "process");
            activity.SetTag("messaging.message.id", cloudEvent.Id);
            activity.SetTag("cloudevents.event_type", cloudEvent.Type);
            if (orderId is { } id)
            {
                activity.SetTag(MeshLoomTelemetry.OrderIdTag, id.ToString());
            }
        }

        return activity;
    }
}
