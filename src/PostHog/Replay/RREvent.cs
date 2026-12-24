using System.Text.Json.Serialization;

namespace PostHog.Replay;

/// <summary>
/// An rrweb event, sent inside the <c>$snapshot_data</c> of a <c>$snapshot</c> event.
/// </summary>
internal class RREvent
{
    /// <summary>Creates an rrweb event.</summary>
    /// <param name="type">The event type.</param>
    /// <param name="timestamp">Unix time in milliseconds.</param>
    /// <param name="data">The event data, serialized as JSON.</param>
    public RREvent(RREventType type, long timestamp, object? data)
    {
        Type = type;
        Timestamp = timestamp;
        Data = data;
    }

    /// <summary>The event type.</summary>
    [JsonPropertyName("type")]
    public RREventType Type { get; }

    /// <summary>Unix time in milliseconds.</summary>
    [JsonPropertyName("timestamp")]
    public long Timestamp { get; }

    /// <summary>The event data.</summary>
    [JsonPropertyName("data")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public object? Data { get; }
}

/// <summary>Recording metadata: the scene size in device-independent pixels and an href.</summary>
internal sealed class RRMetaEvent(int width, int height, long timestamp, string href)
    : RREvent(RREventType.Meta, timestamp, new Dictionary<string, object> { ["href"] = href, ["width"] = width, ["height"] = height });

/// <summary>A full snapshot: every wireframe of the scene.</summary>
internal sealed class RRFullSnapshotEvent(IReadOnlyList<RRWireframe> wireframes, int initialOffsetTop, int initialOffsetLeft, long timestamp)
    : RREvent(
        RREventType.FullSnapshot,
        timestamp,
        new Dictionary<string, object>
        {
            ["wireframes"] = wireframes,
            ["initialOffset"] = new Dictionary<string, object> { ["top"] = initialOffsetTop, ["left"] = initialOffsetLeft },
        });

/// <summary>Wireframes added, removed or updated since the last snapshot.</summary>
internal sealed class RRIncrementalSnapshotEvent(RRIncrementalMutationData mutationData, long timestamp)
    : RREvent(RREventType.IncrementalSnapshot, timestamp, mutationData);

/// <summary>A touch or mouse interaction.</summary>
internal sealed class RRIncrementalMouseInteractionEvent(RRIncrementalMouseInteractionData data, long timestamp)
    : RREvent(RREventType.IncrementalSnapshot, timestamp, data);

/// <summary>A custom event with a tag and a payload.</summary>
internal sealed class RRCustomEvent(string tag, object payload, long timestamp)
    : RREvent(RREventType.Custom, timestamp, new Dictionary<string, object> { ["tag"] = tag, ["payload"] = payload });

/// <summary>
/// A node of the scene. Screenshot replay sends one <c>"screenshot"</c> wireframe per window.
/// Coordinates are device-independent pixels relative to the scene.
/// </summary>
internal sealed record RRWireframe(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("width")] int Width,
    [property: JsonPropertyName("height")] int Height,
    [property: JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type = null,
    [property: JsonPropertyName("base64"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Base64 = null);

/// <summary>A wireframe that was added or updated.</summary>
internal sealed record RRMutatedNode(
    [property: JsonPropertyName("wireframe")] RRWireframe Wireframe,
    [property: JsonPropertyName("parentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ParentId = null);

/// <summary>A wireframe that was removed.</summary>
internal sealed record RRRemovedNode(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("parentId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ParentId = null);

/// <summary>The data of a mutation incremental snapshot.</summary>
#pragma warning disable CA1822 // Wire constants serialize as instance properties.
internal sealed record RRIncrementalMutationData(
    [property: JsonPropertyName("adds"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RRMutatedNode>? Adds = null,
    [property: JsonPropertyName("removes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RRRemovedNode>? Removes = null,
    [property: JsonPropertyName("updates"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<RRMutatedNode>? Updates = null)
{
    /// <summary>Always <see cref="RRIncrementalSource.Mutation"/>.</summary>
    [JsonPropertyName("source")]
    public RRIncrementalSource Source => RRIncrementalSource.Mutation;
}

/// <summary>The data of a mouse interaction incremental snapshot. Coordinates are scene DIPs.</summary>
internal sealed record RRIncrementalMouseInteractionData(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("type")] RRMouseInteraction Type,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y)
{
    /// <summary>Always <see cref="RRIncrementalSource.MouseInteraction"/>.</summary>
    [JsonPropertyName("source")]
    public RRIncrementalSource Source => RRIncrementalSource.MouseInteraction;

    /// <summary>The pointer type: always 2 (touch), as posthog-android sends.</summary>
    [JsonPropertyName("pointerType")]
    public int PointerType => 2;
}
#pragma warning restore CA1822
