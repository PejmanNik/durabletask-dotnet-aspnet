using DurableTask.Core.History;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace DurableTask.AspNetCore.Utilize;

/// <summary>
/// Reads the history JSON returned by IOrchestrationServiceClient.GetOrchestrationHistoryAsync.
/// The JSON carries no type names, so the concrete type is resolved from the EventType property.
/// </summary>
internal static class HistoryEventSerializer
{
    private static readonly Dictionary<string, Type> TypesByName =
        HistoryEvent.KnownTypes().ToDictionary(t => t.Name);

    public static IList<HistoryEvent> Deserialize(string? json)
    {
        return string.IsNullOrEmpty(json) ? [] : JArray.Parse(json).Select(ToEvent).ToList();
    }

    private static HistoryEvent ToEvent(JToken token)
    {
        var eventType = token[nameof(HistoryEvent.EventType)]?.ToObject<EventType>()
            ?? throw new InvalidOperationException("The history contains an event without an event type.");

        if (eventType == EventType.ExecutionRewound)
        {
            // Json.NET cannot choose between the constructors of this class
            var rewound = new ExecutionRewoundEvent(-1);
            using var reader = token.CreateReader();
            JsonSerializer.CreateDefault().Populate(reader, rewound);
            return rewound;
        }

        // every class is named "<EventType>Event", except GenericEvent
        var typeName = eventType == EventType.GenericEvent ? nameof(GenericEvent) : $"{eventType}Event";

        return TypesByName.TryGetValue(typeName, out var type)
            ? (HistoryEvent)token.ToObject(type)!
            : throw new InvalidOperationException($"The history contains an unknown event type '{eventType}'.");
    }
}
