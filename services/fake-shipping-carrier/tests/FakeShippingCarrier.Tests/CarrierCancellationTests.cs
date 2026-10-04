using System.Net;
using System.Net.Http.Json;
using FakeShippingCarrier.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace FakeShippingCarrier.Tests;

/// <summary>POST /v1/carrier/shipments/{shipmentId}/cancel (Milestone 4b): idempotent, and a
/// cancellation before any booking leaves a tombstone that refuses a later booking.</summary>
public class CarrierCancellationTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private const string InternalApiKey = "shipping-carrier-tests-internal-key";

    [Fact]
    public async Task CancelAfterBooking_CancelsIt_AndAReplayedBookingReportsCancelled()
    {
        var client = CreateClient();
        var shipmentId = Guid.NewGuid();
        var booked = await BookAsync(client, shipmentId);

        var cancelled = await CancelAsync(client, shipmentId);
        var replay = await BookAsync(client, shipmentId);

        Assert.Equal(booked.CarrierShipmentId, cancelled.CarrierShipmentId);
        Assert.Equal(CarrierShipmentStatus.Cancelled, cancelled.Status);
        Assert.Equal(CarrierShipmentStatus.Cancelled, replay.Status);
        Assert.Equal(booked.TrackingNumber, replay.TrackingNumber);
    }

    [Fact]
    public async Task CancelBeforeBooking_RecordsATombstone_AndALaterBookingIsRefused()
    {
        var client = CreateClient();
        var shipmentId = Guid.NewGuid();

        var tombstone = await CancelAsync(client, shipmentId);
        var late = await BookAsync(client, shipmentId);

        Assert.Equal(CarrierShipmentStatus.Cancelled, tombstone.Status);
        Assert.Equal(tombstone.CarrierShipmentId, late.CarrierShipmentId);
        Assert.Equal(CarrierShipmentStatus.Cancelled, late.Status);
        Assert.Equal(string.Empty, late.TrackingNumber);
    }

    [Fact]
    public async Task CancelTwice_IsIdempotent()
    {
        var client = CreateClient();
        var shipmentId = Guid.NewGuid();

        var first = await CancelAsync(client, shipmentId);
        var second = await CancelAsync(client, shipmentId);

        Assert.Equal(first, second);
    }

    [Fact]
    public async Task BookAndCancelRacing_EveryShipmentEndsCancelled()
    {
        var client = CreateClient();
        var shipmentIds = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid()).ToList();

        await Task.WhenAll(shipmentIds.SelectMany(id => new Task[] { BookAsync(client, id), CancelAsync(client, id) }));

        foreach (var id in shipmentIds)
        {
            Assert.Equal(CarrierShipmentStatus.Cancelled, (await BookAsync(client, id)).Status);
        }
    }

    [Fact]
    public async Task Cancel_WithoutInternalApiKey_Is401()
    {
        var response = await factory.CreateClient().PostAsync($"/v1/carrier/shipments/{Guid.NewGuid()}/cancel", content: null);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private HttpClient CreateClient()
    {
        var client = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["InternalAuth:ApiKey"] = InternalApiKey }))).CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    private static async Task<CarrierShipmentResult> BookAsync(HttpClient client, Guid shipmentId)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "/v1/carrier/shipments")
        {
            Content = JsonContent.Create(new CreateCarrierShipmentRequest(shipmentId, "Grace Hopper", "1 Compiler Lane")),
        };
        message.Headers.Add("Idempotency-Key", shipmentId.ToString());
        var response = await client.SendAsync(message);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CarrierShipmentResult>())!;
    }

    private static async Task<CarrierShipmentResult> CancelAsync(HttpClient client, Guid shipmentId)
    {
        var response = await client.PostAsync($"/v1/carrier/shipments/{shipmentId}/cancel", content: null);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<CarrierShipmentResult>())!;
    }
}
