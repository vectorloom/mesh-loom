using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using Orders.Contracts;

namespace Workers.Inventory.Clients;

public enum StatusUpdateOutcome
{
    /// <summary>200: the order is now in the requested status (including "already was" -- a
    /// same-status update is a no-op per Milestone 3a).</summary>
    Applied,

    /// <summary>422: the transition table doesn't allow it, i.e. the order has already moved past
    /// this step (for example a redelivery after the payment step advanced it).</summary>
    IllegalTransition,
}

/// <summary>
/// Typed client for Orders.Api's internal endpoint. Same handler/resilience setup as
/// <see cref="InventoryApiClient"/>; base URL from OrdersApi:BaseUrl.
/// </summary>
public sealed class OrdersApiClient(HttpClient http)
{
    // OrderStatus names (Orders.Domain is private to Orders.Api; the wire format is the name).
    public const string InventoryReserved = "InventoryReserved";
    public const string Failed = "Failed";

    /// <summary>PUT /v1/internal/orders/{id}/status. A 404 is non-transient (the order doesn't
    /// exist, so retrying can't help).</summary>
    public async Task<StatusUpdateOutcome> UpdateStatusAsync(
        Guid orderId,
        string status,
        string? reason,
        CancellationToken cancellationToken)
    {
        using var response = await http.PutAsJsonAsync(
            $"v1/internal/orders/{orderId}/status",
            new UpdateOrderStatusRequest(status, reason),
            cancellationToken);

        if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
        {
            return StatusUpdateOutcome.IllegalTransition;
        }

        DownstreamResponse.ThrowIfFailed(response, $"Orders.Api PUT /v1/internal/orders/{{id}}/status ({status})");
        return StatusUpdateOutcome.Applied;
    }
}
