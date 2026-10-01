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
    /// original outcome. Both 200 (Reserved) and 422 (InsufficientStock) carry a
    /// <see cref="ReservationResult"/> and are returned; anything else throws.
    /// </summary>
    public async Task<ReservationResult> ReserveAsync(ReserveStockRequest request, CancellationToken cancellationToken)
    {
        using var response = await http.PostAsJsonAsync("v1/reservations", request, cancellationToken);

        if (response.StatusCode != HttpStatusCode.UnprocessableEntity)
        {
            DownstreamResponse.ThrowIfFailed(response, "Inventory.Api POST /v1/reservations");
        }

        return await response.Content.ReadFromJsonAsync<ReservationResult>(cancellationToken)
            ?? throw new NonTransientDownstreamException("Inventory.Api returned an empty reservation result.", response.StatusCode);
    }
}
