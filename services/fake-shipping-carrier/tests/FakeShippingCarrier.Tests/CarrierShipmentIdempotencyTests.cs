using System.Net;
using System.Net.Http.Json;
using FakeShippingCarrier.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FakeShippingCarrier.Tests;

/// <summary>
/// POST /v1/carrier/shipments is idempotent via the Idempotency-Key header, per
/// docs/coding-standards.md ("Idempotent consumers").
/// </summary>
public class CarrierShipmentIdempotencyTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string InternalApiKey = "shipping-carrier-tests-internal-key";

    private readonly WebApplicationFactory<Program> _factory;

    public CarrierShipmentIdempotencyTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["InternalAuth:ApiKey"] = InternalApiKey,
                })));
    }

    [Fact]
    public async Task CreatingTwiceWithSameIdempotencyKey_ReturnsSameCarrierShipment()
    {
        var client = CreateInternalClient();
        var request = new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane");
        var idempotencyKey = Guid.NewGuid().ToString();

        var first = await CreateAsync(client, request, idempotencyKey);
        var second = await CreateAsync(client, request, idempotencyKey);

        Assert.Equal(first.CarrierShipmentId, second.CarrierShipmentId);
        Assert.Equal(first.TrackingNumber, second.TrackingNumber);
    }

    [Fact]
    public async Task CreatingWithoutIdempotencyKey_ReturnsBadRequest()
    {
        var client = CreateInternalClient();
        var response = await client.PostAsJsonAsync(
            "/v1/carrier/shipments",
            new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane"));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreatingWithoutInternalApiKey_Returns401ProblemDetails()
    {
        var client = _factory.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/carrier/shipments")
        {
            Content = JsonContent.Create(new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane")),
        };
        message.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());

        var response = await client.SendAsync(message);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    /// <summary>The booking endpoint requires X-Internal-Api-Key, the way the shipping worker
    /// calls it (docs/coding-standards.md, "Service-to-service calls").</summary>
    private HttpClient CreateInternalClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    private static async Task<CarrierShipmentResult> CreateAsync(HttpClient client, CreateCarrierShipmentRequest request, string idempotencyKey)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/carrier/shipments")
        {
            Content = JsonContent.Create(request),
        };
        message.Headers.Add("Idempotency-Key", idempotencyKey);

        var response = await client.SendAsync(message);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<CarrierShipmentResult>())!;
    }
}
