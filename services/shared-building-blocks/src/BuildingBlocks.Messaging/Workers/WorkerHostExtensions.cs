using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Serilog;

namespace BuildingBlocks.Messaging.Workers;

/// <summary>
/// The host shape every worker shares: a minimal WebApplication that exists to run consumers and
/// exposes only /health and /health/ready (docs/coding-standards.md requires both, and the
/// compose healthcheck hits the latter).
/// </summary>
public static class WorkerHostExtensions
{
    public static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(30);

    /// <summary>
    /// Serilog (console and Seq, tagged with <paramref name="serviceName"/>), a 30 s graceful
    /// shutdown, and the Service Bus clients. The caller adds MassTransit and its health checks.
    /// </summary>
    public static WebApplicationBuilder AddWorkerHost(this WebApplicationBuilder builder, string serviceName)
    {
        builder.AddWorkerHostCore(serviceName);
        builder.Services.AddServiceBusClients();
        return builder;
    }

    /// <summary>
    /// The same host shape without Service Bus: Serilog and the 30 s graceful shutdown only, for a
    /// worker that consumes something else (Workers.Notification pulls from Event Grid).
    /// </summary>
    public static WebApplicationBuilder AddWorkerHostCore(this WebApplicationBuilder builder, string serviceName)
    {
        builder.Host.UseSerilog((context, services, configuration) => configuration
            .ReadFrom.Configuration(context.Configuration)
            .ReadFrom.Services(services)
            .Enrich.FromLogContext()
            .Enrich.WithProperty("Service", serviceName)
            .WriteTo.Console()
            .WriteTo.Seq(context.Configuration["Seq:ServerUrl"] ?? "http://localhost:5341"));

        // Graceful shutdown (docs/coding-standards.md): give an in-flight message up to 30s to
        // finish. MassTransit stops the receive endpoint first; if a consumer still can't finish,
        // its ConsumeContext.CancellationToken fires (every HTTP call receives it) and the
        // message's lock is abandoned, so Service Bus redelivers it instead of it being lost.
        // Workers.Notification's pull loop instead releases what it received but didn't handle.
        builder.Services.Configure<HostOptions>(options => options.ShutdownTimeout = ShutdownTimeout);
        return builder;
    }

    /// <summary>/health (liveness: runs no checks) and /health/ready (checks tagged "ready"), and
    /// nothing else.</summary>
    public static WebApplication MapWorkerHealthEndpoints(this WebApplication app)
    {
        app.MapHealthChecks("/health", new HealthCheckOptions
        {
            Predicate = _ => false,
        });
        app.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = check => check.Tags.Contains("ready"),
        });
        return app;
    }
}
