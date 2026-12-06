using MeshLoom.Testing.Workers;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Entities;
using Microsoft.Extensions.Logging;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>
/// A scripted <see cref="TaskOrchestrationContext"/> for running the saga as plain code: activity
/// calls are recorded and answered by <see cref="ActivityResult"/>, and each external event is
/// either scripted (<see cref="Reply"/>) or times out at once. Everything the saga does is
/// appended to <see cref="Journal"/> in order ("activity:SendReserveInventory",
/// "wait:InventoryResult", "status:InventoryReserved", ...), so tests can assert the sequence.
/// </summary>
public sealed class FakeOrchestrationContext(FulfillmentInput input) : TaskOrchestrationContext
{
    private readonly Dictionary<string, object> _replies = [];
    private readonly CapturingLoggerProvider _logs = new();
    private ILoggerFactory? _loggerFactory;

    public FakeOrchestrationContext(FulfillmentInput input, CapturingLoggerProvider logs)
        : this(input)
    {
        _logs = logs;
    }

    public List<string> Journal { get; } = [];

    public List<(string Name, object? Input)> ActivityCalls { get; } = [];

    /// <summary>The options (retry policy) of each activity's most recent call, by name.</summary>
    public Dictionary<string, TaskOptions?> ActivityOptions { get; } = [];

    public List<object?> CustomStatuses { get; } = [];

    public IReadOnlyList<LogEntry> Logs => _logs.Entries;

    /// <summary>The value an activity returns; throw a <see cref="TaskFailedException"/> from it to
    /// simulate an activity that failed after its retries. Defaults: status updates apply, sends
    /// succeed.</summary>
    public Func<string, object?, object?> ActivityResult { get; set; } = (name, _) =>
        name == FulfillmentActivities.UpdateOrderStatus ? true : null;

    public override TaskName Name => OrderFulfillmentSaga.Name;

    public override string InstanceId => input.OrderId.ToString();

    public override ParentOrchestrationInstance? Parent => null;

    public override DateTime CurrentUtcDateTime => new(2026, 10, 3, 12, 0, 0, DateTimeKind.Utc);

    public override bool IsReplaying => false;

    public override TaskOrchestrationEntityFeature Entities => throw new NotSupportedException();

    protected override ILoggerFactory LoggerFactory => _loggerFactory ??= Microsoft.Extensions.Logging.LoggerFactory.Create(builder =>
        builder.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));

    public void Reply(string eventName, object payload) => _replies[eventName] = payload;

    public IEnumerable<string> StatusUpdates => ActivityCalls
        .Where(call => call.Name == FulfillmentActivities.UpdateOrderStatus)
        .Select(call => ((OrderStatusChange)call.Input!).Status);

    public override Task<TResult> CallActivityAsync<TResult>(TaskName name, object? input = null, TaskOptions? options = null)
    {
        ActivityCalls.Add((name.Name, input));
        ActivityOptions[name.Name] = options;
        Journal.Add(name.Name == FulfillmentActivities.UpdateOrderStatus
            ? $"status:{((OrderStatusChange)input!).Status}"
            : $"activity:{name.Name}");
        try
        {
            return Task.FromResult((TResult)ActivityResult(name.Name, input)!);
        }
        catch (Exception ex)
        {
            return Task.FromException<TResult>(ex);
        }
    }

    /// <summary>
    /// The SDK's WaitForExternalEvent(name, timeout) races this against
    /// <see cref="CreateTimer(DateTime, CancellationToken)"/>. A scripted reply is already
    /// complete, so it wins; an unscripted one never completes, so the timer wins and the SDK
    /// cancels this wait, which surfaces to the saga as the TaskCanceledException Durable
    /// Functions throws on a timeout.
    /// </summary>
    public override Task<T> WaitForExternalEvent<T>(string eventName, CancellationToken cancellationToken = default)
    {
        Journal.Add($"wait:{eventName}");
        if (_replies.TryGetValue(eventName, out var reply))
        {
            return Task.FromResult((T)reply);
        }

        var never = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        cancellationToken.Register(() => never.TrySetCanceled(cancellationToken));
        return never.Task;
    }

    /// <summary>Fires after a few real milliseconds, whatever the duration, which it records.</summary>
    public override Task CreateTimer(DateTime fireAt, CancellationToken cancellationToken)
    {
        Timers.Add(fireAt - CurrentUtcDateTime);
        return Task.Delay(TimeSpan.FromMilliseconds(5), cancellationToken);
    }

    /// <summary>The duration of every timer the saga started, i.e. every timeout it waited
    /// with.</summary>
    public List<TimeSpan> Timers { get; } = [];

    public override T? GetInput<T>()
        where T : default => (T)(object)input;

    public override void SetCustomStatus(object? customStatus) => CustomStatuses.Add(customStatus);

    public override void SendEvent(string instanceId, string eventName, object payload) => throw new NotSupportedException();

    public override Task<TResult> CallSubOrchestratorAsync<TResult>(TaskName orchestratorName, object? input = null, TaskOptions? options = null) =>
        throw new NotSupportedException();

    public override void ContinueAsNew(object? newInput = null, bool preserveUnprocessedEvents = true) => throw new NotSupportedException();

    public override Guid NewGuid() => Guid.NewGuid();
}
