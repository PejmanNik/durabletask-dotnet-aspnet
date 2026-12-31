using System.Reflection;
using DurableTask.AspNetCore.Utilize;
using DurableTask.Core;
using DurableTask.Core.Entities;
using DurableTask.Core.History;
using DurableTask.Core.Query;
using DurableTask.Core.Settings;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Converters;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Moq;
using Newtonsoft.Json;

namespace DurableTask.AspNetCore.Tests;

public class ClientOperationsTests
{
    private readonly Mock<IBackend> backend = new();
    private readonly SelfHostedDurableTaskClient client;

    public ClientOperationsTests()
    {
        client = new SelfHostedDurableTaskClient(
            "test",
            new TaskHubClient(backend.Object),
            Mock.Of<IOptionsMonitor<DurableTaskClientOptions>>(
                m => m.Get(It.IsAny<string>()) == new DurableTaskClientOptions()));
        backend.Setup(b => b.PurgeInstanceStateAsync(It.IsAny<string>())).ReturnsAsync(new Core.PurgeResult(1));
    }

    // root -> running child -> completed grandchild
    private void SetupTree()
    {
        Setup("root", OrchestrationStatus.Running, "child");
        Setup("child", OrchestrationStatus.Running, "grandchild");
        Setup("grandchild", OrchestrationStatus.Completed);
    }

    private OrchestrationState Setup(string id, OrchestrationStatus status, params string[] children)
    {
        var state = State(id, status);
        backend.Setup(b => b.GetOrchestrationStateAsync(id, It.IsAny<bool>())).ReturnsAsync([state]);
        backend.Setup(b => b.GetOrchestrationStateAsync(id, It.IsAny<string>())).ReturnsAsync(state);
        backend.Setup(b => b.GetOrchestrationHistoryAsync(id, "exec")).ReturnsAsync(JsonConvert.SerializeObject(
            children.Select(c => new SubOrchestrationInstanceCreatedEvent(0) { InstanceId = c })));
        return state;
    }

    private static OrchestrationState State(string id, OrchestrationStatus status) => new()
    {
        Name = "name",
        Version = "1.0",
        Input = "{\"a\":1}",
        OrchestrationStatus = status,
        OrchestrationInstance = new OrchestrationInstance { InstanceId = id, ExecutionId = "exec" }
    };

    [Theory]
    [InlineData(true, new[] { "root", "child" })]
    [InlineData(false, new[] { "root" })]
    public async Task Terminate_ShouldOnlyReachRunningDescendantsWhenRecursive(bool recursive, string[] expected)
    {
        SetupTree();
        var terminated = new List<string>();
        backend.Setup(b => b.ForceTerminateTaskOrchestrationAsync(It.IsAny<string>(), It.IsAny<string>()))
            .Callback((string id, string _) => terminated.Add(id)).Returns(Task.CompletedTask);

        await client.TerminateInstanceAsync("root", new TerminateInstanceOptions(Recursive: recursive));

        Assert.Equal(expected, terminated);
    }

    [Fact]
    public async Task Purge_WhenRecursive_ShouldSkipRunningDescendantsAndDeleteTheParentLast()
    {
        SetupTree();
        var purged = new List<string>();
        backend.Setup(b => b.PurgeInstanceStateAsync(It.IsAny<string>()))
            .Callback((string id) => purged.Add(id)).ReturnsAsync(new Core.PurgeResult(1));

        var result = await client.PurgeInstanceAsync("root", new PurgeInstanceOptions(Recursive: true));

        Assert.Equal(["grandchild", "root"], purged);
        Assert.Equal(2, result.PurgedInstanceCount);
    }

