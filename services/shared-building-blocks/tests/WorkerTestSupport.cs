// Linked (<Compile Include=... Link=...>) into the worker test projects from Milestone 3d on, the
// same way TestImages.cs is shared: the test doubles every worker's harness tests need. A linked
// file rather than a test-helper project, which would be one more project in every worker
// solution for a few small classes. (Workers.Inventory.Tests predates it and keeps its own
// copies.)
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using MassTransit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace MeshLoom.Testing.Workers;

/// <summary>A recorded outbound request. The body and headers are captured eagerly, since the
/// request is disposed.</summary>
public sealed record RecordedRequest(
    HttpMethod Method,
    string Path,
    IReadOnlyDictionary<string, string> Headers,
    string Body)
{
    public string? ApiKey => Header(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName);

    public string? IdempotencyKey => Header("Idempotency-Key");

    public string? Header(string name) => Headers.TryGetValue(name, out var value) ? value : null;
}

/// <summary>
/// Primary HttpMessageHandler standing in for a downstream API. Each call is answered by
/// <see cref="Respond"/> (default: 200 with no body) and recorded, so tests can assert on what
/// the worker sent, including its headers on every attempt. The int argument is the 1-based
/// call number.
/// </summary>
public sealed class StubApiHandler : HttpMessageHandler
{
    private readonly ConcurrentQueue<RecordedRequest> _requests = new();
    private int _calls;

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
            request.Headers.ToDictionary(h => h.Key, h => string.Join(",", h.Value), StringComparer.OrdinalIgnoreCase),
            request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken));
        _requests.Enqueue(recorded);
        return await Respond(recorded, Interlocked.Increment(ref _calls), cancellationToken);
    }

    // The handler factory disposes handlers when their lifetime ends; the stub outlives that.
    protected override void Dispose(bool disposing)
    {
    }
}

/// <param name="Scopes">The logger scopes active when the entry was written, outermost first,
/// flattened to key/value pairs where the scope state is a dictionary.</param>
public sealed record LogEntry(
    string Category,
    LogLevel Level,
    EventId EventId,
    string Message,
    Exception? Exception,
    IReadOnlyList<IReadOnlyDictionary<string, object?>> Scopes)
{
    /// <summary>Everything this entry could put in a log sink: message, exception (with inner
    /// exceptions and stack trace) and scope values.</summary>
    public string AllText =>
        string.Join(
            "\n",
            new[] { Message, Exception?.ToString() }
                .Concat(Scopes.SelectMany(scope => scope.Select(kv => $"{kv.Key}={kv.Value}"))));

    public object? ScopeValue(string key) =>
        Scopes.Select(scope => scope.TryGetValue(key, out var value) ? value : null).LastOrDefault(value => value is not null);
}

/// <summary>Captures every log entry (all categories, Debug and up), with its active scopes, so
/// tests can assert on alertable events, log scopes, and what never appears in logs.</summary>
public sealed class CapturingLoggerProvider : ILoggerProvider, ISupportExternalScope
{
    private readonly ConcurrentQueue<LogEntry> _entries = new();
    private IExternalScopeProvider _scopes = new LoggerExternalScopeProvider();

    public IReadOnlyList<LogEntry> Entries => _entries.ToList();

    /// <summary>Waits for the message.dead_lettered alert, which ends the full cycle of retries and
    /// delayed redeliveries. The harness's InactivityTask alone isn't enough for that: on a CI
    /// runner it has completed between two redeliveries. Returns at the timeout too, so the
    /// caller's own assertions report what is missing.</summary>
    public async Task WaitForDeadLetterAsync()
    {
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < TimeSpan.FromSeconds(20)
            && !_entries.Any(e => e.EventId == BuildingBlocks.Messaging.Workers.MessagingLogEvents.MessageDeadLettered))
        {
            await Task.Delay(50);
        }

