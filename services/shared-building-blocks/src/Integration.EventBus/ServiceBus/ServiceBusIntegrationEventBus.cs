using MassTransit;

namespace Integration.EventBus.ServiceBus;

/// <summary>
/// The Service Bus leg of integration-event delivery. Sends via MassTransit's
/// ISendEndpointProvider rather than IPublishEndpoint because the destinations are explicit,
/// named queues (order-placed-trigger, payment-queue, ...), not a topic subscribers bind to.
/// When MassTransit's EF Core outbox is configured on the caller's DbContext (see Orders.Api's
/// Program.cs: AddEntityFrameworkOutbox + UseBusOutbox), these Send calls are captured into the
/// outbox instead of hitting the network immediately — they're only actually delivered once the
/// ambient SaveChangesAsync commits.
/// </summary>
public sealed class ServiceBusIntegrationEventBus(
    ISendEndpointProvider sendEndpointProvider,
    IServiceBusEventRouter router)
{
    public async Task PublishAsync<TEvent>(TEvent @event, CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent
    {
        var queueNames = router.GetQueueNames(@event);

        // An empty routing list is a deliberate "send nowhere" (e.g. an OrderPlaced flagged for
        // review must not start fulfillment), not an error -- the Event Grid leg still publishes.
        if (queueNames.Count == 0)
        {
            return;
        }

        foreach (var queueName in queueNames)
        {
            var endpoint = await sendEndpointProvider.GetSendEndpoint(new Uri($"queue:{queueName}"));
            await endpoint.Send(@event, cancellationToken);
        }
    }
}
