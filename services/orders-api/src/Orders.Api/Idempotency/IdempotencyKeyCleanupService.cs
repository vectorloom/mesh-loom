using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Orders.Infrastructure;

namespace Orders.Api.Idempotency;

/// <summary>
/// Milestone 6b: deletes expired Idempotency-Key records every
/// <see cref="IdempotencyOptions.CleanupInterval"/>. Correctness doesn't depend on it: a lookup
/// already ignores an expired record and a new request with that key deletes it first. This only
/// keeps the table from growing with keys nobody sends again.
/// </summary>
public sealed class IdempotencyKeyCleanupService(
    IServiceScopeFactory scopes,
    IOptions<IdempotencyOptions> options,
    TimeProvider time,
    ILogger<IdempotencyKeyCleanupService> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(options.Value.CleanupInterval, time);
        do
        {
            try
            {
                using var scope = scopes.CreateScope();
                var deleted = await DeleteExpiredAsync(scope.ServiceProvider.GetRequiredService<OrdersDbContext>(), time.GetUtcNow(), stoppingToken);
                if (deleted > 0)
                {
                    logger.LogInformation("Deleted {Count} expired idempotency key(s).", deleted);
                }
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                // The next tick tries again; nothing depends on a sweep succeeding.
                logger.LogWarning(exception, "Deleting expired idempotency keys failed.");
            }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>Deletes every record that expired at or before <paramref name="now"/>.</summary>
    public static Task<int> DeleteExpiredAsync(OrdersDbContext db, DateTimeOffset now, CancellationToken cancellationToken) =>
        db.IdempotencyKeys.Where(k => k.ExpiresAtUtc <= now).ExecuteDeleteAsync(cancellationToken);
}
