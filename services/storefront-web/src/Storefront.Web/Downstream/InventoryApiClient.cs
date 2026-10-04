using System.Net;
using System.Net.Http.Json;
using Inventory.Contracts;

namespace Storefront.Web.Downstream;

/// <summary>
/// Typed client for Inventory.Api's open product reads (InventoryApi:BaseUrl), registered with
/// the shared AddDownstreamApiClient pipeline: explicit timeouts, retries, circuit breaker and a
/// 2 s connect timeout, without the internal API key (the Storefront doesn't hold it).
/// </summary>
public sealed class InventoryApiClient(HttpClient http)
{
    public const string Api = "Inventory.Api";

    public async Task<PagedResponse<ProductResponse>> GetProductsAsync(string? category, int skip, int take, CancellationToken cancellationToken)
    {
        var url = $"v1/products?skip={skip}&take={take}";
        if (!string.IsNullOrWhiteSpace(category))
        {
            url += $"&category={Uri.EscapeDataString(category)}";
        }

        using var response = await http.GetAsync(url, cancellationToken);
        await DownstreamApiException.ThrowIfFailedAsync(response, Api, "GET /v1/products", cancellationToken);
        return await ReadAsync<PagedResponse<ProductResponse>>(response, cancellationToken);
    }

    public async Task<IReadOnlyList<string>> GetCategoriesAsync(CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync("v1/products/categories", cancellationToken);
        await DownstreamApiException.ThrowIfFailedAsync(response, Api, "GET /v1/products/categories", cancellationToken);
        return await ReadAsync<List<string>>(response, cancellationToken);
    }

    /// <summary>The product, or null when Inventory.Api doesn't know it.</summary>
    public async Task<ProductResponse?> GetProductAsync(Guid productId, CancellationToken cancellationToken)
    {
        using var response = await http.GetAsync($"v1/products/{productId}", cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        await DownstreamApiException.ThrowIfFailedAsync(response, Api, "GET /v1/products/{id}", cancellationToken);
        return await ReadAsync<ProductResponse>(response, cancellationToken);
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) =>
        await response.Content.ReadFromJsonAsync<T>(cancellationToken)
        ?? throw new DownstreamApiException(Api, "reading the response", HttpStatusCode.BadGateway, []);
}
