using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.ServiceAuth.Tests;

public class InternalApiKeyHandlerTests
{
    [Fact]
    public async Task StampsConfiguredKeyOnOutboundRequests()
    {
        var capture = new CapturingHandler();
        using var client = CreateClient("outbound-key", capture);

        await client.GetAsync("http://inventory-api/v1/reservations");

        Assert.Equal(["outbound-key"], capture.LastRequest!.Headers.GetValues(InternalServiceAuthDefaults.HeaderName));
    }

    [Fact]
    public async Task ReplacesAnyHeaderTheCallerAlreadySet()
    {
        var capture = new CapturingHandler();
        using var client = CreateClient("outbound-key", capture);
        using var request = new HttpRequestMessage(HttpMethod.Get, "http://inventory-api/v1/reservations");
        request.Headers.Add(InternalServiceAuthDefaults.HeaderName, "stale");

        await client.SendAsync(request);

        Assert.Equal(["outbound-key"], capture.LastRequest!.Headers.GetValues(InternalServiceAuthDefaults.HeaderName));
    }

    [Fact]
    public async Task MissingKey_FailsFastInsteadOfSendingAnUnauthenticatedRequest()
    {
        var capture = new CapturingHandler();
        using var client = CreateClient(configuredKey: null, capture);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.GetAsync("http://inventory-api/v1/reservations"));
        Assert.Null(capture.LastRequest);
    }

    private static HttpClient CreateClient(string? configuredKey, CapturingHandler capture)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["InternalAuth:ApiKey"] = configuredKey })
            .Build());
        services.AddHttpClient("inventory")
            .AddInternalApiKeyHandler()
            .ConfigurePrimaryHttpMessageHandler(() => capture);

        return services.BuildServiceProvider().GetRequiredService<IHttpClientFactory>().CreateClient("inventory");
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            LastRequest = request;
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK));
        }
    }
}
