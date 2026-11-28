using System.Net;
using System.Net.Http.Json;
using FakeShippingCarrier.Contracts;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;

namespace FakeShippingCarrier.Tests;

/// <summary>
/// Milestone 6 part 5: the booking request's optional OrderReference (a shipper's own reference,
/// as real carrier APIs take one) puts the order's id in the carrier's log scope, so its lines can
/// be found in Seq by OrderId. The field is additive: a request without it is booked as before.
/// </summary>
public class CarrierOrderReferenceTests : IClassFixture<WebApplicationFactory<Program>>
{
    private const string InternalApiKey = "shipping-carrier-tests-internal-key";
    private const string Booked = "Carrier shipment {CarrierShipmentId} created";

    private readonly LogEventCapture _logs = new();
    private readonly WebApplicationFactory<Program> _factory;

    public CarrierOrderReferenceTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(new Dictionary<string, string?> { ["InternalAuth:ApiKey"] = InternalApiKey }));
            builder.ConfigureTestServices(services => services.AddSingleton<ILogEventSink>(_logs));
        });
    }

    [Fact]
    public async Task ABookingWithAnOrderReference_LogsUnderThatOrderId()
    {
        var orderId = Guid.NewGuid();
        var request = new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane", OrderReference: orderId.ToString());

        using var response = await BookAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var line = Assert.Single(_logs.Written(Booked), e => e.Properties["ShipmentId"].ToString() == request.ShipmentId.ToString());
        Assert.Equal(orderId, LogEventCapture.OrderIdOf(line));
    }

    [Fact]
    public async Task ABookingWithoutAnOrderReference_IsStillBooked_WithoutAnOrderId()
    {
        var request = new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane");

        using var response = await BookAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(request.ShipmentId, (await response.Content.ReadFromJsonAsync<CarrierShipmentResult>())!.ShipmentId);
        var line = Assert.Single(_logs.Written(Booked), e => e.Properties["ShipmentId"].ToString() == request.ShipmentId.ToString());
        Assert.Null(LogEventCapture.OrderIdOf(line));
    }

    [Fact]
    public async Task AnOrderReferenceThatIsNotAGuid_IsAccepted_AndOpensNoScope()
    {
        var request = new CreateCarrierShipmentRequest(Guid.NewGuid(), "Grace Hopper", "1 Compiler Lane", OrderReference: "PO-12345");

        using var response = await BookAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var line = Assert.Single(_logs.Written(Booked), e => e.Properties["ShipmentId"].ToString() == request.ShipmentId.ToString());
        Assert.Null(LogEventCapture.OrderIdOf(line));
    }

    private async Task<HttpResponseMessage> BookAsync(CreateCarrierShipmentRequest request)
    {
        var client = _factory.CreateClient();
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/carrier/shipments") { Content = JsonContent.Create(request) };
        message.Headers.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        message.Headers.Add("Idempotency-Key", Guid.NewGuid().ToString());
        return await client.SendAsync(message);
    }
}
