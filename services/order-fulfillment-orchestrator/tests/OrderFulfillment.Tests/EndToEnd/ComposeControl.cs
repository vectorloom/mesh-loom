using System.Diagnostics;

namespace OrderFulfillment.Tests.EndToEnd;

/// <summary>
/// Drives the compose stack from an E2E test (Milestone 4b): stop and start a container, and
/// recreate a service with environment overrides. Uses the docker CLI from the repo root, so
/// compose reads infra/.env exactly as it does by hand.
/// </summary>
public static class ComposeControl
{
    private static readonly string RepoRoot = FindRepoRoot();

    public static Task StopAsync(string container) => DockerAsync(["stop", container]);

    public static Task StartAsync(string container) => DockerAsync(["start", container]);

    /// <summary>docker compose up -d for one service, with <paramref name="overrides"/> as the
    /// shell environment compose substitutes from (unset keys fall back to infra/.env and the
    /// compose defaults).</summary>
    public static Task RecreateAsync(string service, IReadOnlyDictionary<string, string?> overrides) =>
        DockerAsync(["compose", "-f", "infra/docker-compose.yml", "up", "-d", service], overrides);

    /// <summary>The container's log lines since <paramref name="since"/>.</summary>
    public static async Task<string> LogsAsync(string container, DateTimeOffset since) =>
        await DockerAsync(["logs", "--since", since.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ"), container]);

    /// <summary>Polls <paramref name="url"/> until it answers 200.</summary>
    public static async Task WaitForReadyAsync(string url, TimeSpan timeout)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(5) };
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            try
            {
                using var response = await http.GetAsync(url);
                if (response.IsSuccessStatusCode)
                {
                    return;
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"{url} was not ready after {timeout}.");
    }

    private static async Task<string> DockerAsync(IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string?>? environment = null)
    {
        var start = new ProcessStartInfo("docker")
        {
            WorkingDirectory = RepoRoot,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        foreach (var (key, value) in environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
            {
                start.Environment.Remove(key);
            }
            else
            {
                start.Environment[key] = value;
            }
        }

        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(5));
        if (process.ExitCode != 0)
        {
            throw new InvalidOperationException($"docker {string.Join(' ', arguments)} exited {process.ExitCode}: {await stderr}");
        }

        return await stdout + await stderr;
    }

    private static string FindRepoRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "build-all.sh")))
        {
            directory = directory.Parent;
        }

        return directory?.FullName ?? throw new InvalidOperationException("Repo root (build-all.sh) not found.");
    }
}

/// <summary>Every E2E class shares the one compose stack, so they run one at a time.</summary>
[CollectionDefinition(Name)]
public sealed class EndToEndCollection
{
    public const string Name = "End-to-end against compose";
}
