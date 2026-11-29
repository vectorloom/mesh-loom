namespace Orders.Infrastructure.Idempotency;

/// <summary>
/// Milestone 6b: one Idempotency-Key a partner client sent with POST /v1/orders, and the response
/// it got. Written in the same SaveChangesAsync as the order and both outbox rows, so a key
/// exists exactly when its order does. The primary key is (ClientId, Key): keys are per client,
/// and the constraint is what picks one winner when duplicates race.
/// </summary>
public class IdempotencyRecord
{
    /// <summary>The longest key accepted (also the column size).</summary>
    public const int MaxKeyLength = 64;

    /// <summary>The calling partner client (its token's client_id).</summary>
    public required string ClientId { get; set; }

    /// <summary>The Idempotency-Key header's value, as sent.</summary>
    public required string Key { get; set; }

    /// <summary>SHA-256 (hex) of the canonical request body: the same key with a different body
    /// is refused rather than replayed.</summary>
    public required string RequestHash { get; set; }

    public Guid OrderId { get; set; }

    /// <summary>The status of the stored response (201: only placed orders are stored).</summary>
    public int ResponseStatusCode { get; set; }

    /// <summary>The response body exactly as first sent (an OrderResponse), replayed as is.</summary>
    public required string ResponseBody { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    /// <summary>After this the key is forgotten: a lookup ignores the record, a new request with
    /// the key replaces it, and IdempotencyKeyCleanupService deletes it.</summary>
    public DateTimeOffset ExpiresAtUtc { get; set; }
}
