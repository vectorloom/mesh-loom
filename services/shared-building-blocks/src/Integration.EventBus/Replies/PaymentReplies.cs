namespace Integration.EventBus.Replies;

/// <summary>Answers <see cref="Commands.ChargePayment"/>: the gateway approved the charge.</summary>
public sealed record PaymentCharged(Guid OrderId, Guid CommandId, Guid ChargeId) : IFulfillmentReply;

/// <summary>Answers <see cref="Commands.ChargePayment"/>: the gateway declined it.
/// <paramref name="Reason"/> is the gateway's decline reason.</summary>
public sealed record PaymentDeclined(Guid OrderId, Guid CommandId, string Reason) : IFulfillmentReply;

/// <summary>
/// Answers <see cref="Commands.RefundPayment"/>. Always a success: <see cref="RefundedChargeIds"/>
/// lists every charge for the order that is now refunded (including ones refunded earlier), and is
/// empty when nothing was ever charged.
/// </summary>
public sealed record PaymentRefunded(Guid OrderId, Guid CommandId, IReadOnlyList<Guid> RefundedChargeIds) : IFulfillmentReply;
