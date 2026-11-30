using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using BuildingBlocks.Observability;
using BuildingBlocks.ServiceAuth;
using Serilog.Events;

namespace Gateway.Tests;

/// <summary>
/// The gateway in an order's trace: with AcceptIncomingTraceContext on (the default, as locally) it
/// continues the caller's trace and its proxy span is the backend's parent; off (an internet-facing
/// edge) the caller's trace is dropped. Health is not traced, and no token or internal key ends up
/// in any log event or span.
/// </summary>
public sealed class EdgeTelemetryTests
{
    [Fact]
    public async Task ByDefault_TheCallersTraceIsContinued_AndTheGatewaySitsBetweenCallerAndBackend()
    {
        await using var app = await GatewayApp.StartAsync();
        var trace = ActivityTraceId.CreateRandom();
        var callerSpan = ActivitySpanId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/orders?customerId=c-1");
        request.Headers.Add("traceparent", $"00-{trace}-{callerSpan}-01");

        await app.CreatePartnerClient().SendAsync(request);

        // The stub backend runs in this process, so its own server span ("GET", no route) is
        // exported too: it is the gateway proxy span's child, as Orders.Api's is in compose.
        var spans = await app.WaitForSpansAsync(s => s.Any(IsGatewayServer) && s.Any(a => a.Kind == ActivityKind.Client) && s.Count(a => a.Kind == ActivityKind.Server) == 2);
        var server = Assert.Single(spans, IsGatewayServer);
        var proxy = Assert.Single(spans, a => a.Kind == ActivityKind.Client);
        var backend = Assert.Single(spans, a => a.Kind == ActivityKind.Server && !IsGatewayServer(a));
        Assert.Equal(trace, server.TraceId);
        Assert.Equal(callerSpan, server.ParentSpanId);
        Assert.Equal(trace, proxy.TraceId);
        Assert.Equal(server.SpanId, proxy.ParentSpanId);
        Assert.Equal(trace, backend.TraceId);
        Assert.Equal(proxy.SpanId, backend.ParentSpanId);

        var sent = ActivityContext.Parse(Assert.Single(app.Backend.Requests).Headers["traceparent"], null);
        Assert.Equal(trace, sent.TraceId);
        Assert.Equal(proxy.SpanId, sent.SpanId); // the backend's parent is the gateway's proxy span
    }

    [Fact]
    public async Task WithIncomingTraceContextOff_TheCallersTraceIsDropped_ButTheGatewaysOwnIsPropagated()
    {
        await using var app = await GatewayApp.StartAsync(new Dictionary<string, string?> { [IncomingTraceContext.AcceptKey] = "false" });
        var callerTrace = ActivityTraceId.CreateRandom();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/v1/orders?customerId=c-1");
        request.Headers.Add("traceparent", $"00-{callerTrace}-{ActivitySpanId.CreateRandom()}-01");
        request.Headers.Add("baggage", "tenant=injected");

        await app.CreatePartnerClient().SendAsync(request);

        var spans = await app.WaitForSpansAsync(s => s.Any(IsGatewayServer));
        var server = Assert.Single(spans, IsGatewayServer);
        Assert.NotEqual(callerTrace, server.TraceId);
        Assert.Equal(default, server.ParentSpanId);
        var received = Assert.Single(app.Backend.Requests);
        Assert.Equal(server.TraceId, ActivityContext.Parse(received.Headers["traceparent"], null).TraceId);
        Assert.False(received.Headers.TryGetValue("baggage", out var baggage) && baggage.Contains("injected", StringComparison.Ordinal));
    }

    [Fact]
    public async Task HealthEndpoints_ProduceNoSpans_AndReadinessFollowsTheBackend()
    {
        await using var app = await GatewayApp.StartAsync();
        var client = app.CreateClient();

        var live = await client.GetAsync("/health");
        var ready = await client.GetAsync("/health/ready");
        await app.Backend.DisposeAsync();
        var notReady = await client.GetAsync("/health/ready");

        Assert.Equal(HttpStatusCode.OK, live.StatusCode);
        Assert.Equal(HttpStatusCode.OK, ready.StatusCode);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, notReady.StatusCode);
        await Task.Delay(300);
        Assert.DoesNotContain(app.Spans, s => (s.GetTagItem("url.path") as string ?? s.DisplayName).Contains("health", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task NoTokenOrInternalKey_AppearsInAnyLogEventOrSpan()
    {
        await using var app = await GatewayApp.StartAsync();
        var valid = GatewayApp.Token("partner-a");
        var expired = GatewayApp.Token("partner-a", expires: DateTime.UtcNow.AddMinutes(-10));
        var badlySigned = GatewayApp.Token("partner-a", signingKey: new string('x', 64));

        foreach (var token in new[] { valid, expired, badlySigned })
        {
            foreach (var path in new[] { "/v1/orders?customerId=c-1", $"/v1/internal/orders/{Guid.NewGuid()}/status", "/nowhere" })
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, path);
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                request.Headers.Add(InternalServiceAuthDefaults.HeaderName, GatewayApp.InternalApiKey);
                await app.CreateClient().SendAsync(request);
            }
        }

        await app.CreateClient().PostAsJsonAsync("/v1/orders", new { customerId = "c-1" });
        await app.WaitForSpansAsync(s => s.Count(a => a.Kind == ActivityKind.Server) >= 10);

        // Each token's signature, and the key, must be nowhere: a JWT's header and claims are only
        // base64 of public facts, but its last segment is what proves it.
        var secrets = new[] { valid, expired, badlySigned }.Select(t => t.Split('.')[2]).Append(GatewayApp.InternalApiKey).ToList();
        var logText = string.Join("\n", app.Logs.Events.Select(Render));
        var spanText = string.Join("\n", app.Spans.Select(s =>
            string.Join("|", s.DisplayName, s.StatusDescription, string.Join(",", s.TagObjects.Select(t => $"{t.Key}={t.Value}")), string.Join(",", s.Events.SelectMany(e => e.Tags).Select(t => $"{t.Key}={t.Value}")))));

        Assert.NotEmpty(app.Logs.Events);
        Assert.All(secrets, secret =>
        {
            Assert.DoesNotContain(secret, logText, StringComparison.Ordinal);
            Assert.DoesNotContain(secret, spanText, StringComparison.Ordinal);
        });
        Assert.DoesNotContain("Bearer ", logText, StringComparison.Ordinal);
    }

    /// <summary>The gateway's request span (named after its YARP route), not the stub backend's.</summary>
    private static bool IsGatewayServer(Activity activity) =>
        activity.Kind == ActivityKind.Server && activity.DisplayName.StartsWith("GET /v1/orders", StringComparison.Ordinal);

    private static string Render(LogEvent logEvent) =>
        logEvent.RenderMessage() + " " + logEvent.Exception + " " + string.Join(",", logEvent.Properties.Select(p => $"{p.Key}={p.Value}"));
}
