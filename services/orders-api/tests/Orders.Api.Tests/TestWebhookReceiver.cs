using System.Collections.Concurrent;
using Azure.Messaging;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;

namespace Orders.Api.Tests;

/// <summary>
/// A tiny in-process Kestrel listener standing in for the analytics-sink container in
/// docker-compose, so tests can assert exactly what the Event Grid emulator pushed instead of
/// grepping a container's log output. Reached from the emulator container via
/// <see cref="HostAlias"/>, which the fixture maps to the daemon's <c>host-gateway</c>: Docker
/// Desktop defines host.docker.internal by itself, Docker Engine on Linux (CI) doesn't.
/// </summary>
public sealed class TestWebhookReceiver : IAsyncDisposable
{
    /// <summary>The hostname the emulator container pushes to; the receiver listens on 0.0.0.0.</summary>
    public const string HostAlias = "host.docker.internal";

    private readonly WebApplication _app;
    private readonly ConcurrentBag<CloudEvent> _received = [];
    private readonly ConcurrentQueue<ReceivedPush> _pushes = new();

    private TestWebhookReceiver(WebApplication app)
    {
        _app = app;
    }

    public int Port { get; private set; }

    public static async Task<TestWebhookReceiver> StartAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://0.0.0.0:0");
        builder.Logging.ClearProviders();

        var app = builder.Build();
        var receiver = new TestWebhookReceiver(app);

        app.MapPost("/eventgrid-webhook", async context =>
        {
            var body = await BinaryData.FromStreamAsync(context.Request.Body);
            receiver._pushes.Enqueue(new ReceivedPush(context.Request.ContentType, body.ToString()));
            foreach (var cloudEvent in CloudEvent.ParseMany(body, skipValidation: true))
            {
                receiver._received.Add(cloudEvent);
            }

            context.Response.StatusCode = StatusCodes.Status200OK;
        });

        await app.StartAsync();

        receiver.Port = new Uri(app.Urls.First()).Port;

        return receiver;
    }

    /// <summary>Waits for a CloudEvent whose JSON data payload has an "orderId" property
    /// matching <paramref name="orderId"/> -- tests know the OrderId from OrderResponse, not the
    /// internal EventId the outbox dispatcher assigns.</summary>
    public async Task<CloudEvent?> WaitForOrderEventAsync(Guid orderId, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var match = _received.FirstOrDefault(e => MatchesOrderId(e, orderId));
            if (match is not null)
            {
                return match;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        return null;
    }

    /// <summary>Waits for a CloudEvent with this id and returns it with the raw push that carried
    /// it, so tests can check the delivery format as well as the content.</summary>
    public async Task<(CloudEvent Event, ReceivedPush Push)?> WaitForEventIdAsync(string id, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var match = _received.FirstOrDefault(e => e.Id == id);
            if (match is not null)
            {
                return (match, _pushes.First(p => p.Body.Contains(id, StringComparison.Ordinal)));
            }

            await Task.Delay(TimeSpan.FromMilliseconds(200));
        }

        return null;
    }

    public int CountReceivedForOrder(Guid orderId) => _received.Count(e => MatchesOrderId(e, orderId));

    private static bool MatchesOrderId(CloudEvent cloudEvent, Guid orderId)
    {
        if (cloudEvent.Data is null)
        {
            return false;
        }

        // Notification contracts are camelCase JSON (EventGridNotifications.SerializerOptions).
        using var doc = System.Text.Json.JsonDocument.Parse(cloudEvent.Data);
        return doc.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object
            && doc.RootElement.TryGetProperty("orderId", out var orderIdProperty)
            && orderIdProperty.GetGuid() == orderId;
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}

/// <summary>One HTTP push as received: its Content-Type and raw body.</summary>
public sealed record ReceivedPush(string? ContentType, string Body);
