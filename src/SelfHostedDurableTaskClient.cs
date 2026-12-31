using DurableTask.AspNetCore.Extensions;
using DurableTask.AspNetCore.Utilize;
using DurableTask.Core;
using DurableTask.Core.Entities;
using DurableTask.Core.History;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Runtime.CompilerServices;

namespace DurableTask.AspNetCore;

// based on durabletask-dotnet/src/Client/OrchestrationServiceClientShim/ShimDurableTaskClient.cs
internal sealed class SelfHostedDurableTaskClient : DurableTaskClient
{
    private readonly TaskHubClient client;
    private readonly DurableTaskClientOptions options;
    private SelfHostedDurableEntityClient? entities;

    public SelfHostedDurableTaskClient(
        string name,
        TaskHubClient client,
        IOptionsMonitor<DurableTaskClientOptions> options,
        ILoggerFactory? loggerFactory = null) : base(name)
    {
        this.options = options.Get(name);

        // the shared TaskHubClient uses the data converter of the default options
        this.client = name == Options.DefaultName
            ? client
            : new TaskHubClient(client.ServiceClient, new CoreDataConverterShim(this.options.DataConverter), loggerFactory);
    }

    public override DurableEntityClient Entities
    {
        get
        {
            if (entities is not null)
            {
                return entities;
            }

            if (!options.EnableEntitySupport)
            {
                throw new InvalidOperationException("Entity support is not enabled.");
            }

            var entityService = As<IEntityOrchestrationService>();
            if (entityService.EntityBackendQueries is null)
            {
                throw new InvalidOperationException("The configured IOrchestrationServiceClient does not support entities.");
            }

            entities = new SelfHostedDurableEntityClient(client.ServiceClient, entityService.EntityBackendQueries, options.DataConverter, Name);
            return entities;
        }
    }

    public override AsyncPageable<OrchestrationMetadata> GetAllInstancesAsync(OrchestrationQuery? filter = null)
    {
        var queryClient = As<Core.Query.IOrchestrationServiceQueryClient>();
        return Pageable.Create(async (continuation, pageSize, cancellation) =>
        {
            var coreQuery = new Core.Query.OrchestrationQuery()
            {
                RuntimeStatus = filter?.Statuses?.Select(x => x.ToCore()).ToArray(),
                CreatedTimeFrom = filter?.CreatedFrom?.UtcDateTime,
                CreatedTimeTo = filter?.CreatedTo?.UtcDateTime,
                TaskHubNames = filter?.TaskHubNames?.ToList(),
                PageSize = pageSize ?? filter?.PageSize ?? OrchestrationQuery.DefaultPageSize,
                ContinuationToken = continuation ?? filter?.ContinuationToken,
                InstanceIdPrefix = filter?.InstanceIdPrefix,
                FetchInputsAndOutputs = filter?.FetchInputsAndOutputs ?? false,
            };

            var result = await queryClient.GetOrchestrationWithQueryAsync(coreQuery, cancellation);

            var metadata = result.OrchestrationState
                .Select(x => CreateMetadata(x, coreQuery.FetchInputsAndOutputs))
                .ToList();

            return new Page<OrchestrationMetadata>(metadata, result.ContinuationToken);
        });
    }

    public override async Task<OrchestrationMetadata?> GetInstancesAsync(string instanceId, bool getInputsAndOutputs = false, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var state = await client.GetOrchestrationStateAsync(instanceId);
        if (state == null)
        {
            return null;
        }

        return CreateMetadata(state, getInputsAndOutputs);
    }

    public override Task RaiseEventAsync(string instanceId, string eventName, object? eventPayload = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        // data converter can handle null payloads
        return client.RaiseEventAsync(CreateOrchestrationInstance(instanceId), eventName, eventPayload!);
    }

    public override Task ResumeInstanceAsync(string instanceId, string? reason = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return client.ResumeInstanceAsync(CreateOrchestrationInstance(instanceId), reason);
    }

