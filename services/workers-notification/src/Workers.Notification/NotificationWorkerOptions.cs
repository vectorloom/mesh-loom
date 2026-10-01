namespace Workers.Notification;

/// <summary>Where to pull from: the namespace endpoint, topic and queue subscription.</summary>
public sealed class EventGridSubscriptionOptions
{
    public const string SectionName = "EventGrid";

    public string Endpoint { get; set; } = string.Empty;

    public string TopicName { get; set; } = "order-events";

    public string SubscriptionName { get; set; } = "notifications";

    /// <summary>Ignored by the emulator. In Azure this would be a managed identity instead.</summary>
    public string AccessKey { get; set; } = "local-dev-key";
}

/// <summary>How the pull loop behaves (section "Notifications"). Every value is set explicitly in
/// appsettings.json; the defaults here match it.</summary>
public sealed class NotificationWorkerOptions
{
    public const string SectionName = "Notifications";

    /// <summary>Events per receive. The emulator returns at most one regardless (section 2b).</summary>
    public int MaxEvents { get; set; } = 10;

    /// <summary>How long Azure holds an empty receive open (10-120 s). The emulator ignores it and
    /// always holds 50 s.</summary>
    public TimeSpan MaxWaitTime { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The SDK's per-request network timeout. It must exceed the longest a receive is legitimately
    /// held open (MaxWaitTime in Azure, a fixed 50 s in the emulator). The loop never cancels a
    /// receive any sooner on purpose: the emulator has no lock expiry, so an event it hands to a
    /// receive the client has already abandoned stays locked until the emulator restarts.
    /// </summary>
    public TimeSpan NetworkTimeout { get; set; } = TimeSpan.FromSeconds(65);

    /// <summary>The SDK's own retries per call (exponential), before the loop's backoff applies.</summary>
    public int ClientMaxRetries { get; set; } = 3;

    /// <summary>
    /// After this many deliveries of one event, it is rejected (and alerted on) instead of being
    /// released again. Counted as the larger of the broker's deliveryCount and this worker's own
    /// count per CloudEvent id, because the emulator always reports 1.
    /// </summary>
    public int MaxDeliveryAttempts { get; set; } = 5;

    /// <summary>Delay asked for on a release (0, 10, 60, 600 or 3600 s, the values Event Grid
    /// accepts). The emulator ignores it.</summary>
    public int ReleaseDelaySeconds { get; set; } = 10;

    /// <summary>The loop's own pause after releasing anything, since the emulator hands a released
    /// event straight back.</summary>
    public TimeSpan PauseAfterRelease { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Backoff between failed receives: doubles from Initial up to Max, reset by a
    /// successful receive. Never a hot loop while Event Grid is unreachable.</summary>
    public TimeSpan ReceiveBackoffInitial { get; set; } = TimeSpan.FromSeconds(1);

    public TimeSpan ReceiveBackoffMax { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>How many recently handled CloudEvent ids are remembered for deduplication.</summary>
    public int RecentlyHandledCapacity { get; set; } = 10_000;

    /// <summary>Bound on the release of unhandled events during shutdown, which can't use the
    /// (already cancelled) stopping token.</summary>
    public TimeSpan SettleTimeout { get; set; } = TimeSpan.FromSeconds(5);
}
