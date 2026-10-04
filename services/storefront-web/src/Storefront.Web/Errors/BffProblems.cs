namespace Storefront.Web.Errors;

/// <summary>A request the BFF itself rejects, with a friendly title (and per-field messages for a
/// validation problem). <see cref="BffExceptionHandler"/> writes it as ProblemDetails.</summary>
public sealed class BffProblemException(int statusCode, string title, IDictionary<string, string[]>? errors = null)
    : Exception(title)
{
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
}
