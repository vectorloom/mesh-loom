using System.Net;
using Azure;
using Azure.Messaging.EventGrid.Namespaces;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Workers.Notification.Notifications;

namespace Workers.Notification.Tests;

/// <summary>
/// The real worker host (Program: options, the GA EventGridReceiverClient, the pull loop, the
/// readiness check) against the pinned Event Grid emulator, with the compose topology for the
/// notifications subscription. Only the notifier is swapped for a recording one, so the test can
/// see what was "sent".
/// </summary>
public sealed class NotificationWorkerEmulatorTests : IAsyncLifetime
{
    private const string Topic = "order-events";
    private const string Subscription = "notifications";

    private readonly ScriptedNotifier _notifier = new();
    private IContainer _emulator = null!;
    private string _configPath = null!;
    private WebApplicationFactory<Program> _factory = null!;

    private Uri Endpoint => new($"http://{_emulator.Hostname}:{_emulator.GetMappedPublicPort(6500)}");

    [Fact]
    public async Task PublishedEvent_IsReceivedAndAcknowledgedByTheWorker_AndASecondReceiveIsEmpty()
    {
        // Readiness answers once the emulator is reachable (the ack-an-unknown-token probe).
        using var http = _factory.CreateClient();
        Assert.Equal(HttpStatusCode.OK, (await http.GetAsync("/health/ready")).StatusCode);

        var cloudEvent = TestEvents.OrderPlaced(requiresReview: true);
        await new EventGridSenderClient(Endpoint, Topic, new AzureKeyCredential("test-key")).SendAsync(cloudEvent);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(20);
        while (_notifier.Calls.Count == 0 && DateTime.UtcNow < deadline)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        }

        var (notification, template) = Assert.Single(_notifier.Calls);
        Assert.Equal(cloudEvent.Subject, $"orders/{notification.OrderId}");
        Assert.Equal(NotificationTemplates.OrderUnderReview, template);

        // Stop the worker so its own pending receive can't take anything, then look: the event was
        // acknowledged, so nothing is left. (The emulator holds an empty receive open for 50 s, so
        // "empty" is a receive still waiting after a few seconds.)
        await _factory.DisposeAsync();
        var receiver = new EventGridReceiverClient(Endpoint, Topic, Subscription, new AzureKeyCredential("test-key"));
        using var window = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var leftover = await ReceiveOrNullAsync(receiver, window.Token);
        Assert.Null(leftover);
    }

    public async Task InitializeAsync()
    {
        _configPath = Path.Combine(Path.GetTempPath(), $"eventgrid-notification-tests-{Guid.NewGuid():N}.json");
        await File.WriteAllTextAsync(_configPath, $$"""
            { "Topics": { "{{Topic}}": [ "pull://{{Subscription}}" ] } }
            """);
        _emulator = new ContainerBuilder(TestImages.EventGridEmulator)
            .WithPortBinding(6500, assignRandomHostPort: true)
            .WithBindMount(_configPath, "/app/appsettings.json")
            .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(6500).ForPath("/health")))
            .Build();
        await _emulator.StartAsync();

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EventGrid:Endpoint"] = Endpoint.ToString(),
                ["EventGrid:TopicName"] = Topic,
                ["EventGrid:SubscriptionName"] = Subscription,
            }));
            builder.ConfigureTestServices(services => services.AddSingleton<ICustomerNotifier>(_notifier));
        });
        _ = _factory.Server; // starts the host, and with it the pull loop
    }

    public async Task DisposeAsync()
    {
        await _factory.DisposeAsync();
        await _emulator.DisposeAsync();
        File.Delete(_configPath);
    }

    private static async Task<Azure.Messaging.CloudEvent?> ReceiveOrNullAsync(EventGridReceiverClient receiver, CancellationToken cancellationToken)
    {
        try
        {
            ReceiveResult result = await receiver.ReceiveAsync(maxEvents: 1, cancellationToken: cancellationToken);
            foreach (var detail in result.Details)
            {
                await receiver.AcknowledgeAsync([detail.BrokerProperties.LockToken], CancellationToken.None);
                return detail.Event;
            }

            return null;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return null;
        }
    }
}
