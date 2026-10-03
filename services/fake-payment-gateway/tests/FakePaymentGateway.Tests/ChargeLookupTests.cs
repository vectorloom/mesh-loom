using System.Net;
using System.Net.Http.Json;
using FakePaymentGateway.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FakePaymentGateway.Tests;

/// <summary>
/// GET /v1/charges?orderId= (Milestone 4): the saga's refund step finds an order's charges with
/// it, because re-POSTing the charge to learn its id would charge an order that was never charged.
/// </summary>
public class ChargeLookupTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string InternalApiKey = "payment-gateway-tests-internal-key";

    private readonly WebApplicationFactory<Program> _factory;

    public ChargeLookupTests(WebApplicationFactory<Program> factory)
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
    public async Task Lookup_ReturnsTheOrdersCharge_WithItsCurrentStatus()
    {
        var client = CreateInternalClient();
        var orderId = Guid.NewGuid();
        var charge = await ChargeAsync(client, orderId, 25m);

        var found = Assert.Single((await client.GetFromJsonAsync<List<ChargeResult>>($"/v1/charges?orderId={orderId}"))!);
        Assert.Equal(charge.ChargeId, found.ChargeId);
        Assert.Equal(ChargeStatus.Approved, found.Status);

        using var refund = new HttpRequestMessage(HttpMethod.Post, $"/v1/charges/{charge.ChargeId}/refund");
        refund.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        (await client.SendAsync(refund)).EnsureSuccessStatusCode();

        var afterRefund = Assert.Single((await client.GetFromJsonAsync<List<ChargeResult>>($"/v1/charges?orderId={orderId}"))!);
        Assert.Equal(ChargeStatus.Refunded, afterRefund.Status);
    }

    [Fact]
    public async Task Lookup_ForAnOrderNeverCharged_IsEmpty_AndChargesNothing()
    {
        var client = CreateInternalClient();
        var orderId = Guid.NewGuid();

        Assert.Empty((await client.GetFromJsonAsync<List<ChargeResult>>($"/v1/charges?orderId={orderId}"))!);
        Assert.Empty((await client.GetFromJsonAsync<List<ChargeResult>>($"/v1/charges?orderId={orderId}"))!);
    }

    [Fact]
    public async Task Lookup_WithoutOrderId_Is400()
    {
        var response = await CreateInternalClient().GetAsync("/v1/charges");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Lookup_WithoutInternalApiKey_Is401()
    {
        var response = await _factory.CreateClient().GetAsync($"/v1/charges?orderId={Guid.NewGuid()}");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private HttpClient CreateInternalClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    private static async Task<ChargeResult> ChargeAsync(HttpClient client, Guid orderId, decimal amount)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/charges")
        {
            Content = JsonContent.Create(new ChargeRequest(orderId, amount, "4111111111111111")),
        };
        message.Headers.Add("Idempotency-Key", orderId.ToString());
        var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ChargeResult>())!;
    }
}
