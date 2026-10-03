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
    /// GET /v1/charges?orderId= -- every charge recorded for the order with its current status;
    /// empty when it was never charged. Refunds find their charges this way and never re-POST a
    /// charge, which would charge an order that was never charged.
    /// </summary>
    public async Task<IReadOnlyList<ChargeResult>> ListChargesAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"v1/charges?orderId={orderId}", cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "FakePaymentGateway GET /v1/charges?orderId=");

        return await response.Content.ReadFromJsonAsync<List<ChargeResult>>(cancellationToken)
            ?? throw new NonTransientDownstreamException("FakePaymentGateway returned an empty charge list.", response.StatusCode);
    }

    /// <summary>POST /v1/charges/{id}/refund (full amount). Idempotent by the Idempotency-Key
    /// header. A 404 (unknown charge) is non-transient.</summary>
    public async Task<RefundResult> RefundAsync(Guid chargeId, string idempotencyKey, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, $"v1/charges/{chargeId}/refund")
        {
            Content = JsonContent.Create(new RefundRequest()),
        };
        message.Headers.Add(IdempotencyKeyHeader, idempotencyKey);

        using var response = await http.SendAsync(message, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "FakePaymentGateway POST /v1/charges/{id}/refund");

        return await response.Content.ReadFromJsonAsync<RefundResult>(cancellationToken)
            ?? throw new NonTransientDownstreamException("FakePaymentGateway returned an empty refund result.", response.StatusCode);
    }
}
