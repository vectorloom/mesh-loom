using System.Text.Json;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.ServiceAuth.Tests;

/// <summary>
/// Drives the real scheme through IAuthenticationService (the same path the authentication
/// middleware and authorization policies use), with no web host -- just a DI container and a
/// DefaultHttpContext.
/// </summary>
public class InternalApiKeyAuthenticationHandlerTests
{
    private const string ConfiguredKey = "test-internal-key-123";

    [Fact]
    public async Task CorrectKey_Authenticates()
    {
        var context = CreateContext(ConfiguredKey, headerValue: ConfiguredKey);

        var result = await context.AuthenticateAsync(InternalServiceAuthDefaults.AuthenticationScheme);

        Assert.True(result.Succeeded);
        Assert.Equal("internal-service", result.Principal!.Identity!.Name);
    }

    [Theory]
    [InlineData("wrong-key")]
    [InlineData("test-internal-key-12")]
    [InlineData("test-internal-key-1234")]
    public async Task WrongKey_Fails(string headerValue)
    {
        var context = CreateContext(ConfiguredKey, headerValue);

        var result = await context.AuthenticateAsync(InternalServiceAuthDefaults.AuthenticationScheme);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failure);
    }

    [Fact]
    public async Task MissingHeader_IsNoResult_SoOtherSchemesCanStillAuthenticate()
    {
        var context = CreateContext(ConfiguredKey, headerValue: null);

        var result = await context.AuthenticateAsync(InternalServiceAuthDefaults.AuthenticationScheme);

        Assert.True(result.None);
    }

    [Fact]
    public async Task KeyNotConfigured_RejectsEvenAnEmptyMatch()
    {
        var context = CreateContext(configuredKey: null, headerValue: "anything");

        var result = await context.AuthenticateAsync(InternalServiceAuthDefaults.AuthenticationScheme);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task Challenge_Writes401ProblemDetails()
    {
        var context = CreateContext(ConfiguredKey, headerValue: null);
        context.Response.Body = new MemoryStream();

        await context.ChallengeAsync(InternalServiceAuthDefaults.AuthenticationScheme);

        Assert.Equal(StatusCodes.Status401Unauthorized, context.Response.StatusCode);
        Assert.StartsWith("application/problem+json", context.Response.ContentType);
        context.Response.Body.Position = 0;
        using var body = await JsonDocument.ParseAsync(context.Response.Body);
        Assert.Equal(401, body.RootElement.GetProperty("status").GetInt32());
        Assert.DoesNotContain(ConfiguredKey, body.RootElement.GetRawText());
    }

    [Fact]
    public async Task AddInternalServiceAuth_DoesNotReplaceExistingDefaultScheme()
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging();
        services.AddAuthentication("Existing")
            .AddScheme<AuthenticationSchemeOptions, NoOpHandler>("Existing", configureOptions: null);

        services.AddInternalServiceAuth();

        await using var provider = services.BuildServiceProvider();
        var schemes = provider.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Equal("Existing", (await schemes.GetDefaultAuthenticateSchemeAsync())!.Name);
        Assert.NotNull(await schemes.GetSchemeAsync(InternalServiceAuthDefaults.AuthenticationScheme));

        var policyProvider = provider.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationPolicyProvider>();
        var policy = await policyProvider.GetPolicyAsync(InternalServiceAuthDefaults.PolicyName);
        Assert.NotNull(policy);
        Assert.Equal([InternalServiceAuthDefaults.AuthenticationScheme], policy!.AuthenticationSchemes);
    }

    private static DefaultHttpContext CreateContext(string? configuredKey, string? headerValue)
    {
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["InternalAuth:ApiKey"] = configuredKey })
            .Build());
        services.AddLogging();
        services.AddInternalServiceAuth();

        var context = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        context.Request.Path = "/v1/test";
        if (headerValue is not null)
        {
            context.Request.Headers[InternalServiceAuthDefaults.HeaderName] = headerValue;
        }

        return context;
    }

    private sealed class NoOpHandler(
        Microsoft.Extensions.Options.IOptionsMonitor<AuthenticationSchemeOptions> options,
        Microsoft.Extensions.Logging.ILoggerFactory logger,
        System.Text.Encodings.Web.UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync() =>
            Task.FromResult(AuthenticateResult.NoResult());
    }
}
