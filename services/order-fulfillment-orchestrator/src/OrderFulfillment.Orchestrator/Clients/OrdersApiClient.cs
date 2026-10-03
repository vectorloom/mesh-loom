using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using Orders.Contracts;

namespace OrderFulfillment.Orchestrator.Clients;

/// <summary>
/// Typed client for Orders.Api's internal status endpoint, registered with
/// AddDownstreamApiClient (X-Internal-Api-Key, the standard resilience pipeline, the 2 s connect
/// timeout); base URL from OrdersApi:BaseUrl. Since Milestone 4 the saga is its only caller.
/// </summary>
public sealed class OrdersApiClient(HttpClient http)
{
    /// <summary>
    /// PUT /v1/internal/orders/{id}/status. True when the order is now in <paramref name="status"/>
    /// (a same-status update is a no-op that also returns true); false on 422, an illegal
    /// transition. Anything else that fails throws, and the activity's retry policy takes over.
    /// </summary>
    public async Task<bool> UpdateStatusAsync(Guid orderId, string status, string? reason, CancellationToken cancellationToken)
    {
        using var response = await http.PutAsJsonAsync(
            $"v1/internal/orders/{orderId}/status",
            new UpdateOrderStatusRequest(status, reason),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return false;
        }

        DownstreamResponse.ThrowIfFailed(response, $"Orders.Api PUT /v1/internal/orders/{{id}}/status ({status})");
        return true;
    }
}
