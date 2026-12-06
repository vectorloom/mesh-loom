using Microsoft.Extensions.Configuration;

namespace BuildingBlocks.Data;

/// <summary>
/// How often, and how patiently, <see cref="DeadlockRetryingExecutionStrategy"/> runs an operation
/// again after SQL Server chose it as a deadlock victim. Section <c>SqlServer:DeadlockRetry</c>;
/// both values are optional. Deliberately small and bounded: a deadlock victim usually succeeds on
/// the first retry, because its partner finishes while it waits, and a request must not hang on a
/// database that keeps deadlocking.
/// </summary>
public sealed class DeadlockRetryOptions
{
    public const string SectionName = "SqlServer:DeadlockRetry";

    /// <summary>The largest values accepted, so a typo can't turn a request into a long wait.</summary>
    public const int MaxAllowedRetryCount = 10;

    public static readonly TimeSpan MaxAllowedRetryDelay = TimeSpan.FromSeconds(5);

    /// <summary>Retries after the first attempt (default 3; 0 turns retrying off).</summary>
    public int MaxRetryCount { get; set; } = 3;

    /// <summary>The cap on the wait before a retry (default 1 s). EF Core's backoff makes the first
    /// retry immediate and the next ones about 1 s and 3 s, each capped at this value.</summary>
    public TimeSpan MaxRetryDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>The section's values over the defaults, validated.</summary>
    public static DeadlockRetryOptions From(IConfiguration configuration)
    {
        var options = new DeadlockRetryOptions();
        configuration.GetSection(SectionName).Bind(options);
        options.Validate();
        return options;
    }

    public void Validate()
    {
        if (MaxRetryCount is < 0 or > MaxAllowedRetryCount)
        {
            throw new InvalidOperationException(
                $"{SectionName}:MaxRetryCount must be between 0 and {MaxAllowedRetryCount}; it is {MaxRetryCount}.");
        }

        if (MaxRetryDelay < TimeSpan.Zero || MaxRetryDelay > MaxAllowedRetryDelay)
        {
            throw new InvalidOperationException(
                $"{SectionName}:MaxRetryDelay must be between 0 and {MaxAllowedRetryDelay}; it is {MaxRetryDelay}.");
        }
    }
}
