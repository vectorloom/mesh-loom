using System.Net;

namespace BuildingBlocks.Messaging.Workers;

/// <summary>
/// A downstream API rejected the request in a way retrying can't fix: a 4xx other than 408
/// (timeout), 409 (a concurrency conflict our APIs ask callers to retry) or 429 (throttling), or
/// a response body we can't use. The worker pipeline (<see cref="WorkerConsumerPipeline"/>)
/// skips both the in-process retry and the delayed redelivery for it, so the message goes
/// straight to the dead-letter queue instead of burning retries.
/// Transient failures surface as <see cref="HttpRequestException"/> (after the resilience
/// pipeline's own retries) or Polly's timeout/circuit-breaker exceptions, and are retried.
/// </summary>
public sealed class NonTransientDownstreamException(string message, HttpStatusCode? statusCode = null)
    : Exception(message)
{
    public HttpStatusCode? StatusCode { get; } = statusCode;
}

public static class DownstreamResponse
{
    /// <summary>Throws the right exception type for a failed response; returns for 2xx.</summary>
    public static void ThrowIfFailed(HttpResponseMessage response, string operation)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var status = response.StatusCode;
        var code = (int)status;
        var transient = code >= 500
            || status is HttpStatusCode.RequestTimeout or HttpStatusCode.Conflict or HttpStatusCode.TooManyRequests;

        if (!transient)
        {
            throw new NonTransientDownstreamException($"{operation} was rejected with {code} {status}.", status);
        }

        throw new HttpRequestException($"{operation} failed with {code} {status}.", inner: null, status);
    }
}
