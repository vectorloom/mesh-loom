using System.Diagnostics;
using MeshLoom.Testing;

namespace OrderFulfillment.Tests.EndToEnd;

/// <summary>
/// Drives the compose stack from an E2E test (Milestone 4b): stop and start a container, and
/// recreate a service with environment overrides. Uses the docker CLI from the repo root, so
/// compose reads infra/.env exactly as it does by hand.
/// </summary>
public static class ComposeControl
{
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

    /// <summary>Polls the container's log until a line since <paramref name="since"/> contains
    /// <paramref name="text"/>, and returns that line.</summary>
    public static Task<string> WaitForLogAsync(string container, DateTimeOffset since, string text, TimeSpan timeout) =>
        WaitForLogAsync(container, since, line => line.Contains(text), timeout, $"'{text}'");

    public static async Task<string> WaitForLogAsync(string container, DateTimeOffset since, Func<string, bool> match, TimeSpan timeout, string description)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (DateTime.UtcNow < deadline)
        {
            var line = (await LogsAsync(container, since)).Split('\n').FirstOrDefault(match);
            if (line is not null)
            {
                return line;
            }

            await Task.Delay(1000);
        }

        throw new TimeoutException($"{container} never logged {description} within {timeout}.");
    }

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
            WorkingDirectory = RepoRoot.Path,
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
}

/// <summary>
/// Every E2E class shares the one compose stack, so they run one at a time within this assembly;
/// the collection fixture holds the cross-process <see cref="E2ELock"/> for the whole collection,
/// so no other E2E run (another process, or the Storefront's suite) overlaps it.
/// </summary>
[CollectionDefinition(Name)]
public sealed class EndToEndCollection : ICollectionFixture<E2ELockFixture>
{
    public const string Name = "End-to-end against compose";
}
