namespace Workers.Notification;

/// <summary>
/// A bounded, in-memory set of CloudEvent ids this process has already handled, oldest evicted
/// first. Event Grid delivers at least once (an acknowledge that fails or times out means a
/// redelivery), so a repeat id is acknowledged without notifying again. In memory only: a restart
/// forgets it, and so does a second instance. A real email sender would need a durable store
/// keyed by the event id (a table with a unique key, written before or with the send) to make
/// "at most one email per event" hold across restarts and instances. Used only by the single pull
/// loop, so not thread-safe.
/// </summary>
public sealed class RecentlyHandledEvents(int capacity)
{
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    public bool Contains(string id) => _ids.Contains(id);

    public void Add(string id)
    {
        if (!_ids.Add(id))
        {
            return;
        }

        _order.Enqueue(id);
        while (_order.Count > capacity)
        {
            _ids.Remove(_order.Dequeue());
        }
    }
}

/// <summary>
/// How many times this process has seen each CloudEvent id, bounded like
/// <see cref="RecentlyHandledEvents"/>. Needed because the emulator always reports
/// deliveryCount 1 (docs/architecture.md section 2b), so the broker's count alone can't stop a
/// poison event from being released forever.
/// </summary>
public sealed class DeliveryAttempts(int capacity)
{
    private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);
    private readonly Queue<string> _order = new();

    /// <summary>Records one more delivery of <paramref name="id"/> and returns how many this process
    /// has seen, this one included.</summary>
    public int Record(string id)
    {
        if (_counts.TryGetValue(id, out var count))
        {
            return _counts[id] = count + 1;
        }

        _counts[id] = 1;
        _order.Enqueue(id);
        while (_order.Count > capacity)
        {
            _counts.Remove(_order.Dequeue());
        }

        return 1;
    }
}
