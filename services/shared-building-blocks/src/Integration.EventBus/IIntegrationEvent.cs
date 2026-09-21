namespace Integration.EventBus;

/// <summary>
/// Marker for the wire-format events multiple services react to asynchronously. This is the one
/// contract type that legitimately lives in shared-building-blocks rather than a single
/// service's own Contracts project, since no one service owns an event other services react to
/// — see docs/coding-standards.md, "Repo & solution layout".
/// </summary>
public interface IIntegrationEvent
{
    Guid EventId { get; }

    DateTimeOffset OccurredAtUtc { get; }
}
