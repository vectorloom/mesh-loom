using System.Diagnostics;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;

namespace BuildingBlocks.Observability;

/// <summary>
/// Whether a host continues the trace context a caller sends (traceparent, tracestate, baggage):
/// <c>Observability:AcceptIncomingTraceContext</c>, default true. Locally every caller is ours
/// (and the E2E tests send a traceparent so they know the TraceId), so accepting is right. A
/// public-facing host in Azure (the Storefront) should set it to false: anyone on the internet
/// could otherwise pin requests to a trace id of their choosing, force sampling decisions
/// (the sampled flag) and inject baggage. Its requests then start their own traces, and
/// everything downstream still continues those. Internal services keep accepting, since their
/// callers are our own services.
/// </summary>
public static class IncomingTraceContext
{
    public const string AcceptKey = "Observability:AcceptIncomingTraceContext";

    /// <summary>
    /// Stops this process from continuing incoming trace context. Two places read it: ASP.NET
    /// Core's hosting (the DistributedContextPropagator in DI, which creates the request activity)
    /// and OpenTelemetry's ASP.NET Core instrumentation (which re-extracts with OpenTelemetry's
    /// default propagator when that isn't the plain W3C one). Both are replaced by propagators that
    /// still inject outgoing context but never extract.
    /// </summary>
    internal static DistributedContextPropagator Ignore()
    {
        Sdk.SetDefaultTextMapPropagator(new NoExtractTextMapPropagator(
            new CompositeTextMapPropagator([new TraceContextPropagator(), new BaggagePropagator()])));
        return new NoExtractPropagator(DistributedContextPropagator.CreateDefaultPropagator());
    }

    /// <summary>Undoes <see cref="Ignore"/> for OpenTelemetry's process-wide default, so a host
    /// that accepts (or a later test host in the same process) isn't affected by one that doesn't.</summary>
    internal static void RestoreDefault()
    {
        if (Propagators.DefaultTextMapPropagator is NoExtractTextMapPropagator)
        {
            Sdk.SetDefaultTextMapPropagator(new CompositeTextMapPropagator([new TraceContextPropagator(), new BaggagePropagator()]));
        }
    }

    private sealed class NoExtractPropagator(DistributedContextPropagator inner) : DistributedContextPropagator
    {
        public override IReadOnlyCollection<string> Fields => inner.Fields;

        public override void Inject(Activity? activity, object? carrier, PropagatorSetterCallback? setter) =>
            inner.Inject(activity, carrier, setter);

        public override void ExtractTraceIdAndState(object? carrier, PropagatorGetterCallback? getter, out string? traceId, out string? traceState)
        {
            traceId = null;
            traceState = null;
        }

        public override IEnumerable<KeyValuePair<string, string?>>? ExtractBaggage(object? carrier, PropagatorGetterCallback? getter) => null;
    }

    private sealed class NoExtractTextMapPropagator(TextMapPropagator inner) : TextMapPropagator
    {
        public override ISet<string>? Fields => inner.Fields;

        public override PropagationContext Extract<T>(PropagationContext context, T carrier, Func<T, string, IEnumerable<string>?> getter) => context;

        public override void Inject<T>(PropagationContext context, T carrier, Action<T, string, string> setter) =>
            inner.Inject(context, carrier, setter);
    }
}
