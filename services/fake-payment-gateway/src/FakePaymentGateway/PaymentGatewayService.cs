using System.Collections.Concurrent;
using FakePaymentGateway.Contracts;
using Microsoft.Extensions.Options;

namespace FakePaymentGateway;

/// <summary>
/// Standing in for a real gateway (Stripe et al.), so its idempotency is in-memory rather
/// than backed by a database — this process IS the "external system," and restarting it
/// losing its idempotency memory is an acceptable, explicit tradeoff for a sample (see
/// docs/build-instructions.md: thin/stand-in services get no Infrastructure project).
/// </summary>
public class PaymentGatewayService(ILogger<PaymentGatewayService> logger, IOptions<PaymentGatewayOptions> options)
{
    private const decimal HardDeclineThreshold = 5000m;
    private const double RandomDeclineRate = 0.05;

    private readonly ConcurrentDictionary<string, ChargeResult> _chargesByIdempotencyKey = new();
    private readonly ConcurrentDictionary<Guid, ChargeResult> _chargesById = new();
    private readonly ConcurrentDictionary<string, RefundResult> _refundsByIdempotencyKey = new();

    public ChargeResult Charge(string idempotencyKey, ChargeRequest request)
    {
        if (_chargesByIdempotencyKey.TryGetValue(idempotencyKey, out var existing))
        {
            logger.LogInformation("Replaying existing charge {ChargeId} for Idempotency-Key {IdempotencyKey}.", existing.ChargeId, idempotencyKey);
            return existing;
        }

        var declineReason = DetermineDeclineReason(request.Amount);
        var maskedToken = CardTokenMasking.Mask(request.CardToken);
        var candidate = new ChargeResult(
            Guid.NewGuid(),
            request.OrderId,
            declineReason is null ? ChargeStatus.Approved : ChargeStatus.Declined,
            request.Amount,
            maskedToken,
            declineReason);

        // GetOrAdd resolves the race if two requests with the same brand-new key arrive
        // concurrently: whichever candidate lands first is the one every caller sees.
        var result = _chargesByIdempotencyKey.GetOrAdd(idempotencyKey, candidate);
        _chargesById.TryAdd(result.ChargeId, result);

        logger.LogInformation(
            "Charge {ChargeId} for order {OrderId}, card {MaskedCardToken}: {Status}{DeclineReason}.",
            result.ChargeId,
            result.OrderId,
            result.MaskedCardToken,
            result.Status,
            result.DeclineReason is null ? string.Empty : $" ({result.DeclineReason})");

        return result;
    }

    public RefundResult? Refund(Guid chargeId, string idempotencyKey, RefundRequest request)
    {
        if (_refundsByIdempotencyKey.TryGetValue(idempotencyKey, out var existingRefund))
        {
            logger.LogInformation("Replaying existing refund {RefundId} for Idempotency-Key {IdempotencyKey}.", existingRefund.RefundId, idempotencyKey);
            return existingRefund;
        }

        if (!_chargesById.TryGetValue(chargeId, out var charge))
        {
            return null;
        }

        var refundAmount = request.Amount ?? charge.Amount;
        var candidate = new RefundResult(Guid.NewGuid(), chargeId, refundAmount, ChargeStatus.Refunded);
        var result = _refundsByIdempotencyKey.GetOrAdd(idempotencyKey, candidate);

        _chargesById.TryUpdate(chargeId, charge with { Status = ChargeStatus.Refunded }, charge);

        logger.LogInformation("Refund {RefundId} for charge {ChargeId}: {Amount}.", result.RefundId, chargeId, result.Amount);

        return result;
    }

    public bool ChargeExists(Guid chargeId) => _chargesById.ContainsKey(chargeId);

    private string? DetermineDeclineReason(decimal amount)
    {
        if (amount > HardDeclineThreshold)
        {
            return $"Amount exceeds the gateway's {HardDeclineThreshold:C0} limit.";
        }

        if (options.Value.RandomDeclinesEnabled && Random.Shared.NextDouble() < RandomDeclineRate)
        {
            return "Card declined by issuer.";
        }

        return null;
    }
}
