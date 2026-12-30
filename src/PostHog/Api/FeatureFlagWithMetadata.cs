using System.Text.Json.Serialization;

namespace PostHog.Api;

/// <summary>
/// A feature flag as returned by the <c>/flags</c> endpoint.
/// </summary>
/// <remarks>
/// <see cref="Enabled"/>, <see cref="Variant"/> and <see cref="FeatureFlagMetadata.Payload"/> render the flag's
/// <see cref="Value"/> the way records before <c>/flags?v=4</c> carried it. The public API and events read those.
/// </remarks>
[JsonConverter(typeof(FeatureFlagResultJsonConverter))]
internal record FeatureFlagResult
{
    /// <summary>
    /// The key of the feature flag.
    /// </summary>
    public string Key { get; init; } = null!;

    /// <summary>
    /// Indicates whether the feature flag is enabled.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// The variant of the feature flag, if any.
    /// </summary>
    public string? Variant { get; init; }

    /// <summary>
    /// The reason for the evaluation of the feature flag.
    /// </summary>
    public EvaluationReason Reason { get; init; } = null!;

    /// <summary>
    /// Metadata associated with the feature flag.
    /// </summary>
    public FeatureFlagMetadata Metadata { get; init; } = null!;

    /// <summary>
    /// Whether the flag failed evaluation due to a transient error.
    /// </summary>
    public bool? Failed { get; init; }

    /// <summary>
    /// The typed value: a <see cref="bool"/>, a <see cref="string"/>, or a <see cref="System.Text.Json.JsonElement"/>
    /// for a number or object. <c>null</c> when the flag has no value, failed, or could not be read.
    /// </summary>
    public object? Value { get; init; }

    /// <summary>
    /// Whether the record has a <c>value</c> member, which only servers that support <c>/flags?v=4</c> send.
    /// </summary>
    public bool HasTypedValue { get; init; }

    /// <summary>
    /// The path of the known field whose JSON type is wrong, such as <c>metadata.id</c>, which makes the record
    /// unreadable. Such a record reads as a disabled flag. <c>null</c> for a readable record.
    /// </summary>
    public string? UnreadableField { get; init; }
}

/// <summary>
/// The reason for the evaluation of the feature flag.
/// </summary>
internal record EvaluationReason
{
    /// <summary>
    /// The code representing the reason.
    /// </summary>
    public string? Code { get; init; } = null!;

    /// <summary>
    /// A description of the reason.
    /// </summary>
    public string? Description { get; init; } = null!;

    /// <summary>
    /// The index of the condition that matched.
    /// </summary>
    public int? ConditionIndex { get; init; }
}

/// <summary>
/// Metadata associated with the feature flag.
/// </summary>
internal record FeatureFlagMetadata
{
    /// <summary>
    /// The ID of the feature flag.
    /// </summary>
    public int? Id { get; init; }

    /// <summary>
    /// The version of the feature flag.
    /// </summary>
    public int? Version { get; init; }

    /// <summary>
    /// The payload of the feature flag.
    /// </summary>
    public string? Payload { get; init; }

    /// <summary>
    /// A description of the feature flag.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// Whether the feature flag is linked to an experiment. <c>null</c> when the server does not
    /// report the field (older deployments).
    /// </summary>
    public bool? HasExperiment { get; init; }

    /// <summary>
    /// The version of the flag's configuration format. Always 1 for a record without a typed value.
    /// </summary>
    public int? ConfigVersion { get; init; }

    /// <summary>
    /// The type of the rule that produced the result, if any.
    /// </summary>
    public string? RuleType { get; init; }

    /// <summary>
    /// The ID of the rule that produced the result, if any.
    /// </summary>
    public string? RuleId { get; init; }

    /// <summary>
    /// The key of the assigned variant, if any. It can differ from the flag's value.
    /// </summary>
    public string? VariantKey { get; init; }

    /// <summary>
    /// Whether a variant override on the matched condition produced the result.
    /// </summary>
    public bool? ForcedVariant { get; init; }
}