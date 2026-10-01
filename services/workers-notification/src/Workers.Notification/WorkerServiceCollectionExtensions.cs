using Azure;
using Azure.Messaging.EventGrid.Namespaces;
using Microsoft.Extensions.Options;
using Workers.Notification.EventGrid;
using Workers.Notification.Notifications;

namespace Workers.Notification;

public static class WorkerServiceCollectionExtensions
{
    /// <summary>
    /// Everything the pull loop needs: options, the EventGridReceiverClient (explicit retry and
    /// network timeout), the event source over it, the notifier and the loop itself as a hosted
    /// service. Shared by Program.cs and the tests.
    /// </summary>
    public static IServiceCollection AddNotificationWorker(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<EventGridSubscriptionOptions>()
            .Bind(configuration.GetSection(EventGridSubscriptionOptions.SectionName))
            .Validate(o => Uri.TryCreate(o.Endpoint, UriKind.Absolute, out _), "EventGrid:Endpoint must be an absolute URI (the namespace endpoint).")
            .ValidateOnStart();
        services.AddOptions<NotificationWorkerOptions>()
            .Bind(configuration.GetSection(NotificationWorkerOptions.SectionName))
            .Validate(o => o.MaxDeliveryAttempts > 0, "Notifications:MaxDeliveryAttempts must be positive.")
            .Validate(o => o.MaxEvents > 0, "Notifications:MaxEvents must be positive.")
            .Validate(o => o.NetworkTimeout > o.MaxWaitTime, "Notifications:NetworkTimeout must exceed MaxWaitTime, or every empty receive times out.")
            .ValidateOnStart();

        // Resolved lazily, so test configuration overrides apply.
        services.AddSingleton(sp =>
        {
            var subscription = sp.GetRequiredService<IOptions<EventGridSubscriptionOptions>>().Value;
            var worker = sp.GetRequiredService<IOptions<NotificationWorkerOptions>>().Value;
            var clientOptions = new EventGridReceiverClientOptions();
            clientOptions.Retry.Mode = Azure.Core.RetryMode.Exponential;
            clientOptions.Retry.MaxRetries = worker.ClientMaxRetries;
            clientOptions.Retry.Delay = TimeSpan.FromMilliseconds(500);
            clientOptions.Retry.MaxDelay = TimeSpan.FromSeconds(5);
            clientOptions.Retry.NetworkTimeout = worker.NetworkTimeout;
            return new EventGridReceiverClient(
                new Uri(subscription.Endpoint),
                subscription.TopicName,
                subscription.SubscriptionName,
                new AzureKeyCredential(subscription.AccessKey),
                clientOptions);
        });

        services.AddSingleton<INotificationEventSource, EventGridNotificationEventSource>();
        services.AddSingleton<ICustomerNotifier, LoggingCustomerNotifier>();
        services.AddSingleton<LoopDelay>();
        services.AddHostedService<NotificationPullLoop>();
        return services;
    }
}