    public override async Task<string> ScheduleNewOrchestrationInstanceAsync(TaskName orchestratorName, object? input = null, StartOrchestrationOptions? options = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();

        var version = string.Empty;
        if (options?.Version is { } v)
        {
            version = v;
        }
        else if (!string.IsNullOrEmpty(this.options.DefaultVersion))
        {
            version = this.options.DefaultVersion;
        }

        var dedupeStatuses = options?.DedupeStatuses?
            .Select(s => Enum.Parse<OrchestrationRuntimeStatus>(s, ignoreCase: true).ToCore())
            .ToArray();

        var instance = await client.CreateOrchestrationInstanceAsync(
            orchestratorName.Name,
            version,
            options?.InstanceId ?? Guid.NewGuid().ToString("N"),
            input,
            options?.Tags.ToDictionary(),
            dedupeStatuses,
            options?.StartAt?.UtcDateTime ?? DateTime.UtcNow
            );

        return instance.InstanceId;
    }

    public override Task SuspendInstanceAsync(string instanceId, string? reason = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return client.SuspendInstanceAsync(CreateOrchestrationInstance(instanceId), reason);
    }

    public override async Task<OrchestrationMetadata> WaitForInstanceCompletionAsync(string instanceId, bool getInputsAndOutputs = false, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var state = await client.WaitForOrchestrationAsync(CreateOrchestrationInstance(instanceId), Timeout.InfiniteTimeSpan, cancellation);
        if (state is null)
        {
            // some backends return null instead of throwing when the wait is canceled
            cancellation.ThrowIfCancellationRequested();
            throw new InvalidOperationException($"The backend returned no state for orchestration '{instanceId}'.");
        }

        return CreateMetadata(state, getInputsAndOutputs);
    }

    public override async Task<OrchestrationMetadata> WaitForInstanceStartAsync(string instanceId, bool getInputsAndOutputs = false, CancellationToken cancellation = default)
    {
        while (true)
        {
            var metadata = await GetInstancesAsync(instanceId, getInputsAndOutputs, cancellation)
                ?? throw new InvalidOperationException($"Orchestration with instanceId '{instanceId}' does not exist");

            if (metadata.RuntimeStatus != OrchestrationRuntimeStatus.Pending)
            {
                return metadata;
            }

            await Task.Delay(TimeSpan.FromSeconds(1), cancellation);
        }
    }

    public override async Task TerminateInstanceAsync(string instanceId, TerminateInstanceOptions? options = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var reason = this.options.DataConverter.Serialize(options?.Output);

        // terminate can handle null payloads
        await client.TerminateInstanceAsync(CreateOrchestrationInstance(instanceId), reason!);

        if (options?.Recursive != true)
        {
            return;
        }

        await foreach (var (id, state) in GetDescendantsAsync(instanceId, cancellation))
        {
            // a sub-orchestration that was just scheduled may not have a state yet
            if (state is null || !state.OrchestrationStatus.IsTerminal())
            {
                await client.TerminateInstanceAsync(CreateOrchestrationInstance(id), reason!);
            }
        }
    }

    public override async Task<Microsoft.DurableTask.Client.PurgeResult> PurgeInstanceAsync(string instanceId, PurgeInstanceOptions? options = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var purgeClient = As<IOrchestrationServicePurgeClient>();

        // the sub-orchestrations are only known from the history, so collect them before deleting it
        var descendants = new List<string>();
        if (options?.Recursive == true)
        {
            await foreach (var (id, state) in GetDescendantsAsync(instanceId, cancellation))
            {
                if (state is not null && state.OrchestrationStatus.IsTerminal())
                {
                    descendants.Add(id);
                }
            }
        }

        var deleted = 0;

        // delete the parent last, so a failed purge can be retried
        foreach (var id in descendants.AsEnumerable().Reverse().Append(instanceId))
        {
            cancellation.ThrowIfCancellationRequested();
            deleted += (await purgeClient.PurgeInstanceStateAsync(id)).DeletedInstanceCount;
        }

        return new Microsoft.DurableTask.Client.PurgeResult(deleted);
    }

