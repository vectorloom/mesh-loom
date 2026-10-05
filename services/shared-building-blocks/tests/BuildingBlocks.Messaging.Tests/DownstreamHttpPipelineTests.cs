using System.Net;
using BuildingBlocks.Messaging.Workers;
using BuildingBlocks.ServiceAuth;
using MeshLoom.Testing.Workers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.Messaging.Tests;

/// <summary>
/// Guards for the shared HTTP pipeline (<see cref="DownstreamHttpExtensions.AddDownstreamApiClient{TClient}"/>)
/// on its own, against a stub primary handler: until Milestone 6 it was only exercised through the
/// workers' configuration tests. The defaults are what every worker and the saga rely on (the
/// internal key on every attempt, unsafe methods retried because their calls are idempotent); the
/// two options are what the Storefront turns off.
/// </summary>
public sealed class DownstreamHttpPipelineTests
{
    private const string ApiKey = "pipeline-tests-key";

    [Fact]
    public async Task Defaults_StampTheInternalKey_OnEveryAttempt()
    {
        var (client, stub) = Build();
        stub.Respond = (_, call, _) => Task.FromResult(new HttpResponseMessage(call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));

        using var response = await client.Http.GetAsync("v1/things");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, request => Assert.Equal(ApiKey, request.ApiKey));
    }

    [Fact]
    public async Task Defaults_RetryAPost_OnATransientFailure()
    {
        var (client, stub) = Build();
        stub.Respond = (_, call, _) => Task.FromResult(new HttpResponseMessage(call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.Created));

        using var response = await client.Http.PostAsync("v1/things", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count(r => r.Method == HttpMethod.Post));
    }

    [Fact]
    public async Task SendInternalApiKeyFalse_LeavesTheHeaderOff()
    {
        var (client, stub) = Build(options => options.SendInternalApiKey = false);

        using var get = await client.Http.GetAsync("v1/things");
        using var post = await client.Http.PostAsync("v1/things", new StringContent("{}"));

        Assert.Equal(2, stub.Requests.Count);
        Assert.All(stub.Requests, request => Assert.Null(request.Header(InternalServiceAuthDefaults.HeaderName)));
    }

    [Fact]
    public async Task RetryUnsafeMethodsFalse_SendsAPostExactlyOnce()
    {
        var (client, stub) = Build(options => options.RetryUnsafeMethods = false);
        stub.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        using var response = await client.Http.PostAsync("v1/things", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Single(stub.Requests);
    }

    [Fact]
    public async Task RetryUnsafeMethodsFalse_StillRetriesAGet()
    {
        var (client, stub) = Build(options => options.RetryUnsafeMethods = false);
        stub.Respond = (_, call, _) => Task.FromResult(new HttpResponseMessage(call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));

        using var response = await client.Http.GetAsync("v1/things");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
    }

    private static (PipelineClient Client, StubApiHandler Stub) Build(Action<DownstreamApiClientOptions>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Things:BaseUrl"] = "http://things.test",
                ["InternalAuth:ApiKey"] = ApiKey,
                ["DownstreamHttp:Resilience:Retry:MaxRetryAttempts"] = "2",
                ["DownstreamHttp:Resilience:Retry:BackoffType"] = "Constant",
                ["DownstreamHttp:Resilience:Retry:UseJitter"] = "false",
                ["DownstreamHttp:Resilience:Retry:Delay"] = "00:00:00.010",
                ["DownstreamHttp:Resilience:CircuitBreaker:MinimumThroughput"] = "1000",
            })
            .Build();

        var stub = new StubApiHandler();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging();

        // The pipeline exactly as the services build it, with only the primary (socket) handler
        // swapped for the stub.
        services.AddDownstreamApiClient<PipelineClient>("Things:BaseUrl", configuration, configure)
            .ConfigurePrimaryHttpMessageHandler(() => stub);

        return (services.BuildServiceProvider().GetRequiredService<PipelineClient>(), stub);
    }

    private sealed class PipelineClient(HttpClient http)
    {
        public HttpClient Http { get; } = http;
    }
}
