using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Logs;
using Serilog.Core;
using Serilog.Events;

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
/// to every span before any exporter sees it:
/// <list type="bullet">
/// <item>Database statement text is removed: the EF Core instrumentation (1.18.0-beta.1) has no
/// switch for it any more and always records the SQL.</item>
/// <item>Query strings in url.full and url.query keep their keys but lose their values (the
/// instrumentation already does this by default; enforced here so a setting can't undo it).</item>
/// <item>Every string attribute, every span event's attributes (the recorded exceptions' message
/// and stack trace included, via <see cref="EventTags"/>) and the status description go through
/// <see cref="TelemetryRedaction.Redact"/>: no payment token or card-like number survives.</item>
/// </list>
/// Request and response bodies and headers are never recorded in the first place: no
/// instrumentation here is configured to capture them.
/// </summary>
public sealed class TelemetryHygieneProcessor : BaseProcessor<Activity>
{
    /// <summary>The statement-text attributes: the current semantic convention and the old one.</summary>
    public static readonly IReadOnlyList<string> DbStatementTags = ["db.query.text", "db.statement"];

    public static readonly IReadOnlyList<string> UrlTags = ["url.full", "url.query", "http.url"];

    public override void OnEnd(Activity data)
    {
        foreach (var tag in DbStatementTags)
        {
            if (data.GetTagItem(tag) is not null)
            {
                data.SetTag(tag, null);
            }
        }

        foreach (var tag in UrlTags)
        {
            if (data.GetTagItem(tag) is string url && (tag == "url.query" || url.Contains('?')))
            {
                data.SetTag(tag, TelemetryRedaction.RedactQuery(url));
            }
        }

        foreach (var (key, value) in data.TagObjects.ToList())
        {
            if (value is string text && !ReferenceEquals(TelemetryRedaction.Redact(text), text))
            {
                data.SetTag(key, TelemetryRedaction.Redact(text));
            }
        }

        foreach (var activityEvent in data.Events)
        {
            foreach (var (key, value) in activityEvent.Tags.ToList())
            {
                if (value is string text && !ReferenceEquals(TelemetryRedaction.Redact(text), text))
                {
                    EventTags.Set(activityEvent, key, TelemetryRedaction.Redact(text));
                }
            }
        }

        if (data.StatusDescription is { } description)
        {
            data.SetStatus(data.Status, TelemetryRedaction.Redact(description));
        }
    }
}

/// <summary>
/// Edits a recorded span event's attribute in place. Span events can't be replaced or removed
/// once added, and ActivityEvent copies its attributes into an internal list (System.Diagnostics
/// on .NET 10: field "_tags", an Activity+TagsLinkedList with a Set(KeyValuePair) method), so
/// this goes through that list by reflection. It is the only way to clean an exception message
/// a library recorded (MassTransit records consumer faults as "exception" events). If a runtime
/// update changes that shape, nothing is edited, and TelemetryHygieneTests fails rather than a
/// token leaking unnoticed.
/// </summary>
internal static class EventTags
{
    private static readonly System.Reflection.FieldInfo? TagsField =
        typeof(ActivityEvent).GetField("_tags", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);

    private static readonly System.Reflection.MethodInfo? SetMethod =
        TagsField?.FieldType.GetMethod("Set", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic, [typeof(KeyValuePair<string, object?>)]);

    public static void Set(ActivityEvent activityEvent, string key, string value)
    {
        if (TagsField?.GetValue(activityEvent) is { } tags && SetMethod is not null)
        {
            SetMethod.Invoke(tags, [new KeyValuePair<string, object?>(key, value)]);
        }
    }
}

/// <summary>The same redaction for log records leaving through OpenTelemetry (OTLP, Azure
/// Monitor): every string attribute, and the formatted message.</summary>
public sealed class LogHygieneProcessor : BaseProcessor<LogRecord>
{
    public override void OnEnd(LogRecord data)
    {
        if (data.Attributes is { Count: > 0 } attributes)
        {
            data.Attributes = attributes
                .Select(attribute => attribute.Value is string text
                    ? new KeyValuePair<string, object?>(attribute.Key, TelemetryRedaction.Redact(text))
                    : attribute)
                .ToList();
        }

        if (data.FormattedMessage is { } message)
        {
            data.FormattedMessage = TelemetryRedaction.Redact(message);
        }

        if (data.Body is { } body)
        {
            data.Body = TelemetryRedaction.Redact(body);
        }
    }
}

/// <summary>The same redaction for Serilog's events (console and Seq): every string property,
/// so the rendered message, built from them, is clean too. Runs after the LogContext enricher.</summary>
public sealed class LogEventRedactionEnricher : ILogEventEnricher
{
    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        foreach (var (name, value) in logEvent.Properties.ToList())
        {
            if (value is ScalarValue { Value: string text } && TelemetryRedaction.Redact(text) is var redacted && !ReferenceEquals(redacted, text))
            {
                logEvent.AddOrUpdateProperty(new LogEventProperty(name, new ScalarValue(redacted)));
            }
        }
    }
}
