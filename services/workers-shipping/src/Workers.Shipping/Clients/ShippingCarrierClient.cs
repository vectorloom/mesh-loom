using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using FakeShippingCarrier.Contracts;

namespace Workers.Shipping.Clients;

/// <summary>
/// Typed client for FakeShippingCarrier (standing in for UPS et al.). Same handler/resilience
/// setup as <see cref="ShippingApiClient"/>; base URL from ShippingCarrier:BaseUrl.
/// </summary>
public sealed class ShippingCarrierClient(HttpClient http)
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// POST /v1/carrier/shipments. Idempotent by the Idempotency-Key header: a repeat with the
    /// same key returns the original booking (same tracking number) instead of booking again.
    /// </summary>
    public async Task<CarrierShipmentResult> CreateShipmentAsync(
        CreateCarrierShipmentRequest request,
        string idempotencyKey,
        CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/carrier/shipments")
        {
            Content = JsonContent.Create(request),
        };
        message.Headers.Add(IdempotencyKeyHeader, idempotencyKey);

        using var response = await http.SendAsync(message, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "FakeShippingCarrier POST /v1/carrier/shipments");

        return await response.Content.ReadFromJsonAsync<CarrierShipmentResult>(cancellationToken)
            ?? throw new NonTransientDownstreamException("FakeShippingCarrier returned an empty booking.", response.StatusCode);
    }
}
