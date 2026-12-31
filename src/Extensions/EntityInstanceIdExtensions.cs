using Microsoft.DurableTask.Entities;

namespace DurableTask.AspNetCore.Extensions;

internal static class EntityInstanceIdExtensions
{
    public static Core.Entities.EntityId ToCore(this EntityInstanceId id)
    {
        return new Core.Entities.EntityId(id.Name, id.Key);
    }

    public static EntityInstanceId ToExtended(this Core.Entities.EntityId id)
    {
        return new EntityInstanceId(id.Name, id.Key);
    }

    extension(Core.Entities.EntityId)
    {
        /// <summary>
        /// Parses an entity instance ID in the "@name@key" format. Names cannot contain '@', but keys can.
        /// </summary>
        /// <exception cref="InvalidOperationException">The instance ID is missing or malformed.</exception>
        public static Core.Entities.EntityId Parse(string? instanceId)
        {
            try
            {
                return Core.Entities.EntityId.FromString(instanceId ?? string.Empty);
            }
            catch (ArgumentException e)
            {
                throw new InvalidOperationException($"Entity instance ID '{instanceId}' is invalid.", e);
            }
        }
    }
}
