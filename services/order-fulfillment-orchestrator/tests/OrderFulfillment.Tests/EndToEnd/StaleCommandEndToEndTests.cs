using System.Net.Http.Json;
using System.Text.Json;
using Azure.Messaging.ServiceBus;
using OrderFulfillment.Orchestrator.Messaging;

namespace OrderFulfillment.Tests.EndToEnd;

/// <summary>
/// Recreates the orchestrator with short payment and inventory reply timeouts for the stale-command
/// tests, and restores the compose defaults afterwards (and restarts any worker a test stopped).
/// </summary>
public sealed class ShortTimeoutOrchestratorFixture : IAsyncLifetime
{
    public static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(20);

    public async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable(E2EFactAttribute.Variable) != "1")
        {
            return;
        }

        await ComposeControl.RecreateAsync("order-fulfillment-orchestrator", new Dictionary<string, string?>
        {
            ["FULFILLMENT_PAYMENT_TIMEOUT"] = StepTimeout.ToString("c"),
            ["FULFILLMENT_INVENTORY_TIMEOUT"] = StepTimeout.ToString("c"),
        });
        await ComposeControl.WaitForReadyAsync("http://localhost:5111/health/ready", TimeSpan.FromMinutes(2));
    }

    public async Task DisposeAsync()
    {
        if (Environment.GetEnvironmentVariable(E2EFactAttribute.Variable) != "1")
        {
            return;
        }

        await ComposeControl.StartAsync("mesh-loom-workers-payment");
        await ComposeControl.StartAsync("mesh-loom-workers-inventory");
        await ComposeControl.RecreateAsync("order-fulfillment-orchestrator", new Dictionary<string, string?>
        {
            ["FULFILLMENT_PAYMENT_TIMEOUT"] = null,
            ["FULFILLMENT_INVENTORY_TIMEOUT"] = null,
        });
        await ComposeControl.WaitForReadyAsync("http://localhost:5111/health/ready", TimeSpan.FromMinutes(2));
    }
}

/// <summary>
/// The proof that matters for Milestone 4b (MESHLOOM_E2E=1): a forward command that had not run
/// when the saga compensated is refused when it finally arrives. Each test stops the step's worker,
/// places an order, takes the forward command off its queue before it expires (standing in for a
/// command stuck in redelivery or dead-lettered), lets the saga time out and compensate, then
/// resubmits the command the way the DLQ runbook does (same body and application properties).
/// The worker consumes it, the API answers with the compensation's tombstone, and nothing is
/// reserved or charged.
/// </summary>
[Collection(EndToEndCollection.Name)]
[Trait("Category", "E2E")]
public sealed class StaleCommandEndToEndTests(ShortTimeoutOrchestratorFixture _) : IClassFixture<ShortTimeoutOrchestratorFixture>, IDisposable
{
    private const string ServiceBusConnection = "Endpoint=sb://localhost;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey=SAS_KEY_VALUE;UseDevelopmentEmulator=true";
    private const int ApprovedCharge = 0;
    private const int VoidedCharge = 3;
    private const int AlreadyCancelledReservation = 3;

    private readonly ComposeStack _stack = new();

    [E2EFact]
    public async Task StaleChargePayment_AfterTheSagaCompensated_IsRefusedAsVoided_AndNothingIsCharged()
    {
        await _stack.AuthenticateAsync();
        var product = (await _stack.ProductsAsync()).Last(p => p.Price <= 100m && p.Stock >= 2);
        var stockBefore = await _stack.StockAsync(product.Id);

        await ComposeControl.StopAsync("mesh-loom-workers-payment");
        var orderId = await _stack.PlaceOrderAsync($"e2e-stale-charge-{Guid.NewGuid():N}", product, 1);
        Assert.Equal("InventoryReserved", await _stack.WaitForStatusAsync(orderId, "InventoryReserved", "Failed", "Compensated", "Completed"));

        // The saga sent ChargePayment with a 20 s time-to-live; take it before it expires.
        var stale = await TakeCommandAsync("payment-queue", orderId, "ChargePayment");

        var since = DateTimeOffset.UtcNow;
        await ComposeControl.StartAsync("mesh-loom-workers-payment");

        // The payment step times out: RefundPayment (nothing charged, so a Voided tombstone) and
        // ReleaseInventory, then Compensated.
        Assert.Equal("Compensated", await _stack.WaitForStatusAsync(orderId, "Compensated", "Failed", "Completed"));
        Assert.Equal(stockBefore, await _stack.StockAsync(product.Id));

        await ResubmitAsync("payment-queue", stale);
        await WaitUntilConsumedAsync("payment-queue", orderId);
        var workerLog = await WaitForLogAsync("mesh-loom-workers-payment", since, orderId, "refused: the order was already compensated");

        var charges = await _stack.ChargesAsync(orderId);
        Assert.DoesNotContain(charges, c => c.GetProperty("status").GetInt32() == ApprovedCharge);
        Assert.Contains(charges, c => c.GetProperty("status").GetInt32() == VoidedCharge);
        Assert.Contains("Voided", workerLog);
        Assert.Equal(stockBefore, await _stack.StockAsync(product.Id));
    }

