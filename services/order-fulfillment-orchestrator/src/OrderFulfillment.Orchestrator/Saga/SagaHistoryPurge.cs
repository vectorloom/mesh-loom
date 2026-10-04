using Microsoft.Azure.Functions.Worker;
using Microsoft.DurableTask.Client;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// Purges the history of finished saga instances (Milestone 4b). A finished instance's history
/// still holds the shipping name and address (and, for instances started before Milestone 4b, the
/// payment token), so it is kept only as long as it is useful for inspection:
/// <see cref="FulfillmentOptions.HistoryRetention"/>, 7 days by default. Runs hourly.
/// </summary>
public sealed class SagaHistoryPurge(IOptions<FulfillmentOptions> options, TimeProvider timeProvider, ILogger<SagaHistoryPurge> logger)
{
    public const string FunctionName = "PurgeSagaHistory";

    /// <summary>Completed, failed and terminated instances only: a running or suspended saga is
    /// never purged, whatever its age.</summary>
    public static readonly IReadOnlyList<OrchestrationRuntimeStatus> PurgeableStatuses =
        [OrchestrationRuntimeStatus.Completed, OrchestrationRuntimeStatus.Failed, OrchestrationRuntimeStatus.Terminated];

    /// <summary>
    /// Instances created before <paramref name="now"/> minus <paramref name="retention"/>, in a
    /// purgeable status. CreatedFrom is the Unix epoch rather than null, because the Azure Storage
    /// backend needs a lower bound for its table query.
    /// </summary>
    public static PurgeInstancesFilter FilterFor(DateTimeOffset now, TimeSpan retention) =>
        new(CreatedFrom: DateTimeOffset.UnixEpoch, CreatedTo: now - retention, Statuses: PurgeableStatuses);

    [Function(FunctionName)]
    public async Task Run(
        [TimerTrigger("0 0 * * * *")] TimerInfo timer,
        [DurableClient] DurableTaskClient client,
        CancellationToken cancellationToken)
    {
        var retention = options.Value.HistoryRetention;
        var filter = FilterFor(timeProvider.GetUtcNow(), retention);
        var result = await client.PurgeAllInstancesAsync(filter, cancellationToken);
        logger.LogInformation(
            SagaLogEvents.SagaHistoryPurged,
            "SagaHistoryPurged: purged {PurgedInstanceCount} finished saga instance(s) created before {CreatedTo:O} (retention {Retention}).",
            result.PurgedInstanceCount,
            filter.CreatedTo,
            retention);
    }
}
