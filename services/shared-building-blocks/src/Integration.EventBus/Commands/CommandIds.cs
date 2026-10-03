using System.Security.Cryptography;
using System.Text;

namespace Integration.EventBus.Commands;

/// <summary>
/// Deterministic CommandIds: the same command type for the same order always gets the same id, so
/// every re-sent copy (a retried saga activity, a redelivered worker message) carries the id of
/// the first and a consumer can recognize the duplicate. MD5 of "&lt;TypeName&gt;:&lt;OrderId:N&gt;",
/// the scheme Milestone 3's workers used for ChargePayment and ArrangeShipment, so those ids are
/// unchanged.
/// </summary>
public static class CommandIds
{
    public static Guid For<TCommand>(Guid orderId)
        where TCommand : IIntegrationCommand =>
        new(MD5.HashData(Encoding.UTF8.GetBytes($"{typeof(TCommand).Name}:{orderId:N}")));
}
