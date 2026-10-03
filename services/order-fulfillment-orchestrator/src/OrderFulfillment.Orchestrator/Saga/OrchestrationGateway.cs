using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// The three Durable client operations the starter and the reply relay use, behind a seam so
/// their decisions can be unit-tested without a task hub.
/// </summary>
public interface IOrchestrationGateway
{
    /// <summary>The instance's runtime status, or null if no instance has that id.</summary>
    Task<OrchestrationRuntimeStatus?> GetStatusAsync(string instanceId, CancellationToken cancellationToken);

    Task ScheduleAsync(string orchestratorName, string instanceId, object input, CancellationToken cancellationToken);

    Task RaiseEventAsync(string instanceId, string eventName, object payload, CancellationToken cancellationToken);
}

public sealed class DurableClientGateway(DurableTaskClient client) : IOrchestrationGateway
{
    public async Task<OrchestrationRuntimeStatus?> GetStatusAsync(string instanceId, CancellationToken cancellationToken) =>
        (await client.GetInstanceAsync(instanceId, getInputsAndOutputs: false, cancellationToken))?.RuntimeStatus;

    public Task ScheduleAsync(string orchestratorName, string instanceId, object input, CancellationToken cancellationToken) =>
        client.ScheduleNewOrchestrationInstanceAsync(orchestratorName, input, new StartOrchestrationOptions(InstanceId: instanceId), cancellationToken);

    public Task RaiseEventAsync(string instanceId, string eventName, object payload, CancellationToken cancellationToken) =>
        client.RaiseEventAsync(instanceId, eventName, payload, cancellationToken);
}
