using System.Net;
using System.Text.Json;

namespace Storefront.Web.Downstream;

/// <summary>
/// Orders.Api or Inventory.Api answered with an error. Carries only what the BFF needs to map it
/// to its own ProblemDetails (<see cref="Errors.BffExceptionHandler"/>): the status and, for a
/// validation problem, the names of the fields it rejected. The downstream title, detail and
/// messages are deliberately not kept, so they can't be passed through to the browser.
/// </summary>
public sealed class DownstreamApiException(string api, string operation, HttpStatusCode statusCode, IReadOnlyList<string> invalidFields)
    : Exception($"{api} {operation} failed with {(int)statusCode} {statusCode}.")
{
    public string Api { get; } = api;

    public HttpStatusCode StatusCode { get; } = statusCode;

    /// <summary>The downstream validation problem's field names, as it sent them (for example
    /// "Request.Shipping.Address"). Empty for anything but a 400 validation problem.</summary>
    public IReadOnlyList<string> InvalidFields { get; } = invalidFields;

    /// <summary>Returns for a 2xx; otherwise throws, reading the field names of a validation
    /// problem.</summary>
    public static async Task ThrowIfFailedAsync(HttpResponseMessage response, string api, string operation, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        IReadOnlyList<string> fields = [];
        if (response.StatusCode == HttpStatusCode.BadRequest)
        {
            fields = await ReadInvalidFieldsAsync(response, cancellationToken);
        }

        throw new DownstreamApiException(api, operation, response.StatusCode, fields);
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
