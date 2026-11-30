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
    IReadOnlyList<PriceChange>? priceChanges = null,
    string? problemType = null,
    TimeSpan? retryAfter = null)
    : Exception($"{api} {operation} failed with {(int)statusCode} {statusCode}.")
{
    /// <summary>Milestone 7: a 429's Retry-After (the gateway's rate limit), passed on to the browser.</summary>
    public TimeSpan? RetryAfter { get; } = retryAfter;

    /// <summary>Milestone 6b: the ProblemDetails type of a 409 or 422, so the BFF can tell Orders.Api's
    /// problems apart (only the type, never its text).</summary>
    public string? ProblemType { get; } = problemType;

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
        string? problemType = null;
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            fields = await ReadInvalidFieldsAsync(response, cancellationToken);
        }
        else if (response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity)
        {
            (problemType, priceChanges) = await ReadProblemAsync(response, cancellationToken);
        }

        var retryAfter = response.StatusCode == HttpStatusCode.TooManyRequests
            ? BuildingBlocks.Messaging.Workers.DownstreamHttpExtensions.RetryAfter(response)
            : null;
        throw new DownstreamApiException(api, operation, response.StatusCode, fields, priceChanges, problemType, retryAfter);
    }

    /// <summary>A 409's or 422's problem type and, for price-changed, its changed lines; nothing
    /// for a body that can't be read.</summary>
    private static async Task<(string? Type, IReadOnlyList<PriceChange> PriceChanges)> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        try
        {
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(cancellationToken), cancellationToken: cancellationToken);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("type", out var typeElement)
                || typeElement.ValueKind != JsonValueKind.String)
            {
                return (null, []);
            }

            var type = typeElement.GetString();
            var changes = type == OrderProblemTypes.PriceChanged
                          && root.TryGetProperty(OrderProblemExtensions.PriceChanges, out var list)
                          && list.ValueKind == JsonValueKind.Array
                ? list.Deserialize<List<PriceChange>>(JsonSerializerOptions.Web) ?? []
                : [];
            return (type, changes);
        }
        catch (JsonException)
        {
            return (null, []);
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
