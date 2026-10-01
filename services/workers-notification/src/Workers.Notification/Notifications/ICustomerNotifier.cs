using Integration.EventBus.Notifications;

namespace Workers.Notification.Notifications;

/// <summary>Which message the customer gets for a placed order.</summary>
public static class NotificationTemplates
{
    public const string OrderReceived = "order-received";

    /// <summary>The fraud check held the order for manual review (RequiresReview).</summary>
    public const string OrderUnderReview = "order-under-review";

    public static string For(OrderPlacedNotificationV1 notification) =>
        notification.RequiresReview ? OrderUnderReview : OrderReceived;
}

/// <summary>"Sends" a customer notification. Any exception is treated as transient: the event is
/// released and delivered again later.</summary>
public interface ICustomerNotifier
{
    Task NotifyAsync(OrderPlacedNotificationV1 notification, string template, CancellationToken cancellationToken);
}

/// <summary>
/// Sends no email: this sample has no mail provider, so "sending" is the structured
/// CustomerNotified log entry, which is what the end-to-end checks look for. A real implementation
/// would call an email/SMS provider here, with its own timeout and retry, and would need a
/// durable dedupe store keyed by the CloudEvent id (see RecentlyHandledEvents) so a redelivery
/// after a restart can't send the same email twice.
/// </summary>
public sealed class LoggingCustomerNotifier(ILogger<LoggingCustomerNotifier> logger) : ICustomerNotifier
{
    public Task NotifyAsync(OrderPlacedNotificationV1 notification, string template, CancellationToken cancellationToken)
    {
        logger.LogInformation(
            NotificationLogEvents.CustomerNotified,
            "CustomerNotified: customer {CustomerId} notified about order {OrderId} with template {Template} ({TotalAmount}, {ItemCount} line(s)).",
            notification.CustomerId,
            notification.OrderId,
            template,
            notification.TotalAmount,
            notification.ItemCount);
        return Task.CompletedTask;
    }
}
