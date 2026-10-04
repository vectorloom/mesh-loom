using Integration.EventBus.Replies;

namespace OrderFulfillment.Orchestrator.Saga;

/// <summary>
/// The external events the saga waits for, one name per step. The reply relay maps each worker
/// reply (<see cref="IFulfillmentReply"/>) to one of these and raises it on the instance whose id
/// is the reply's OrderId (<see cref="ToEvent"/>).
/// </summary>
public static class SagaEvents
{
    public const string InventoryResult = nameof(InventoryResult);
    public const string PaymentResult = nameof(PaymentResult);
    public const string ShipmentResult = nameof(ShipmentResult);
    public const string ReleaseResult = nameof(ReleaseResult);
    public const string RefundResult = nameof(RefundResult);
    public const string CancelResult = nameof(CancelResult);

    /// <summary>The event name and payload for a reply.</summary>
    public static (string Name, object Payload) ToEvent(IFulfillmentReply reply) => reply switch
    {
        InventoryReserved r => (InventoryResult, new InventoryResult(r.CommandId, true, r.ReservationId, null)),
        InventoryReservationFailed r => (InventoryResult, new InventoryResult(r.CommandId, false, null, r.Reason)),
        PaymentCharged r => (PaymentResult, new PaymentResult(r.CommandId, true, r.ChargeId, null)),
        PaymentDeclined r => (PaymentResult, new PaymentResult(r.CommandId, false, null, r.Reason)),
        ShipmentArranged r => (ShipmentResult, new ShipmentResult(r.CommandId, true, r.ShipmentId, r.TrackingNumber, r.EstimatedDeliveryDate, null)),
        ShipmentFailed r => (ShipmentResult, new ShipmentResult(r.CommandId, false, null, null, null, r.Reason)),
        InventoryReleased r => (ReleaseResult, new ReleaseResult(r.CommandId, r.ReservationId, r.StockReturned)),
        PaymentRefunded r => (RefundResult, new RefundResult(r.CommandId, r.RefundedChargeIds)),
        ShipmentCancelled r => (CancelResult, new CancelShipmentResult(r.CommandId, r.ShipmentId, r.CarrierCancelled)),
        _ => throw new ArgumentException($"No saga event for reply type {reply.GetType().Name}.", nameof(reply)),
    };
}

public sealed record InventoryResult(Guid CommandId, bool Reserved, Guid? ReservationId, string? Reason);

public sealed record PaymentResult(Guid CommandId, bool Charged, Guid? ChargeId, string? Reason);

public sealed record ShipmentResult(
    Guid CommandId,
    bool Arranged,
    Guid? ShipmentId,
    string? TrackingNumber,
    DateOnly? EstimatedDeliveryDate,
    string? Reason);

public sealed record ReleaseResult(Guid CommandId, Guid? ReservationId, bool StockReturned);

public sealed record RefundResult(Guid CommandId, IReadOnlyList<Guid> RefundedChargeIds);

public sealed record CancelShipmentResult(Guid CommandId, Guid? ShipmentId, bool CarrierCancelled);
