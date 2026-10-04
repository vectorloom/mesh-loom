using System.Diagnostics;
using MeshLoom.Testing;

namespace OrderFulfillment.Tests.EndToEnd;

/// <summary>
/// The cross-process E2E lock (EndToEndSupport.cs). Runs in every build, not just with
/// MESHLOOM_E2E=1, on a lock file of its own so it never touches a real run's tmp/e2e.lock. The
/// second process is this test assembly itself, started through <see cref="E2ELockProbe.Main"/>.
/// </summary>
public sealed class E2ELockTests : IDisposable
{
    private readonly string _lockPath = Path.Combine(Path.GetTempPath(), $"meshloom-e2e-lock-test-{Guid.NewGuid():N}", "e2e.lock");

    [Fact]
    public async Task ASecondAcquireInAnotherProcess_TimesOut_NamingTheLockFile()
    {
        using (E2ELock.Acquire(_lockPath, TimeSpan.Zero))
        {
            var (exitCode, output) = await RunProbeAsync("acquire", lockTimeout: "2");

            Assert.Equal(E2ELockProbe.TimedOut, exitCode);
            Assert.Contains(_lockPath, output);
            Assert.Contains("Another end-to-end run holds the lock file", output);
            Assert.Contains(E2ELock.TimeoutVariable, output);
        }

        // Released: the other process gets it at once.
        var (exitAfterRelease, _) = await RunProbeAsync("acquire", lockTimeout: "2");
        Assert.Equal(0, exitAfterRelease);
    }

    [Fact]
    public async Task ALockHolderThatDies_LeavesNoStaleLock()
    {
        using var holder = StartProbe("hold", lockTimeout: "5");
        Assert.Equal(E2ELockProbe.Acquired, await holder.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(60)));
        Assert.Throws<TimeoutException>(() => E2ELock.Acquire(_lockPath, TimeSpan.FromMilliseconds(200)));

        holder.Kill(entireProcessTree: true);
        await holder.WaitForExitAsync();

        using var acquired = E2ELock.Acquire(_lockPath, TimeSpan.FromSeconds(10));
        Assert.Equal(_lockPath, acquired.Path);
    }

    [Fact]
    public void TheTimeout_IsSecondsOrATimeSpan_AndDefaultsToTenMinutes()
    {
        var original = Environment.GetEnvironmentVariable(E2ELock.TimeoutVariable);
        try
        {
            Environment.SetEnvironmentVariable(E2ELock.TimeoutVariable, null);
            Assert.Equal(TimeSpan.FromMinutes(10), E2ELock.ConfiguredTimeout());
            Environment.SetEnvironmentVariable(E2ELock.TimeoutVariable, "30");
            Assert.Equal(TimeSpan.FromSeconds(30), E2ELock.ConfiguredTimeout());
            Environment.SetEnvironmentVariable(E2ELock.TimeoutVariable, "00:02:00");
            Assert.Equal(TimeSpan.FromMinutes(2), E2ELock.ConfiguredTimeout());
            Environment.SetEnvironmentVariable(E2ELock.TimeoutVariable, "soon");
            Assert.Throws<InvalidOperationException>(() => E2ELock.ConfiguredTimeout());
        }
        finally
        {
            Environment.SetEnvironmentVariable(E2ELock.TimeoutVariable, original);
        }
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(Path.GetDirectoryName(_lockPath)!, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private async Task<(int ExitCode, string Output)> RunProbeAsync(string mode, string lockTimeout)
    {
        using var probe = StartProbe(mode, lockTimeout);
        var stdout = probe.StandardOutput.ReadToEndAsync();
        var stderr = probe.StandardError.ReadToEndAsync();
        await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
        return (probe.ExitCode, await stdout + await stderr);
    }

    private Process StartProbe(string mode, string lockTimeout)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(typeof(E2ELockProbe).Assembly.Location);
        start.ArgumentList.Add(mode);
        start.ArgumentList.Add(_lockPath);
        start.Environment[E2ELock.TimeoutVariable] = lockTimeout;
        return Process.Start(start)!;
    }
}

/// <summary>
/// Entry point for running this test assembly as a second process (<c>dotnet
/// OrderFulfillment.Tests.dll acquire|hold &lt;lock path&gt;</c>), with the timeout from
/// MESHLOOM_E2E_LOCK_TIMEOUT as a real E2E run reads it. "acquire" takes the lock and exits;
/// "hold" takes it, says so, and waits to be killed.
/// </summary>
public static class E2ELockProbe
{
    public const int TimedOut = 3;
    public const string Acquired = "acquired";

    public static int Main(string[] args)
    {
        if (args is not ["acquire" or "hold", var path])
        {
            Console.Error.WriteLine("usage: OrderFulfillment.Tests.dll acquire|hold <lock path>");
            return 2;
        }

        try
        {
            using var held = E2ELock.Acquire(path);
            Console.WriteLine(Acquired);
            if (args[0] == "hold")
            {
                Thread.Sleep(Timeout.Infinite);
            }

            return 0;
        }
        catch (TimeoutException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return TimedOut;
        }
    }
}
