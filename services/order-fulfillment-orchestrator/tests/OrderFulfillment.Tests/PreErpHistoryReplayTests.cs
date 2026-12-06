using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.DurableTask.Protobuf;
using Microsoft.DurableTask.Worker.Grpc;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>
/// Milestone 7b is the first change to the saga's shape since Milestone 4b, so it is proven
/// replay-safe for in-flight instances (docs/adr/0030): a real history, recorded from the pre-7b
/// saga against the compose stack (Fixtures/pre-7b-completed-history.json, from the Durable
/// status endpoint with showHistory), is replayed against the new code by the Durable worker's
/// own replay engine (<see cref="GrpcOrchestrationRunner"/>, what the isolated Functions worker
/// runs), not by the test fake.
/// <para>
/// The instance is cut where the old code finished: its last activity, the Completed status
/// update, is scheduled but its result is the new event. The old code would complete the
/// orchestration there; the new code must replay the whole history without a non-determinism
/// failure and then schedule SendSubmitOrderToErp, and complete Completed once that returns.
/// </para>
/// <para>
/// The status endpoint lists only completions, timers and raised events, so the scheduling
/// events (TaskScheduled, OrchestratorStarted) are rebuilt the way the runtime writes them: each
/// task is scheduled at the end of the episode before its completion, and sequence numbers are
/// handed out in order, as the saga awaits every activity and timer one at a time.
/// </para>
/// </summary>
public sealed class PreErpHistoryReplayTests
{
    private static readonly string FixturePath = Path.Combine(AppContext.BaseDirectory, "Fixtures", "pre-7b-completed-history.json");

    [Fact]
    public void AnInstanceStartedBefore7b_ReplaysUnchanged_AndThenSubmitsToTheErp()
    {
        var history = RecordedHistory.Load(FixturePath);

        // Episode 1: the Completed status update's result arrives at the new code.
        var first = Run(history.InstanceId, history.PastEvents, history.CompletedStatusResult);

        var scheduled = Assert.Single(first.Actions);
        Assert.Equal(OrchestratorAction.OrchestratorActionTypeOneofCase.ScheduleTask, scheduled.OrchestratorActionTypeCase);
        Assert.Equal(FulfillmentActivities.SendSubmitOrderToErp, scheduled.ScheduleTask.Name);
        Assert.Equal(history.NextSequenceNumber, scheduled.Id);

        // Its input comes from a pre-7b FulfillmentInput: no order date and no unit prices, so
        // the saga's start stands in for the order date and the lines carry no price.
        // The shim serializes an activity input as a one-element parameter array.
        var submission = Assert.Single(JsonSerializer.Deserialize<ErpSubmission[]>(scheduled.ScheduleTask.Input)!);
        Assert.Equal(history.OrderId, submission.OrderId);
        Assert.Equal("replay-fixture-customer", submission.CustomerId);
        Assert.Equal("Replay Fixture", submission.CustomerName);
        Assert.Equal(24.00m, submission.TotalAmount);
        Assert.Equal(history.StartedAt, submission.OrderedAtUtc);
        Assert.Equal(history.CompletedStatusAt, submission.CompletedAtUtc);
        var line = Assert.Single(submission.Lines);
        Assert.Equal(2, line.Quantity);
        Assert.Null(line.UnitPrice);
        Assert.DoesNotContain("Fixture Lane", scheduled.ScheduleTask.Input);

        // Episode 2: the send returns, and the orchestration completes as it did before 7b.
        var pastEvents = history.PastEvents
            .Concat(history.CompletedStatusResult)
            .Append(Scheduled(scheduled.Id, scheduled.ScheduleTask.Name, history.CompletedStatusAt))
            .ToList();
        var second = Run(history.InstanceId, pastEvents, Completion(scheduled.Id, result: null, history.CompletedStatusAt.AddMilliseconds(50)));

        var completion = Assert.Single(second.Actions);
        Assert.Equal(OrchestrationStatus.Completed, completion.CompleteOrchestration.OrchestrationStatus);
        var outcome = JsonSerializer.Deserialize<FulfillmentOutcome>(completion.CompleteOrchestration.Result)!;
        Assert.Equal("Completed", outcome.Status);
        Assert.Equal(history.TrackingNumber, outcome.TrackingNumber);
    }

