using System.Diagnostics;
using System.Text.Json.Nodes;
using Azure.Messaging.ServiceBus;
using Integration.EventBus;
using Integration.EventBus.Commands;
using Integration.EventBus.Events;
using Integration.EventBus.Replies;
using MeshLoom.Testing;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Clients;
using OrderFulfillment.Orchestrator.Messaging;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>
/// Milestone 6: every hop through the orchestrator keeps the order's trace (docs/architecture.md
/// section 2d has the carriers). The envelope writes the current trace context where MassTransit
/// reads it and reads it back; the starter schedules the orchestration inside the OrderPlaced
/// message's trace; the relay raises the event inside the reply's trace; a send activity sends
/// under a producer span of its own; and a message without trace context still works.
/// </summary>
public sealed class TracePropagationTests : IDisposable
{
    private readonly ActivityCapture _listening = new("MeshLoom");

    public void Dispose() => _listening.Dispose();

    [Fact]
    public void Create_WritesTheCurrentTraceContext_WhereMassTransitReadsIt()
    {
        using var current = ActivityCapture.Source.StartActivity("sending")!;

        var message = MassTransitEnvelope.Create(NewCommand(), "payment-queue", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);

        Assert.Equal(current.Id, message.ApplicationProperties[MassTransitEnvelope.DiagnosticIdProperty]);
        Assert.Equal(current.Id, message.ApplicationProperties[MassTransitEnvelope.MassTransitActivityIdProperty]);
        Assert.Equal(current.Id, JsonNode.Parse(message.Body.ToString())!["headers"]![MassTransitEnvelope.MassTransitActivityIdProperty]!.GetValue<string>());
    }

    [Fact]
    public void Create_WithoutACurrentActivity_WritesNoTraceContext()
    {
        Activity.Current = null;

        var message = MassTransitEnvelope.Create(NewCommand(), "payment-queue", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);

        Assert.False(message.ApplicationProperties.ContainsKey(MassTransitEnvelope.DiagnosticIdProperty));
        Assert.Null(MassTransitEnvelope.Read(Received(message)).TraceParent);
    }