    [Fact]
    public async Task PurgeAll_WhenRecursive_ShouldThrow()
    {
        await Assert.ThrowsAsync<NotSupportedException>(() =>
            client.PurgeAllInstancesAsync(new PurgeInstancesFilter(), new PurgeInstanceOptions(Recursive: true)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Restart_ShouldReuseTheSerializedInput(bool newId)
    {
        Setup("id", OrchestrationStatus.Completed);
        TaskMessage? sent = null;
        backend.Setup(b => b.CreateTaskOrchestrationAsync(It.IsAny<TaskMessage>(), It.IsAny<OrchestrationStatus[]>()))
            .Callback((TaskMessage m, OrchestrationStatus[] _) => sent = m).Returns(Task.CompletedTask);

        var id = await client.RestartAsync("id", newId);

        var started = Assert.IsType<ExecutionStartedEvent>(sent!.Event);
        Assert.Equal(("name", "1.0", "{\"a\":1}"), (started.Name, started.Version, started.Input));
        Assert.Equal(id, sent.OrchestrationInstance.InstanceId);
        Assert.Equal(!newId, id == "id");
    }

    [Fact]
    public async Task Restart_WhenRunningOrMissing_ShouldThrow()
    {
        Setup("id", OrchestrationStatus.Running);
        backend.Setup(b => b.GetOrchestrationStateAsync("missing", It.IsAny<bool>())).ReturnsAsync([null!]);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RestartAsync("id"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RestartAsync("missing"));
    }

    [Fact]
    public async Task Rewind_ShouldCallTheBackendOnlyForFailedInstances()
    {
        Setup("failed", OrchestrationStatus.Failed);
        Setup("done", OrchestrationStatus.Completed);
        backend.Setup(b => b.RewindTaskOrchestrationAsync("failed", "why")).Returns(Task.CompletedTask);

        await client.RewindInstanceAsync("failed", "why");

        backend.Verify(b => b.RewindTaskOrchestrationAsync("failed", "why"), Times.Once);
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.RewindInstanceAsync("done", "why"));
        await Assert.ThrowsAsync<ArgumentException>(() => client.RewindInstanceAsync("@entity@key", "why"));
    }

    [Fact]
    public async Task ListInstanceIds_ShouldFilterByCompletedTimeAndSkipEmptyPages()
    {
        var now = DateTime.UtcNow;
        OrchestrationState Done(string id, DateTime completed)
        {
            var state = State(id, OrchestrationStatus.Completed);
            state.CompletedTime = completed;
            return state;
        }

        backend.Setup(b => b.GetOrchestrationWithQueryAsync(
                It.Is<Core.Query.OrchestrationQuery>(q => q.ContinuationToken == null), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrchestrationQueryResult([Done("old", now.AddDays(-2))], "next"));
        backend.Setup(b => b.GetOrchestrationWithQueryAsync(
                It.Is<Core.Query.OrchestrationQuery>(q => q.ContinuationToken == "next"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrchestrationQueryResult(
                [Done("new", now), Done("@entity@key", now), State("running", OrchestrationStatus.Running)], "more"));

        var page = await client.ListInstanceIdsAsync(completedTimeFrom: now.AddDays(-1));

        Assert.Equal(["new"], page.Values);
        Assert.Equal("more", page.ContinuationToken);
    }

    [Fact]
    public void History_ShouldRoundTripEveryEventType()
    {
        HistoryEvent[] events =
        [
            new ContinueAsNewEvent(1, "i"), new EventRaisedEvent(1, "i") { Name = "n" }, new EventSentEvent(1),
            new ExecutionCompletedEvent(1, "r", OrchestrationStatus.Failed, new FailureDetails("t", "m", "s", null, true)),
            new ExecutionResumedEvent(1, "r"), new ExecutionRewoundEvent(1, "r"),
            new ExecutionStartedEvent(1, "i") { Name = "n" }, new ExecutionSuspendedEvent(1, "r"),
            new ExecutionTerminatedEvent(1, "i"), new GenericEvent(1, "d"),
            new HistoryStateEvent(1, State("id", OrchestrationStatus.Running)),
            new OrchestratorCompletedEvent(1), new OrchestratorStartedEvent(1),
            new SubOrchestrationInstanceCompletedEvent(1, 2, "r"),
            new SubOrchestrationInstanceCreatedEvent(1) { InstanceId = "c" },
            new SubOrchestrationInstanceFailedEvent(1, 2, "r", "d"), new TaskCompletedEvent(1, 2, "r"),
            new TaskFailedEvent(1, 2, "r", "d", new FailureDetails("t", "m", "s", null, true)),
            new TaskScheduledEvent(1, "n", "v", "i"), new TimerCreatedEvent(1, DateTime.UtcNow),
            new TimerFiredEvent(1, DateTime.UtcNow)
        ];
        var json = JsonConvert.SerializeObject(events);

        var actual = HistoryEventSerializer.Deserialize(json);

        Assert.Equal(events.Select(e => e.GetType()), actual.Select(e => e.GetType()));
        Assert.Equal(json, JsonConvert.SerializeObject(actual));
    }

    [Theory]
    [InlineData(true, 3, null)]
    [InlineData(false, 1, "next")]
    public async Task CleanEntityStorage_ShouldHonorContinueUntilComplete(bool untilComplete, int removed, string? token)
    {
        var queries = new Mock<EntityBackendQueries>();
        queries.Setup(q => q.CleanEntityStorageAsync(
                It.IsAny<EntityBackendQueries.CleanEntityStorageRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((EntityBackendQueries.CleanEntityStorageRequest r, CancellationToken _) =>
                r.ContinuationToken is null
                    ? new EntityBackendQueries.CleanEntityStorageResult { EmptyEntitiesRemoved = 1, ContinuationToken = "next" }
                    : new EntityBackendQueries.CleanEntityStorageResult { EmptyEntitiesRemoved = 2 });
        var entities = new SelfHostedDurableEntityClient(
            backend.Object, queries.Object, JsonDataConverter.Default, "test");

        var result = await entities.CleanEntityStorageAsync(new CleanEntityStorageRequest(), untilComplete);

        Assert.Equal(removed, result.EmptyEntitiesRemoved);
        Assert.Equal(token, result.ContinuationToken);
    }

    [Fact]
    public async Task NamedClient_ShouldUseItsOwnOptions()
    {
        TaskMessage? sent = null;
        backend.Setup(b => b.CreateTaskOrchestrationAsync(It.IsAny<TaskMessage>(), It.IsAny<OrchestrationStatus[]>()))
            .Callback((TaskMessage m, OrchestrationStatus[] _) => sent = m).Returns(Task.CompletedTask);
        var services = new ServiceCollection();
        services.AddSelfHostedDurableTaskHub(backend.Object);
        services.AddDurableTaskClient("named", b => b
            .Configure(o => { o.DefaultVersion = "7"; o.DataConverter = new FixedConverter(); })
            .UseSelfHosted());
        await using var provider = services.BuildServiceProvider();
        var named = provider.GetRequiredService<IDurableTaskClientProvider>().GetClient("named");

        await named.ScheduleNewOrchestrationInstanceAsync("name", "input");

        var started = Assert.IsType<ExecutionStartedEvent>(sent!.Event);
        Assert.Equal(("7", "fixed"), (started.Version, started.Input));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("named")]
    public async Task Worker_ShouldPassVersioningToTheHub(string? name)
    {
        var services = new ServiceCollection();
        services.AddSelfHostedDurableTaskHub(backend.Object);
        services.AddDurableTaskWorker(name ?? Options.DefaultName, b => b
            .UseVersioning(new DurableTaskWorkerOptions.VersioningOptions
            {
                Version = "2.0",
                MatchStrategy = DurableTaskWorkerOptions.VersionMatchStrategy.CurrentOrOlder,
                FailureStrategy = DurableTaskWorkerOptions.VersionFailureStrategy.Fail
            })
            .UseSelfHosted());
        await using var provider = services.BuildServiceProvider();

        var hub = provider.GetRequiredService<TaskHubWorker>();

        // TaskHubWorker does not expose its settings
        var settings = (VersioningSettings?)typeof(TaskHubWorker)
            .GetField("versioningSettings", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(hub);
        Assert.Equal("2.0", settings?.Version);
        Assert.Equal(VersioningSettings.VersionMatchStrategy.CurrentOrOlder, settings?.MatchStrategy);
        Assert.Equal(VersioningSettings.VersionFailureStrategy.Fail, settings?.FailureStrategy);
    }

    private sealed class FixedConverter : Microsoft.DurableTask.DataConverter
    {
        public override string? Serialize(object? value) => "fixed";
        public override object? Deserialize(string? data, Type targetType) => null;
    }

    public interface IBackend : IOrchestrationService, IOrchestrationServiceClient,
        IOrchestrationServiceQueryClient, IOrchestrationServicePurgeClient
    {
        Task RewindTaskOrchestrationAsync(string instanceId, string reason);
    }
}
