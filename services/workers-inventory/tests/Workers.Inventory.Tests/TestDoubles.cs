using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;

namespace Workers.Inventory.Tests;

/// <summary>A recorded outbound request (body captured eagerly, since the request is disposed).</summary>
public sealed record RecordedRequest(HttpMethod Method, string Path, string? ApiKey, string Body);

/// <summary>
/// Primary HttpMessageHandler standing in for Inventory.Api or Orders.Api. Each call is answered
/// by <see cref="Respond"/> (default: 200 with no body) and recorded, so tests can assert on
/// what the worker sent, including the X-Internal-Api-Key header on every attempt.
/// </summary>
public sealed class StubApiHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();

    public Func<RecordedRequest, int, CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
        (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));

    public IReadOnlyList<RecordedRequest> Requests => _requests.ToList();

    public static HttpResponseMessage Json<T>(HttpStatusCode status, T body) =>
        new(status) { Content = JsonContent.Create(body) };

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var recorded = new RecordedRequest(
            request.Method,
            request.RequestUri!.AbsolutePath,
            request.Headers.TryGetValues(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, out var values) ? values.Single() : null,
            request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
        _requests.Enqueue(recorded);
        return await Respond(recorded, _requests.Count, cancellationToken);
    }

    // The handler factory disposes handlers when their lifetime ends; the stub outlives that.
    protected override void Dispose(bool disposing)
    {
    }
}

public sealed record LogEntry(LogLevel Level, EventId EventId, string Message, Exception? Exception);

/// <summary>Captures log entries so tests can assert on alertable events like MessageDeadLettered.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();

    public IReadOnlyList<LogEntry> Entries => _entries.ToList();

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(_entries);

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(ConcurrentQueue<LogEntry> entries) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            entries.Enqueue(new LogEntry(logLevel, eventId, formatter(state, exception), exception));
    }
}

/// <summary>
/// Test-only consumer filter: lets the consumer run to completion (including any
/// context.Send), then throws, simulating a failure after the send but before the delivery is
/// acknowledged. Registered innermost on the consumer pipe, inside the in-memory outbox.
/// </summary>
public sealed class ThrowAfterConsumeFilter<TConsumer> : MassTransit.IFilter<MassTransit.ConsumerConsumeContext<TConsumer>>
    where TConsumer : class
{
    private int _consumerCompletions;

    public int ConsumerCompletions => Volatile.Read(ref _consumerCompletions);

    public async Task Send(MassTransit.ConsumerConsumeContext<TConsumer> context, MassTransit.IPipe<MassTransit.ConsumerConsumeContext<TConsumer>> next)
    {
        await next.Send(context);
        Interlocked.Increment(ref _consumerCompletions);
        throw new InvalidOperationException("Simulated failure after the consumer completed.");
    }

    public void Probe(MassTransit.ProbeContext context) => context.CreateScope("throwAfterConsume");
}