    [Fact]
    public void WriteThenRead_KeepsTheTraceId()
    {
        ActivityTraceId trace;
        ServiceBusMessage sent;
        using (var current = ActivityCapture.Source.StartActivity("sending")!)
        {
            trace = current.TraceId;
            sent = MassTransitEnvelope.Create(NewCommand(), "payment-queue", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var envelope = MassTransitEnvelope.Read(Received(sent));

        Assert.Equal(trace, envelope.TraceContext!.Value.TraceId);
    }

    [Theory]
    [InlineData(true, true, true, "diagnostic")]
    [InlineData(false, true, true, "mt-property")]
    [InlineData(false, false, true, "envelope")]
    [InlineData(false, false, false, null)]
    public void Read_PrefersDiagnosticId_ThenMtActivityId_ThenTheEnvelopeHeader(bool diagnostic, bool mtProperty, bool envelopeHeader, string? expected)
    {
        var ids = new Dictionary<string, string>
        {
            ["diagnostic"] = TraceParent(),
            ["mt-property"] = TraceParent(),
            ["envelope"] = TraceParent(),
        };
        Activity.Current = null;
        var message = MassTransitEnvelope.Create(NewCommand(), "payment-queue", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        if (envelopeHeader)
        {
            var body = JsonNode.Parse(message.Body.ToString())!;
            body["headers"]![MassTransitEnvelope.MassTransitActivityIdProperty] = ids["envelope"];
            message.Body = BinaryData.FromString(body.ToJsonString());
        }

        if (diagnostic)
        {
            message.ApplicationProperties[MassTransitEnvelope.DiagnosticIdProperty] = ids["diagnostic"];
        }

        if (mtProperty)
        {
            message.ApplicationProperties[MassTransitEnvelope.MassTransitActivityIdProperty] = ids["mt-property"];
        }

        Assert.Equal(expected is null ? null : ids[expected], MassTransitEnvelope.Read(Received(message)).TraceParent);
    }

    [Fact]
    public void AnInvalidTraceParent_IsIgnored()
    {
        var message = MassTransitEnvelope.Create(NewCommand(), "payment-queue", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        message.ApplicationProperties[MassTransitEnvelope.DiagnosticIdProperty] = "not-a-traceparent";

        Assert.Null(MassTransitEnvelope.Read(Received(message)).TraceContext);
    }

    [Fact]
    public async Task TheStarter_SchedulesTheOrchestration_InsideTheOrderPlacedMessagesTrace()
    {
        var (envelope, trace) = Traced(NewOrder());
        var gateway = new RecordingGateway();
        Activity.Current = null;

        Assert.Equal(StartDecision.Started, await Starter().StartAsync(gateway, envelope, CancellationToken.None));

        var scheduledIn = Assert.Single(gateway.ScheduledIn);
        Assert.Equal(trace, scheduledIn!.TraceId);
        Assert.Equal(envelope.TraceContext!.Value.SpanId, scheduledIn.ParentSpanId);
    }

    [Fact]
    public async Task TheStarter_AddsNoSpan_WhenTheInvocationIsAlreadyInTheMessagesTrace()
    {
        var (envelope, _) = Traced(NewOrder());
        var gateway = new RecordingGateway();
        using var invocation = ActivityCapture.Source.StartActivity("function StartFulfillment", ActivityKind.Internal, envelope.TraceContext!.Value)!;

        await Starter().StartAsync(gateway, envelope, CancellationToken.None);

        Assert.Same(invocation, Assert.Single(gateway.ScheduledIn));
    }

    [Fact]
    public async Task TheRelay_RaisesTheEvent_InsideTheRepliesTrace()
    {
        var orderId = Guid.NewGuid();
        var (envelope, trace) = Traced(new PaymentCharged(orderId, Guid.NewGuid(), Guid.NewGuid()));
        var gateway = new RecordingGateway();
        gateway.Statuses[orderId.ToString()] = OrchestrationRuntimeStatus.Running;
        Activity.Current = null;

        Assert.True(await new ReplyRelay(NullLogger<ReplyRelay>.Instance).RelayAsync(gateway, envelope, CancellationToken.None));

        Assert.Equal(trace, Assert.Single(gateway.RaisedIn)!.TraceId);
    }

    [Fact]
    public async Task AMessageWithNoTraceContext_StillStartsTheSaga()
    {
        Activity.Current = null;
        var message = MassTransitEnvelope.Create(NewOrder(), "order-placed-trigger", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var envelope = MassTransitEnvelope.Read(Received(message));
        var gateway = new RecordingGateway();

        Assert.Null(envelope.TraceParent);
        Assert.Equal(StartDecision.Started, await Starter().StartAsync(gateway, envelope, CancellationToken.None));
        Assert.Null(Assert.Single(gateway.ScheduledIn));
    }

    [Fact]
    public async Task ASendActivity_SendsUnderAProducerSpanOfItsOwn_TaggedWithTheOrder()
    {
        var sender = new RecordingSender();
        var activities = new FulfillmentActivities(sender, new OrdersApiClient(new HttpClient()), NullLogger<FulfillmentActivities>.Instance);
        var orderId = Guid.NewGuid();
        using var activitySpan = ActivityCapture.Source.StartActivity("activity:SendRefundPayment")!;

        await activities.SendRefundPaymentAsync(orderId, CancellationToken.None);

        var sentIn = Assert.Single(sender.SentIn)!;
        Assert.Equal(ActivityKind.Producer, sentIn.Kind);
        Assert.Equal("payment-queue send", sentIn.DisplayName);
        Assert.Equal(activitySpan.SpanId, sentIn.ParentSpanId);
        Assert.Equal(orderId.ToString(), sentIn.GetTagItem("order.id"));
        Assert.Equal(orderId.ToString(), activitySpan.GetTagItem("order.id"));
    }

    private static string TraceParent() => $"00-{ActivityTraceId.CreateRandom()}-{ActivitySpanId.CreateRandom()}-01";

    /// <summary>A message created inside a span of its own trace, received the way a trigger
    /// receives it; and that trace's id.</summary>
    private static (ReceivedEnvelope Envelope, ActivityTraceId Trace) Traced<T>(T message)
        where T : notnull
    {
        using var sender = ActivityCapture.Source.StartActivity("sender", ActivityKind.Producer, default(ActivityContext))!;
        var sent = MassTransitEnvelope.Create(message, "queue", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        return (MassTransitEnvelope.Read(Received(sent)), sender.TraceId);
    }

    private static ServiceBusReceivedMessage Received(ServiceBusMessage sent) =>
        ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: sent.Body,
            messageId: sent.MessageId,
            correlationId: sent.CorrelationId,
            contentType: sent.ContentType,
            properties: sent.ApplicationProperties);

    private static ChargePayment NewCommand() => new(Guid.NewGuid(), Guid.NewGuid(), 10m, null, "Ada Lovelace", "1 Analytical Way");

    private static OrderPlaced NewOrder() => new(
        Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "customer-1", 19.99m,
        [new OrderPlacedLineItem(Guid.NewGuid(), 1, 19.99m)], null, "Ada Lovelace", "1 Analytical Way");

    private static FulfillmentStarter Starter() =>
        new(Options.Create(new FulfillmentOptions()), NullLogger<FulfillmentStarter>.Instance);

    private sealed class RecordingGateway : IOrchestrationGateway
    {
        public Dictionary<string, OrchestrationRuntimeStatus> Statuses { get; } = [];

        public List<Activity?> ScheduledIn { get; } = [];

        public List<Activity?> RaisedIn { get; } = [];

        public Task<OrchestrationRuntimeStatus?> GetStatusAsync(string instanceId, CancellationToken cancellationToken) =>
            Task.FromResult<OrchestrationRuntimeStatus?>(Statuses.TryGetValue(instanceId, out var status) ? status : null);

        public Task ScheduleAsync(string orchestratorName, string instanceId, object input, CancellationToken cancellationToken)
        {
            ScheduledIn.Add(Activity.Current);
            return Task.CompletedTask;
        }

        public Task RaiseEventAsync(string instanceId, string eventName, object payload, CancellationToken cancellationToken)
        {
            RaisedIn.Add(Activity.Current);
            return Task.CompletedTask;
        }
    }

    private sealed class RecordingSender : ICommandSender
    {
        public List<Activity?> SentIn { get; } = [];

        public Task SendAsync<T>(string queueName, T command, Guid correlationId, TimeSpan? timeToLive, CancellationToken cancellationToken)
            where T : IIntegrationCommand
        {
            SentIn.Add(Activity.Current);
            return Task.CompletedTask;
        }
    }
}
