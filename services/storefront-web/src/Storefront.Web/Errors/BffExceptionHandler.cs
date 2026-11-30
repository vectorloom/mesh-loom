using System.Net;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using Polly.CircuitBreaker;
using Polly.Timeout;
using Storefront.Web.Downstream;

namespace Storefront.Web.Errors;

/// <summary>
/// Turns every failure behind an /api endpoint into one consistent ProblemDetails with a friendly
/// title the UI shows as is (and per-field messages for a validation problem). Downstream
/// ProblemDetails are never passed through: their title, detail and messages can carry internal
/// detail, so only their status (and, for a 400, which fields) is used.
/// <list type="bullet">
/// <item>The BFF's own rejections (<see cref="BffProblemException"/>): as raised.</item>
/// <item>Downstream 400: 400, the fields it named mapped to the form's fields, with our own text.</item>
/// <item>Downstream 404 / 409 / 422: the same status, our own text.</item>
/// <item>Downstream 429 (the gateway's rate limit, Milestone 7): 429 "we're busy", with its Retry-After.</item>
/// <item>Downstream 401/403 (the Storefront's token was refused), 5xx (a gateway 504 included), unreachable, circuit open: 503.</item>
/// <item>A downstream call that timed out: 504.</item>
/// <item>Anything else: 500.</item>
/// </list>
/// Non-/api requests (the server-rendered pages) fall through to the error page.
/// </summary>
public sealed class BffExceptionHandler(ILogger<BffExceptionHandler> logger) : IExceptionHandler
{
    /// <summary>The downstream validation fields the checkout form has, by the name Orders.Api
    /// uses (its command wraps the request as "Request").</summary>
    private static readonly Dictionary<string, (string Field, string Message)> DownstreamFields = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Request.Shipping.RecipientName"] = ("shipping.recipientName", "Please check the recipient's name."),
        ["Request.Shipping.Address"] = ("shipping.address", "Please check the shipping address."),
        ["Request.PaymentMethodToken"] = ("paymentMethodToken", "Please choose another payment method."),
    };

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        // The original path: with a handling path configured, the middleware has already pointed
        // Request.Path at the error page by the time handlers run.
        var path = httpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path ?? httpContext.Request.Path;
        if (!new PathString(path).StartsWithSegments("/api"))
        {
            return false;
        }

        var problem = ToProblem(httpContext, exception);
        if (exception is DownstreamApiException { StatusCode: HttpStatusCode.TooManyRequests } limited)
        {
            var seconds = Math.Max(1, (int)Math.Ceiling((limited.RetryAfter ?? TimeSpan.FromSeconds(1)).TotalSeconds));
            httpContext.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        problem.Extensions["traceId"] = System.Diagnostics.Activity.Current?.Id ?? httpContext.TraceIdentifier;

        // Written directly, as its runtime type (so a validation problem keeps its "errors"),
        // whatever the request's Accept header says: the Vue code always reads JSON.
        httpContext.Response.StatusCode = problem.Status!.Value;
        await httpContext.Response.WriteAsJsonAsync(problem, problem.GetType(), options: null, contentType: "application/problem+json", cancellationToken);
        return true;
    }

    private ProblemDetails ToProblem(HttpContext httpContext, Exception exception)
    {
        switch (exception)
        {
            case BffProblemException bff when bff.Errors is { Count: > 0 }:
                return new ValidationProblemDetails(bff.Errors) { Status = bff.StatusCode, Title = bff.Title };

            case BffProblemException bff:
                var problem = Problem(bff.StatusCode, bff.Title);
                problem.Type = bff.Type;
                foreach (var (key, value) in bff.Extensions)
                {
                    problem.Extensions[key] = value;
                }

                return problem;

            case DownstreamApiException downstream:
                return FromDownstream(downstream);

            case TimeoutRejectedException:
            case OperationCanceledException when !httpContext.RequestAborted.IsCancellationRequested:
                logger.LogWarning(exception, "A downstream call timed out.");
                return Problem(StatusCodes.Status504GatewayTimeout, "That took too long. Please try again.");

            case HttpRequestException:
            case BrokenCircuitException:
                logger.LogWarning(exception, "A downstream API is unreachable.");
                return Unavailable();

            default:
                logger.LogError(exception, "Unhandled error behind {Path}.", httpContext.Features.Get<IExceptionHandlerPathFeature>()?.Path ?? httpContext.Request.Path);
                return Problem(StatusCodes.Status500InternalServerError, "Something went wrong on our side. Please try again.");
        }
    }

    private ProblemDetails FromDownstream(DownstreamApiException downstream)
    {
        switch (downstream.StatusCode)
        {
            case HttpStatusCode.BadRequest:
                logger.LogWarning("{Api} rejected a request as invalid; fields: {Fields}.", downstream.Api, string.Join(", ", downstream.InvalidFields));
                var errors = downstream.InvalidFields
                    .Select(field => DownstreamFields.TryGetValue(field, out var mapped) ? mapped : (Field: string.Empty, Message: "Something in your request couldn't be accepted."))
                    .GroupBy(e => e.Field)
                    .ToDictionary(g => g.Key, g => g.Select(e => e.Message).Distinct().ToArray());
                return errors.Count > 0
                    ? new ValidationProblemDetails(errors) { Status = StatusCodes.Status400BadRequest, Title = "Please check the highlighted fields." }
                    : Problem(StatusCodes.Status400BadRequest, "Something in your request couldn't be accepted.");

            case HttpStatusCode.NotFound:
                return Problem(StatusCodes.Status404NotFound, "We couldn't find that.");

            case HttpStatusCode.Conflict:
                return Problem(StatusCodes.Status409Conflict, "That changed while you were working on it. Please try again.");

            case HttpStatusCode.UnprocessableEntity:
                return Problem(StatusCodes.Status422UnprocessableEntity, "We couldn't complete that request.");

            case HttpStatusCode.TooManyRequests:
                // The gateway's limit for the whole Storefront client. Nothing the customer did wrong,
                // and nothing was placed under this attempt's key yet, so it is kept (CheckoutService):
                // trying again uses the same Idempotency-Key.
                logger.LogWarning("{Api} rate-limited the Storefront (429, Retry-After {RetryAfter}).", downstream.Api, downstream.RetryAfter);
                return Problem(StatusCodes.Status429TooManyRequests, "We're busy right now. Please try again in a moment.");

            case HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden:
                // The customer can't fix this: the Storefront's own client credentials were refused.
                logger.LogError("{Api} refused the Storefront's credentials ({Status}).", downstream.Api, (int)downstream.StatusCode);
                return Unavailable();

            default:
                logger.LogWarning(downstream, "{Api} failed.", downstream.Api);
                return Unavailable();
        }
    }

    private static ProblemDetails Unavailable() =>
        Problem(StatusCodes.Status503ServiceUnavailable, "The store is having trouble right now. Please try again in a moment.");

    private static ProblemDetails Problem(int status, string title) => new() { Status = status, Title = title };
}
