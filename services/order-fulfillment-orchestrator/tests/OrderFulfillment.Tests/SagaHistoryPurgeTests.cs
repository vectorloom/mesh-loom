using Microsoft.DurableTask.Client;
using OrderFulfillment.Orchestrator;
using OrderFulfillment.Orchestrator.Saga;

namespace OrderFulfillment.Tests;

/// <summary>The purge filter (Milestone 4b): only finished instances, only older than the
/// retention.</summary>
public sealed class SagaHistoryPurgeTests
{
    private static readonly DateTimeOffset Now = new(2026, 10, 10, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Filter_TakesFinishedInstancesCreatedBeforeNowMinusTheRetention()
    {
        var filter = SagaHistoryPurge.FilterFor(Now, TimeSpan.FromDays(7));

        Assert.Equal(Now.AddDays(-7), filter.CreatedTo);
        Assert.Equal(DateTimeOffset.UnixEpoch, filter.CreatedFrom);
    }

    [Fact]
    public void Filter_NeverTakesARunningPendingOrSuspendedInstance()
    {
        var statuses = SagaHistoryPurge.FilterFor(Now, TimeSpan.FromDays(7)).Statuses!.ToList();

        Assert.Equal(
            [OrchestrationRuntimeStatus.Completed, OrchestrationRuntimeStatus.Failed, OrchestrationRuntimeStatus.Terminated],
            statuses);
        Assert.DoesNotContain(OrchestrationRuntimeStatus.Running, statuses);
        Assert.DoesNotContain(OrchestrationRuntimeStatus.Pending, statuses);
        Assert.DoesNotContain(OrchestrationRuntimeStatus.Suspended, statuses);
    }

    [Fact]
    public void Retention_DefaultsToSevenDays()
    {
        Assert.Equal(TimeSpan.FromDays(7), new FulfillmentOptions().HistoryRetention);
    }
}
