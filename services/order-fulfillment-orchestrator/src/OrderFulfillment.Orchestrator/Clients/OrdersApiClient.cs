using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using OrderFulfillment.Orchestrator.Saga;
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
    /// PUT /v1/internal/orders/{id}/status, with the tracking number and reason code when the saga
    /// has them (Milestone 5). True when the order is now in the change's status
    /// (a same-status update is a no-op that also returns true); false on 422, an illegal
    /// transition. Anything else that fails throws, and the activity's retry policy takes over.
    /// </summary>
    public async Task<bool> UpdateStatusAsync(OrderStatusChange change, CancellationToken cancellationToken)
    {
        var status = change.Status;
        using var response = await http.PutAsJsonAsync(
            $"v1/internal/orders/{change.OrderId}/status",
            new UpdateOrderStatusRequest(status, change.Reason, change.TrackingNumber, change.StatusReasonCode),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return false;
        }

        DownstreamResponse.ThrowIfFailed(response, $"Orders.Api PUT /v1/internal/orders/{{id}}/status ({status})");
        return true;
    }
}
