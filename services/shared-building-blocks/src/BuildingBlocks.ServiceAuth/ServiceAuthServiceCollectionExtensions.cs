using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.ServiceAuth;

public static class ServiceAuthServiceCollectionExtensions
{
    /// <summary>
    /// Registers the <see cref="InternalServiceAuthDefaults.AuthenticationScheme"/> scheme and the
    /// <see cref="InternalServiceAuthDefaults.PolicyName"/> policy (which authenticates with that
    /// scheme only). Uses the parameterless AddAuthentication() so a service's existing default
    /// scheme -- Orders.Api's partner JwtBearer -- is left untouched; endpoints opt in with
    /// RequireAuthorization(InternalServiceAuthDefaults.PolicyName).
    /// </summary>
    public static IServiceCollection AddInternalServiceAuth(this IServiceCollection services)
    {
        services.AddOptions<InternalAuthOptions>().BindConfiguration(InternalAuthOptions.SectionName);

        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, InternalApiKeyAuthenticationHandler>(
                InternalServiceAuthDefaults.AuthenticationScheme, configureOptions: null);

        services.AddAuthorizationBuilder()
            .AddPolicy(InternalServiceAuthDefaults.PolicyName, policy => policy
                .AddAuthenticationSchemes(InternalServiceAuthDefaults.AuthenticationScheme)
                .RequireAuthenticatedUser());

        return services;
    }

    /// <summary>Adds <see cref="InternalApiKeyHandler"/> to this HttpClient's pipeline, with the key
    /// read from InternalAuth:ApiKey.</summary>
    public static IHttpClientBuilder AddInternalApiKeyHandler(this IHttpClientBuilder builder)
    {
        builder.Services.AddOptions<InternalAuthOptions>().BindConfiguration(InternalAuthOptions.SectionName);
        builder.Services.AddTransient<InternalApiKeyHandler>();
        return builder.AddHttpMessageHandler<InternalApiKeyHandler>();
    }
}