    /// <summary>A control for the test above: the same machinery fails a history that doesn't
    /// match the code (an extra activity the code never calls), so the passing replay means
    /// something.</summary>
    [Fact]
    public void TheReplayEngine_RejectsAHistoryTheCodeDoesNotMatch()
    {
        var history = RecordedHistory.Load(FixturePath);
        var tampered = history.PastEvents.ToList();
        var firstScheduled = tampered.FindIndex(e => e.EventTypeCase == HistoryEvent.EventTypeOneofCase.TaskScheduled);
        tampered[firstScheduled] = Scheduled(tampered[firstScheduled].EventId, "SomeOtherActivity", history.StartedAt);

        var response = Run(history.InstanceId, tampered, history.CompletedStatusResult);

        var completion = Assert.Single(response.Actions, a => a.OrchestratorActionTypeCase == OrchestratorAction.OrchestratorActionTypeOneofCase.CompleteOrchestration);
        Assert.Equal(OrchestrationStatus.Failed, completion.CompleteOrchestration.OrchestrationStatus);
        Assert.Contains("NonDeterministic", completion.CompleteOrchestration.FailureDetails.ErrorType, StringComparison.OrdinalIgnoreCase);
    }

    private static OrchestratorResponse Run(string instanceId, IEnumerable<HistoryEvent> pastEvents, IEnumerable<HistoryEvent> newEvents)
    {
        var request = new OrchestratorRequest { InstanceId = instanceId };
        request.PastEvents.AddRange(pastEvents);
        request.NewEvents.AddRange(newEvents);

        var encoded = GrpcOrchestrationRunner.LoadAndRun<FulfillmentInput, FulfillmentOutcome>(
            Convert.ToBase64String(request.ToByteArray()),
            async (context, _) => await OrderFulfillmentSaga.Run(context),
            services: null);
        return OrchestratorResponse.Parser.ParseFrom(Convert.FromBase64String(encoded));
    }

    private static HistoryEvent Scheduled(int id, string name, DateTimeOffset at) => new()
    {
        EventId = id,
        Timestamp = Timestamp.FromDateTimeOffset(at),
        TaskScheduled = new TaskScheduledEvent { Name = name },
    };

    private static HistoryEvent[] Completion(int id, string? result, DateTimeOffset at) =>
    [
        new() { EventId = -1, Timestamp = Timestamp.FromDateTimeOffset(at), OrchestratorStarted = new OrchestratorStartedEvent() },
        new()
        {
            EventId = -1,
            Timestamp = Timestamp.FromDateTimeOffset(at),
            TaskCompleted = result is null
                ? new TaskCompletedEvent { TaskScheduledId = id }
                : new TaskCompletedEvent { TaskScheduledId = id, Result = result },
        },
    ];

