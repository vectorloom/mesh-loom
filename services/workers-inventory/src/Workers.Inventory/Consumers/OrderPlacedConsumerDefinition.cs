using MassTransit;
using Microsoft.Extensions.Options;
using Workers.Inventory.Clients;

namespace Workers.Inventory.Consumers;

/// <summary>
/// The transport-independent middleware for <see cref="OrderPlacedConsumer"/>, applied both on
/// the real Service Bus endpoint (Program.cs) and in the MassTransit test harness. Outermost
/// first:
/// <list type="number">
/// <item><see cref="DeadLetterAlertFilter"/>: logs MessageDeadLettered for anything that gets
/// past the retries.</item>
/// <item>UseMessageRetry: 3 attempts in total (1 + 2 retries, 200 ms then 400 ms apart).
/// <see cref="NonTransientDownstreamException"/> (validation or other 4xx, except 408, 409 and
/// 429) is not retried. This sits on top of the HttpClients' own resilience retries, so a
/// persistently failing API is tried at most 3 × (1 + MaxRetryAttempts) times per delivery; the
/// circuit breaker cuts that short.</item>
/// <item>UseInMemoryOutbox: ChargePayment is only actually sent if the consumer completes, and
/// a retried attempt never leaks an earlier attempt's send.</item>
/// </list>
/// The Service Bus-specific settings (ConfigureConsumeTopology = false, native dead-lettering)
/// are set on the endpoint in Program.cs because the in-memory test transport doesn't have them.
/// </summary>
public sealed class OrderPlacedConsumerDefinition : ConsumerDefinition<OrderPlacedConsumer>
{
    public static readonly TimeSpan FirstRetryInterval = TimeSpan.FromMilliseconds(200);
    public static readonly TimeSpan RetryIntervalIncrement = TimeSpan.FromMilliseconds(200);
    public const int RetryLimit = 2;

    private readonly WorkerOptions _options;

    public OrderPlacedConsumerDefinition(IOptions<WorkerOptions> options)
    {
        _options = options.Value;
        EndpointName = _options.OrderPlacedQueue;
    }

    protected override void ConfigureConsumer(
        IReceiveEndpointConfigurator endpointConfigurator,
        IConsumerConfigurator<OrderPlacedConsumer> consumerConfigurator,
        IRegistrationContext context)
    {
        // No Fault<OrderPlaced> events. Nothing consumes them, and publishing one means creating a
        // MassTransit/Fault--... topic -- on the Service Bus emulator (2.0.1) topic operations
        // hang, which stalled the whole consume after the final retry: no alert, no
        // dead-lettering, just a lock that lapsed until MaxDeliveryCount (docs/architecture.md
        // section 2a). Our topology is queue-only and declared in Config.json anyway.
        endpointConfigurator.PublishFaults = false;

        endpointConfigurator.UseFilter(new DeadLetterAlertFilter(
            context.GetRequiredService<ILoggerFactory>().CreateLogger<DeadLetterAlertFilter>(),
            _options.OrderPlacedQueue,
            _options.MaxDeliveryCount));

        // Retry and outbox go on the consumer's pipe, which runs inside the endpoint's consume
        // pipe, so the alert filter above is guaranteed to sit outside the retry. (With both on
        // the endpoint, MassTransit places the retry outside the filter regardless of call
        // order, and the alert fired once per attempt.)
        consumerConfigurator.UseMessageRetry(retry =>
        {
            retry.Incremental(RetryLimit, FirstRetryInterval, RetryIntervalIncrement);
            retry.Ignore<NonTransientDownstreamException>();
        });

        consumerConfigurator.UseInMemoryOutbox(context);
    }
}
