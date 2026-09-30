using System.Net;
using System.Net.Http.Json;
using FakePaymentGateway.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FakePaymentGateway.Tests;

/// <summary>
/// POST /v1/charges is idempotent via the Idempotency-Key header — the same pattern Stripe
/// uses — per docs/coding-standards.md ("Idempotent consumers").
/// </summary>
public class ChargeIdempotencyTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string InternalApiKey = "payment-gateway-tests-internal-key";

    private readonly WebApplicationFactory<Program> _factory;

    public ChargeIdempotencyTests(WebApplicationFactory<Program> factory)
    {
        // Random declines would make this test flaky; disable them for a deterministic run.
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["PaymentGateway:RandomDeclinesEnabled"] = "false",
                    ["InternalAuth:ApiKey"] = InternalApiKey,
                })));
    }

    [Fact]
    public async Task ChargingTwiceWithSameIdempotencyKey_ReturnsSameCharge()
    {
        var client = CreateInternalClient();
        var request = new ChargeRequest(Guid.NewGuid(), 42.50m, "4111111111111111");
        var idempotencyKey = Guid.NewGuid().ToString();

        var firstResponse = await SendChargeAsync(client, request, idempotencyKey);
        Assert.Equal(HttpStatusCode.OK, firstResponse.StatusCode);
        var first = await firstResponse.Content.ReadFromJsonAsync<ChargeResult>();

        var secondResponse = await SendChargeAsync(client, request, idempotencyKey);
        Assert.Equal(HttpStatusCode.OK, secondResponse.StatusCode);
        var second = await secondResponse.Content.ReadFromJsonAsync<ChargeResult>();

        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.Equal(first!.ChargeId, second!.ChargeId);
        Assert.Equal(ChargeStatus.Approved, first.Status);
    }

    [Fact]
    public async Task ChargingWithoutIdempotencyKey_ReturnsBadRequest()
    {
        var client = CreateInternalClient();
        var response = await client.PostAsJsonAsync("/v1/charges", new ChargeRequest(Guid.NewGuid(), 10m, "4111111111111111"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task ChargingOverGatewayLimit_IsAlwaysDeclined()
    {
        var client = CreateInternalClient();
        var request = new ChargeRequest(Guid.NewGuid(), 5000.01m, "4111111111111111");

        var response = await SendChargeAsync(client, request, Guid.NewGuid().ToString());
        var result = await response.Content.ReadFromJsonAsync<ChargeResult>();

        Assert.Equal(ChargeStatus.Declined, result!.Status);
    }

    [Fact]
    public async Task ChargeResponse_NeverContainsFullCardToken()
    {
        var client = CreateInternalClient();
        const string cardToken = "4111111111111111";
        var response = await SendChargeAsync(client, new ChargeRequest(Guid.NewGuid(), 10m, cardToken), Guid.NewGuid().ToString());

        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain(cardToken, body);
        Assert.Contains("1111", body); // last 4 digits are still visible, per the masking rule
    }

    [Fact]
    public async Task ChargingWithoutInternalApiKey_Returns401ProblemDetails()
    {
        var client = _factory.CreateClient();

        var response = await SendChargeAsync(client, new ChargeRequest(Guid.NewGuid(), 10m, "4111111111111111"), Guid.NewGuid().ToString());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task RefundingWithoutInternalApiKey_Returns401()
    {
        var client = _factory.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, $"/v1/charges/{Guid.NewGuid()}/refund");
        message.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        var response = await client.SendAsync(message);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    /// <summary>Every endpoint here requires X-Internal-Api-Key, the way the payment worker calls
    /// it (docs/coding-standards.md, "Service-to-service calls").</summary>
    private HttpClient CreateInternalClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    private static async Task<HttpResponseMessage> SendChargeAsync(HttpClient client, ChargeRequest request, string idempotencyKey)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/charges")
        {
            Content = JsonContent.Create(request),
        };
        message.Headers.Add("Idempotency-Key", idempotencyKey);
        return await client.SendAsync(message);
    }
}
