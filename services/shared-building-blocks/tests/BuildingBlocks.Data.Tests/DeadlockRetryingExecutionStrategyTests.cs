using System.ComponentModel;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;

namespace BuildingBlocks.Data.Tests;

/// <summary>
/// Milestone 7c (ADR 0031): the strategy retries a deadlock victim (1205) and nothing else. Each
/// case runs through the strategy EF Core actually builds from <c>RetryDeadlocks</c>, so these
/// test its ShouldRetryOn as EF Core calls it, including EF Core's own unwrapping. No database is
/// needed: the operation throws before any connection would be opened.
/// </summary>
public class DeadlockRetryingExecutionStrategyTests
{
    private const int MaxRetries = 3;

    public static TheoryData<string, Exception> Retried => new()
    {
        { "1205", SqlExceptions.Create(1205) },
        { "1205 in a DbUpdateException (SaveChanges)", new DbUpdateException("save failed", SqlExceptions.Create(1205)) },
        { "1205 three levels down", new InvalidOperationException("outer", new DbUpdateException("save failed", SqlExceptions.Create(1205))) },
        { "1205 as the second error of a batch", SqlExceptions.Create(3621, 1205) },
    };

    /// <summary>Not deadlocks. The connection errors and timeouts are the ones EF Core's default
    /// <c>EnableRetryOnFailure</c> retries (asserted below), and this strategy deliberately doesn't:
    /// after one of them a write's commit outcome is unknown.</summary>
    public static TheoryData<string, Exception> NotRetried => new()
    {
        { "2627 duplicate primary key", SqlExceptions.Create(2627) },
        { "2601 duplicate unique index", SqlExceptions.Create(2601) },
        { "2627 in a DbUpdateException", new DbUpdateException("save failed", SqlExceptions.Create(2627)) },
        { "547 constraint", SqlExceptions.Create(547) },
        { "1222 lock request timeout", SqlExceptions.Create(1222) },
        { "-2 command timeout", SqlExceptions.Create(-2) },
        { "53 server not found", SqlExceptions.Create(53) },
        { "64 connection dropped", SqlExceptions.Create(64) },
        { "233 no process on the other end", SqlExceptions.Create(233) },
        { "10053 connection aborted", SqlExceptions.Create(10053) },
        { "10054 connection reset", SqlExceptions.Create(10054) },
        { "10060 connection timed out", SqlExceptions.Create(10060) },
        { "4060 cannot open database", SqlExceptions.Create(4060) },
        { "40197 Azure SQL service error", SqlExceptions.Create(40197) },
        { "40501 Azure SQL busy", SqlExceptions.Create(40501) },
        { "40613 Azure SQL database unavailable", SqlExceptions.Create(40613) },
        { "TimeoutException", new TimeoutException("timed out") },
        { "Win32Exception", new Win32Exception(10054) },
        { "InvalidOperationException", new InvalidOperationException("not SQL") },
        { "DbUpdateConcurrencyException", new DbUpdateConcurrencyException("stale") },
    };

    [Theory]
    [MemberData(nameof(Retried))]
    public async Task ADeadlock_IsRetried_UpToTheLimit(string _, Exception failure)
    {
        var attempts = 0;
        var strategy = CreateStrategy();

        var thrown = await Assert.ThrowsAsync<RetryLimitExceededException>(() =>
            strategy.ExecuteAsync(() =>
            {
                attempts++;
                return Task.FromException<int>(failure);
            }));

        Assert.Equal(MaxRetries + 1, attempts);
        Assert.Same(failure, thrown.InnerException);
        Assert.True(DeadlockRetryingExecutionStrategy.IsDeadlock(failure));
    }

    [Theory]
    [MemberData(nameof(NotRetried))]
    public async Task AnythingElse_IsThrownAtOnce_Unchanged(string _, Exception failure)
    {
        var attempts = 0;
        var strategy = CreateStrategy();

        var thrown = await Assert.ThrowsAnyAsync<Exception>(() =>
            strategy.ExecuteAsync(() =>
            {
                attempts++;
                return Task.FromException<int>(failure);
            }));

        Assert.Equal(1, attempts);
        Assert.Same(failure, thrown);
        Assert.False(DeadlockRetryingExecutionStrategy.IsDeadlock(failure));
    }

