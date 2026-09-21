using Integration.EventBus.Events;

namespace Orders.Infrastructure.Outbox;

/// <summary>
/// Maps the EventType discriminator stored in EventGridOutboxMessages back to its CLR type for
/// deserialization in EventGridOutboxDispatcher. Extend this alongside any new integration
/// event type Orders.Api starts publishing through the Event Grid leg.
/// </summary>
public static class EventGridEventTypeRegistry
{
    private static readonly IReadOnlyDictionary<string, Type> TypesByName = new Dictionary<string, Type>
    {
        [nameof(OrderPlaced)] = typeof(OrderPlaced),
        [nameof(OrderCancelled)] = typeof(OrderCancelled),
    };

    public static Type Resolve(string eventType) =>
        TypesByName.TryGetValue(eventType, out var type)
            ? type
            : throw new NotSupportedException($"Unknown Event Grid outbox event type '{eventType}'.");
}
