using System.Runtime.CompilerServices;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.Messaging.Workers;

/// <summary>
/// The transport-independent middleware every worker consumer runs, applied from its consumer
/// definition so the real Service Bus endpoint and the MassTransit test harness run the same
/// pipeline. Outermost first:
/// <list type="number">
/// <item><see cref="DeadLetterAlertFilter"/>: logs MessageDeadLettered for anything that gets
/// past both retry stages.</item>
/// <item>UseDelayedRedelivery: the second, slower stage, so a short downstream outage doesn't
/// dead-letter messages. By default 30 s, 2 min, then 5 min
/// (<see cref="WorkerEndpointOptions.DelayedRedeliveryIntervals"/>), each a Service Bus scheduled
/// copy on the same queue. <see cref="NonTransientDownstreamException"/> is not redelivered.</item>
/// <item>UseMessageRetry: 3 attempts in total (1 + 2 retries, 200 ms then 400 ms apart).
/// <see cref="NonTransientDownstreamException"/> (validation or other 4xx, except 408, 409 and
/// 429) is not retried. This sits on top of the HttpClients' own resilience retries, so a
/// persistently failing API is tried at most 3 × (1 + MaxRetryAttempts) times per delivery; the
/// circuit breaker cuts that short. Worst case that's about 3 × the 30 s total HTTP timeout,
/// longer than the queues' 1-minute LockDuration, which MassTransit's automatic lock renewal
/// (up to 5 minutes by default) covers.</item>
/// <item>UseInMemoryOutbox: sends only actually leave if the consumer completes, and a retried
/// attempt never leaks an earlier attempt's send.</item>
/// </list>
/// The Service Bus-specific settings (ConfigureConsumeTopology = false, native dead-lettering)
/// are set by <see cref="WorkerReceiveEndpointExtensions.WorkerReceiveEndpoint{TConsumer}"/>,
/// because the in-memory test transport doesn't have them.
/// </summary>
public static class WorkerConsumerPipeline
{
    public static readonly TimeSpan FirstRetryInterval = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan RetryIntervalIncrement = TimeSpan.FromMilliseconds(200);
    public const int RetryLimit = 2;

    private static readonly ConditionalWeakTable<IReceiveEndpointConfigurator, OrderIdExtractors> AlertOrderIdExtractors = new();

    /// <summary>
    /// Applies the worker pipeline to one consumer. Call from
    /// ConsumerDefinition.ConfigureConsumer; <paramref name="orderIdOf"/> extracts the OrderId the
    /// MessageDeadLettered event reports (it falls back to the message's CorrelationId).
    /// </summary>
    public static void UseWorkerPipeline<TConsumer>(
        this IConsumerConfigurator<TConsumer> consumerConfigurator,
        IReceiveEndpointConfigurator endpointConfigurator,
        IRegistrationContext context,
        string queueName,
        WorkerEndpointOptions options,
        Func<ConsumeContext, Guid?> orderIdOf)
        where TConsumer : class
    {
        // No Fault<T> events. Nothing consumes them, and publishing one means creating a
        // MassTransit/Fault--... topic. On the Service Bus emulator (2.0.1) topic operations
        // hang, which stalled the whole consume after the final retry: no alert, no
        // dead-lettering, just a lock that lapsed until MaxDeliveryCount (docs/architecture.md
        // section 2a). Our topology is queue-only and declared in Config.json anyway.
        endpointConfigurator.PublishFaults = false;

        // One alert filter per endpoint, however many consumers share it (inventory-queue and
        // payment-queue each carry a command and its compensation since Milestone 4). A second
        // filter would log MessageDeadLettered twice. Each consumer adds how to find the OrderId
        // in its own message type.
        AlertOrderIdExtractors.GetValue(endpointConfigurator, endpoint =>
        {
            var extractors = new OrderIdExtractors();
            endpoint.UseFilter(new DeadLetterAlertFilter(
                context.GetRequiredService<ILoggerFactory>().CreateLogger<DeadLetterAlertFilter>(),
                queueName,
                options.MaxDeliveryCount,
                extractors.OrderIdOf));
            return extractors;
        }).Add(orderIdOf);

        // Redelivery, retry and outbox go on the consumer's pipe, which runs inside the endpoint's
        // consume pipe, so the alert filter above is guaranteed to sit outside all of them. (With
        // the retry on the endpoint, MassTransit placed it outside the filter regardless of call
        // order, and the alert fired once per attempt.)
        //
        // Delayed redelivery outermost, so each redelivery gets a fresh round of in-process
        // retries. On Service Bus it re-sends the message to this same queue as a native
        // scheduled message (ScheduledEnqueueTime) and completes the current delivery, so no
        // lock is held while waiting, and no topic or separate scheduler is involved (verified
        // against emulator 2.0.1 by ServiceBusEmulatorSchedulingTests). The copy carries
        // MT-Redelivery-Count, which the alert reports.
        consumerConfigurator.UseDelayedRedelivery(redelivery =>
        {
            redelivery.Intervals(options.EffectiveDelayedRedeliveryIntervals.ToArray());
            redelivery.Ignore<NonTransientDownstreamException>();
        });

        consumerConfigurator.UseMessageRetry(retry =>
        {
            retry.Incremental(RetryLimit, FirstRetryInterval, RetryIntervalIncrement);
            retry.Ignore<NonTransientDownstreamException>();
        });

        consumerConfigurator.UseInMemoryOutbox(context);

        // Milestone 6: order.id on the consume span too (the alert filter above runs under
        // MassTransit's receive span, one level up).
        consumerConfigurator.UseFilter(new OrderTagConsumerFilter<TConsumer>(orderIdOf));
    }
}

