using System.Text.Json;
using Azure;
using Azure.Messaging;
using Azure.Messaging.EventGrid.Namespaces;

namespace Orders.Api.Tests;

/// <summary>
/// Guards for the Event Grid emulator's namespace-topic behavior that Workers.Notification and
/// Orders.Api's publisher rely on (docs/architecture.md section 2b), in the same spirit as the
/// Service Bus emulator guards: each test pins what the emulator does today, including where it
/// differs from Azure, so an image upgrade that changes it fails here and the doc gets updated.
/// Everything goes through the GA Azure.Messaging.EventGrid.Namespaces clients over plain http
/// with an AzureKeyCredential, which is itself one of the findings (no workaround needed). Runs
/// against a probe topic of its own (<see cref="OrdersApiFixture.EmulatorProbeTopic"/>), shaped
/// like order-events: one pull subscription and one push subscription.
/// </summary>
[Collection(OrdersApiCollection.Name)]
public class EventGridEmulatorNamespaceTopicTests(OrdersApiFixture fixture)
{
    private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(10);

    /// <summary>How long "nothing arrives" is watched for. The emulator holds an empty receive
    /// open for 50 s whatever maxWaitTime says, so the absence checks cancel instead.</summary>
    private static readonly TimeSpan AbsenceWindow = TimeSpan.FromSeconds(3);

    private EventGridSenderClient Sender => new(fixture.EventGridNamespaceEndpoint, OrdersApiFixture.EmulatorProbeTopic, new AzureKeyCredential("test-key"));

    private EventGridReceiverClient Receiver => new(
        fixture.EventGridNamespaceEndpoint,
        OrdersApiFixture.EmulatorProbeTopic,
        OrdersApiFixture.EmulatorProbeSubscription,
        new AzureKeyCredential("test-key"));

    [Fact]
    public async Task PublishedEvent_IsPulledFromTheQueueSubscription_AndPushedToTheWebhookAsAJsonArray()
    {
        var sent = NewEvent("delivered");
        await Sender.SendAsync(sent);

        var received = await ReceiveAsync(Receiver, sent.Id);
        Assert.Equal(sent.Type, received.Event.Type);
        Assert.Equal(sent.Source, received.Event.Source);
        Assert.Equal(sent.Subject, received.Event.Subject);
        Assert.Equal("application/json", received.Event.DataContentType);
        Assert.Equal("delivered", JsonDocument.Parse(received.Event.Data!).RootElement.GetProperty("Tag").GetString());
        Assert.False(string.IsNullOrEmpty(received.BrokerProperties.LockToken));
        await AcknowledgeAsync(received);

        // The push subscription gets its own copy of the same event: one POST whose body is a JSON
        // array of structured-mode CloudEvents, with Content-Type application/json (not
        // application/cloudevents-batch+json, and not binary mode).
        var pushed = await fixture.WebhookReceiver.WaitForEventIdAsync(sent.Id, TimeSpan.FromSeconds(30));
        Assert.NotNull(pushed);
        Assert.Equal(sent.Type, pushed.Value.Event.Type);
        Assert.StartsWith("application/json", pushed.Value.Push.ContentType);
        var body = JsonDocument.Parse(pushed.Value.Push.Body).RootElement;
        Assert.Equal(JsonValueKind.Array, body.ValueKind);
        Assert.Contains(body.EnumerateArray(), e => e.GetProperty("id").GetString() == sent.Id && e.GetProperty("specversion").GetString() == "1.0");
    }

    [Fact]
    public async Task AcknowledgedEvent_IsGone()
    {
        var sent = NewEvent("acknowledged");
        await Sender.SendAsync(sent);

        await AcknowledgeAsync(await ReceiveAsync(Receiver, sent.Id));

        await AssertNotRedeliveredAsync(sent.Id);
    }