    /// <summary>The fixture turned into the runtime's full history, cut before the result of the
    /// last activity (the Completed status update).</summary>
    private sealed record RecordedHistory(
        string InstanceId,
        Guid OrderId,
        string TrackingNumber,
        DateTimeOffset StartedAt,
        DateTimeOffset CompletedStatusAt,
        IReadOnlyList<HistoryEvent> PastEvents,
        IReadOnlyList<HistoryEvent> CompletedStatusResult,
        int NextSequenceNumber)
    {
        public static RecordedHistory Load(string path)
        {
            using var document = JsonDocument.Parse(File.ReadAllText(path));
            var root = document.RootElement;
            var instanceId = root.GetProperty("instanceId").GetString()!;
            var events = root.GetProperty("historyEvents").EnumerateArray().ToList();

            var built = new List<HistoryEvent>();
            var sequence = 0;
            DateTimeOffset startedAt = default;
            string? trackingNumber = null;

            foreach (var recorded in events)
            {
                var type = recorded.GetProperty("EventType").GetString();
                var at = recorded.GetProperty("Timestamp").GetDateTimeOffset();
                var stamp = Timestamp.FromDateTimeOffset(at);
                switch (type)
                {
                    case "ExecutionStarted":
                        startedAt = at;
                        built.Add(new HistoryEvent { EventId = -1, Timestamp = stamp, OrchestratorStarted = new OrchestratorStartedEvent() });
                        built.Add(new HistoryEvent
                        {
                            EventId = -1,
                            Timestamp = stamp,
                            ExecutionStarted = new ExecutionStartedEvent
                            {
                                Name = recorded.GetProperty("FunctionName").GetString(),
                                Input = recorded.GetProperty("Input").GetString(),
                                OrchestrationInstance = new OrchestrationInstance { InstanceId = instanceId },
                            },
                        });
                        break;
                    case "TaskCompleted":
                        // Scheduled at the end of the previous episode; completed in a new one.
                        var id = sequence++;
                        built.Add(new HistoryEvent { EventId = id, Timestamp = stamp, TaskScheduled = new TaskScheduledEvent { Name = recorded.GetProperty("FunctionName").GetString() } });
                        built.Add(new HistoryEvent { EventId = -1, Timestamp = stamp, OrchestratorStarted = new OrchestratorStartedEvent() });
                        var completed = new TaskCompletedEvent { TaskScheduledId = id };
                        var result = recorded.GetProperty("Result");
                        if (result.ValueKind != JsonValueKind.Null)
                        {
                            completed.Result = result.GetRawText();
                        }

                        built.Add(new HistoryEvent { EventId = -1, Timestamp = stamp, TaskCompleted = completed });
                        break;
                    case "TimerCreated":
                        built.Add(new HistoryEvent
                        {
                            EventId = sequence++,
                            Timestamp = stamp,
                            TimerCreated = new TimerCreatedEvent { FireAt = Timestamp.FromDateTimeOffset(recorded.GetProperty("FireAt").GetDateTimeOffset()) },
                        });
                        break;
                    case "EventRaised":
                        built.Add(new HistoryEvent { EventId = -1, Timestamp = stamp, OrchestratorStarted = new OrchestratorStartedEvent() });
                        built.Add(new HistoryEvent
                        {
                            EventId = -1,
                            Timestamp = stamp,
                            EventRaised = new EventRaisedEvent { Name = recorded.GetProperty("Name").GetString(), Input = recorded.GetProperty("Input").GetString() },
                        });
                        break;
                    case "ExecutionCompleted":
                        trackingNumber = recorded.GetProperty("Result").GetProperty("TrackingNumber").GetString();
                        break;
                    default:
                        throw new InvalidOperationException($"Unexpected event {type} in the fixture.");
                }
            }

            // The last two built events are the Completed status update's OrchestratorStarted and
            // TaskCompleted: they become the new events, everything before them is the past.
            var lastCompletion = built.FindLastIndex(e => e.EventTypeCase == HistoryEvent.EventTypeOneofCase.TaskCompleted);
            var lastScheduled = built.FindLastIndex(e => e.EventTypeCase == HistoryEvent.EventTypeOneofCase.TaskScheduled);
            if (built[lastScheduled].TaskScheduled.Name != FulfillmentActivities.UpdateOrderStatus)
            {
                throw new InvalidOperationException("The fixture should end with the Completed status update.");
            }

            return new RecordedHistory(
                instanceId,
                Guid.Parse(instanceId),
                trackingNumber ?? throw new InvalidOperationException("The fixture has no ExecutionCompleted."),
                startedAt,
                built[lastCompletion].Timestamp.ToDateTimeOffset(),
                built.GetRange(0, lastCompletion - 1),
                built.GetRange(lastCompletion - 1, 2),
                sequence);
        }
    }
}
