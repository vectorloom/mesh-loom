// Linked (<Compile Include=... Link=...>) into every project that has end-to-end tests against the
// compose stack (OrderFulfillment.Tests, Storefront.Web.Tests), the same way TestImages.cs is
// shared: the E2E opt-in attribute and the cross-process lock that keeps two E2E runs off the stack
// at the same time (docs/architecture.md section 15, part 0).
using System.Diagnostics;
using System.Globalization;

namespace MeshLoom.Testing;

/// <summary>
/// An xUnit fact that runs only with MESHLOOM_E2E=1, against the running docker-compose stack
/// (build-all.sh runs this category in a pass of its own when the variable is set). Tag the class
/// Category=E2E so the normal pass can filter it out.
/// </summary>
public sealed class E2EFactAttribute : FactAttribute
{
    public const string Variable = "MESHLOOM_E2E";

    public E2EFactAttribute()
    {
        if (!Enabled)
        {
            Skip = $"End-to-end test against the compose stack; set {Variable}=1 to run it (docs/architecture.md section 10).";
        }
    }

    public static bool Enabled => Environment.GetEnvironmentVariable(Variable) == "1";
}

/// <summary>
/// An exclusive lock on <c>&lt;repo&gt;/tmp/e2e.lock</c>, so only one E2E suite (from any solution,
/// in any process) drives the compose stack at a time. Two overlapping runs upset each other: the
/// stale-command tests stop workers and recreate the orchestrator under the other run's orders.
/// The lock is an open <see cref="FileStream"/> with <see cref="FileShare.None"/>, so the OS drops
/// it when the process exits or dies: there are no stale locks to clean up.
/// </summary>
public sealed class E2ELock : IDisposable
{
    public const string TimeoutVariable = "MESHLOOM_E2E_LOCK_TIMEOUT";

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromMinutes(10);

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);

    private readonly FileStream _stream;

    private E2ELock(FileStream stream, string path)
    {
        _stream = stream;
        Path = path;
    }

    public string Path { get; }

    public static string DefaultPath => System.IO.Path.Combine(RepoRoot.Path, "tmp", "e2e.lock");

    /// <summary>MESHLOOM_E2E_LOCK_TIMEOUT as a number of seconds or a TimeSpan (00:10:00);
    /// 10 minutes when unset.</summary>
    public static TimeSpan ConfiguredTimeout()
    {
        var value = Environment.GetEnvironmentVariable(TimeoutVariable);
        if (string.IsNullOrWhiteSpace(value))
        {
            return DefaultTimeout;
        }

        // Seconds first: TimeSpan.Parse reads a bare "30" as 30 days.
        if (int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
        {
            return TimeSpan.FromSeconds(seconds);
        }

        return TimeSpan.TryParse(value, CultureInfo.InvariantCulture, out var timeout)
            ? timeout
            : throw new InvalidOperationException($"{TimeoutVariable}='{value}' is neither a number of seconds nor a TimeSpan (00:10:00).");
    }

    /// <summary>Waits up to <paramref name="timeout"/> (default: <see cref="ConfiguredTimeout"/>)
    /// for the lock, then throws a <see cref="TimeoutException"/> naming the lock file.</summary>
    public static E2ELock Acquire(string? path = null, TimeSpan? timeout = null)
    {
        path ??= DefaultPath;
        var wait = timeout ?? ConfiguredTimeout();
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                var stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                // For a curious human only (nothing reads it back): who holds the lock.
                stream.SetLength(0);
                using (var writer = new StreamWriter(stream, leaveOpen: true))
                {
                    writer.Write($"pid {Environment.ProcessId}, since {DateTimeOffset.UtcNow:O}, {Environment.CommandLine}");
                }

                stream.Flush(flushToDisk: true);
                return new E2ELock(stream, path);
            }
            catch (IOException) when (stopwatch.Elapsed < wait)
            {
                Thread.Sleep(PollInterval);
            }
            catch (IOException ex)
            {
                throw new TimeoutException(
                    $"Another end-to-end run holds the lock file {path}: waited {wait} for it. Only one E2E suite may drive " +
                    $"the compose stack at a time. Let the other run finish, or raise {TimeoutVariable} (seconds or 00:10:00).",
                    ex);
            }
        }
    }

    public void Dispose() => _stream.Dispose();
}

/// <summary>
/// Holds the <see cref="E2ELock"/> for the lifetime of an E2E collection (use it as that
/// collection's <c>ICollectionFixture</c>). Takes nothing when MESHLOOM_E2E isn't set, since the
/// tests then skip.
/// </summary>
public sealed class E2ELockFixture : IDisposable
{
    private readonly E2ELock? _lock = E2EFactAttribute.Enabled ? E2ELock.Acquire() : null;

    public void Dispose() => _lock?.Dispose();
}

/// <summary>
/// Secrets for the E2E tests: an explicit MESHLOOM_E2E_&lt;name&gt; variable wins, otherwise the
/// value compose itself reads from the gitignored infra/.env. Nothing here is committed.
/// </summary>
public static class E2ESecrets
{
    public static string Get(string dotEnvKey)
    {
        var fromEnvironment = Environment.GetEnvironmentVariable($"MESHLOOM_E2E_{dotEnvKey}");
        if (!string.IsNullOrWhiteSpace(fromEnvironment))
        {
            return fromEnvironment;
        }

        var dotEnv = System.IO.Path.Combine(RepoRoot.Path, "infra", ".env");
        var line = File.Exists(dotEnv)
            ? File.ReadLines(dotEnv).FirstOrDefault(l => l.StartsWith(dotEnvKey + "=", StringComparison.Ordinal))
            : null;
        var value = line?[(dotEnvKey.Length + 1)..].Trim();
        return string.IsNullOrEmpty(value)
            ? throw new InvalidOperationException($"Set MESHLOOM_E2E_{dotEnvKey}, or fill in {dotEnvKey} in infra/.env.")
            : value;
    }
}

/// <summary>The repository root: the nearest ancestor of the test binaries holding build-all.sh.</summary>
public static class RepoRoot
{
    private static readonly Lazy<string> Root = new(() =>
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(System.IO.Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root (build-all.sh) not found.");
    });

    public static string Path => Root.Value;
}
