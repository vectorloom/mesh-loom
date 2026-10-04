using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using Shipping.Contracts;

namespace Workers.Shipping.Clients;

/// <summary>
/// Typed client for Shipping.Api. Registered with the X-Internal-Api-Key handler and the standard
/// resilience pipeline (see WorkerServiceCollectionExtensions); base URL from ShippingApi:BaseUrl.
/// </summary>
public sealed class ShippingApiClient(HttpClient http)
{
    /// <summary>POST /v1/shipments. Idempotent by OrderId: a repeat returns the existing
    /// shipment, including any carrier details already recorded on it.</summary>
    public async Task<ShipmentResponse> CreateShipmentAsync(CreateShipmentRequest request, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("v1/shipments", request, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "Shipping.Api POST /v1/shipments");

        return await response.Content.ReadFromJsonAsync<ShipmentResponse>(cancellationToken)
            ?? throw new NonTransientDownstreamException("Shipping.Api returned an empty shipment.", response.StatusCode);
    }

    /// <summary>
    /// POST /v1/shipments/by-order/{orderId}/cancel (Milestone 4b): cancels the order's shipment,
    /// or records a Cancelled tombstone when it has none. Idempotent. A 409 (a concurrent change)
    /// is transient and retried.
    /// </summary>
    public async Task<CancelShipmentResponse> CancelByOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync($"v1/shipments/by-order/{orderId}/cancel", content: null, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "Shipping.Api POST /v1/shipments/by-order/{orderId}/cancel");

        return await response.Content.ReadFromJsonAsync<CancelShipmentResponse>(cancellationToken)
            ?? throw new NonTransientDownstreamException("Shipping.Api returned an empty cancellation.", response.StatusCode);
    }

    /// <summary>PUT /v1/shipments/{id}/carrier-details. Idempotent: the same details again
    /// change nothing. A 404 (unknown shipment) is non-transient.</summary>
    public async Task RecordCarrierDetailsAsync(Guid shipmentId, RecordCarrierDetailsRequest request, CancellationToken cancellationToken)
    {
        using var response = await http.PutAsJsonAsync($"v1/shipments/{shipmentId}/carrier-details", request, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "Shipping.Api PUT /v1/shipments/{id}/carrier-details");
    }
}
