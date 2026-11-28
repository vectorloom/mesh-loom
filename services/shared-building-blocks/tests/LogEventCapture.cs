using System.Collections.Concurrent;
using Serilog.Core;
using Serilog.Events;

namespace MeshLoom.Testing;

// Linked into the test projects that need it, like ActivityCapture.cs.

/// <summary>A Serilog sink that records every event a host writes. Register it as an
/// <see cref="ILogEventSink"/> in the host's services: AddObservability's Serilog setup reads
/// sinks from DI (ReadFrom.Services), so the events are the ones the console and Seq get, with
/// the log scope's properties (OrderId) already applied.</summary>
public sealed class LogEventCapture : ILogEventSink
{
    private readonly ConcurrentQueue<LogEvent> _events = new();

    public IReadOnlyList<LogEvent> Events => _events.ToList();

    public void Emit(LogEvent logEvent) => _events.Enqueue(logEvent);

    /// <summary>The events whose message template starts with <paramref name="templatePrefix"/>.</summary>
    public IReadOnlyList<LogEvent> Written(string templatePrefix) =>
        Events.Where(e => e.MessageTemplate.Text.StartsWith(templatePrefix, StringComparison.Ordinal)).ToList();

    /// <summary>The event's "OrderId" property (the order log scope), or null.</summary>
    public static object? OrderIdOf(LogEvent logEvent) =>
        logEvent.Properties.TryGetValue("OrderId", out var value) && value is ScalarValue scalar ? scalar.Value : null;
}
