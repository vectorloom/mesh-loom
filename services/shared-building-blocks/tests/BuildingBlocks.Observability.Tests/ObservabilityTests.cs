using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace BuildingBlocks.Observability.Tests;

/// <summary>What every host gets from <see cref="ObservabilityExtensions.AddObservability"/>,
/// checked through an in-memory exporter: trace continuation, the health filter, the exporter
/// choice, log correlation and the resource.</summary>
public sealed class ObservabilityTests
{
    [Fact]
    public async Task AnIncomingTraceparent_IsContinued_ThroughAnOutgoingHttpClientCall()
    {
        await using var app = await ObservedApp.StartAsync();
        var trace = ActivityTraceId.CreateRandom();
        var callerSpan = ActivitySpanId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/call");
        request.Headers.Add("traceparent", $"00-{trace}-{callerSpan}-01");

        using var response = await app.Client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        // (The downstream is an in-process Kestrel server, so its own "GET" server span is
        // exported too; the app's span is the routed "GET /call".)
        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "GET /call"));
        var server = Assert.Single(spans, a => a.DisplayName == "GET /call");
        var client = Assert.Single(spans, a => a.Kind == ActivityKind.Client);
        Assert.Equal(trace, server.TraceId);
        Assert.Equal(callerSpan, server.ParentSpanId);
        Assert.Equal(trace, client.TraceId);
        Assert.Equal(server.SpanId, client.ParentSpanId);

        // ...and the downstream call carries the trace on to the next service.
        var sent = Assert.Single(app.Downstream.Requests);
        Assert.Equal(trace, ActivityContext.Parse(sent.Headers["traceparent"], null).TraceId);
    }

    /// <summary>Observability:AcceptIncomingTraceContext = false (a public-facing host in Azure):
    /// the caller's traceparent is ignored, the request starts its own trace, and the outgoing call
    /// still carries that new trace downstream.</summary>
    [Fact]
    public async Task WithIncomingTraceContextOff_ARequestStartsItsOwnTrace_AndStillPropagatesIt()
    {
        await using var app = await ObservedApp.StartAsync(new Dictionary<string, string?> { [IncomingTraceContext.AcceptKey] = "false" });
        var callerTrace = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/call");
        request.Headers.Add("traceparent", $"00-{callerTrace}-{ActivitySpanId.CreateRandom()}-01");
        request.Headers.Add("baggage", "tenant=injected");

        await app.Client.SendAsync(request);

        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "GET /call"));
        var server = spans.Single(a => a.DisplayName == "GET /call");
        Assert.NotEqual(callerTrace, server.TraceId);
        Assert.Equal(default, server.ParentSpanId);
        Assert.Empty(server.Baggage);
        var sent = Assert.Single(app.Downstream.Requests);
        Assert.Equal(server.TraceId, ActivityContext.Parse(sent.Headers["traceparent"], null).TraceId);
    }

    [Fact]
    public async Task ByDefault_IncomingTraceContextIsAccepted_EvenAfterAHostThatTurnedItOff()
    {
        await using (await ObservedApp.StartAsync(new Dictionary<string, string?> { [IncomingTraceContext.AcceptKey] = "false" }))
        {
        }

        await using var app = await ObservedApp.StartAsync();
        var callerTrace = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/call");
        request.Headers.Add("traceparent", $"00-{callerTrace}-{ActivitySpanId.CreateRandom()}-01");

        await app.Client.SendAsync(request);

        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "GET /call"));
        Assert.Equal(callerTrace, spans.Single(a => a.DisplayName == "GET /call").TraceId);
    }

    [Fact]
    public async Task HealthEndpoints_AndTheChecksTheyRun_ProduceNoSpans()
    {
        await using var app = await ObservedApp.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/health")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/health/ready")).StatusCode);
        Assert.Contains(app.Downstream.Requests, r => r.Path == "/health");
        await app.Client.GetAsync("/call");

        // The /call trace proves the exporter is live; nothing from the health requests got there.
        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "GET /call"));
        Assert.All(spans, span => Assert.DoesNotContain("/health", span.GetTagItem("url.path") as string ?? span.DisplayName));
        Assert.DoesNotContain(spans, span => (span.GetTagItem("url.full") as string)?.EndsWith("/health", StringComparison.Ordinal) == true);

        // Only the /call trace: its server span, its client span and the downstream's span.
        Assert.All(spans, span => Assert.Equal(spans.Single(a => a.DisplayName == "GET /call").TraceId, span.TraceId));
    }

    [Fact]
    public async Task ALogLineWrittenInsideAnActivity_CarriesItsTraceIdAndSpanId()
    {
        await using var app = await ObservedApp.StartAsync();

        var ids = await app.Client.GetFromJsonAsync<Dictionary<string, string>>("/log");

        var line = Assert.Single(app.Logs.Events, e => e.MessageTemplate.Text.StartsWith("Inside the request", StringComparison.Ordinal));
        Assert.Equal(ids!["traceId"], line.TraceId?.ToHexString());
        Assert.Equal(ids["spanId"], line.SpanId?.ToHexString());
        Assert.Equal("\"" + ObservedApp.ServiceName + "\"", line.Properties["Service"].ToString());
    }

    [Fact]
    public async Task TheResource_NamesTheServiceItsVersionAndEnvironment()
    {
        await using var app = await ObservedApp.StartAsync();

        var resource = app.App.Services.GetRequiredService<TracerProvider>().GetResource();
        var attributes = resource.Attributes.ToDictionary(a => a.Key, a => a.Value);

        Assert.Equal(ObservedApp.ServiceName, attributes["service.name"]);
        Assert.False(string.IsNullOrEmpty(attributes["service.version"] as string));
        Assert.Equal("Testing", attributes["deployment.environment"]);
    }

    [Theory]
    [InlineData(null, null, false, false)]
    [InlineData("http://otel-collector:4317", null, true, false)]
    [InlineData(null, "InstrumentationKey=00000000-0000-0000-0000-000000000000", false, true)]
    [InlineData("http://otel-collector:4317", "InstrumentationKey=00000000-0000-0000-0000-000000000000", true, true)]
    [InlineData("  ", "", false, false)]
    public void TheExporterChoice_FollowsConfiguration(string? otlp, string? appInsights, bool expectOtlp, bool expectAzureMonitor)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [TelemetryExporters.OtlpEndpointKey] = otlp,
            [TelemetryExporters.AzureMonitorKey] = appInsights,
        }).Build();

        var exporters = TelemetryExporters.From(configuration);

        Assert.Equal(expectOtlp, exporters.Otlp);
        Assert.Equal(expectAzureMonitor, exporters.AzureMonitor);
        Assert.Equal(expectOtlp || expectAzureMonitor, exporters.ExportsLogs);
    }

    [Theory]
    [InlineData(TelemetryExporters.OtlpEndpointKey, "http://127.0.0.1:1")]
    [InlineData(TelemetryExporters.AzureMonitorKey, "InstrumentationKey=00000000-0000-0000-0000-000000000000;IngestionEndpoint=http://127.0.0.1:1/")]
    public async Task AConfiguredExporter_IsRegistered_AndLogsAreHandedToOpenTelemetry(string key, string value)
    {
        await using var app = await ObservedApp.StartAsync(new Dictionary<string, string?> { [key] = value });

        // The OpenTelemetry logger provider is the only one left: Serilog forwards to it.
        var providers = app.App.Services.GetServices<Microsoft.Extensions.Logging.ILoggerProvider>().Select(p => p.GetType().Name).ToList();
        Assert.Contains("OpenTelemetryLoggerProvider", providers);
        Assert.DoesNotContain("ConsoleLoggerProvider", providers);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/call")).StatusCode);
    }

    [Fact]
    public async Task WithNoExporter_NoOpenTelemetryLoggerProvider_IsRegistered()
    {
        await using var app = await ObservedApp.StartAsync();

        var providers = app.App.Services.GetServices<Microsoft.Extensions.Logging.ILoggerProvider>().Select(p => p.GetType().Name);
        Assert.DoesNotContain("OpenTelemetryLoggerProvider", providers);
    }

    [Fact]
    public async Task WithNoExporterConfigured_TheHostRunsAndStillCreatesSpans()
    {
        await using var app = await ObservedApp.StartAsync();

        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/call")).StatusCode);
        Assert.NotEmpty(await app.WaitForSpansAsync(s => s.Count > 0));
    }

    [Fact]
    public async Task WithAnUnreachableOtlpEndpoint_NothingFails()
    {
        await using var app = await ObservedApp.StartAsync(new Dictionary<string, string?>
        {
            [TelemetryExporters.OtlpEndpointKey] = "http://127.0.0.1:1",
        });

        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/call")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await app.Client.GetAsync("/log")).StatusCode);
    }
}