    /// <summary>The control for <see cref="NotRetried"/>: EF Core's default
    /// <c>EnableRetryOnFailure</c> does retry these connection errors and timeouts, so the
    /// narrowing is real. (233, 40501 and 40613 too, but EF Core waits at least 5 s before each of
    /// those retries, so they are left out here.)</summary>
    [Theory]
    [InlineData(64)]
    [InlineData(10053)]
    [InlineData(10054)]
    [InlineData(10060)]
    [InlineData(4060)]
    [InlineData(40197)]
    [InlineData(1205)]
    public Task EnableRetryOnFailure_WouldRetryIt(int number) => AssertEnableRetryOnFailureRetries(SqlExceptions.Create(number));

    [Fact]
    public Task EnableRetryOnFailure_WouldRetryATimeoutException() => AssertEnableRetryOnFailureRetries(new TimeoutException("timed out"));

    private static async Task AssertEnableRetryOnFailureRetries(Exception failure)
    {
        var attempts = 0;
        using var db = new DbContext(new DbContextOptionsBuilder()
            .UseSqlServer("Server=unused.invalid;Database=unused", sql => sql.EnableRetryOnFailure(MaxRetries, TimeSpan.Zero, null))
            .Options);

        await Assert.ThrowsAsync<RetryLimitExceededException>(() =>
            db.Database.CreateExecutionStrategy().ExecuteAsync(() =>
            {
                attempts++;
                return Task.FromException<int>(failure);
            }));

        Assert.Equal(MaxRetries + 1, attempts);
    }

    [Fact]
    public async Task ADeadlockThatClears_Succeeds_OnTheRetry()
    {
        var attempts = 0;
        var strategy = CreateStrategy();

        var result = await strategy.ExecuteAsync(() =>
        {
            attempts++;
            return attempts < 3 ? Task.FromException<string>(SqlExceptions.Create(1205)) : Task.FromResult("written");
        });

        Assert.Equal("written", result);
        Assert.Equal(3, attempts);
    }

    [Fact]
    public void NoException_IsNotADeadlock() => Assert.False(DeadlockRetryingExecutionStrategy.IsDeadlock(null));

    [Fact]
    public void Defaults_AreSmallAndBounded()
    {
        var options = DeadlockRetryOptions.From(Configuration());

        Assert.Equal(3, options.MaxRetryCount);
        Assert.Equal(TimeSpan.FromSeconds(1), options.MaxRetryDelay);
    }

    [Fact]
    public async Task Configuration_SetsTheRetryCount()
    {
        var attempts = 0;
        var strategy = CreateStrategy(new()
        {
            ["SqlServer:DeadlockRetry:MaxRetryCount"] = "1",
            ["SqlServer:DeadlockRetry:MaxRetryDelay"] = "00:00:00",
        });

        await Assert.ThrowsAsync<RetryLimitExceededException>(() =>
            strategy.ExecuteAsync(() =>
            {
                attempts++;
                return Task.FromException<int>(SqlExceptions.Create(1205));
            }));

        Assert.Equal(2, attempts);
    }

    [Theory]
    [InlineData("MaxRetryCount", "-1")]
    [InlineData("MaxRetryCount", "11")]
    [InlineData("MaxRetryDelay", "-00:00:01")]
    [InlineData("MaxRetryDelay", "00:00:06")]
    public void OutOfRangeSettings_FailAtStartup(string key, string value)
    {
        var exception = Assert.Throws<InvalidOperationException>(() =>
            DeadlockRetryOptions.From(Configuration(new() { [$"SqlServer:DeadlockRetry:{key}"] = value })));

        Assert.Contains($"SqlServer:DeadlockRetry:{key}", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void RetryDeadlocks_IsTheStrategyEfCoreUses()
    {
        using var db = CreateContext(Configuration());

        Assert.IsType<DeadlockRetryingExecutionStrategy>(db.Database.CreateExecutionStrategy());
        Assert.True(db.Database.CreateExecutionStrategy().RetriesOnFailure);
    }

    private static IExecutionStrategy CreateStrategy(Dictionary<string, string?>? settings = null)
    {
        settings ??= new() { ["SqlServer:DeadlockRetry:MaxRetryDelay"] = "00:00:00" };
        settings.TryAdd("SqlServer:DeadlockRetry:MaxRetryCount", MaxRetries.ToString(System.Globalization.CultureInfo.InvariantCulture));
        return CreateContext(Configuration(settings)).Database.CreateExecutionStrategy();
    }

    private static DbContext CreateContext(IConfiguration configuration) =>
        new(new DbContextOptionsBuilder()
            .UseSqlServer("Server=unused.invalid;Database=unused", sql => sql.RetryDeadlocks(configuration))
            .Options);

    private static IConfiguration Configuration(Dictionary<string, string?>? settings = null) =>
        new ConfigurationBuilder().AddInMemoryCollection(settings ?? []).Build();
}
