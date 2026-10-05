using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Serilog.Events;

namespace BuildingBlocks.Observability.Tests;

/// <summary>The span processors every host runs before its exporters, and the health check
/// publisher.</summary>
public sealed class ProcessorAndHealthTests
{
    [Fact]
    public async Task ARootClientSpan_IsNotExported_ButAClientSpanUnderWorkIs()
    {
        await using var app = await ObservedApp.StartAsync(map: web => web.MapGet("/background", () =>
        {
            // A call with no parent, as a polling loop makes it.
            using (new SuppressParent())
            {
                using var root = MeshLoomTelemetry.ActivitySource.StartActivity("poll", ActivityKind.Client);
            }

            using var underWork = MeshLoomTelemetry.ActivitySource.StartActivity("work-call", ActivityKind.Client);
            return Microsoft.AspNetCore.Http.Results.Ok();
        }));

        await app.Client.GetAsync("/background");

        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "GET /background"));
        Assert.Contains(spans, a => a.DisplayName == "work-call");
        Assert.DoesNotContain(spans, a => a.DisplayName == "poll");
    }

    [Fact]
    public void Hygiene_RemovesDatabaseStatementText()
    {
        using var span = new Activity("SELECT OrdersDb").Start();
        span.SetTag("db.query.text", "SELECT * FROM Orders WHERE CustomerId = @p0");
        span.SetTag("db.statement", "SELECT * FROM Orders");
        span.SetTag("db.system.name", "microsoft.sql_server");
        span.Stop();

        new TelemetryHygieneProcessor().OnEnd(span);

        Assert.Null(span.GetTagItem("db.query.text"));
        Assert.Null(span.GetTagItem("db.statement"));
        Assert.Equal("microsoft.sql_server", span.GetTagItem("db.system.name"));
    }

    [Fact]
    public async Task HealthPublisher_RecordsStatusAndDuration_AndLogsOnlyChanges()
    {
        await using var app = await ObservedApp.StartAsync();
        var publisher = app.App.Services.GetServices<IHealthCheckPublisher>().OfType<HealthCheckTelemetryPublisher>().Single();
        var gauge = new Dictionary<string, double>();
        var durations = new List<(string Check, string Status)>();
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name == HealthCheckTelemetryPublisher.MeterName)
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<double>((instrument, value, tags, _) =>
        {
            var tagMap = tags.ToArray().ToDictionary(t => t.Key, t => t.Value?.ToString() ?? string.Empty);
            if (instrument.Name == HealthCheckTelemetryPublisher.StatusInstrument)
            {
                gauge[tagMap[HealthCheckTelemetryPublisher.CheckNameTag]] = value;
            }
            else if (instrument.Name == HealthCheckTelemetryPublisher.DurationInstrument)
            {
                durations.Add((tagMap[HealthCheckTelemetryPublisher.CheckNameTag], tagMap[HealthCheckTelemetryPublisher.CheckStatusTag]));
            }
        });
        meters.Start();

        await publisher.PublishAsync(Report(("downstream", HealthStatus.Healthy)), CancellationToken.None);
        await publisher.PublishAsync(Report(("downstream", HealthStatus.Healthy)), CancellationToken.None);
        await publisher.PublishAsync(Report(("downstream", HealthStatus.Unhealthy)), CancellationToken.None);
        await publisher.PublishAsync(Report(("downstream", HealthStatus.Unhealthy)), CancellationToken.None);
        meters.RecordObservableInstruments();

        Assert.Equal(0, gauge["downstream"]);
        Assert.Equal(4, durations.Count(d => d.Check == "downstream"));
        Assert.Equal(2, durations.Count(d => d.Status == "Unhealthy"));

        var changes = app.Logs.Events.Where(e => e.Properties.TryGetValue("HealthCheck", out var check) && check.ToString() == "\"downstream\"").ToList();
        Assert.Equal(2, changes.Count);
        Assert.Equal(LogEventLevel.Information, changes[0].Level);
        Assert.Equal(LogEventLevel.Warning, changes[1].Level);
        Assert.Equal("\"Healthy\"", changes[1].Properties["PreviousHealthStatus"].ToString());
    }

    [Theory]
    [InlineData(HealthStatus.Healthy, 1)]
    [InlineData(HealthStatus.Degraded, 0.5)]
    [InlineData(HealthStatus.Unhealthy, 0)]
    public void HealthStatus_MapsToAGaugeValue(HealthStatus status, double expected) =>
        Assert.Equal(expected, HealthCheckTelemetryPublisher.ToValue(status));

    private static HealthReport Report(params (string Name, HealthStatus Status)[] checks) =>
        new(
            checks.ToDictionary(c => c.Name, c => new HealthReportEntry(c.Status, null, TimeSpan.FromMilliseconds(12), null, null)),
            TimeSpan.FromMilliseconds(12));

    /// <summary>Clears Activity.Current for its lifetime, so a span started inside has no parent.</summary>
    private sealed class SuppressParent : IDisposable
    {
        private readonly Activity? _saved = Activity.Current;

        public SuppressParent() => Activity.Current = null;

        public void Dispose() => Activity.Current = _saved;
    }
}
