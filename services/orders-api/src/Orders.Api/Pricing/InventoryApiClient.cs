using System.Net;
using Inventory.Contracts;

namespace Orders.Api.Pricing;

/// <summary>
/// Milestone 6b: typed client for Inventory.Api's open product reads (InventoryApi:BaseUrl), on
/// the shared AddDownstreamApiClient pipeline (explicit timeouts, retries, circuit breaker, 2 s
/// connect timeout) without the internal API key: the product reads are public. It only sends
/// GETs, which are safe to retry.
/// </summary>
public sealed class InventoryApiClient(HttpClient http)
{
    public const string BaseUrlKey = "InventoryApi:BaseUrl";

    /// <summary>
    /// The current products for <paramref name="productIds"/> (at most
    /// <see cref="ProductBatch.MaxIds"/> distinct), keyed by id; an id Inventory.Api doesn't know is
    /// absent. Throws <see cref="PricingUnavailableException"/> when Inventory.Api can't be read
    /// after the resilience pipeline's retries, never a partial answer.
    /// </summary>
    public async Task<IReadOnlyDictionary<Guid, ProductResponse>> GetProductsAsync(IReadOnlyCollection<Guid> productIds, CancellationToken cancellationToken)
    {
        HttpResponseMessage response;
        try
        {
            response = await http.GetAsync(ProductBatch.For(productIds), cancellationToken);
        }
        catch (Exception exception) when (IsUnavailable(exception, cancellationToken))
        {
            throw new PricingUnavailableException("Inventory.Api could not be reached.", exception);
        }

        using (response)
        {
            if ((int)response.StatusCode >= 500 || response.StatusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
            {
                throw new PricingUnavailableException($"Inventory.Api answered {(int)response.StatusCode}.", null);
            }

            // Anything else that isn't a success is a bug on our side (a malformed batch call),
            // not an outage: a 500, not a 503.
            response.EnsureSuccessStatusCode();

            List<ProductResponse>? products;
            try
            {
                products = await response.Content.ReadFromJsonAsync<List<ProductResponse>>(cancellationToken);
            }
            catch (Exception exception) when (IsUnavailable(exception, cancellationToken) || exception is System.Text.Json.JsonException)
            {
                throw new PricingUnavailableException("Inventory.Api's answer could not be read.", exception);
            }

            return (products ?? throw new PricingUnavailableException("Inventory.Api answered with no body.", null))
                .ToDictionary(p => p.Id);
        }
    }

    /// <summary>A failure to reach or hear from Inventory.Api: a network error, a Polly rejection
    /// (timeout, open circuit, rate limiter), or HttpClient's own timeout. Not the caller giving up
    /// (its token), which just propagates.</summary>
    private static bool IsUnavailable(Exception exception, CancellationToken cancellationToken) => exception switch
    {
        HttpRequestException => true,
        Polly.ExecutionRejectedException => true,
        OperationCanceledException => !cancellationToken.IsCancellationRequested,
        IOException => true,
        _ => false,
    };
}

/// <summary>Inventory.Api couldn't be read, so the order can't be priced: a 503, with nothing
/// written. Orders.Api never falls back to the caller's prices.</summary>
public sealed class PricingUnavailableException(string message, Exception? inner) : Exception(message, inner);
