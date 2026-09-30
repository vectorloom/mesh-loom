using System.Net;
using System.Net.Http.Json;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using MassTransit.EntityFrameworkCoreIntegration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Orders.Contracts;

namespace Orders.Api.Tests;

[Collection(OrdersApiCollection.Name)]
public class DiagnosticOutboxTests(OrdersApiFixture fixture)
{
    [Fact]
    public async Task Diagnose_RawServiceBusSendReceive_Works()
    {
        await using var client = new ServiceBusClient(fixture.ServiceBusConnectionString);
        var sender = client.CreateSender("order-placed-trigger");
        var probe = $"raw-diagnostic-probe-{Guid.NewGuid():N}";
        await sender.SendMessageAsync(new ServiceBusMessage(probe));

        var message = await fixture.ReceiveFromOrderPlacedTriggerAsync(probe, TimeSpan.FromSeconds(15));
        Assert.NotNull(message);
        Assert.Equal(probe, message!.Body.ToString());
    }

    [Fact]
    public async Task Diagnose_BusHealthReport()
    {
        var healthCheckService = fixture.Services.GetRequiredService<Microsoft.Extensions.Diagnostics.HealthChecks.HealthCheckService>();
        var report = await healthCheckService.CheckHealthAsync();

        var summary = string.Join(" | ", report.Entries.Select(e =>
            $"{e.Key}={e.Value.Status} desc='{e.Value.Description}' data={string.Join(",", e.Value.Data.Select(d => $"{d.Key}={d.Value}"))} ex={e.Value.Exception?.Message}"));

        Assert.True(
            report.Status == Microsoft.Extensions.Diagnostics.HealthChecks.HealthStatus.Healthy,
            $"OverallStatus={report.Status}; {summary}");
    }

    [Fact]
    public async Task Diagnose_BusControlSendEndpoint_ReplicatesOutboxSend()
    {
        var bus = fixture.Services.GetRequiredService<MassTransit.IBusControl>();

        try
        {
            var endpoint = await bus.GetSendEndpoint(new Uri("sb://servicebus-emulator/order-placed-trigger"));
            await endpoint.Send(new Integration.EventBus.Events.OrderPlaced(
                Guid.NewGuid(), DateTimeOffset.UtcNow, Guid.NewGuid(), "diag-customer", 1.00m, []));
        }
        catch (Exception ex)
        {
            throw new Exception($"Send via IBusControl failed: {ex.GetType().FullName}: {ex.Message}\nInner: {ex.InnerException?.GetType().FullName}: {ex.InnerException?.Message}\n{ex}", ex);
        }
    }

    [Fact]
    public async Task Diagnose_AdminClient_CanCreateArbitraryTempQueue()
    {
        var adminClient = new ServiceBusAdministrationClient(fixture.ServiceBusAdminConnectionString);
        var tempQueueName = $"diagnostic-temp-{Guid.NewGuid():N}";

        try
        {
            await adminClient.CreateQueueAsync(tempQueueName);
        }
        catch (Exception ex)
        {
            throw new Exception($"CreateQueueAsync failed: {ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    [Fact]
    public async Task Diagnose_OrderPlacedOutboxMessageIsDelivered()
    {
        var client = await fixture.CreateAuthorizedClientAsync();
        var request = new CreateOrderRequest(
            $"customer-{Guid.NewGuid():N}",
            [new CreateOrderLineItemRequest(Guid.NewGuid(), 1, 10.00m)],
            TestOrderData.PaymentMethodToken,
            TestOrderData.Shipping);

        var response = await client.PostAsJsonAsync("/v1/orders", request);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = await response.Content.ReadFromJsonAsync<OrderResponse>();

        // The bus-outbox delivery service removes an OutboxMessage row once it's been sent, so the
        // order's row disappearing is the signal that the Service Bus leg delivered it.
        var orderId = created!.OrderId.ToString();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        int pending;
        do
        {
            pending = await fixture.WithDbContextAsync(db =>
                db.Set<OutboxMessage>().CountAsync(m => m.Body.Contains(orderId)));
            if (pending == 0)
            {
                break;
            }

            await Task.Delay(TimeSpan.FromSeconds(1));
        }
        while (DateTime.UtcNow < deadline);

        var summary = await fixture.WithDbContextAsync(async db =>
        {
            var messageCount = await db.Set<OutboxMessage>().CountAsync();
            var states = await db.Set<OutboxState>().ToListAsync();
            var stateSummary = string.Join(" | ", states.Select(s =>
                $"OutboxId={s.OutboxId}, LockId={s.LockId}, Created={s.Created}, Delivered={s.Delivered}, LastSequenceNumber={s.LastSequenceNumber}"));
            return $"messageCount={messageCount}; states=[{stateSummary}]";
        });

        Assert.True(pending == 0, $"Order {orderId} still has {pending} undelivered outbox message(s). {summary}");
    }
}
