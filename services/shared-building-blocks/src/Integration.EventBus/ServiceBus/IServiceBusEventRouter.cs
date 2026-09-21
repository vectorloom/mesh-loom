namespace Integration.EventBus.ServiceBus;

/// <summary>
/// Decides which Service Bus queue(s) a given integration event fans out to. Kept separate from
/// ServiceBusIntegrationEventBus so the routing table — infrastructure knowledge, not domain
/// knowledge — can be swapped or extended without touching the publish mechanics.
/// </summary>
public interface IServiceBusEventRouter
{
    IReadOnlyCollection<string> GetQueueNames(IIntegrationEvent @event);
}