    public override async Task<Microsoft.DurableTask.Client.PurgeResult> PurgeAllInstancesAsync(PurgeInstancesFilter filter, PurgeInstanceOptions? options = null, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (options?.Recursive == true)
        {
            throw new NotSupportedException(
                "Recursive purge is only supported for a single instance. Use PurgeInstanceAsync instead.");
        }

        var result = await As<IOrchestrationServicePurgeClient>().PurgeInstanceStateAsync(new DurableTask.Core.PurgeInstanceFilter(
            filter.CreatedFrom?.UtcDateTime ?? DateTime.MinValue,
            filter.CreatedTo?.UtcDateTime,
            filter.Statuses?.Select(x => x.ToCore()).ToArray()
        ));

        return result.ToExpanded();
    }

    public override async Task<string> RestartAsync(string instanceId, bool restartWithNewInstanceId = false, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        var state = await GetRequiredStateAsync(instanceId);

        if (!restartWithNewInstanceId && !state.OrchestrationStatus.IsTerminal())
        {
            throw new InvalidOperationException(
                $"Orchestration '{instanceId}' cannot be restarted with the same ID while its status is {state.OrchestrationStatus}.");
        }

        var instance = new OrchestrationInstance
        {
            InstanceId = restartWithNewInstanceId ? Guid.NewGuid().ToString("N") : instanceId,
            ExecutionId = Guid.NewGuid().ToString("N")
        };

        // state.Input is already serialized, so bypass TaskHubClient, which would serialize it again
        await client.ServiceClient.CreateTaskOrchestrationAsync(
            new TaskMessage
            {
                OrchestrationInstance = instance,
                Event = new ExecutionStartedEvent(-1, state.Input)
                {
                    Name = state.Name,
                    Version = state.Version,
                    Tags = state.Tags,
                    OrchestrationInstance = instance
                }
            },
            [OrchestrationStatus.Pending, OrchestrationStatus.Running, OrchestrationStatus.Suspended]);

        return instance.InstanceId;
    }

    public override async Task RewindInstanceAsync(string instanceId, string reason, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        if (instanceId.StartsWith('@'))
        {
            throw new ArgumentException("Entities cannot be rewound.", nameof(instanceId));
        }

        // rewind is not part of the Core interfaces, but backends such as Azure Storage expose this method
        var method = client.ServiceClient.GetType()
            .GetMethod("RewindTaskOrchestrationAsync", [typeof(string), typeof(string)]);
        if (method is null || !typeof(Task).IsAssignableFrom(method.ReturnType))
        {
            throw new NotImplementedException(
                $"{client.ServiceClient.GetType()} does not support rewinding orchestrations.");
        }

        var state = await GetRequiredStateAsync(instanceId);
        if (state.OrchestrationStatus != OrchestrationStatus.Failed)
        {
            throw new InvalidOperationException(
                $"Only failed orchestrations can be rewound, but the status of '{instanceId}' is {state.OrchestrationStatus}.");
        }

        await method.CreateDelegate<Func<string, string, Task>>(client.ServiceClient)(instanceId, reason);
    }

    public override async Task<IList<HistoryEvent>> GetOrchestrationHistoryAsync(string instanceId, CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return await GetHistoryAsync(await GetRequiredStateAsync(instanceId));
    }

