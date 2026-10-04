using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using Orders.Contracts;

namespace Workers.Payment.Clients;

/// <summary>
/// Typed client for Orders.Api's internal payment-method endpoint (Milestone 4b), with the same
/// handler/resilience setup as <see cref="PaymentGatewayClient"/>; base URL from OrdersApi:BaseUrl.
/// This worker reads the token just before charging, so it travels in no message and no saga
/// history. It never logs the token.
/// </summary>
public sealed class OrdersApiClient(HttpClient http)
{
    /// <summary>GET /v1/internal/orders/{id}/payment-method: the token, or null (404) when the
    /// order is unknown or has none.</summary>
    public async Task<string?> GetPaymentMethodTokenAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"v1/internal/orders/{orderId}/payment-method", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        DownstreamResponse.ThrowIfFailed(response, "Orders.Api GET /v1/internal/orders/{id}/payment-method");
        var body = await response.Content.ReadFromJsonAsync<PaymentMethodResponse>(cancellationToken)
            ?? throw new NonTransientDownstreamException("Orders.Api returned an empty payment method.", response.StatusCode);
        return body.PaymentMethodToken;
    }
}
