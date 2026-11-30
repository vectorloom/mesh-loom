using System.Net;
using System.Net.Http.Json;
using Orders.Contracts;

namespace Storefront.Web.Downstream;

/// <summary>
/// Typed client for Orders.Api's partner endpoints (OrdersApi:BaseUrl), registered with the shared
/// AddDownstreamApiClient pipeline without the internal API key. Since Milestone 6b it retries POST
/// too: every POST /v1/orders carries the checkout attempt's Idempotency-Key, so a retry of a
/// request whose response was lost gets the first order replayed instead of placing a second.
/// <see cref="PartnerTokenHandler"/> adds the Storefront's own client-credentials token to every call.
/// </summary>
public sealed class OrdersApiClient(HttpClient http)
{
    public const string Api = "Orders.Api";

    public const string IdempotencyKeyHeader = "Idempotency-Key";

    /// <param name="idempotencyKey">The checkout attempt's key (<see cref="Checkout.CheckoutAttempt"/>);
    /// the resilience pipeline resends the same request, header included, on every retry.</param>
    public async Task<OrderResponse> CreateOrderAsync(CreateOrderRequest request, string idempotencyKey, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, "v1/orders") { Content = JsonContent.Create(request) };
        message.Headers.Add(IdempotencyKeyHeader, idempotencyKey);
        using var response = await http.SendAsync(message, cancellationToken);
        await DownstreamApiException.ThrowIfFailedAsync(response, Api, "POST /v1/orders", cancellationToken);
        return await ReadAsync<OrderResponse>(response, cancellationToken);
    }

    /// <summary>The order, or null when Orders.Api doesn't know it or (since Milestone 6b) another
    /// client placed it. Any of the Storefront's customers' orders: the caller checks that it is
    /// the signed-in customer's.</summary>
    public async Task<OrderResponse?> GetOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"v1/orders/{orderId}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await DownstreamApiException.ThrowIfFailedAsync(response, Api, "GET /v1/orders/{id}", cancellationToken);
        return await ReadAsync<OrderResponse>(response, cancellationToken);
    }

    public async Task<OrderListResponse> ListOrdersAsync(string customerId, int skip, int take, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"v1/orders?customerId={Uri.EscapeDataString(customerId)}&skip={skip}&take={take}", cancellationToken);
        await DownstreamApiException.ThrowIfFailedAsync(response, Api, "GET /v1/orders", cancellationToken);
        return await ReadAsync<OrderListResponse>(response, cancellationToken);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await response.Content.ReadFromJsonAsync<T>(cancellationToken)
        ?? throw new DownstreamApiException(Api, "reading the response", HttpStatusCode.BadGateway, []);
}
