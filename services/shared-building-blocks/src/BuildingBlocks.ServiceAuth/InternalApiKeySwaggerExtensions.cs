using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.OpenApi.Models;
using Swashbuckle.AspNetCore.SwaggerGen;

namespace BuildingBlocks.ServiceAuth;

public static class InternalApiKeySwaggerExtensions
{
    public const string SecuritySchemeId = "InternalApiKey";

    /// <summary>
    /// Adds an apiKey security definition for the <see cref="InternalServiceAuthDefaults.HeaderName"/>
    /// header and applies it only to operations whose endpoint requires the
    /// <see cref="InternalServiceAuthDefaults.PolicyName"/> policy, so Swagger UI's "Authorize"
    /// dialog offers the key and "Try it out" sends it on exactly those calls. Opt-in, separate from
    /// <see cref="ServiceAuthServiceCollectionExtensions.AddInternalServiceAuth"/>, so services
    /// without Swagger (the workers) never touch Swashbuckle.
    /// </summary>
    public static SwaggerGenOptions AddInternalApiKeySecurity(this SwaggerGenOptions options)
    {
        options.AddSecurityDefinition(SecuritySchemeId, new OpenApiSecurityScheme
        {
            Type = SecuritySchemeType.ApiKey,
            In = ParameterLocation.Header,
            Name = InternalServiceAuthDefaults.HeaderName,
            Description = "Shared internal service key (InternalAuth:ApiKey / INTERNAL_API_KEY). Only for the worker-facing endpoints.",
        });
        options.OperationFilter<InternalApiKeyOperationFilter>();
        return options;
    }
}

/// <summary>
/// Reads the endpoint's authorization metadata (RequireAuthorization adds an IAuthorizeData per
/// policy, including ones inherited from a route group) and, for InternalService endpoints,
/// replaces the operation's security requirements with the internal key alone. Replacing rather
/// than appending matters for Orders.Api: its document-level Bearer requirement would otherwise
/// still be advertised for internal routes, which that policy never accepts.
/// </summary>
public sealed class InternalApiKeyOperationFilter : IOperationFilter
{
    public void Apply(OpenApiOperation operation, OperationFilterContext context)
    {
        var requiresInternalService = context.ApiDescription.ActionDescriptor.EndpointMetadata
            .OfType<IAuthorizeData>()
            .Any(authorize => authorize.Policy == InternalServiceAuthDefaults.PolicyName);
        if (!requiresInternalService)
        {
            return;
        }

        operation.Security =
        [
            new OpenApiSecurityRequirement
            {
                {
                    new OpenApiSecurityScheme
                    {
                        Reference = new OpenApiReference
                        {
                            Type = ReferenceType.SecurityScheme,
                            Id = InternalApiKeySwaggerExtensions.SecuritySchemeId,
                        },
                    },
                    []
                },
            },
        ];
    }
}
