using System.Net;
using System.Net.Http.Json;
using BuildingBlocks.Messaging.Workers;
using Inventory.Contracts;

namespace Workers.Inventory.Clients;

/// <summary>
/// Typed client for Inventory.Api. Registered with the X-Internal-Api-Key handler and the
/// standard resilience pipeline (see WorkerServiceCollectionExtensions); base URL from
/// InventoryApi:BaseUrl.
/// </summary>
public sealed class InventoryApiClient(HttpClient http)
{
    /// <summary>
    /// POST /v1/reservations -- idempotent by OrderId, so a redelivered message replays the
    /// original outcome. Both 200 (Reserved, or Released for an order already compensated) and
    /// 422 (InsufficientStock) carry a <see cref="ReservationResult"/> and are returned; anything
    /// else throws.
    /// </summary>
    public async Task<ReservationResult> ReserveAsync(ReserveStockRequest request, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("v1/reservations", request, cancellationToken);

        if (response.StatusCode != HttpStatusCode.UnprocessableEntity)
        {
            DownstreamResponse.ThrowIfFailed(response, "Inventory.Api POST /v1/reservations");
        }

        return await ReadResultAsync(response, cancellationToken);
    }

    /// <summary>
    /// GET /v1/reservations?orderId= -- the order's reservation in whatever status, or null (404)
    /// when it never had one. Compensation looks a reservation up this way and never re-POSTs one,
    /// which would reserve stock for an order that never reserved any.
    /// </summary>
    public async Task<ReservationResult?> FindByOrderAsync(Guid orderId, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"v1/reservations?orderId={orderId}", cancellationToken);

        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        DownstreamResponse.ThrowIfFailed(response, "Inventory.Api GET /v1/reservations?orderId=");
        return await ReadResultAsync(response, cancellationToken);
    }

    /// <summary>POST /v1/reservations/{id}/release -- idempotent: releasing an already released
    /// reservation is a no-op that returns it.</summary>
    public async Task<ReservationResult> ReleaseAsync(Guid reservationId, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsync($"v1/reservations/{reservationId}/release", content: null, cancellationToken);
        DownstreamResponse.ThrowIfFailed(response, "Inventory.Api POST /v1/reservations/{id}/release");
        return await ReadResultAsync(response, cancellationToken);
    }

    private static async Task<ReservationResult> ReadResultAsync(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await response.Content.ReadFromJsonAsync<ReservationResult>(cancellationToken)
        ?? throw new NonTransientDownstreamException("Inventory.Api returned an empty reservation result.", response.StatusCode);
}