        // Long enough for a wrongly duplicated alert to show up.
        await Task.Delay(250);
    }

    public ILogger CreateLogger(string categoryName) => new CapturingLogger(categoryName, this);

    public void SetScopeProvider(IExternalScopeProvider scopeProvider) => _scopes = scopeProvider;

    public void Dispose()
    {
    }

    private sealed class CapturingLogger(string category, CapturingLoggerProvider provider) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => provider._scopes.Push(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            var scopes = new List<IReadOnlyDictionary<string, object?>>();
            provider._scopes.ForEachScope(
                (scope, list) => list.Add(scope is IEnumerable<KeyValuePair<string, object?>> pairs
                    ? pairs.ToDictionary(kv => kv.Key, kv => kv.Value)
                    : new Dictionary<string, object?> { ["Scope"] = scope?.ToString() }),
                scopes);
            provider._entries.Enqueue(new LogEntry(category, logLevel, eventId, formatter(state, exception), exception, scopes));
        }
    }
}

/// <summary>
/// Test-only consumer filter: lets the consumer run to completion (including any
/// context.Send), then throws, simulating a failure after the send but before the delivery is
/// acknowledged. Registered innermost on the consumer pipe, inside the in-memory outbox.
/// </summary>
public sealed class ThrowAfterConsumeFilter<TConsumer> : IFilter<ConsumerConsumeContext<TConsumer>>
    where TConsumer : class
{
    private int _consumerCompletions;

    public int ConsumerCompletions => Volatile.Read(ref _consumerCompletions);

    public async Task Send(ConsumerConsumeContext<TConsumer> context, IPipe<ConsumerConsumeContext<TConsumer>> next)
    {
        await next.Send(context);
        Interlocked.Increment(ref _consumerCompletions);
        throw new InvalidOperationException("Simulated failure after the consumer completed.");
    }

    public void Probe(ProbeContext context) => context.CreateScope("throwAfterConsume");
}

/// <summary>Configuration every worker test host shares: the shrunk resilience and redelivery
/// settings that keep failure tests fast.</summary>
public static class WorkerTestSettings
{
    public const string ApiKey = "worker-tests-internal-key";
    public static readonly TimeSpan AttemptTimeout = TimeSpan.FromMilliseconds(300);
    public const int HttpMaxRetryAttempts = 3;

    /// <summary>Delayed redelivery shrunk from 30 s/2 min/5 min to milliseconds, same count.</summary>
    public static readonly TimeSpan[] DelayedRedeliveryIntervals =
        [TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(100)];

    /// <summary>300 ms attempt timeout, 10 ms constant HTTP retry delay, and a circuit breaker
    /// whose minimum throughput is high enough that it never opens mid-test.</summary>
    public static Dictionary<string, string?> Configuration(IDictionary<string, string?> baseUrls)
    {
        var settings = new Dictionary<string, string?>(baseUrls)
        {
            ["InternalAuth:ApiKey"] = ApiKey,
            ["DownstreamHttp:Resilience:AttemptTimeout:Timeout"] = AttemptTimeout.ToString("c"),
            ["DownstreamHttp:Resilience:TotalRequestTimeout:Timeout"] = "00:00:10",
            ["DownstreamHttp:Resilience:Retry:MaxRetryAttempts"] = HttpMaxRetryAttempts.ToString(),
            ["DownstreamHttp:Resilience:Retry:BackoffType"] = "Constant",
            ["DownstreamHttp:Resilience:Retry:UseJitter"] = "false",
            ["DownstreamHttp:Resilience:Retry:Delay"] = "00:00:00.010",
            ["DownstreamHttp:Resilience:CircuitBreaker:SamplingDuration"] = "00:00:01",
            ["DownstreamHttp:Resilience:CircuitBreaker:MinimumThroughput"] = "1000",
        };

        for (var i = 0; i < DelayedRedeliveryIntervals.Length; i++)
        {
            settings[$"Worker:DelayedRedeliveryIntervals:{i}"] = DelayedRedeliveryIntervals[i].ToString("c");
        }

        return settings;
    }

    /// <summary>
    /// The innermost (primary) handler of the named client's real handler chain, as
    /// IHttpMessageHandlerFactory builds it: walks past the resilience and key handlers.
    /// </summary>
    public static HttpMessageHandler PrimaryHandler(IServiceProvider services, string clientName)
    {
        HttpMessageHandler handler = services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(clientName);
        while (handler is DelegatingHandler delegating)
        {
            handler = delegating.InnerHandler!;
        }

        return handler;
    }

    /// <summary>Walks up from the test output folder to the repo root (where build-all.sh is).</summary>
    public static string RepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root (build-all.sh) not found.");
    }
}
