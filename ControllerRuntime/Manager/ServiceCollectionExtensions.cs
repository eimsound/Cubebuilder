using ControllerRuntime.Cache;
using ControllerRuntime.Client;
using k8s;
using KubeMachinery.Schema;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ControllerRuntime.Manager;

/// <summary>
/// <see cref="Microsoft.Extensions.DependencyInjection"/> and <see cref="Microsoft.Extensions.Hosting"/>
/// integration for running a controller-runtime <see cref="IManager"/> inside a .NET Generic Host.
/// </summary>
public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddControllerRuntimeManager(
        this IServiceCollection services,
        Action<ManagerOptions>? configure = null,
        KubernetesClientConfiguration? config = null)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddSingleton<IManager>(sp =>
        {
            var options = new ManagerOptions
            {
                LoggerFactory = sp.GetService<ILoggerFactory>()
            };
            configure?.Invoke(options);
            return new Manager(config, options);
        });

        RegisterSharedServices(services);
        return services;
    }

    public static IServiceCollection AddControllerRuntimeManager(
        this IServiceCollection services,
        IManager manager)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(manager);

        services.AddSingleton(manager);
        RegisterSharedServices(services);
        return services;
    }

    private static void RegisterSharedServices(IServiceCollection services)
    {
        services.AddSingleton(sp => sp.GetRequiredService<IManager>().Client);
        services.AddSingleton(sp => sp.GetRequiredService<IManager>().Cache);
        services.AddSingleton(sp => sp.GetRequiredService<IManager>().Scheme);
        services.AddHostedService<ManagerHostedService>();
    }

    private sealed class ManagerHostedService(IManager manager) : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
            manager.StartAsync(stoppingToken);
    }
}
