using System.Net;
using System.Net.Http.Json;
using FakePaymentGateway.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FakePaymentGateway.Tests;

/// <summary>
/// POST /v1/charges/by-order/{orderId}/refund (Milestone 4b): compensation keyed by OrderId that
/// leaves a Voided tombstone when the order was never charged, so a charge arriving later (stuck,
/// redelivered, resubmitted from a DLQ) is refused instead of charging a compensated order.
/// </summary>
public class ChargeTombstoneTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string InternalApiKey = "payment-gateway-tests-internal-key";

    private readonly WebApplicationFactory<Program> _factory;

    public ChargeTombstoneTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["PaymentGateway:RandomDeclinesEnabled"] = "false",
                    ["InternalAuth:ApiKey"] = InternalApiKey,
                })));
    }

    [Fact]
    public async Task RefundBeforeAnyCharge_VoidsTheOrder_AndALaterChargeIsRefusedAsVoided()
    {
        var client = CreateInternalClient();
        var orderId = Guid.NewGuid();

        var refund = await RefundByOrderAsync(client, orderId);
        Assert.True(refund.Voided);
        Assert.Empty(refund.RefundedChargeIds);

        // The payment worker's key (the OrderId) and any other key are both refused.
        var stale = await ChargeAsync(client, orderId, orderId.ToString());
        var otherKey = await ChargeAsync(client, orderId, Guid.NewGuid().ToString());

        Assert.Equal(ChargeStatus.Voided, stale.Status);
        Assert.Equal(ChargeStatus.Voided, otherKey.Status);
        Assert.DoesNotContain(await ChargesAsync(client, orderId), c => c.Status == ChargeStatus.Approved);
    }

    [Fact]
    public async Task RefundAfterACharge_RefundsIt_AndAReplayedChargeReportsRefunded()
    {
        var client = CreateInternalClient();
        var orderId = Guid.NewGuid();
        var charge = await ChargeAsync(client, orderId, orderId.ToString());
        Assert.Equal(ChargeStatus.Approved, charge.Status);

        var refund = await RefundByOrderAsync(client, orderId);

        Assert.False(refund.Voided);
        Assert.Equal([charge.ChargeId], refund.RefundedChargeIds);
        var replay = await ChargeAsync(client, orderId, orderId.ToString());
        Assert.Equal(charge.ChargeId, replay.ChargeId);
        Assert.Equal(ChargeStatus.Refunded, replay.Status);
    }

    [Fact]
    public async Task RefundByOrderTwice_IsIdempotent()
    {
        var client = CreateInternalClient();
        var orderId = Guid.NewGuid();
        await ChargeAsync(client, orderId, orderId.ToString());

        var first = await RefundByOrderAsync(client, orderId);
        var second = await RefundByOrderAsync(client, orderId);

        Assert.Equal(first.RefundedChargeIds, second.RefundedChargeIds);
        Assert.All(await ChargesAsync(client, orderId), c => Assert.Equal(ChargeStatus.Refunded, c.Status));
    }

    [Fact]
    public async Task ChargeAndRefundRacing_ResolveToOneWinner_AndNoApprovedChargeIsLeft()
    {
        var client = CreateInternalClient();
        var orderIds = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToList();

        await Task.WhenAll(orderIds.SelectMany(orderId => new Task[]
        {
            ChargeAsync(client, orderId, orderId.ToString()),
            RefundByOrderAsync(client, orderId),
        }));

        foreach (var orderId in orderIds)
        {
            var charges = await ChargesAsync(client, orderId);
            Assert.Single(charges); // the charge or the tombstone, never both
            Assert.Contains(charges[0].Status, new[] { ChargeStatus.Refunded, ChargeStatus.Voided });
        }
    }

    [Fact]
    public async Task RefundByOrder_RequiresTheInternalKey_AndAnIdempotencyKey()
    {
        var unauthenticated = await _factory.CreateClient().PostAsync($"/v1/charges/by-order/{Guid.NewGuid()}/refund", content: null);
        var withoutKey = await CreateInternalClient().PostAsync($"/v1/charges/by-order/{Guid.NewGuid()}/refund", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, unauthenticated.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, withoutKey.StatusCode);
    }

    private HttpClient CreateInternalClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    private static async Task<OrderRefundResult> RefundByOrderAsync(HttpClient client, Guid orderId)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/v1/charges/by-order/{orderId}/refund");
        message.Headers.Add("Idempotency-Key", $"refund:{orderId}");
        var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<OrderRefundResult>())!;
    }

    private static async Task<ChargeResult> ChargeAsync(HttpClient client, Guid orderId, string idempotencyKey)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/charges")
        {
            Content = JsonContent.Create(new ChargeRequest(orderId, 25m, "4111111111111111")),
        };
        message.Headers.Add("Idempotency-Key", idempotencyKey);
        var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ChargeResult>())!;
    }

    private static async Task<List<ChargeResult>> ChargesAsync(HttpClient client, Guid orderId) =>
        (await client.GetFromJsonAsync<List<ChargeResult>>($"/v1/charges?orderId={orderId}"))!;
}
