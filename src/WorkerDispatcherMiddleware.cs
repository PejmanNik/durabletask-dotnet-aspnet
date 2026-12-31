using DurableTask.AspNetCore.Extensions;
using DurableTask.AspNetCore.Utilize;
using DurableTask.Core;
using DurableTask.Core.Command;
using DurableTask.Core.Entities;
using DurableTask.Core.Entities.OperationFormat;
using DurableTask.Core.History;
using DurableTask.Core.Middleware;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Worker;
using Microsoft.DurableTask.Worker.Shims;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DurableTask.AspNetCore;

internal interface IWorkerDispatcherMiddleware
{
    Task ActivityMiddleware(IDurableTaskFactory2 factory, DispatchMiddlewareContext context, Func<Task> next);
    Task OrchestrationMiddleware(IDurableTaskFactory2 factory, DispatchMiddlewareContext context, Func<Task> next);
    Task EntityMiddleware(IDurableTaskFactory2 factory, DispatchMiddlewareContext context, Func<Task> next);
}

internal sealed class WorkerDispatcherMiddleware : IWorkerDispatcherMiddleware
{
    private readonly IServiceProvider serviceProvider;
    private readonly DurableTaskShimFactory taskShimFactory;
    private readonly ILogger logger;

    public WorkerDispatcherMiddleware(
        IServiceProvider serviceProvider,
        ILoggerFactory loggerFactory,
        IOptionsMonitor<DurableTaskWorkerOptions> options,
        SelfHostedWorkerRegistration? registration = null)
    {
        taskShimFactory = new DurableTaskShimFactory(
            options.Get(registration?.Name ?? Options.DefaultName), loggerFactory);
        this.serviceProvider = serviceProvider;
        logger = loggerFactory.CreateLogger<WorkerDispatcherMiddleware>();
    }

    public async Task ActivityMiddleware(
        IDurableTaskFactory2 factory,
        DispatchMiddlewareContext context,
        Func<Task> next)
    {
        var instance = context.GetProperty<OrchestrationInstance>();
        var scheduledEvent = context.GetProperty<TaskScheduledEvent>();
        var coreTaskActivity = context.GetProperty<TaskActivity>();

        if (scheduledEvent.Name is null)
            throw new InvalidOperationException($"{nameof(TaskScheduledEvent)}.Name is null.");

        if (coreTaskActivity is not ShimTaskActivity shimTaskActivity)
            throw new InvalidOperationException($"{nameof(TaskActivity)} is not {nameof(ShimTaskActivity)}.");

        await using var scope = serviceProvider.CreateAsyncScope();
        if (!factory.TryCreateActivity(scheduledEvent.Name, scope.ServiceProvider, out var activity))
        {
            var failure = CreateNotFoundFailure("Activity", scheduledEvent.Name);
            context.SetProperty(new ActivityExecutionResult
            {
                ResponseEvent = new TaskFailedEvent(
                    -1, scheduledEvent.EventId, failure.ErrorMessage, null, failure)
            });
            return;
        }

        var taskActivity = taskShimFactory.CreateActivity(scheduledEvent.Name, activity);
        var taskContext = new TaskContext(instance);

        // The durable task library, does not provide a way to handle
        // task activity execution directly in middleware (unlike orchestrations)
        // so we need to inject the actual execution function into the shim
        shimTaskActivity.SetExecutionFunction(() => taskActivity.RunAsync(taskContext, scheduledEvent.Input));

        await next();
    }

    public async Task OrchestrationMiddleware(
        IDurableTaskFactory2 factory,
        DispatchMiddlewareContext context,
        Func<Task> next)
    {
        await using var scope = serviceProvider.CreateAsyncScope();

        var result = ExecuteOrchestration(
            factory,
            scope.ServiceProvider,
            context.GetProperty<OrchestrationRuntimeState>(),
            context.GetProperty<TaskOrchestrationEntityParameters>());

        context.SetProperty(result);
        await next();
    }

    public async Task EntityMiddleware(IDurableTaskFactory2 factory, DispatchMiddlewareContext context, Func<Task> next)
    {
        await using var scope = serviceProvider.CreateAsyncScope();

        var result = await ExecuteEntityBatchAsync(
            factory,
            scope.ServiceProvider,
            context.GetProperty<EntityBatchRequest>());

        context.SetProperty(result);
        await next();
    }

    private OrchestratorExecutionResult ExecuteOrchestration(
        IDurableTaskFactory2 factory,
        IServiceProvider services,
        OrchestrationRuntimeState runtimeState,
        TaskOrchestrationEntityParameters? entityParameters)
    {
        if (!factory.TryCreateOrchestrator(runtimeState.Name, services, out var orchestrator))
        {
            var failure = CreateNotFoundFailure("Orchestrator", runtimeState.Name);
            return new OrchestratorExecutionResult
            {
                Actions =
                [
                    new OrchestrationCompleteOrchestratorAction
                    {
                        Id = -1,
                        OrchestrationStatus = OrchestrationStatus.Failed,
                        Result = failure.ErrorMessage,
                        FailureDetails = failure
                    }
                ]
            };
        }

        var parent = runtimeState.ParentInstance switch
        {
            { } p => new ParentOrchestrationInstance(new TaskName(p.Name), p.OrchestrationInstance.InstanceId),
            _ => null
        };

        var taskOrchestration = taskShimFactory.CreateOrchestration(runtimeState.Name, orchestrator, parent);
        return new TaskOrchestrationExecutor(
                runtimeState,
                taskOrchestration,
                BehaviorOnContinueAsNew.Carryover,
                entityParameters,
                ErrorPropagationMode.UseFailureDetails)
            .Execute();
    }

    private async Task<EntityBatchResult> ExecuteEntityBatchAsync(
        IDurableTaskFactory2 factory,
        IServiceProvider services,
        EntityBatchRequest request)
    {
        var entityId = EntityId.Parse(request.InstanceId);

        if (!factory.TryCreateEntity(entityId.Name, services, out var entity))
        {
            // fail every operation in the batch and leave the entity state untouched
            var failure = CreateNotFoundFailure("Entity", entityId.Name);
            return new EntityBatchResult
            {
                Results = (request.Operations ?? [])
                    .Select(_ => new OperationResult { FailureDetails = failure })
                    .ToList(),
                Actions = [],
                EntityState = request.EntityState
            };
        }

        return await taskShimFactory
            .CreateEntity(entityId.Name, entity, entityId)
            .ExecuteOperationBatchAsync(request);
    }

    private FailureDetails CreateNotFoundFailure(string taskType, string? name)
    {
        var kind = taskType.ToLowerInvariant();
        logger.LogError("No {Kind} task named '{Name}' is registered with this worker.", kind, name);

        return new FailureDetails(
            $"{taskType}TaskNotFound",
            $"No {kind} task named '{name}' was found.",
            stackTrace: null,
            innerFailure: null,
            isNonRetriable: true);
    }
}