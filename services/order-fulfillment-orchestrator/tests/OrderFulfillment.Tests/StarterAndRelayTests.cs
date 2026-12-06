using Integration.EventBus.Events;
using Integration.EventBus.Replies;
using MeshLoom.Testing.Workers;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Messaging;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>
/// The two Service Bus-triggered entry points' decisions, against a fake Durable client
/// (<see cref="FakeGateway"/>), with real MassTransit envelopes as input.
/// </summary>
public sealed class StarterAndRelayTests
{
    private readonly CapturingLoggerProvider _logs = new();
    private readonly FakeGateway _gateway = new();

    [Fact]
    public async Task OrderPlaced_SchedulesTheSaga_WithTheOrderIdAsInstanceId_AndConfiguredTimeouts()
    {
        var order = NewOrder();

        var decision = await Starter(stepTimeout: TimeSpan.FromMinutes(4)).StartAsync(_gateway, Envelope(order), CancellationToken.None);

        Assert.Equal(StartDecision.Started, decision);
        var (name, instanceId, input) = Assert.Single(_gateway.Scheduled);
        Assert.Equal(OrderFulfillmentSaga.Name, name);
        Assert.Equal(order.OrderId.ToString(), instanceId);
        var fulfillment = Assert.IsType<FulfillmentInput>(input);
        Assert.Equal(order.OrderId, fulfillment.OrderId);
        Assert.Equal(order.TotalAmount, fulfillment.TotalAmount);
        Assert.Equal(order.RecipientName, fulfillment.RecipientName);
        Assert.Equal([new FulfillmentLine(order.Items[0].ProductId, order.Items[0].Quantity, order.Items[0].UnitPrice)], fulfillment.Lines);
        Assert.Equal(TimeSpan.FromMinutes(4), fulfillment.Timeouts.Step);
        Assert.DoesNotContain(order.PaymentMethodToken!, System.Text.Json.JsonSerializer.Serialize(fulfillment)); // Milestone 4b
    }

    /// <summary>Milestone 7b: the ERP record's order date is the order's own (OrderPlaced's
    /// OrderedAtUtc), which for an order released from review is not the event's time.</summary>
    [Fact]
    public async Task TheInputCarriesTheOrdersDate_NotTheEventsTime()
    {
        var placedAt = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.Zero);
        var order = NewOrder() with { OccurredAtUtc = placedAt.AddDays(2), OrderedAtUtc = placedAt };

        await Starter().StartAsync(_gateway, Envelope(order), CancellationToken.None);

