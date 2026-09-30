namespace Integration.EventBus;

/// <summary>
/// Marker for wire-format commands: a request for exactly one processor to do something, sent
/// to one named queue (ISendEndpointProvider, "queue:&lt;name&gt;"), never published to a topic
/// the way <see cref="IIntegrationEvent"/>s fan out. Same versioning rule as events
/// (docs/coding-standards.md, "Event schema versioning"): only additive, optional fields; a
/// breaking change ships as a new command type.
/// </summary>
public interface IIntegrationCommand
{
    /// <summary>
    /// Identifies the logical command, for tracing and consumer-side deduplication. When a
    /// redelivered message can cause the same command to be sent again, the sender derives this
    /// deterministically (e.g. from the OrderId) so every copy carries the same id.
    /// </summary>
    Guid CommandId { get; }
}
