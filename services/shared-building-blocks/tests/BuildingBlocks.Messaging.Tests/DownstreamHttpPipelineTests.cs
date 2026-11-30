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

    /// <summary>Milestone 7: a 429 whose Retry-After fits the budget is retried after waiting for
    /// it; a longer one comes straight back as the 429 (the Storefront's "we're busy").</summary>
    [Fact]
    public async Task MaxRetryAfter_RetriesA429WithinIt_AfterWaitingForRetryAfter()
    {
        var (client, stub) = Build(options => options.MaxRetryAfter = TimeSpan.FromSeconds(2));
        stub.Respond = (_, call, _) => Task.FromResult(call == 1 ? TooManyRequests(TimeSpan.FromSeconds(1)) : new HttpResponseMessage(HttpStatusCode.Created));
        var started = DateTime.UtcNow;

        using var response = await client.Http.PostAsync("v1/things", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
        Assert.True(DateTime.UtcNow - started >= TimeSpan.FromSeconds(0.9), "The retry didn't wait for Retry-After.");
    }

    [Fact]
    public async Task MaxRetryAfter_ReturnsA429BeyondIt_WithoutRetrying()
    {
        var (client, stub) = Build(options => options.MaxRetryAfter = TimeSpan.FromSeconds(2));
        stub.Respond = (_, _, _) => Task.FromResult(TooManyRequests(TimeSpan.FromSeconds(30)));

        using var response = await client.Http.PostAsync("v1/things", new StringContent("{}"));

        Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        Assert.Single(stub.Requests);
        Assert.Equal(TimeSpan.FromSeconds(30), response.Headers.RetryAfter?.Delta);
    }

    [Fact]
    public async Task MaxRetryAfter_LeavesOtherTransientFailuresAlone()
    {
        var (client, stub) = Build(options => options.MaxRetryAfter = TimeSpan.FromSeconds(2));
        stub.Respond = (_, call, _) => Task.FromResult(new HttpResponseMessage(call == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK));

        using var response = await client.Http.GetAsync("v1/things");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, stub.Requests.Count);
    }

    [Fact]
    public async Task ResilienceOverridesKey_OverlaysTheSharedSection_ForThisClientOnly()
    {
        var (client, stub) = Build(options => options.ResilienceOverridesKey = "Things:Resilience");
        stub.Respond = (_, _, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));

        using var response = await client.Http.GetAsync("v1/things");

        // Things:Resilience:Retry:MaxRetryAttempts = 4 over the shared 2; the shared delay and
        // backoff still apply (the run stays fast).
        Assert.Equal(5, stub.Requests.Count);
    }

    private static HttpResponseMessage TooManyRequests(TimeSpan retryAfter)
    {
        var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        response.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(retryAfter);
        return response;
    }

    private static (PipelineClient Client, StubApiHandler Stub) Build(Action<DownstreamApiClientOptions>? configure = null)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Things:Resilience:Retry:MaxRetryAttempts"] = "4",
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