/// <summary>Tags the span current inside the consumer pipe (MassTransit's consume span) with
/// order.id, from the same OrderId extractor the dead-letter alert uses.</summary>
internal sealed class OrderTagConsumerFilter<TConsumer>(Func<ConsumeContext, Guid?> orderIdOf) : IFilter<ConsumerConsumeContext<TConsumer>>
    where TConsumer : class
{
    public Task Send(ConsumerConsumeContext<TConsumer> context, IPipe<ConsumerConsumeContext<TConsumer>> next)
    {
        if ((orderIdOf(context) ?? context.CorrelationId) is { } orderId)
        {
            BuildingBlocks.Observability.MeshLoomTelemetry.TagOrder(orderId);
        }

        return next.Send(context);
    }

    public void Probe(ProbeContext context) => context.CreateFilterScope("orderTag");
}

/// <summary>The OrderId extractors of every consumer on one endpoint; the first that recognizes
/// the message wins.</summary>
internal sealed class OrderIdExtractors
{
    private readonly List<Func<ConsumeContext, Guid?>> _extractors = [];

    public void Add(Func<ConsumeContext, Guid?> extractor) => _extractors.Add(extractor);

    public Guid? OrderIdOf(ConsumeContext context) =>
        _extractors.Select(extract => extract(context)).FirstOrDefault(orderId => orderId is not null);
}

public static class WorkerReceiveEndpointExtensions
{
    /// <summary>
    /// A worker's receive endpoint on a queue pre-declared in Config.json, hosting
    /// <typeparamref name="TConsumer"/>, whose definition applies
    /// <see cref="WorkerConsumerPipeline.UseWorkerPipeline{TConsumer}"/>.
    /// </summary>
    public static void WorkerReceiveEndpoint<TConsumer>(
        this IServiceBusBusFactoryConfigurator cfg,
        IBusRegistrationContext context,
        string queueName)
        where TConsumer : class, IConsumer =>
        cfg.WorkerReceiveEndpoint(context, queueName, e => e.ConfigureConsumer<TConsumer>(context));

    /// <summary>
    /// The same endpoint hosting two consumers, for a queue that carries a command and its
    /// compensating command (inventory-queue: ReserveInventory and ReleaseInventory;
    /// payment-queue: ChargePayment and RefundPayment). Both definitions apply the worker
    /// pipeline; it adds the dead-letter alert filter only once per endpoint.
    /// </summary>
    public static void WorkerReceiveEndpoint<TConsumer1, TConsumer2>(
        this IServiceBusBusFactoryConfigurator cfg,
        IBusRegistrationContext context,
        string queueName)
        where TConsumer1 : class, IConsumer
        where TConsumer2 : class, IConsumer =>
        cfg.WorkerReceiveEndpoint(context, queueName, e =>
        {
            e.ConfigureConsumer<TConsumer1>(context);
            e.ConfigureConsumer<TConsumer2>(context);
        });

    private static void WorkerReceiveEndpoint(
        this IServiceBusBusFactoryConfigurator cfg,
        IBusRegistrationContext context,
        string queueName,
        Action<IServiceBusReceiveEndpointConfigurator> configureConsumers)
    {
        cfg.ReceiveEndpoint(queueName, e =>
        {
            // The queue is declared in Config.json; don't create topics/subscriptions for the
            // message type.
            e.ConfigureConsumeTopology = false;

            // Service Bus native dead-lettering instead of MassTransit's "_error"/"_skipped"
            // queues: a message that faults after the retries is moved to this queue's
            // $DeadLetterQueue (see DeadLetterAlertFilter), and one redelivered past
            // MaxDeliveryCount (Config.json) is dead-lettered by Service Bus itself. One place
            // to look, matching the runbook in docs/architecture.md.
            e.ConfigureDeadLetterQueueErrorTransport();
            e.ConfigureDeadLetterQueueDeadLetterTransport();

            configureConsumers(e);
        });
    }
}
