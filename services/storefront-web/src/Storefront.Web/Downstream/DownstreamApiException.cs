using System.Net;
using System.Text.Json;
using Orders.Contracts;

namespace Storefront.Web.Downstream;

/// <summary>
/// Orders.Api or Inventory.Api answered with an error. Carries only what the BFF needs to map it
/// to its own ProblemDetails (<see cref="Errors.BffExceptionHandler"/>): the status and, for a
/// validation problem, the names of the fields it rejected. The downstream title, detail and
/// messages are deliberately not kept, so they can't be passed through to the browser. Since
/// Milestone 6b it also keeps, from Orders.Api's 409 price-changed problem, the typed list of
/// changed lines (ids and prices only, no text).
/// </summary>
public sealed class DownstreamApiException(
    string api,
    string operation,
    HttpStatusCode statusCode,
    IReadOnlyList<string> invalidFields,
    IReadOnlyList<PriceChange>? priceChanges = null)
    : Exception($"{api} {operation} failed with {(int)statusCode} {statusCode}.")
{
    public string Api { get; } = api;

    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>The downstream validation problem's field names, as it sent them (for example
    /// "Request.Shipping.Address"). Empty for anything but a 400 validation problem.</summary>
    public IReadOnlyList<string> InvalidFields { get; } = invalidFields;

    /// <summary>Milestone 6b: the lines Orders.Api refused because their price isn't the current
    /// one (a 409 of type <see cref="OrderProblemTypes.PriceChanged"/>). Empty otherwise.</summary>
    public IReadOnlyList<PriceChange> PriceChanges { get; } = priceChanges ?? [];

    /// <summary>Returns for a 2xx; otherwise throws, reading the field names of a validation
    /// problem.</summary>
    public static async Task ThrowIfFailedAsync(HttpResponseMessage response, string api, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        IReadOnlyList<string> fields = [];
        IReadOnlyList<PriceChange> priceChanges = [];
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            fields = await ReadInvalidFieldsAsync(response, cancellationToken);
        }
        else if (response.StatusCode == HttpStatusCode.Conflict)
        {
            priceChanges = await ReadPriceChangesAsync(response, cancellationToken);
        }

        throw new DownstreamApiException(api, operation, response.StatusCode, fields, priceChanges);
    }

    /// <summary>The changed lines of a price-changed problem, or none for any other 409 (or one
    /// that can't be read).</summary>
    private static async Task<IReadOnlyList<PriceChange>> ReadPriceChangesAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                   && type.GetString() == OrderProblemTypes.PriceChanged
                   && root.TryGetProperty(OrderProblemExtensions.PriceChanges, out var changes)
                   && changes.ValueKind == JsonValueKind.Array
                ? changes.Deserialize<List<PriceChange>>(JsonSerializerOptions.Web) ?? []
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static async Task<IReadOnlyList<string>> ReadInvalidFieldsAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("errors", out var errors)
                   && errors.ValueKind == JsonValueKind.Object
                ? errors.EnumerateObject().Select(e => e.Name).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }
}
