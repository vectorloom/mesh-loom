using System.Diagnostics;
using System.Diagnostics.Metrics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;

namespace BuildingBlocks.Observability.Tests;

/// <summary>
/// The telemetry hygiene rules (Milestone 6), each driven through a real host with an in-memory
/// exporter: the payment token never leaves unmasked in a span attribute, span event (exceptions
/// included), log attribute or metric tag; query strings lose their values but keep the path; no
/// bodies or headers are recorded, so the internal API key and a partner bearer token never
/// appear.
/// </summary>
public sealed class TelemetryHygieneTests
{
    private const string Token = "pm_live_visa_4242424242424242";
    private const string InternalKey = "internal-key-that-must-not-leak";
    private const string BearerToken = "eyJhbGciOiJIUzI1NiJ9.partner-token-that-must-not-leak.sig";

    [Fact]
    public async Task TheToken_IsMasked_InSpanAttributes_Events_ExceptionsAndStatus()
    {
        await using var app = await ObservedApp.StartAsync(map: web => web.MapGet("/leaky", () =>
        {
            var span = Activity.Current!;
            span.SetTag("payment.method", Token);
            span.AddEvent(new ActivityEvent("charge", tags: new ActivityTagsCollection { ["detail"] = $"charging {Token}" }));
            span.AddException(new InvalidOperationException($"Gateway refused {Token} (card 4242424242424242)."));
            span.SetStatus(ActivityStatusCode.Error, $"declined {Token}");
            return Results.Ok();
        }));

        await app.Client.GetAsync("/leaky");

        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "GET /leaky"));
        var leaky = spans.Single(a => a.DisplayName == "GET /leaky");
        AssertClean(AllText(spans), Token, "4242424242424242");
        Assert.Equal(TelemetryRedaction.Redact(Token), leaky.GetTagItem("payment.method"));
        Assert.EndsWith("4242", (string)leaky.GetTagItem("payment.method")!);
        Assert.Contains("****4242", leaky.StatusDescription);
    }

    [Fact]
    public async Task QueryStrings_LoseTheirValues_ButKeepThePath()
    {
        await using var app = await ObservedApp.StartAsync();

        await app.Client.GetAsync("/call?customerId=customer-secret-1&page=2");

        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "GET /call") && s.Any(a => a.Kind == ActivityKind.Client));
        var server = spans.Single(a => a.DisplayName == "GET /call");
        var client = spans.Single(a => a.Kind == ActivityKind.Client);

        Assert.Equal("/call", server.GetTagItem("url.path"));
        Assert.Equal("?customerId=Redacted&page=Redacted", server.GetTagItem("url.query"));
        // .NET's own HttpClient span is stricter still: it replaces the whole query with "*".
        Assert.Contains("/v1/things?", (string)client.GetTagItem("url.full")!);
        AssertClean(AllText(spans), "customer-secret-1", "c-1");
    }

    [Fact]
    public async Task HeadersAndBodies_AreNeverRecorded()
    {
        await using var app = await ObservedApp.StartAsync(map: web => web.MapPost("/echo", async (HttpContext context, IHttpClientFactory factory) =>
        {
            using var downstream = new HttpRequestMessage(HttpMethod.Post, "v1/things")
            {
                Content = new StringContent($"{{\"token\":\"{Token}\"}}"),
            };
            downstream.Headers.Add("X-Internal-Api-Key", InternalKey);
            downstream.Headers.Authorization = new("Bearer", BearerToken);
            using var response = await factory.CreateClient("downstream").SendAsync(downstream);
            return Results.Ok();
        }));
        using var request = new HttpRequestMessage(HttpMethod.Post, "/echo")
        {
            Content = new StringContent($"{{\"paymentMethodToken\":\"{Token}\"}}", System.Text.Encoding.UTF8, "application/json"),
        };
        request.Headers.Add("X-Internal-Api-Key", InternalKey);
        request.Headers.Authorization = new("Bearer", BearerToken);

        await app.Client.SendAsync(request);

        var spans = await app.WaitForSpansAsync(s => s.Any(a => a.DisplayName == "POST /echo") && s.Any(a => a.Kind == ActivityKind.Client));
        AssertClean(AllText(spans), InternalKey, BearerToken, Token, "4242424242424242");
    }

    [Fact]
    public async Task SerilogEvents_HaveTheTokenMasked()
    {
        await using var app = await ObservedApp.StartAsync(map: web => web.MapGet("/log-token", (ILogger<TelemetryHygieneTests> logger) =>
        {
            logger.LogWarning("Charge failed for {PaymentMethod}.", Token);
            return Results.Ok();
        }));

        await app.Client.GetAsync("/log-token");

        var line = Assert.Single(app.Logs.Events, e => e.MessageTemplate.Text.StartsWith("Charge failed", StringComparison.Ordinal));
        Assert.DoesNotContain(Token, line.RenderMessage());
        Assert.Contains("****4242", line.RenderMessage());
    }

    [Fact]
    public async Task OpenTelemetryLogRecords_HaveTheTokenMasked()
    {
        var records = new List<LogRecord>();
        await using var app = await ObservedApp.StartAsync(
            new Dictionary<string, string?> { [TelemetryExporters.OtlpEndpointKey] = "http://127.0.0.1:1" },
            map: web => web.MapGet("/log-token", (ILogger<TelemetryHygieneTests> logger) =>
            {
                logger.LogWarning("Charge failed for {PaymentMethod}.", Token);
                return Results.Ok();
            }),
            configure: o => o.ConfigureLogging = logging => logging.AddInMemoryExporter(records));

        await app.Client.GetAsync("/log-token");

        var record = Assert.Single(records.ToArray(), r => r.FormattedMessage?.StartsWith("Charge failed", StringComparison.Ordinal) == true);
        var text = string.Join("\n", new[] { record.FormattedMessage, record.Body }.Concat(record.Attributes!.Select(a => $"{a.Key}={a.Value}")));
        AssertClean(text, Token);
        Assert.Contains("****4242", text);
    }

    [Fact]
    public async Task MetricTags_NeverCarryOrderOrPaymentData()
    {
        var tagValues = new List<string>();
        using var meters = new MeterListener
        {
            InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Meter.Name.StartsWith(MeshLoomTelemetry.Name, StringComparison.Ordinal))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            },
        };
        meters.SetMeasurementEventCallback<long>((_, _, tags, _) => { lock (tagValues) { tagValues.AddRange(tags.ToArray().Select(t => $"{t.Key}={t.Value}")); } });
        meters.SetMeasurementEventCallback<double>((_, _, tags, _) => { lock (tagValues) { tagValues.AddRange(tags.ToArray().Select(t => $"{t.Key}={t.Value}")); } });
        meters.Start();

        BusinessMetrics.OrderPlaced(requiresReview: false, BusinessMetrics.FraudCheckEnabled);
        BusinessMetrics.SagaFinished("Completed", TimeSpan.FromSeconds(3));
        BusinessMetrics.SagaStepTimedOut("payment");
        BusinessMetrics.SagaCompensationFailed();
        BusinessMetrics.MessageDeadLettered("payment-queue");
        BusinessMetrics.ErpSubmission(sent: true); // Milestone 7b
        BusinessMetrics.ErpSubmission(sent: false);

        lock (tagValues)
        {
            Assert.NotEmpty(tagValues);
            Assert.All(tagValues, tag => Assert.Matches(@"^(requires_review=(True|False)|fraud_check=(enabled|disabled|missing)|status=(Completed|Compensated|Failed)|step=(inventory|payment|shipment)|queue=[a-z-]+|outcome=(sent|not_sent)|health\.check\.(name|status)=.*)$", tag));
        }
    }

    [Theory]
    [InlineData("pm_test_visa", "********visa")]
    [InlineData("card pm_live_4242424242424242 declined", "card ********************4242 declined")]
    [InlineData("number 4111111111111111.", "number ************1111.")]
    [InlineData("FSC348467476739", "FSC348467476739")] // a tracking number
    [InlineData("4bf92f3577b34da6a3ce929d0e0e4736", "4bf92f3577b34da6a3ce929d0e0e4736")] // a trace id
    [InlineData("d1f8c2a0-1234-4b6e-9c51-6f0f6f0f6f0f", "d1f8c2a0-1234-4b6e-9c51-6f0f6f0f6f0f")] // an order id
    [InlineData("pm_", "pm_")]
    public void Redact_MasksTokensAndCardNumbers_Only(string input, string expected) =>
        Assert.Equal(expected, TelemetryRedaction.Redact(input));

    [Theory]
    [InlineData("http://orders-api/v1/orders?customerId=c-1&take=20", "http://orders-api/v1/orders?customerId=Redacted&take=Redacted")]
    [InlineData("customerId=c-1", "customerId=Redacted")]
    [InlineData("http://store/?category=Plumbing#top", "http://store/?category=Redacted")]
    [InlineData("http://orders-api/v1/orders/abc", "http://orders-api/v1/orders/abc")]
    public void RedactQuery_KeepsKeysAndPath(string input, string expected) =>
        Assert.Equal(expected, TelemetryRedaction.RedactQuery(input));

    private static string AllText(IEnumerable<Activity> spans) => string.Join(
        "\n",
        spans.SelectMany(span => new[] { span.DisplayName, span.StatusDescription }
            .Concat(span.TagObjects.Select(t => $"{t.Key}={t.Value}"))
            .Concat(span.Events.SelectMany(e => e.Tags.Select(t => $"{e.Name}:{t.Key}={t.Value}"))))
            .Where(text => text is not null));

    private static void AssertClean(string text, params string[] secrets)
    {
        foreach (var secret in secrets)
        {
            Assert.DoesNotContain(secret, text);
        }
    }
}
