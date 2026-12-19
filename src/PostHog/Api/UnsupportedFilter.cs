using System.Text.Json;

namespace PostHog.Api;

/// <summary>
/// A filter whose type this SDK can't evaluate locally, such as <c>person_metadata</c> or a type added after the SDK
/// shipped. Local evaluation treats it as inconclusive.
/// </summary>
/// <param name="Definition">The filter as received, kept so it serializes back unchanged.</param>
internal sealed record UnsupportedFilter(JsonElement Definition) : Filter
{
    /// <summary>
    /// Whether the filter's <c>type</c> was omitted, JSON <c>null</c>, or an empty string. The flags service can't
    /// parse such a filter at all, so in a flag condition it makes the whole flag inconclusive instead of only
    /// itself.
    /// </summary>
    public bool MissingType { get; init; }

    // Compare the JSON text, so a reloaded definition equals the one it replaces.
    public bool Equals(UnsupportedFilter? other)
        => other is not null && Definition.GetRawText() == other.Definition.GetRawText();

    public override int GetHashCode() => StringComparer.Ordinal.GetHashCode(Definition.GetRawText());
}
