using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using FakePaymentGateway.Contracts;

namespace Workers.Payment.Clients;

/// <summary>
/// Typed client for FakePaymentGateway (standing in for Stripe et al.). Registered with the
/// X-Internal-Api-Key handler and the standard resilience pipeline (see
/// WorkerServiceCollectionExtensions); base URL from PaymentGateway:BaseUrl.
/// </summary>
public sealed class PaymentGatewayClient(HttpClient http)
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <summary>
    /// POST /v1/charges. Idempotent by the Idempotency-Key header: a repeat with the same key
    /// replays the original result, approved or declined, instead of charging again. Both
    /// outcomes are a 200 carrying a <see cref="ChargeResult"/>; anything else throws.
    /// </summary>
    public async Task<ChargeResult> ChargeAsync(ChargeRequest request, string idempotencyKey, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/charges")
        {
            Content = JsonContent.Create(request),
        };
        message.Headers.Add(IdempotencyKeyHeader, idempotencyKey);

        using var response = await http.SendAsync(message, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "FakePaymentGateway POST /v1/charges");

        return await response.Content.ReadFromJsonAsync<ChargeResult>(cancellationToken)
            ?? throw new NonTransientDownstreamException("FakePaymentGateway returned an empty charge result.", response.StatusCode);
    }

    /// <summary>
    /// POST /v1/charges/by-order/{orderId}/refund (Milestone 4b) -- compensation keyed by OrderId in
    /// one call: refunds every approved charge of the order, or records a Voided tombstone when it
    /// was never charged, so a stale charge request can't charge it later. Idempotent; never
    /// re-POSTs a charge to discover one.
    /// </summary>
    public async Task<OrderRefundResult> RefundByOrderAsync(Guid orderId, string idempotencyKey, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"v1/charges/by-order/{orderId}/refund");
        message.Headers.Add(IdempotencyKeyHeader, idempotencyKey);

        using var response = await http.SendAsync(message, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "FakePaymentGateway POST /v1/charges/by-order/{orderId}/refund");

        return await response.Content.ReadFromJsonAsync<OrderRefundResult>(cancellationToken)
            ?? throw new NonTransientDownstreamException("FakePaymentGateway returned an empty refund result.", response.StatusCode);
    }
}
