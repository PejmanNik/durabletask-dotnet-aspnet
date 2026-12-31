using DurableTask.Core;
using DurableTask.Core.Entities;
using DurableTask.Core.History;
using Microsoft.DurableTask;
using Microsoft.DurableTask.Client;
using Microsoft.DurableTask.Client.Entities;
using Microsoft.DurableTask.Converters;
using Microsoft.DurableTask.Entities;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace DurableTask.AspNetCore.Tests;

public class SelfHostedTests
{
    private readonly Mock<IOrchestrationServiceClient> serviceClient = new();

    private SelfHostedDurableTaskClient CreateClient() => new(
        "test", new TaskHubClient(serviceClient.Object), Monitor(new DurableTaskClientOptions()));

    [Fact]
    public async Task Schedule_ShouldForwardDedupeStatuses()
    {
        OrchestrationStatus[]? sent = null;
        serviceClient
            .Setup(c => c.CreateTaskOrchestrationAsync(It.IsAny<TaskMessage>(), It.IsAny<OrchestrationStatus[]>()))
            .Callback((TaskMessage _, OrchestrationStatus[] statuses) => sent = statuses)
            .Returns(Task.CompletedTask);
        var options = new StartOrchestrationOptions("id")
            .WithDedupeStatuses(OrchestrationRuntimeStatus.Completed, OrchestrationRuntimeStatus.Running);

        await CreateClient().ScheduleNewOrchestrationInstanceAsync("name", null, options);

        Assert.Equal([OrchestrationStatus.Completed, OrchestrationStatus.Running], sent);
    }

    [Fact]
    public async Task WaitForCompletion_WhenAlreadyCanceled_ShouldThrowOperationCanceled()
    {
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateClient().WaitForInstanceCompletionAsync("id", new CancellationToken(true)));
    }

    [Fact]
    public async Task WaitForCompletion_WhenBackendReturnsNullOnCancel_ShouldThrowOperationCanceled()
    {
        using var cts = new CancellationTokenSource();
        serviceClient
            .Setup(c => c.WaitForOrchestrationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .Callback(cts.Cancel)
            .ReturnsAsync((OrchestrationState)null!);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateClient().WaitForInstanceCompletionAsync("id", cts.Token));
    }

    [Fact]
    public async Task WaitForCompletion_ShouldReturnTags()
    {
        serviceClient
            .Setup(c => c.WaitForOrchestrationAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<TimeSpan>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new OrchestrationState
            {
                Name = "name",
                CreatedTime = DateTime.UtcNow,
                LastUpdatedTime = DateTime.UtcNow,
                OrchestrationInstance = new OrchestrationInstance { InstanceId = "id" },
                Tags = new Dictionary<string, string> { ["a"] = "b" }
            });

        var metadata = await CreateClient().WaitForInstanceCompletionAsync("id");

        Assert.Equal("b", metadata.Tags["a"]);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("0", true)]
    [InlineData("5", true)]
    public async Task GetEntity_WithValueTypeState_ShouldReportWhetherStateIsIncluded(string? state, bool included)
    {
        var queries = new Mock<EntityBackendQueries>();
        queries
            .Setup(q => q.GetEntityAsync(
                It.IsAny<EntityId>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EntityBackendQueries.EntityMetadata
            {
                EntityId = new EntityId("counter", "key"),
                SerializedState = state,
                LastModifiedTime = DateTime.UtcNow
            });
        var client = new SelfHostedDurableEntityClient(
            serviceClient.Object, queries.Object, JsonDataConverter.Default, "test");

        var entity = await client.GetEntityAsync<int>(new EntityInstanceId("counter", "key"), included);

        Assert.Equal(included, entity!.IncludesState);
        if (included) Assert.Equal(int.Parse(state!), entity.State);
    }

    [Fact]
    public void AddHub_WithSingleFactory_ShouldShareOneInstance()
    {
        var created = 0;
        var services = new ServiceCollection();
        services.AddSelfHostedDurableTaskHub(_ =>
        {
            created++;
            return CreateBackend().Object;
        });
        using var provider = services.BuildServiceProvider();

        var worker = provider.GetRequiredService<TaskHubWorker>();
        var client = provider.GetRequiredService<TaskHubClient>();

        Assert.Equal(1, created);
        Assert.Same(worker.orchestrationService, client.ServiceClient);
    }

    [Fact]
    public async Task Worker_WhenStopped_ShouldStopTheOrchestrationService()
    {
        var backend = CreateBackend();
        var started = new TaskCompletionSource();
        backend.Setup(b => b.StartAsync()).Callback(started.SetResult).Returns(Task.CompletedTask);
        using var hub = new TaskHubWorker(backend.Object);
        using var worker = new SelfHostedDurableTaskWorker(
            null, Mock.Of<IDurableTaskFactory2>(), hub, Mock.Of<IWorkerDispatcherMiddleware>(),
            Monitor(new DurableTaskWorkerOptions()), NullLogger<SelfHostedDurableTaskWorker>.Instance);

        await worker.StartAsync(CancellationToken.None);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await worker.StopAsync(CancellationToken.None);

        backend.Verify(b => b.StopAsync(false), Times.Once);
    }

    private static IOptionsMonitor<T> Monitor<T>(T options) where T : class
        => Mock.Of<IOptionsMonitor<T>>(m => m.Get(It.IsAny<string>()) == options);

    private static Mock<IBackend> CreateBackend()
    {
        var backend = new Mock<IBackend>();
        backend.Setup(b => b.MaxConcurrentTaskOrchestrationWorkItems).Returns(1);
        backend.Setup(b => b.MaxConcurrentTaskActivityWorkItems).Returns(1);
        backend.Setup(b => b.StopAsync(It.IsAny<bool>())).Returns(Task.CompletedTask);
        return backend;
    }

    public interface IBackend : IOrchestrationService, IOrchestrationServiceClient;
}
