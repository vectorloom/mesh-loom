namespace Storefront.Web.Errors;

/// <summary>A request the BFF itself rejects, with a friendly title (and per-field messages for a
/// validation problem). <see cref="BffExceptionHandler"/> writes it as ProblemDetails.</summary>
public sealed class BffProblemException(
    int statusCode,
    string title,
    IDictionary<string, string[]>? errors = null,
    string? type = null,
    IReadOnlyDictionary<string, object?>? extensions = null)
    : Exception(title)
{
    /// <summary>Milestone 6b: the Storefront's own problem types the UI acts on.</summary>
    public const string PriceChangedType = "/problems/price-changed";

    /// <summary>Milestone 6b part 5: the cart isn't what the checkout page showed.</summary>
    public const string CartChangedType = "/problems/cart-changed";

    /// <summary>The ProblemDetails type, when the UI needs to tell this problem apart.</summary>
    public string? Type { get; } = type;

    /// <summary>Extra members for the ProblemDetails, in the BFF's own shapes.</summary>
    public IReadOnlyDictionary<string, object?> Extensions { get; } = extensions ?? new Dictionary<string, object?>();

    public int StatusCode { get; } = statusCode;

    public string Title { get; } = title;

    /// <summary>Field (camelCase, as the browser sent it) to messages; only for a 400.</summary>
    public IDictionary<string, string[]>? Errors { get; } = errors;

    public static BffProblemException Validation(string field, string message) =>
        new(StatusCodes.Status400BadRequest, "Please check the highlighted fields.", new Dictionary<string, string[]> { [field] = [message] });

    public static BffProblemException Validation(IDictionary<string, string[]> errors) =>
        new(StatusCodes.Status400BadRequest, "Please check the highlighted fields.", errors);

    public static BffProblemException NotFound(string title) => new(StatusCodes.Status404NotFound, title);

    public static BffProblemException Unprocessable(string title) => new(StatusCodes.Status422UnprocessableEntity, title);

    /// <summary>Milestone 6b part 5: the cart no longer matches the checkout page the customer
    /// submitted (changed in another tab, say). Nothing was sent to Orders.Api; the page loads a
    /// freshly priced summary for the customer to review.</summary>
    public static BffProblemException CartChanged() => new(
        StatusCodes.Status409Conflict,
        "Your cart changed since you opened checkout. Please review your order and place it again.",
        type: CartChangedType);

    /// <summary>Milestone 6b: Orders.Api refused the order because prices changed; the UI shows
    /// <paramref name="changes"/> and sends the customer back to the cart.</summary>
    public static BffProblemException PriceChanged(IReadOnlyList<Api.PriceChangeView> changes) => new(
        StatusCodes.Status409Conflict,
        "Some prices changed since you added them to your cart. Please review your cart before placing the order.",
        type: PriceChangedType,
        extensions: new Dictionary<string, object?> { ["priceChanges"] = changes });
}