    [Fact]
    public async Task RejectedEvent_IsGone_AndNotRedelivered()
    {
        var sent = NewEvent("rejected");
        await Sender.SendAsync(sent);

        var received = await ReceiveAsync(Receiver, sent.Id);
        RejectResult result = await Receiver.RejectAsync([received.BrokerProperties.LockToken]);
        Assert.Equal([received.BrokerProperties.LockToken], result.SucceededLockTokens);

        // The emulator has no dead-letter destination: Reject deletes, exactly like Acknowledge.
        // Azure would dead-letter it to the subscription's storage container, if one is set.
        await AssertNotRedeliveredAsync(sent.Id);
    }

    [Fact]
    public async Task ReleasedEvent_IsRedeliveredAtOnce_WithDeliveryCountStillOne_EvenWithADelay()
    {
        var sent = NewEvent("released");
        await Sender.SendAsync(sent);

        var first = await ReceiveAsync(Receiver, sent.Id);
        Assert.Equal(1, first.BrokerProperties.DeliveryCount);
        ReleaseResult released = await Receiver.ReleaseAsync([first.BrokerProperties.LockToken]);
        Assert.Equal([first.BrokerProperties.LockToken], released.SucceededLockTokens);

        var second = await ReceiveAsync(Receiver, sent.Id);
        Assert.NotEqual(first.BrokerProperties.LockToken, second.BrokerProperties.LockToken);

        // Azure would report 2 here. The emulator hard-codes 1 on every delivery, so a consumer
        // can't use the count to stop redelivering a poison event.
        Assert.Equal(1, second.BrokerProperties.DeliveryCount);

        // A release delay is accepted but ignored: the event is back immediately, not after 10 s.
        await Receiver.ReleaseAsync([second.BrokerProperties.LockToken], ReleaseDelay.TenSeconds);
        var started = DateTime.UtcNow;
        var third = await ReceiveAsync(Receiver, sent.Id);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5), "A delayed release came back only after the delay.");
        Assert.Equal(1, third.BrokerProperties.DeliveryCount);
        await AcknowledgeAsync(third);
    }

    [Fact]
    public async Task Receive_ReturnsOneEventPerCall_WhateverMaxEventsSays()
    {
        var sent = new[] { NewEvent("batch-1"), NewEvent("batch-2"), NewEvent("batch-3") };
        await Sender.SendAsync(sent);

        var ids = new List<string>();
        while (!sent.All(e => ids.Contains(e.Id)))
        {
            using var cts = new CancellationTokenSource(ReceiveTimeout);
            ReceiveResult result = await Receiver.ReceiveAsync(maxEvents: 10, maxWaitTime: TimeSpan.FromSeconds(10), cancellationToken: cts.Token);
            Assert.Single(result.Details);
            ids.Add(result.Details[0].Event.Id);
            await AcknowledgeAsync(result.Details[0]);
        }

        Assert.Equal(sent.Length, ids.Count(id => sent.Any(e => e.Id == id)));
    }

    [Fact]
    public async Task EmptyReceive_IgnoresMaxWaitTime()
    {
        // maxWaitTime 10 s, but the emulator keeps the request open for its own fixed 50 s: still
        // pending well after 10 s. Workers.Notification bounds each receive itself for this reason.
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = DateTime.UtcNow;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
        {
            ReceiveResult result = await Receiver.ReceiveAsync(maxEvents: 1, maxWaitTime: TimeSpan.FromSeconds(10), cancellationToken: cts.Token);

            // Another test's leftover, if any: settle it so it doesn't leak, and fail loudly.
            foreach (var detail in result.Details)
            {
                await AcknowledgeAsync(detail);
            }

            Assert.Fail($"Receive returned after {DateTime.UtcNow - started} with {result.Details.Count} event(s).");
        });
    }

    /// <summary>Azure's default receive lock is 60 s; after it, an unacknowledged event becomes
    /// available again. The emulator never expires a lock: the event stays in flight (invisible)
    /// until it is settled, and the original lock token still works long after.</summary>
    [Fact]
    public async Task UnacknowledgedEvent_IsNotRedeliveredAfterAzuresDefaultLockDuration_AndItsLockStaysValid()
    {
        var sent = NewEvent("lock-expiry");
        await Sender.SendAsync(sent);
        var received = await ReceiveAsync(Receiver, sent.Id);

        await Task.Delay(TimeSpan.FromSeconds(65));

        await AssertNotRedeliveredAsync(sent.Id);
        await AcknowledgeAsync(received);
    }

    /// <summary>Workers.Notification's readiness check: acknowledging a lock token that doesn't
    /// exist is a cheap round trip that settles nothing. The emulator answers 200 with the token
    /// listed as failed.</summary>
    [Fact]
    public async Task AcknowledgingAnUnknownLockToken_Succeeds_WithTheTokenListedAsFailed()
    {
        AcknowledgeResult result = await Receiver.AcknowledgeAsync(["readiness-probe"]);

        Assert.Empty(result.SucceededLockTokens);
        Assert.Equal("readiness-probe", Assert.Single(result.FailedLockTokens).LockToken);
    }

    /// <summary>
    /// Milestone 6 probe (docs/architecture.md section 2d): the W3C trace context travels as the
    /// CloudEvents distributed-tracing extension ("traceparent", "tracestate"), and the emulator
    /// keeps both attributes on the pulled event and on the pushed copy. Orders.Api's dispatcher
    /// sets them and Workers.Notification continues the trace from them.
    /// </summary>
    [Fact]
    public async Task TraceparentExtension_SurvivesPullAndPush()
    {
        var sent = NewEvent("traced");
        var traceParent = $"00-{System.Diagnostics.ActivityTraceId.CreateRandom()}-{System.Diagnostics.ActivitySpanId.CreateRandom()}-01";
        sent.ExtensionAttributes["traceparent"] = traceParent;
        sent.ExtensionAttributes["tracestate"] = "meshloom=probe";
        await Sender.SendAsync(sent);

        var received = await ReceiveAsync(Receiver, sent.Id);
        Assert.Equal(traceParent, received.Event.ExtensionAttributes["traceparent"]);
        Assert.Equal("meshloom=probe", received.Event.ExtensionAttributes["tracestate"]);
        await AcknowledgeAsync(received);

        var pushed = await fixture.WebhookReceiver.WaitForEventIdAsync(sent.Id, TimeSpan.FromSeconds(30));
        Assert.NotNull(pushed);
        Assert.Equal(traceParent, pushed.Value.Event.ExtensionAttributes["traceparent"]);
        Assert.Equal("meshloom=probe", pushed.Value.Event.ExtensionAttributes["tracestate"]);
    }

    private static CloudEvent NewEvent(string tag) =>
        new("/tests/emulator-probe", "MeshLoom.Tests.EmulatorProbe.v1", new { Tag = tag })
        {
            Id = Guid.NewGuid().ToString(),
            Subject = $"probes/{tag}",

            // Not set by this constructor; the Orders.Api publisher sets it the same way.
            DataContentType = "application/json",
        };

    /// <summary>Receives until the event with <paramref name="id"/> arrives. Anything else on the
    /// probe queue (a leftover from a failed run) is acknowledged out of the way.</summary>
    private async Task<ReceiveDetails> ReceiveAsync(EventGridReceiverClient receiver, string id)
    {
        using var cts = new CancellationTokenSource(ReceiveTimeout);
        while (true)
        {
            ReceiveResult result = await receiver.ReceiveAsync(maxEvents: 1, cancellationToken: cts.Token);
            foreach (var detail in result.Details)
            {
                if (detail.Event.Id == id)
                {
                    return detail;
                }

                await AcknowledgeAsync(detail);
            }
        }
    }

    private async Task AssertNotRedeliveredAsync(string id)
    {
        using var cts = new CancellationTokenSource(AbsenceWindow);
        try
        {
            while (true)
            {
                ReceiveResult result = await Receiver.ReceiveAsync(maxEvents: 1, cancellationToken: cts.Token);
                foreach (var detail in result.Details)
                {
                    await AcknowledgeAsync(detail);
                    Assert.NotEqual(id, detail.Event.Id);
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Nothing (more) within the window.
        }
    }

    private async Task AcknowledgeAsync(ReceiveDetails detail)
    {
        AcknowledgeResult result = await Receiver.AcknowledgeAsync([detail.BrokerProperties.LockToken]);
        Assert.Equal([detail.BrokerProperties.LockToken], result.SucceededLockTokens);
    }
}
