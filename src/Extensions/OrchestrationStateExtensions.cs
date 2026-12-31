using DurableTask.Core;

namespace DurableTask.AspNetCore.Extensions;

internal static class OrchestrationStateExtensions
{
    /// <summary>
    /// Whether the orchestration completed in the given range. Without any bound, every state matches.
    /// </summary>
    public static bool IsCompletedWithin(this OrchestrationState state, DateTimeOffset? from, DateTimeOffset? to)
    {
        if (from is null && to is null)
        {
            return true;
        }

        return state.OrchestrationStatus.IsTerminal()
            && (from is null || state.CompletedTime >= from.Value.UtcDateTime)
            && (to is null || state.CompletedTime <= to.Value.UtcDateTime);
    }
}