    public override async Task<Page<string>> ListInstanceIdsAsync(
        IEnumerable<OrchestrationRuntimeStatus>? runtimeStatus = null,
        DateTimeOffset? completedTimeFrom = null,
        DateTimeOffset? completedTimeTo = null,
        int pageSize = 100,
        string? lastInstanceKey = null,
        CancellationToken cancellation = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(pageSize);

        var queryClient = As<Core.Query.IOrchestrationServiceQueryClient>();
        var statuses = runtimeStatus?.Select(x => x.ToCore()).ToArray();
        var continuationToken = lastInstanceKey;

        while (true)
        {
            cancellation.ThrowIfCancellationRequested();
            var result = await queryClient.GetOrchestrationWithQueryAsync(
                new Core.Query.OrchestrationQuery
                {
                    RuntimeStatus = statuses,
                    PageSize = pageSize,
                    ContinuationToken = continuationToken,
                    FetchInputsAndOutputs = false
                },
                cancellation);

            // backends cannot filter on the completed time, so it is done here
            var ids = result.OrchestrationState
                .Where(s => !s.OrchestrationInstance.InstanceId.StartsWith('@'))
                .Where(s => s.IsCompletedWithin(completedTimeFrom, completedTimeTo))
                .Select(s => s.OrchestrationInstance.InstanceId)
                .ToList();
            continuationToken = result.ContinuationToken;

            // skip pages where nothing matched, so an empty page always means the end
            if (ids.Count > 0 || continuationToken is null)
            {
                return new Page<string>(ids, continuationToken);
            }
        }
    }

    public override ValueTask DisposeAsync()
    {
        return ValueTask.CompletedTask;
    }

    private T As<T>()
    {
        if (client.ServiceClient is not T t)
        {
            throw new NotSupportedException($"Provided IOrchestrationServiceClient does not implement {typeof(T)}.");
        }

        return t;
    }

    private async Task<OrchestrationState> GetRequiredStateAsync(string instanceId)
    {
        return await client.GetOrchestrationStateAsync(instanceId)
            ?? throw new ArgumentException($"Orchestration '{instanceId}' does not exist.", nameof(instanceId));
    }

    private async Task<IList<HistoryEvent>> GetHistoryAsync(OrchestrationState state)
    {
        var json = await client.ServiceClient.GetOrchestrationHistoryAsync(
            state.OrchestrationInstance.InstanceId, state.OrchestrationInstance.ExecutionId);

        return HistoryEventSerializer.Deserialize(json);
    }

    /// <summary>
    /// Walks the sub-orchestrations recorded in the current history, parents before children.
    /// Each instance is returned before its own history is read.
    /// </summary>
    private async IAsyncEnumerable<(string InstanceId, OrchestrationState? State)> GetDescendantsAsync(
        string instanceId,
        [EnumeratorCancellation] CancellationToken cancellation)
    {
        var visited = new HashSet<string> { instanceId };
        var pending = new Queue<OrchestrationState>();

        if (await client.GetOrchestrationStateAsync(instanceId) is { } root)
        {
            pending.Enqueue(root);
        }

        while (pending.TryDequeue(out var parent))
        {
            cancellation.ThrowIfCancellationRequested();
            foreach (var created in (await GetHistoryAsync(parent)).OfType<SubOrchestrationInstanceCreatedEvent>())
            {
                if (!visited.Add(created.InstanceId))
                {
                    continue;
                }

                var state = await client.GetOrchestrationStateAsync(created.InstanceId);
                yield return (created.InstanceId, state);

                if (state is not null)
                {
                    pending.Enqueue(state);
                }
            }
        }
    }

    private static OrchestrationInstance CreateOrchestrationInstance(string instanceId)
        => new() { InstanceId = instanceId };

    private OrchestrationMetadata CreateMetadata(OrchestrationState state, bool includeInputsAndOutputs)
    {
        return new(state.Name, state.OrchestrationInstance.InstanceId)
        {
            CreatedAt = state.CreatedTime,
            LastUpdatedAt = state.LastUpdatedTime,
            RuntimeStatus = state.OrchestrationStatus.ToExtended(),
            SerializedInput = state.Input,
            SerializedOutput = state.Output,
            SerializedCustomStatus = state.Status,
            Tags = state.Tags?.ToDictionary() ?? [],
            FailureDetails = state.FailureDetails?.ToTaskFailureDetails(),
            DataConverter = includeInputsAndOutputs ? this.options.DataConverter : null,
        };
    }
}