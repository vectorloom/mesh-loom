using System.Net.Http.Json;
using LegacyErp.Contracts;
using MeshLoom.Testing;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;

namespace LegacyErp.Tests;

/// <summary>
/// LegacyErp.Adapter in memory, on a JSON-lines file of the test's own (<see cref="FilePath"/>),
/// with the internal key configured and a Serilog sink capturing what it logs. Two instances on
/// the same file stand for the adapter before and after a restart.
/// </summary>
public sealed class ErpApp : IDisposable
{
    public const string InternalApiKey = "legacy-erp-tests-internal-key";

    private readonly WebApplicationFactory<Program> _factory;

    public ErpApp(string filePath)
    {
        FilePath = filePath;
        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OrderRecordStore:FilePath"] = filePath,
                ["InternalAuth:ApiKey"] = InternalApiKey,
            }));
            builder.ConfigureTestServices(services => services.AddSingleton<ILogEventSink>(Logs));
        });
    }

    public string FilePath { get; }

    public LogEventCapture Logs { get; } = new();

    public static string NewFilePath() => Path.Combine(Path.GetTempPath(), $"legacy-erp-tests-{Guid.NewGuid():N}.jsonl");

    /// <summary>A client that sends the internal key.</summary>
    public HttpClient Client()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add(BuildingBlocks.ServiceAuth.InternalServiceAuthDefaults.HeaderName, InternalApiKey);
        return client;
    }

    public HttpClient ClientWithoutKey() => _factory.CreateClient();

    public Task<HttpResponseMessage> SubmitAsync(SubmitOrderRecordRequest record) =>
        Client().PostAsJsonAsync("/erp/SubmitOrderRecord", record);

    public string[] Lines() => File.Exists(FilePath) ? File.ReadAllLines(FilePath).Where(l => l.Length > 0).ToArray() : [];

    public void Dispose() => _factory.Dispose();
}