        var fulfillment = Assert.IsType<FulfillmentInput>(Assert.Single(_gateway.Scheduled).Input);
        Assert.Equal(placedAt, fulfillment.OrderedAtUtc);
    }

    /// <summary>An OrderPlaced published before 7b has no OrderedAtUtc: its OccurredAtUtc stands in
    /// (the same moment for an order that wasn't held for review).</summary>
    [Fact]
    public async Task AnOrderPlacedFromBefore7b_FallsBackToTheEventsTime()
    {
        var order = NewOrder();
        Assert.Null(order.OrderedAtUtc);

        await Starter().StartAsync(_gateway, Envelope(order), CancellationToken.None);

        var fulfillment = Assert.IsType<FulfillmentInput>(Assert.Single(_gateway.Scheduled).Input);
        Assert.Equal(order.OccurredAtUtc, fulfillment.OrderedAtUtc);
    }

    [Theory]
    [InlineData(OrchestrationRuntimeStatus.Running)]
    [InlineData(OrchestrationRuntimeStatus.Pending)]
    [InlineData(OrchestrationRuntimeStatus.Completed)]
    [InlineData(OrchestrationRuntimeStatus.Failed)]
    public async Task DuplicateDelivery_DoesNotStartASecondInstance_WhateverTheFirstOnesStatus(OrchestrationRuntimeStatus existing)
    {
        // Completed and Failed matter most: scheduling over a finished instance id would replace it.
        var order = NewOrder();
        _gateway.Statuses[order.OrderId.ToString()] = existing;

        var decision = await Starter().StartAsync(_gateway, Envelope(order), CancellationToken.None);

        Assert.Equal(StartDecision.AlreadyStarted, decision);
        Assert.Empty(_gateway.Scheduled);
        Assert.Contains(_logs.Entries, e => e.EventId == SagaLogEvents.DuplicateStartIgnored);
    }

    [Fact]
    public async Task TwoDeliveriesRacing_TheLoserOfTheScheduleIsTreatedAsADuplicate()
    {
        var order = NewOrder();
        _gateway.OnSchedule = instanceId =>
        {
            // The other delivery got there between the check and the schedule.
            _gateway.Statuses[instanceId] = OrchestrationRuntimeStatus.Pending;
            throw new InvalidOperationException($"An orchestration with instance ID '{instanceId}' already exists.");
        };

        var decision = await Starter().StartAsync(_gateway, Envelope(order), CancellationToken.None);

        Assert.Equal(StartDecision.AlreadyStarted, decision);
    }

    [Fact]
    public async Task ScheduleFailure_ForAnyOtherReason_IsRethrown_SoTheMessageIsRetried()
    {
        _gateway.OnSchedule = _ => throw new InvalidOperationException("Task hub storage unavailable.");

        await Assert.ThrowsAsync<InvalidOperationException>(() => Starter().StartAsync(_gateway, Envelope(NewOrder()), CancellationToken.None));
    }

    [Fact]
    public async Task FlaggedOrder_IsNeverScheduled()
    {
        var decision = await Starter().StartAsync(_gateway, Envelope(NewOrder() with { RequiresReview = true }), CancellationToken.None);

        Assert.Equal(StartDecision.RequiresReview, decision);
        Assert.Empty(_gateway.Scheduled);
        Assert.Empty(_gateway.StatusQueries);
        Assert.Contains(_logs.Entries, e => e.EventId == SagaLogEvents.FlaggedOrderIgnored);
    }

    [Fact]
    public async Task OrderCancelled_IsIgnored_AndAnythingElseIsRejected()
    {
        var cancelled = Envelope(new OrderCancelled(Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "Customer request."));

        Assert.Equal(StartDecision.Ignored, await Starter().StartAsync(_gateway, cancelled, CancellationToken.None));
        await Assert.ThrowsAsync<InvalidEnvelopeException>(() =>
            Starter().StartAsync(_gateway, Envelope(new PaymentCharged(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid())), CancellationToken.None));
        Assert.Empty(_gateway.Scheduled);
    }

    public static TheoryData<IFulfillmentReply, string> RepliesAndEvents()
    {
        var orderId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        return new TheoryData<IFulfillmentReply, string>
        {
            { new InventoryReserved(orderId, commandId, Guid.NewGuid()), SagaEvents.InventoryResult },
            { new InventoryReservationFailed(orderId, commandId, "Short."), SagaEvents.InventoryResult },
            { new PaymentCharged(orderId, commandId, Guid.NewGuid()), SagaEvents.PaymentResult },
            { new PaymentDeclined(orderId, commandId, "Declined."), SagaEvents.PaymentResult },
            { new ShipmentArranged(orderId, commandId, Guid.NewGuid(), "FSC1", new DateOnly(2026, 10, 7)), SagaEvents.ShipmentResult },
            { new ShipmentFailed(orderId, commandId, "Rejected."), SagaEvents.ShipmentResult },
            { new InventoryReleased(orderId, commandId, null, false), SagaEvents.ReleaseResult },
            { new PaymentRefunded(orderId, commandId, []), SagaEvents.RefundResult },
            { new ShipmentCancelled(orderId, commandId, null, false), SagaEvents.CancelResult },
        };
    }

    [Theory]
    [MemberData(nameof(RepliesAndEvents))]
    public async Task EveryReply_IsRaisedAsItsStepsEvent_OnTheOrdersInstance(IFulfillmentReply reply, string expectedEvent)
    {
        _gateway.Statuses[reply.OrderId.ToString()] = OrchestrationRuntimeStatus.Running;

        var raised = await Relay().RelayAsync(_gateway, Envelope(reply), CancellationToken.None);

        Assert.True(raised);
        var (instanceId, eventName, payload) = Assert.Single(_gateway.Raised);
        Assert.Equal(reply.OrderId.ToString(), instanceId);
        Assert.Equal(expectedEvent, eventName);
        // As JSON: records holding a list compare the list by reference.
        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(SagaEvents.ToEvent(reply).Payload), System.Text.Json.JsonSerializer.Serialize(payload));
    }

    [Fact]
    public async Task ReplyPayloads_CarryWhatTheSagaNeeds()
    {
        var orderId = Guid.NewGuid();
        var commandId = Guid.NewGuid();
        var eta = new DateOnly(2026, 10, 7);

        Assert.Equal(new ShipmentResult(commandId, true, Guid.Empty, "FSC1", eta, null), SagaEvents.ToEvent(new ShipmentArranged(orderId, commandId, Guid.Empty, "FSC1", eta)).Payload);
        Assert.Equal(new PaymentResult(commandId, false, null, "Declined."), SagaEvents.ToEvent(new PaymentDeclined(orderId, commandId, "Declined.")).Payload);
        Assert.Equal(new InventoryResult(commandId, false, null, "Short."), SagaEvents.ToEvent(new InventoryReservationFailed(orderId, commandId, "Short.")).Payload);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(OrchestrationRuntimeStatus.Completed)]
    [InlineData(OrchestrationRuntimeStatus.Failed)]
    [InlineData(OrchestrationRuntimeStatus.Terminated)]
    public async Task ReplyForAMissingOrFinishedInstance_IsLoggedAndDropped(OrchestrationRuntimeStatus? status)
    {
        var reply = new PaymentCharged(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        if (status is { } existing)
        {
            _gateway.Statuses[reply.OrderId.ToString()] = existing;
        }

        var raised = await Relay().RelayAsync(_gateway, Envelope(reply), CancellationToken.None);

        Assert.False(raised);
        Assert.Empty(_gateway.Raised);
        var dropped = Assert.Single(_logs.Entries, e => e.EventId == SagaLogEvents.ReplyDropped);
        Assert.Contains(reply.OrderId.ToString(), dropped.Message);
    }

    [Fact]
    public async Task NonReplyOnTheRepliesQueue_IsRejected()
    {
        await Assert.ThrowsAsync<InvalidEnvelopeException>(() => Relay().RelayAsync(_gateway, Envelope(NewOrder()), CancellationToken.None));
    }

    private FulfillmentStarter Starter(TimeSpan? stepTimeout = null) => new(
        Options.Create(new FulfillmentOptions { StepTimeout = stepTimeout ?? TimeSpan.FromMinutes(10) }),
        LoggerFactory().CreateLogger<FulfillmentStarter>());

    private ReplyRelay Relay() => new(LoggerFactory().CreateLogger<ReplyRelay>());

    private ILoggerFactory LoggerFactory() => Microsoft.Extensions.Logging.LoggerFactory.Create(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));

    /// <summary>Wraps a message the way MassTransit puts it on the wire, then reads it back the way
    /// the triggered functions do.</summary>
    private static ReceivedEnvelope Envelope<T>(T message)
        where T : notnull =>
        MassTransitEnvelope.Read(MassTransitEnvelope.Create(message, "queue", Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow).Body);

    private static OrderPlaced NewOrder() => new(
        Guid.NewGuid(),
        DateTimeOffset.UtcNow,
        Guid.NewGuid(),
        "customer-1",
        59.97m,
        [new OrderPlacedLineItem(Guid.NewGuid(), 3, 19.99m)],
        "pm_test_visa_4242424242424242",
        "Ada Lovelace",
        "1 Analytical Engine Way");

    private sealed class FakeGateway : IOrchestrationGateway
    {
        public Dictionary<string, OrchestrationRuntimeStatus> Statuses { get; } = [];

        public List<string> StatusQueries { get; } = [];

        public List<(string Name, string InstanceId, object Input)> Scheduled { get; } = [];

        public List<(string InstanceId, string EventName, object Payload)> Raised { get; } = [];

        public Action<string>? OnSchedule { get; set; }

        public Task<OrchestrationRuntimeStatus?> GetStatusAsync(string instanceId, CancellationToken cancellationToken)
        {
            StatusQueries.Add(instanceId);
            return Task.FromResult<OrchestrationRuntimeStatus?>(Statuses.TryGetValue(instanceId, out var status) ? status : null);
        }

        public Task ScheduleAsync(string orchestratorName, string instanceId, object input, CancellationToken cancellationToken)
        {
            OnSchedule?.Invoke(instanceId);
            Scheduled.Add((orchestratorName, instanceId, input));
            return Task.CompletedTask;
        }

        public Task RaiseEventAsync(string instanceId, string eventName, object payload, CancellationToken cancellationToken)
        {
            Raised.Add((instanceId, eventName, payload));
            return Task.CompletedTask;
        }
    }
}
