using System.Collections.Concurrent;
using System.Diagnostics;

namespace MeshLoom.Testing;

// Linked into the test projects that need it, like TestImages.cs.

/// <summary>Listens to the named ActivitySources (prefix match) while alive, recording every
/// stopped activity, so tests can make libraries such as MassTransit create their spans without
/// an OpenTelemetry pipeline.</summary>
public sealed class ActivityCapture : IDisposable
{
    public static readonly ActivitySource Source = new("MeshLoom.Tests");

    private readonly ActivityListener _listener;
    private readonly ConcurrentQueue<Activity> _stopped = new();

    public ActivityCapture(params string[] sourcePrefixes)
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => sourcePrefixes.Any(prefix => source.Name.StartsWith(prefix, StringComparison.Ordinal)),
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = _stopped.Enqueue,
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public IReadOnlyList<Activity> Stopped => _stopped.ToList();

    public void Dispose() => _listener.Dispose();
}
