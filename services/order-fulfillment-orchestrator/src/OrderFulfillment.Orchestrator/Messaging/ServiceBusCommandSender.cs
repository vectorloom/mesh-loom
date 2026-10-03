using System.Collections.Concurrent;
using Azure.Messaging.ServiceBus;
using Integration.EventBus;

namespace OrderFulfillment.Orchestrator.Messaging;

/// <summary>Sends a command to one named queue in MassTransit's envelope. Send only, never
/// publish: topic operations hang on the Service Bus emulator (docs/architecture.md section 2a).</summary>
public interface ICommandSender
{
    Task SendAsync<T>(string queueName, T command, Guid correlationId, CancellationToken cancellationToken)
        where T : IIntegrationCommand;
}

/// <summary>
/// <see cref="ICommandSender"/> over the ServiceBusClient registered from the
/// ServiceBusConnection setting (the same connection the Service Bus triggers use). The envelope's
/// MessageId is the command's CommandId, which callers derive from the OrderId, so a retried
/// activity re-sends an identical message.
/// </summary>
public sealed class ServiceBusCommandSender(ServiceBusClient client, TimeProvider timeProvider) : ICommandSender, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, ServiceBusSender> _senders = new();

    public Task SendAsync<T>(string queueName, T command, Guid correlationId, CancellationToken cancellationToken)
        where T : IIntegrationCommand
    {
        var sender = _senders.GetOrAdd(queueName, client.CreateSender);
        var message = MassTransitEnvelope.Create(command, queueName, correlationId, command.CommandId, timeProvider.GetUtcNow());
        return sender.SendMessageAsync(message, cancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var sender in _senders.Values)
        {
            await sender.DisposeAsync();
        }
    }
}
