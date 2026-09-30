using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace Processing.Rules;

public static class FraudCheckServiceCollectionExtensions
{
    /// <summary>
    /// Binds <see cref="FraudCheckOptions"/> from the FraudCheck section (the default threshold
    /// applies when it's absent) and registers <see cref="FirstOrderHighValueRule"/> as the
    /// <see cref="IFraudCheck"/>.
    /// </summary>
    public static IServiceCollection AddFraudChecks(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<FraudCheckOptions>()
            .Bind(configuration.GetSection(FraudCheckOptions.SectionName))
            .Validate(o => o.HighValueThreshold >= 0, "FraudCheck:HighValueThreshold must not be negative.");
        services.AddSingleton<IFraudCheck, FirstOrderHighValueRule>();
        return services;
    }
}
