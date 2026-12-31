using DurableTask.AspNetCore.Utilize;
using DurableTask.Core;
using DurableTask.Core.Settings;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Converters;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

#pragma warning disable IDE0130
namespace DurableTask.AspNetCore;

public static class ServiceCollectionExtensions
{
    public static IServiceCollection AddSelfHostedDurableTaskHub<TIOrchestrationService>(
        this IServiceCollection services,
        TIOrchestrationService orchestrationService
    ) where TIOrchestrationService : IOrchestrationService, IOrchestrationServiceClient
    {
        return services.AddSelfHostedDurableTaskHub(_ => orchestrationService, _ => orchestrationService);
    }

    public static IServiceCollection AddSelfHostedDurableTaskHub<TIOrchestrationService>(
        this IServiceCollection services,
        Func<IServiceProvider, TIOrchestrationService> orchestrationServiceFactory)
        where TIOrchestrationService : IOrchestrationService, IOrchestrationServiceClient
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(orchestrationServiceFactory);

        // The worker and the client must share one instance. It is registered through a private holder,
        // so a factory that resolves TIOrchestrationService from the container does not recurse.
        services.AddSingleton(sp => new SharedOrchestrationService<TIOrchestrationService>(orchestrationServiceFactory(sp)));

        return services.AddSelfHostedDurableTaskHub(
            sp => sp.GetRequiredService<SharedOrchestrationService<TIOrchestrationService>>().Instance,
            sp => sp.GetRequiredService<SharedOrchestrationService<TIOrchestrationService>>().Instance);
    }

    public static IServiceCollection AddSelfHostedDurableTaskHub<TIOrchestrationService, TIOrchestrationServiceClient>(
        this IServiceCollection services,
        Func<IServiceProvider, TIOrchestrationService> orchestrationServiceFactory,
        Func<IServiceProvider, TIOrchestrationServiceClient> orchestrationServiceClientFactory)
        where TIOrchestrationService : IOrchestrationService
        where TIOrchestrationServiceClient : IOrchestrationServiceClient
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(orchestrationServiceFactory);
        ArgumentNullException.ThrowIfNull(orchestrationServiceClientFactory);

        return services
            .AddSingleton<IWorkerDispatcherMiddleware, WorkerDispatcherMiddleware>()
            .AddSingleton(sp => new TaskHubClient(
                orchestrationServiceClientFactory(sp),
                BuildDataConverter(sp),
                sp.GetService<ILoggerFactory>())
            )
            .AddSingleton(sp => new TaskHubWorker(
                orchestrationServiceFactory(sp),
                new ShimOrchestrationObjectManager(),
                new ShimActivityObjectManager(),
                BuildVersioningSettings(sp),
                sp.GetService<ILoggerFactory>())
            )
            .AddSingleton(BuildDataConverter)
            .ConfigureAll<DurableTaskWorkerOptions>(o => { o.EnableEntitySupport = true; })
            .ConfigureAll<DurableTaskClientOptions>(o => { o.EnableEntitySupport = true; });
    }

    private static VersioningSettings? BuildVersioningSettings(IServiceProvider sp)
    {
        var name = sp.GetService<SelfHostedWorkerRegistration>()?.Name ?? Options.DefaultName;
        var versioning = sp.GetRequiredService<IOptionsMonitor<DurableTaskWorkerOptions>>().Get(name).Versioning;
        if (versioning is null) return null;

        return new VersioningSettings
        {
            Version = versioning.Version,
            MatchStrategy = versioning.MatchStrategy switch
            {
                DurableTaskWorkerOptions.VersionMatchStrategy.Strict => VersioningSettings.VersionMatchStrategy.Strict,
                DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder => VersioningSettings.VersionMatchStrategy.CurrentOrOlder,
                _ => VersioningSettings.VersionMatchStrategy.None
            },
            FailureStrategy = versioning.FailureStrategy switch
            {
                DurableTaskWorkerOptions.VersionFailureStrategy.Fail => VersioningSettings.VersionFailureStrategy.Fail,
                _ => VersioningSettings.VersionFailureStrategy.Reject
            }
        };
    }

    private static CoreDataConverterShim BuildDataConverter(IServiceProvider sp)
    {
        var options = sp.GetService<IOptions<DurableTaskClientOptions>>();
        if (options?.Value.DataConverter is null) return new CoreDataConverterShim(JsonDataConverter.Default);
        return new CoreDataConverterShim(options.Value.DataConverter);
    }

    private sealed record SharedOrchestrationService<T>(T Instance);
}