    [E2EFact]
    public async Task StaleReserveInventory_AfterTheSagaCompensated_IsRefused_AndNoStockIsHeld()
    {
        await _stack.AuthenticateAsync();
        var product = (await _stack.ProductsAsync()).Last(p => p.Price <= 100m && p.Stock >= 2);
        var stockBefore = await _stack.StockAsync(product.Id);

        await ComposeControl.StopAsync("mesh-loom-workers-inventory");
        var orderId = await _stack.PlaceOrderAsync($"e2e-stale-reserve-{Guid.NewGuid():N}", product, 1);

        var stale = await TakeCommandAsync("inventory-queue", orderId, "ReserveInventory");

        var since = DateTimeOffset.UtcNow;
        await ComposeControl.StartAsync("mesh-loom-workers-inventory");

        // The inventory step times out: ReleaseInventory (nothing reserved, so a Cancelled
        // tombstone), then Failed (Pending can't become Compensated).
        Assert.Equal("Failed", await _stack.WaitForStatusAsync(orderId, "Failed", "Compensated", "Completed"));

        await ResubmitAsync("inventory-queue", stale);
        await WaitUntilConsumedAsync("inventory-queue", orderId);
        await WaitForLogAsync("mesh-loom-workers-inventory", since, orderId, "refused: the order was already compensated");

        var reservation = await _stack.ReservationAsync(orderId);
        Assert.NotNull(reservation);
        Assert.Equal(AlreadyCancelledReservation, reservation!.Value.GetProperty("outcome").GetInt32());
        Assert.Empty(reservation.Value.GetProperty("lines").EnumerateArray());
        Assert.Equal(stockBefore, await _stack.StockAsync(product.Id));
    }

    public void Dispose() => _stack.Dispose();

    /// <summary>Receives (and completes) the order's <paramref name="commandType"/> from the queue,
    /// leaving every other message there.</summary>
    private static async Task<ServiceBusReceivedMessage> TakeCommandAsync(string queue, Guid orderId, string commandType)
    {
        await using var client = new ServiceBusClient(ServiceBusConnection);
        await using var receiver = client.CreateReceiver(queue);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(15);
        while (DateTime.UtcNow < deadline)
        {
            var message = await receiver.ReceiveMessageAsync(TimeSpan.FromSeconds(2));
            if (message is null)
            {
                continue;
            }

            var envelope = MassTransitEnvelope.Read(message.Body);
            if (envelope.Message.GetProperty("orderId").GetGuid() == orderId && envelope.MessageTypes[0].EndsWith(":" + commandType, StringComparison.Ordinal))
            {
                await receiver.CompleteMessageAsync(message);
                return message;
            }

            await receiver.AbandonMessageAsync(message);
        }

        throw new TimeoutException($"No {commandType} for order {orderId} on {queue}.");
    }

    /// <summary>As the DLQ runbook resubmits: the same body and application properties.</summary>
    private static async Task ResubmitAsync(string queue, ServiceBusReceivedMessage original)
    {
        await using var client = new ServiceBusClient(ServiceBusConnection);
        await using var sender = client.CreateSender(queue);
        var copy = new ServiceBusMessage(original.Body) { ContentType = original.ContentType, CorrelationId = original.CorrelationId };
        foreach (var (key, value) in original.ApplicationProperties)
        {
            copy.ApplicationProperties[key] = value;
        }

        await sender.SendMessageAsync(copy);
    }

    private static async Task WaitUntilConsumedAsync(string queue, Guid orderId)
    {
        await using var client = new ServiceBusClient(ServiceBusConnection);
        await using var receiver = client.CreateReceiver(queue);
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var waiting = await receiver.PeekMessagesAsync(50);
            if (!waiting.Any(m => m.Body.ToString().Contains(orderId.ToString())))
            {
                return;
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"The resubmitted command for order {orderId} is still on {queue}.");
    }

    private static async Task<string> WaitForLogAsync(string container, DateTimeOffset since, Guid orderId, string text)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(60);
        while (DateTime.UtcNow < deadline)
        {
            var line = (await ComposeControl.LogsAsync(container, since))
                .Split('\n')
                .FirstOrDefault(l => l.Contains(orderId.ToString()) && l.Contains(text));
            if (line is not null)
            {
                return line;
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"{container} never logged '{text}' for order {orderId}.");
    }
}
