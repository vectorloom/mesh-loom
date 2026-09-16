using System.Net;
using System.Net.Http.Json;
using LegacyErp.Contracts;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;

namespace LegacyErp.Tests;

public class SubmitOrderRecordTests : IClassFixture<WebApplicationFactory<Program>>, IDisposable
{
    private readonly WebApplicationFactory<Program> _factory;
    private readonly string _tempFilePath = Path.Combine(Path.GetTempPath(), $"legacy-erp-tests-{Guid.NewGuid():N}.jsonl");

    public SubmitOrderRecordTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, config) =>
            {
                config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OrderRecordStore:FilePath"] = _tempFilePath,
                });
            });
        });
    }

    [Fact]
    public async Task SubmitOrderRecord_WithValidPayload_ReturnsOk_AndAppendsToStore()
    {
        var client = _factory.CreateClient();
        var request = new SubmitOrderRecordRequest("ORD-1001", "Ada Lovelace", 199.99m, "2026-09-16", "OPEN");

        var response = await client.PostAsJsonAsync("/erp/SubmitOrderRecord", request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(File.Exists(_tempFilePath));
        var contents = await File.ReadAllTextAsync(_tempFilePath);
        Assert.Contains("ORD-1001", contents);
    }

    [Fact]
    public async Task SubmitOrderRecord_WithMissingFields_ReturnsValidationProblem()
    {
        var client = _factory.CreateClient();
        var request = new SubmitOrderRecordRequest(string.Empty, string.Empty, -1m, string.Empty, string.Empty);

        var response = await client.PostAsJsonAsync("/erp/SubmitOrderRecord", request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public void Dispose()
    {
        if (File.Exists(_tempFilePath))
        {
            File.Delete(_tempFilePath);
        }
    }
}
