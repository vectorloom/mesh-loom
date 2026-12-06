using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace BuildingBlocks.Data;

public static class SqlServerDeadlockRetryExtensions
{
    /// <summary>
    /// Milestone 7c: runs this DbContext's database operations under
    /// <see cref="DeadlockRetryingExecutionStrategy"/>, configured from
    /// <c>SqlServer:DeadlockRetry</c> (<see cref="DeadlockRetryOptions"/>). Use inside the
    /// <c>AddDbContext</c> options callback, which runs when a context is created, so
    /// WebApplicationFactory's configuration overrides reach it:
    /// <code>options.UseSqlServer(connectionString, sql => sql.RetryDeadlocks(builder.Configuration))</code>
    /// </summary>
    public static SqlServerDbContextOptionsBuilder RetryDeadlocks(
        this SqlServerDbContextOptionsBuilder sqlServer,
        IConfiguration configuration)
    {
        var options = DeadlockRetryOptions.From(configuration);
        return sqlServer.ExecutionStrategy(dependencies => new DeadlockRetryingExecutionStrategy(dependencies, options));
    }
}
