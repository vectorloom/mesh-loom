using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Observability;

/// <summary>
/// Health checks as telemetry. The host's health check publisher runs every registered check on a
/// timer (<see cref="ObservabilityExtensions.HealthPublishPeriod"/>), independent of who calls
/// /health/ready, and hands the report here:
/// <list type="bullet">
/// <item><c>meshloom.health.status</c>, an observable gauge per check (tag <c>health.check.name</c>):
/// 1 Healthy, 0.5 Degraded, 0 Unhealthy, as of the last run.</item>
/// <item><c>meshloom.health.duration</c>, a histogram of each check's duration in seconds (tags
/// <c>health.check.name</c> and <c>health.check.status</c>).</item>
/// <item>One log line when a check's status <b>changes</b> (and on its first run), never one per
/// run: Information when it becomes Healthy, Warning otherwise (<see cref="StatusChanged"/>).</item>
/// </list>
/// </summary>
public sealed class HealthCheckTelemetryPublisher : IHealthCheckPublisher, IDisposable
{
    public const string MeterName = MeshLoomTelemetry.Name + ".Health";
    public const string StatusInstrument = "meshloom.health.status";
    public const string DurationInstrument = "meshloom.health.duration";
    public const string CheckNameTag = "health.check.name";
    public const string CheckStatusTag = "health.check.status";

    public static readonly EventId StatusChanged = new(4901, "HealthStatusChanged");

    private readonly ConcurrentDictionary<string, HealthStatus> _last = new();
    private readonly Meter _meter;
    private readonly Histogram<double> _duration;
    private readonly ILogger<HealthCheckTelemetryPublisher> _logger;

    public HealthCheckTelemetryPublisher(IMeterFactory meterFactory, ILogger<HealthCheckTelemetryPublisher> logger)
    {
        _logger = logger;
        _meter = meterFactory.Create(MeterName);
        _duration = _meter.CreateHistogram<double>(DurationInstrument, unit: "s", description: "How long each health check took.");
        _meter.CreateObservableGauge(
            StatusInstrument,
            () => _last.Select(check => new Measurement<double>(ToValue(check.Value), new KeyValuePair<string, object?>(CheckNameTag, check.Key))),
            unit: "{status}",
            description: "Each health check's last status: 1 Healthy, 0.5 Degraded, 0 Unhealthy.");
    }

    public static double ToValue(HealthStatus status) => status switch
    {
        HealthStatus.Healthy => 1,
        HealthStatus.Degraded => 0.5,
        _ => 0,
    };

    public Task PublishAsync(HealthReport report, CancellationToken cancellationToken)
    {
        foreach (var (name, entry) in report.Entries)
        {
            _duration.Record(
                entry.Duration.TotalSeconds,
                new KeyValuePair<string, object?>(CheckNameTag, name),
                new KeyValuePair<string, object?>(CheckStatusTag, entry.Status.ToString()));

            var previous = _last.TryGetValue(name, out var known) ? known : (HealthStatus?)null;
            _last[name] = entry.Status;
            if (previous == entry.Status)
            {
                continue;
            }

            // The check's description, never its exception: a probe's exception text can carry
            // a connection string or URL details; the type is enough to start looking.
            _logger.Log(
                entry.Status == HealthStatus.Healthy ? LogLevel.Information : LogLevel.Warning,
                StatusChanged,
                "HealthStatusChanged: {HealthCheck} is {HealthStatus} (was {PreviousHealthStatus}). {HealthDescription} {HealthException}",
                name,
                entry.Status,
                previous?.ToString() ?? "unknown",
                entry.Description,
                entry.Exception?.GetType().Name);
        }

        return Task.CompletedTask;
    }

    public void Dispose() => _meter.Dispose();
}
