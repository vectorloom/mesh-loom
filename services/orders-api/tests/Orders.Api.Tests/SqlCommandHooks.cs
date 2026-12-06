using System.Collections.Concurrent;
using System.Data.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Orders.Api.Tests;

/// <summary>
/// Milestone 7c: a test-only EF Core command interceptor on the host's OrdersDbContext (registered
/// by <see cref="OrdersApiFixture"/>). Inert unless a test arms it:
/// <list type="bullet">
/// <item><see cref="BeforeNextCommand"/> runs a hook once, just before the next command whose text
/// matches, on that command's own connection and transaction (to put the app's real transaction
/// into a deadlock).</item>
/// <item><see cref="Failures"/> records every command that failed with a SQL Server error, so a test
/// can count how often a statement was attempted.</item>
/// </list>
/// </summary>
public sealed class SqlCommandHooks : DbCommandInterceptor
{
    private Armed? _next;

    public ConcurrentQueue<(int Number, string CommandText)> Failures { get; } = new();

    /// <summary>Runs <paramref name="hook"/> once, before the next command matching
    /// <paramref name="match"/>; disarmed as soon as it fires.</summary>
    public void BeforeNextCommand(Func<DbCommand, bool> match, Func<DbCommand, CancellationToken, Task> hook) =>
        _next = new Armed(match, hook);

    public void Disarm() => _next = null;

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await RunHookAsync(command, cancellationToken);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await RunHookAsync(command, cancellationToken);
        return result;
    }

    public override void CommandFailed(DbCommand command, CommandErrorEventData eventData) => Record(command, eventData.Exception);

    public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        Record(command, eventData.Exception);
        return Task.CompletedTask;
    }

    private async Task RunHookAsync(DbCommand command, CancellationToken cancellationToken)
    {
        var next = _next;
        if (next is null || !next.Match(command))
        {
            return;
        }

        if (ReferenceEquals(Interlocked.CompareExchange(ref _next, null, next), next))
        {
            await next.Hook(command, cancellationToken);
        }
    }

    private void Record(DbCommand command, Exception exception)
    {
        if (exception is SqlException sql)
        {
            Failures.Enqueue((sql.Number, command.CommandText));
        }
    }

    private sealed record Armed(Func<DbCommand, bool> Match, Func<DbCommand, CancellationToken, Task> Hook);
}
