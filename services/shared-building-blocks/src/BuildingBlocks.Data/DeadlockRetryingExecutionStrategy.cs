using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace BuildingBlocks.Data;

/// <summary>
/// Milestone 7c (ADR 0031): EF Core's SQL Server retrying strategy, narrowed to <b>deadlocks
/// only</b> (error 1205, anywhere in the exception's inner exceptions).
/// <para>
/// A deadlock victim is safe to run again: SQL Server rolled the victim's whole transaction back
/// before reporting 1205, so nothing it wrote was committed, and the outcome is known.
/// </para>
/// <para>
/// <b>Connection errors, timeouts and Azure SQL's transient errors are deliberately NOT retried</b>,
/// although EF Core's <c>EnableRetryOnFailure</c> would retry them. When a connection drops or a
/// command times out during a write, the client can't tell whether the transaction committed: the
/// commit may have reached the server and only its acknowledgement been lost. Running the write
/// again would then repeat a committed write. For <c>POST /v1/orders</c> without an Idempotency-Key
/// that is a duplicate order (nothing else in the database can tell the two apart); for the
/// workers' calls it is a second attempt the OrderId keys would absorb, but the order case alone
/// rules it out. Those failures surface as errors instead, and the caller decides: a partner retries
/// with its Idempotency-Key, a worker's message is redelivered, and each endpoint's idempotency
/// replays what was committed.
/// </para>
/// <para>
/// The cost: EF Core refuses a user-initiated transaction (<c>BeginTransaction</c>) under any
/// retrying strategy, so code that opens one must run it inside
/// <c>db.Database.CreateExecutionStrategy().ExecuteAsync(...)</c>, which retries the whole unit.
/// The app opens none; MassTransit's bus outbox delivery service already does this, and the tests
/// that open one do it too.
/// </para>
/// </summary>
public sealed class DeadlockRetryingExecutionStrategy(
    ExecutionStrategyDependencies dependencies,
    DeadlockRetryOptions options)
    : SqlServerRetryingExecutionStrategy(dependencies, options.MaxRetryCount, options.MaxRetryDelay, errorNumbersToAdd: null)
{
    /// <summary>SQL Server's "Transaction was deadlocked ... and has been chosen as the deadlock
    /// victim".</summary>
    public const int DeadlockErrorNumber = 1205;

    /// <summary>True only for a deadlock victim: a <see cref="SqlException"/> with an error numbered
    /// 1205, the exception itself or any inner exception (EF Core wraps it in a
    /// <see cref="DbUpdateException"/> during SaveChanges). Nothing else: not a duplicate key
    /// (2627/2601), not a timeout, not a connection error.</summary>
    public static bool IsDeadlock(Exception? exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is SqlException sql && (sql.Number == DeadlockErrorNumber || HasDeadlockError(sql)))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Replaces the base class's transient-error list (which includes connection errors
    /// and timeouts) entirely: see the class remarks.</summary>
    protected override bool ShouldRetryOn(Exception exception) => IsDeadlock(exception);

    private static bool HasDeadlockError(SqlException exception)
    {
        foreach (SqlError error in exception.Errors)
        {
            if (error.Number == DeadlockErrorNumber)
            {
                return true;
            }
        }

        return false;
    }
}
