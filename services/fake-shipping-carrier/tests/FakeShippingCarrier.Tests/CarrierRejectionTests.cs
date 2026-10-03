using System.Net;
using System.Net.Http.Json;
using FakeShippingCarrier.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FakeShippingCarrier.Tests;

/// <summary>ShippingCarrier:RejectAllShipments, the fault-injection switch the saga's
/// shipping-failure check uses (Milestone 4): off by default, 422 when on.</summary>
public class CarrierRejectionTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string InternalApiKey = "shipping-carrier-tests-internal-key";

    [Fact]
    public async Task ByDefault_BookingsAreAccepted()
    {
        var response = await BookAsync(CreateClient(rejectAll: null));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task WithRejectAllShipments_BookingIs422ProblemDetails()
    {
        var response = await BookAsync(CreateClient(rejectAll: "true"));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    private HttpClient CreateClient(string? rejectAll)
    {
        var client = factory.WithWebHostBuilder(builder =>
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["InternalAuth:ApiKey"] = InternalApiKey,
                    ["ShippingCarrier:RejectAllShipments"] = rejectAll,
                }))).CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    private static Task<HttpResponseMessage> BookAsync(HttpClient client)
    {
        var message = new HttpRequestMessage(HttpMethod.Post, "/v1/carrier/shipments")
        {
            Content = JsonContent.Create(new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane")),
        };
        message.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return client.SendAsync(message);
    }
}
