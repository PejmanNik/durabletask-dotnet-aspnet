using DurableTask.Core;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DurableTask.AspNetCore;

internal sealed class SelfHostedDurableTaskWorker : DurableTaskWorker
{
    private readonly IDurableTaskFactory2 factory;
    private readonly IWorkerDispatcherMiddleware middleware;
    private readonly TaskHubWorker worker;
    private readonly DurableTaskWorkerOptions options;
    private readonly ILogger<SelfHostedDurableTaskWorker> logger;

    public SelfHostedDurableTaskWorker(
        string? name,
        IDurableTaskFactory2 factory,
        TaskHubWorker taskHubWorker,
        IWorkerDispatcherMiddleware middleware,
        IOptionsMonitor<DurableTaskWorkerOptions> options,
        ILogger<SelfHostedDurableTaskWorker> logger)
        : base(name, factory)
    {
        worker = taskHubWorker;
        this.middleware = middleware;
        this.factory = factory;
        this.options = options.Get(Name);
        this.logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken cancellationToken)
    {
        WarnAboutConcurrencyOptions();

        worker.AddOrchestrationDispatcherMiddleware((context, next) =>
            middleware.OrchestrationMiddleware(factory, context, next));
        worker.AddActivityDispatcherMiddleware((context, next) =>
            middleware.ActivityMiddleware(factory, context, next));
        worker.AddEntityDispatcherMiddleware((context, next) =>
            middleware.EntityMiddleware(factory, context, next));

        await worker.StartAsync().WaitAsync(cancellationToken);
    }

    private void WarnAboutConcurrencyOptions()
    {
        // the dispatchers read their limits from the orchestration service, so these options have no effect
        var defaults = new DurableTaskWorkerOptions.ConcurrencyOptions();
        var configured = options.Concurrency;

        if (configured.MaximumConcurrentActivityWorkItems != defaults.MaximumConcurrentActivityWorkItems
            || configured.MaximumConcurrentOrchestrationWorkItems != defaults.MaximumConcurrentOrchestrationWorkItems
            || configured.MaximumConcurrentEntityWorkItems != defaults.MaximumConcurrentEntityWorkItems)
        {
            logger.LogWarning(
                "DurableTaskWorkerOptions.Concurrency is ignored by the self-hosted worker. " +
                "Set the concurrency limits on the orchestration service instead.");
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);

        try
        {
            // stop fetching new work and drain in-flight work items; no-op if the worker never started
            await worker.StopAsync().WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // the host shutdown timeout elapsed before the drain completed
        }
    }
}