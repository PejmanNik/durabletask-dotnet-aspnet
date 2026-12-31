using DurableTask.AspNetCore.Utilize;
using Microsoft.DurableTask.Worker;
using Microsoft.Extensions.DependencyInjection;

#pragma warning disable IDE0130
namespace DurableTask.AspNetCore;

public static class DurableTaskWorkerBuilderExtensions
{
    public static IDurableTaskWorkerBuilder UseSelfHosted(this IDurableTaskWorkerBuilder builder)
    {
        builder.Services.AddSingleton(new SelfHostedWorkerRegistration(builder.Name));
        return builder.UseBuildTarget<SelfHostedDurableTaskWorker>();
    }
}
