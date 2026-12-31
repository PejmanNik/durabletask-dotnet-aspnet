namespace DurableTask.AspNetCore.Utilize;

/// <summary>
/// Carries the name of the self-hosted worker, so the shared services can read its named options.
/// </summary>
internal sealed record SelfHostedWorkerRegistration(string Name);
