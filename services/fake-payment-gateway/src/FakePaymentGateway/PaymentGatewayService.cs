using System.Collections.Concurrent;
using System.Globalization;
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
    /// <summary>The only currency this gateway charges in. Spelled out wherever an amount is
    /// shown, rather than using the "C" format: that takes its symbol from the process culture,
    /// and the containers' invariant culture renders it as "¤".</summary>
    public const string CurrencyCode = "USD";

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
            "Charge {ChargeId} for order {OrderId}, {Amount}, card {MaskedCardToken}: {Status}{DeclineReason}.",
            result.ChargeId,
            result.OrderId,
            FormatAmount(result.Amount),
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

        logger.LogInformation("Refund {RefundId} for charge {ChargeId}: {Amount}.", result.RefundId, chargeId, FormatAmount(result.Amount));

        return result;
    }

    public bool ChargeExists(Guid chargeId) => _chargesById.ContainsKey(chargeId);

    /// <summary>Every charge recorded for an order (approved, declined or refunded), with its
    /// current status. Empty when the order was never charged. Read-only: it never creates a
    /// charge. A linear scan, which is fine for an in-memory stand-in.</summary>
    public IReadOnlyList<ChargeResult> ChargesForOrder(Guid orderId) =>
        _chargesById.Values.Where(charge => charge.OrderId == orderId).ToList();

    /// <summary>Culture-invariant, two decimals, explicit currency code: "5000.00 USD".</summary>
    public static string FormatAmount(decimal amount) =>
        string.Create(CultureInfo.InvariantCulture, $"{amount:0.00} {CurrencyCode}");

    private string? DetermineDeclineReason(decimal amount)
    {
        if (amount > HardDeclineThreshold)
        {
            return $"Amount {FormatAmount(amount)} exceeds the gateway's {FormatAmount(HardDeclineThreshold)} limit.";
        }

        if (options.Value.RandomDeclinesEnabled && Random.Shared.NextDouble() < RandomDeclineRate)
        {
            return "Card declined by issuer.";
        }

        return null;
    }
}
