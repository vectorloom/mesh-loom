using Microsoft.Extensions.Configuration;

namespace BuildingBlocks.Observability;

/// <summary>
/// Where telemetry goes, decided from configuration only (environment variables included), with
/// no endpoint written in code. Each destination is independent:
/// <list type="bullet">
/// <item><b>OTLP</b> (traces, metrics, logs) when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set. The
/// exporter reads the endpoint, protocol and headers from the standard OTEL_EXPORTER_OTLP_*
/// variables itself. Locally that is the OpenTelemetry Collector, which forwards everything to
/// the Aspire dashboard and the traces to Seq as well (docs/architecture.md section 2d).</item>
/// <item><b>Azure Monitor</b> (traces, metrics, logs) when <c>APPLICATIONINSIGHTS_CONNECTION_STRING</c>
/// is set: what only the orchestrator had before Milestone 6, now every host.</item>
/// </list>
/// Neither: no exporter at all, and nothing fails. Spans and metrics are still created (for
/// trace context propagation and in-process listeners), just not sent anywhere.
/// </summary>
public sealed record TelemetryExporters(bool Otlp, string? AzureMonitorConnectionString)
{
    public const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    public const string AzureMonitorKey = "APPLICATIONINSIGHTS_CONNECTION_STRING";
    public const string SeqServerUrlKey = "Seq:ServerUrl";

    public bool AzureMonitor => AzureMonitorConnectionString is not null;

    /// <summary>True when logs leave the process through OpenTelemetry (OTLP or Azure Monitor), so
    /// Serilog also has to hand its events to the OpenTelemetry logger provider.</summary>
    public bool ExportsLogs => Otlp || AzureMonitor;

    public static TelemetryExporters From(IConfiguration configuration) => new(
        Otlp: !string.IsNullOrWhiteSpace(configuration[OtlpEndpointKey]),
        AzureMonitorConnectionString: string.IsNullOrWhiteSpace(configuration[AzureMonitorKey]) ? null : configuration[AzureMonitorKey]);
}
