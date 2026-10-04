using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using FakeShippingCarrier.Contracts;
using Microsoft.AspNetCore.Mvc;

namespace Workers.Shipping.Clients;

/// <summary>A carrier booking, or the carrier's refusal (<see cref="RejectionReason"/>).</summary>
public sealed record CarrierBookingOutcome(CarrierShipmentResult? Booking, string? RejectionReason);

/// <summary>
/// Typed client for FakeShippingCarrier (standing in for UPS et al.). Same handler/resilience
/// setup as <see cref="ShippingApiClient"/>; base URL from ShippingCarrier:BaseUrl.
/// </summary>
public sealed class ShippingCarrierClient(HttpClient http)
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// POST /v1/carrier/shipments. Idempotent by the Idempotency-Key header: a repeat with the
    /// same key returns the original booking (same tracking number) instead of booking again. A
    /// 422 is the carrier refusing the shipment, a business outcome returned as a rejection, not
    /// thrown; anything else that fails throws.
    /// </summary>
    public async Task<CarrierBookingOutcome> CreateShipmentAsync(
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
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            var problem = await ReadProblemAsync(response, cancellationToken);
            return new CarrierBookingOutcome(null, problem?.Detail ?? problem?.Title ?? "The carrier rejected the shipment.");
        }

        DownstreamResponse.ThrowIfFailed(response, "FakeShippingCarrier POST /v1/carrier/shipments");

        var booking = await response.Content.ReadFromJsonAsync<CarrierShipmentResult>(cancellationToken)
            ?? throw new NonTransientDownstreamException("FakeShippingCarrier returned an empty booking.", response.StatusCode);
        return new CarrierBookingOutcome(booking, null);
    }

    /// <summary>
    /// POST /v1/carrier/shipments/{shipmentId}/cancel (Milestone 4b): cancels the carrier booking
    /// for the shipment. Idempotent; a shipment the carrier never booked gets a cancellation
    /// tombstone, so a late booking for it is refused.
    /// </summary>
    public async Task<CarrierShipmentResult> CancelAsync(Guid shipmentId, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync($"v1/carrier/shipments/{shipmentId}/cancel", content: null, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "FakeShippingCarrier POST /v1/carrier/shipments/{shipmentId}/cancel");

        return await response.Content.ReadFromJsonAsync<CarrierShipmentResult>(cancellationToken)
            ?? throw new NonTransientDownstreamException("FakeShippingCarrier returned an empty cancellation.", response.StatusCode);
    }

    private static async Task<ProblemDetails?> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            return await response.Content.ReadFromJsonAsync<ProblemDetails>(cancellationToken);
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
