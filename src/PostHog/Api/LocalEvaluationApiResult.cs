using System.Text.Json;
using System.Text.Json.Serialization;
using PostHog.Json;
// System.Text.Json 9+ ships its own JsonStringEnumMemberNameAttribute. Bind to PostHog's,
// which JsonStringEnumMemberNameJsonConverter reads and which is shipped public API.
using JsonStringEnumMemberName = PostHog.Json.JsonStringEnumMemberNameAttribute;
using PostHog.Library;

namespace PostHog.Api;

/// <summary>
/// The API Payload from the <c>/flags/definitions</c> endpoint used to evaluate feature flags
/// locally.
/// </summary>
internal record LocalEvaluationApiResult
{
    /// <summary>
    /// The list of feature flags.
    /// </summary>
    public required IReadOnlyList<LocalFeatureFlag> Flags { get; init; }

    /// <summary>
    /// Property matching semantics for this definition snapshot. Only version 2 enables explicit matching;
    /// missing and other versions retain legacy matching.
    /// </summary>
    [JsonPropertyName("property_matching_version")]
    public int? PropertyMatchingVersion { get; init; }

    /// <summary>
    /// Mappings of group IDs to group type.
    /// </summary>
    [JsonPropertyName("group_type_mapping")]
    public IReadOnlyDictionary<string, string>? GroupTypeMapping { get; init; }

    /// <summary>
    /// A mapping of cohort IDs to a set of filters.
    /// </summary>
    public IReadOnlyDictionary<string, FilterSet>? Cohorts { get; init; }

    /// <summary>
    /// Whether the server gated this project into sending minimal <c>$feature_flag_called</c> events.
    /// <c>null</c> when the server does not report the field (older deployments).
    /// </summary>
    [JsonPropertyName("minimal_flag_called_events")]
    public bool? MinimalFlagCalledEvents { get; init; }

    /// <summary>
    /// Compares this instance to another <see cref="LocalEvaluationApiResult"/> for equality.
    /// </summary>
    /// <remarks>
    /// This is primarily used in unit tests to make it easy to compare expected with actual.
    /// </remarks>
    /// <param name="other">The other <see cref="LocalEvaluationApiResult"/> to compare with.</param>
    /// <returns><c>true</c> if they are equal, otherwise <c>false</c>.</returns>
    public virtual bool Equals(LocalEvaluationApiResult? other)
    {
        if (ReferenceEquals(other, null))
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return Flags.ListsAreEqual(other.Flags)
               && GroupTypeMapping.DictionariesAreEqual(other.GroupTypeMapping)
               && Cohorts.DictionariesAreEqual(other.Cohorts)
               && MinimalFlagCalledEvents == other.MinimalFlagCalledEvents
               && PropertyMatchingVersion == other.PropertyMatchingVersion;
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode() => HashCode.Combine(Flags, GroupTypeMapping, Cohorts, MinimalFlagCalledEvents, PropertyMatchingVersion);
}

/// <summary>
/// The specification of a feature flag.
/// </summary>
internal record LocalFeatureFlag
{
    /// <summary>
    /// The database identifier for the feature flag.
    /// </summary>
    public int Id { get; init; }

    [JsonPropertyName("team_id")]
    public int TeamId { get; init; }

    /// <summary>
    /// A human-friendly description of the feature flag.
    /// </summary>
    /// <remarks>
    /// In the PostHog UI, this is the description field.
    /// </remarks>
    public string? Name { get; init; }

    /// <summary>
    /// The key for the feature flag.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// The evaluation runtime reported by the definition, or <c>null</c> when unknown.
    /// </summary>
    [JsonPropertyName("evaluation_runtime")]
    public string? EvaluationRuntime { get; init; }

    /// <summary>
    /// The set of filters that determine who sees what variant of the feature.
    /// </summary>
    public FeatureFlagFilters? Filters { get; init; }

    /// <summary>
    /// Whether the feature flag is deleted.
    /// </summary>
    public bool Deleted { get; init; }

    /// <summary>
    /// Whether the feature flag is active. If <c>false</c>, the feature flag is not evaluated.
    /// </summary>
    /// <remarks>
    /// On PostHog.com, this is the checkbox under "Status" labeled "Enabled".
    /// </remarks>
    public bool Active { get; init; } = true;

    /// <summary>
    /// Whether the feature flag has experience continuity enabled. This is not relevant for a server-side SDK.
    /// </summary>
    [JsonPropertyName("ensure_experience_continuity")]
    public bool EnsureExperienceContinuity { get; init; }

    /// <summary>
    /// Whether the feature flag is linked to an experiment. <c>null</c> when the server does not
    /// report the field (older deployments).
    /// </summary>
    [JsonPropertyName("has_experiment")]
    public bool? HasExperiment { get; init; }

    /// <summary>
    /// The identifier that person-aggregated conditions hash, like <c>"device_id"</c>. A value that is not a JSON
    /// string reads as <c>null</c>, so it counts as unset instead of failing the definitions.
    /// </summary>
    [JsonPropertyName("bucketing_identifier")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BucketingIdentifier { get; init; }

    /// <summary>
    /// Whether person-aggregated conditions and the holdout hash the device id instead of the distinct id. Only
    /// the exact value <c>"device_id"</c> enables it. The flags service reads only the top-level
    /// <c>bucketing_identifier</c>. When that is unset, this falls back to <c>filters.bucketing_identifier</c>, as
    /// posthog-python does.
    /// </summary>
    [JsonIgnore]
    public bool IsDeviceBucketed =>
        (string.IsNullOrEmpty(BucketingIdentifier) ? Filters?.BucketingIdentifier : BucketingIdentifier) is "device_id";
}

/// <summary>
/// Defines the targeting rules for a feature flag - essentially determining who sees what variant of the feature.
/// </summary>
/// <remarks>
/// In PostHog, this is stored as a JSON blob in the <c>posthog_featureflag</c> table.
/// </remarks>
internal record FeatureFlagFilters
{
    /// <summary>
    /// These are sets of conditions that determine who sees the feature flag. If any group matches, the flag is active
    /// for that user.
    /// </summary>
    public IReadOnlyList<FeatureFlagGroup>? Groups { get; init; }

    /// <summary>
    /// The payloads for the feature flag.
    /// </summary>
    /// <remarks>
    /// You may be tempted to change this type to <c>IReadonlyDictionary&lt;string, JsonDocument&gt;</c>, but that is
    /// incorrect. The payload value is a string <em>containing</em> JSON, not JSON itself. So it needs to be
    /// deserialized as a string, and then parsed as JSON. Ask me how I know.
    /// </remarks>
    [JsonConverter(typeof(ReadonlyDictionaryJsonConverter<string, string>))]
    public IReadOnlyDictionary<string, string>? Payloads { get; init; }

    /// <summary>
    /// The variants for the feature flag.
    /// </summary>
    public Multivariate? Multivariate { get; init; }

    /// <summary>
    /// The index of the aggregation group type. This is the Id of the group.
    /// </summary>
    [JsonPropertyName("aggregation_group_type_index")]
    public int? AggregationGroupTypeIndex { get; init; }

    /// <summary>
    /// When <c>true</c>, local condition evaluation stops and returns a definitive disabled result
    /// as soon as a condition group's property filters match (or the group has no property filters)
    /// but the rollout percentage excludes the user, instead of falling through to later condition
    /// groups. Mirrors the server-side Rust evaluation engine. Defaults to <c>false</c> when absent;
    /// explicit <c>null</c> values are also treated as <c>false</c> during evaluation.
    /// </summary>
    [JsonPropertyName("early_exit")]
    public bool? EarlyExit { get; init; } = false;

    /// <summary>
    /// The raw <c>feature_enrollment</c> marker of an early access feature. Kept as raw JSON so an unexpected value
    /// does not fail the definitions. See <see cref="HasFeatureEnrollment"/>.
    /// </summary>
    [JsonPropertyName("feature_enrollment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? FeatureEnrollment { get; init; }

    /// <summary>
    /// <c>true</c> only when <c>feature_enrollment</c> is the JSON boolean <c>true</c>.
    /// </summary>
    [JsonIgnore]
    public bool HasFeatureEnrollment => FeatureEnrollment is { ValueKind: JsonValueKind.True };

    /// <summary>
    /// The flag's holdout, like <c>{"id": 42, "exclusion_percentage": 10}</c>. Kept as raw JSON so a malformed
    /// holdout counts as no holdout instead of failing the definitions. See <see cref="HoldoutId"/> and
    /// <see cref="HoldoutExclusionPercentage"/>.
    /// </summary>
    [JsonPropertyName("holdout")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Holdout { get; init; }

    /// <summary>
    /// The bucketing identifier, read when the flag does not set one at the top level. See
    /// <see cref="LocalFeatureFlag.IsDeviceBucketed"/>.
    /// </summary>
    [JsonPropertyName("bucketing_identifier")]
    [JsonConverter(typeof(LenientStringJsonConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BucketingIdentifier { get; init; }

    /// <summary>
    /// The holdout's integer <c>id</c>, or <c>null</c> when the flag has no holdout or the id is missing or not an
    /// integer. The flags service reads it as an <c>i64</c>.
    /// </summary>
    [JsonIgnore]
    public long? HoldoutId =>
        Holdout is { ValueKind: JsonValueKind.Object } holdout
        && holdout.TryGetProperty("id", out var id)
        && id.ValueKind == JsonValueKind.Number
        && id.TryGetInt64(out var value)
            ? value
            : null;

    /// <summary>
    /// The holdout's <c>exclusion_percentage</c>, or <c>null</c> when the flag has no complete holdout or it is
    /// malformed. A holdout without a usable <see cref="HoldoutId"/> counts as no holdout.
    /// </summary>
    [JsonIgnore]
    public double? HoldoutExclusionPercentage =>
        HoldoutId is not null
        && Holdout is { ValueKind: JsonValueKind.Object } holdout
        && holdout.TryGetProperty("exclusion_percentage", out var percentage)
        && percentage.ValueKind == JsonValueKind.Number
        && percentage.TryGetDouble(out var value)
            ? value
            : null;

    /// <summary>
    /// Compares this instance to another <see cref="FeatureFlagFilters"/> for equality.
    /// </summary>
    /// <remarks>
    /// This is primarily used in unit tests to make it easy to compare expected with actual.
    /// </remarks>
    /// <param name="other">The other <see cref="FeatureFlagFilters"/> to compare with.</param>
    /// <returns><c>true</c> if they are equal, otherwise <c>false</c>.</returns>
    public virtual bool Equals(FeatureFlagFilters? other)
    {
        if (ReferenceEquals(other, null))
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return Groups.ListsAreEqual(other.Groups)
               && Payloads.DictionariesAreEqual(other.Payloads)
               && Multivariate == other.Multivariate
               && AggregationGroupTypeIndex == other.AggregationGroupTypeIndex
               && EarlyExit == other.EarlyExit
               && HasFeatureEnrollment == other.HasFeatureEnrollment
               && BucketingIdentifier == other.BucketingIdentifier;
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode() => HashCode.Combine(
        Groups,
        Payloads,
        Multivariate,
        AggregationGroupTypeIndex,
        EarlyExit,
        HasFeatureEnrollment,
        BucketingIdentifier);
}

/// <summary>
/// Set of conditions that determine who sees the feature flag. If any group matches, the flag is active for that user.
/// </summary>
internal record FeatureFlagGroup
{
    /// <summary>
    /// Conditions about the user/group. (e.g. "user is in country X" or "user is in cohort Y")
    /// A filter type this SDK can't evaluate is read as an <see cref="UnsupportedFilter"/>.
    /// </summary>
    public IReadOnlyList<Filter>? Properties { get; init; }

    /// <summary>
    /// Optional override to serve a specific variant to users matching this group.
    /// </summary>
    public string? Variant { get; init; }

    /// <summary>
    /// Optional percentage (0-100) for gradual rollouts. May be fractional (e.g. 0.5). Defaults to 100.
    /// </summary>
    [JsonPropertyName("rollout_percentage")]
    public double? RolloutPercentage { get; init; } = 100;

    /// <summary>
    /// Optional per-condition aggregation override used by mixed-targeting flags.
    /// When set, this condition targets the specified group type instead of the
    /// flag-level aggregation. An explicit null means person targeting, even under a group flag. See
    /// <see cref="HasAggregationGroupTypeIndex"/>.
    /// </summary>
    /// <remarks>
    /// Not written when null, so a condition that omits it keeps the flag-level aggregation after a round trip. An
    /// explicit null is not written either. The SDK only reads definitions, so only tests serialize them.
    /// </remarks>
    [JsonPropertyName("aggregation_group_type_index")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AggregationGroupTypeIndex
    {
        get => _aggregationGroupTypeIndex;
        init
        {
            _aggregationGroupTypeIndex = value;
            HasAggregationGroupTypeIndex = true;
        }
    }

    readonly int? _aggregationGroupTypeIndex;

    /// <summary>
    /// Whether the condition sets <see cref="AggregationGroupTypeIndex"/>, also to null. The JSON reader sets it
    /// for an explicit null too, so an omitted value (use the flag-level aggregation) differs from null (person).
    /// </summary>
    [JsonIgnore]
    public bool HasAggregationGroupTypeIndex { get; private init; }

    /// <summary>
    /// The aggregation this condition uses: its own when set, also when set to null, otherwise the flag-level one.
    /// </summary>
    /// <param name="flagAggregation">The flag-level aggregation group type index.</param>
    public int? EffectiveAggregation(int? flagAggregation)
        => HasAggregationGroupTypeIndex ? AggregationGroupTypeIndex : flagAggregation;

    /// <summary>
    /// Compares this instance to another <see cref="FeatureFlagGroup"/> for equality.
    /// </summary>
    /// <param name="other">The other <see cref="FeatureFlagGroup"/> to compare with.</param>
    /// <returns><c>true</c> if they are equal, otherwise <c>false</c>.</returns>
    public virtual bool Equals(FeatureFlagGroup? other)
    {
        if (ReferenceEquals(other, null))
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return ((Properties is null && other.Properties is null)
                || (Properties is not null && other.Properties is not null && Properties.SequenceEqual(other.Properties)))
               && Variant == other.Variant
               && RolloutPercentage == other.RolloutPercentage
               && AggregationGroupTypeIndex == other.AggregationGroupTypeIndex
               && HasAggregationGroupTypeIndex == other.HasAggregationGroupTypeIndex;
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode() => HashCode.Combine(Properties, Variant, RolloutPercentage, AggregationGroupTypeIndex);
}

/// <summary>
/// Container for the variants of a multivariate feature flag.
/// </summary>
internal record Multivariate
{
    /// <summary>
    /// The set of variants.
    /// </summary>
    public required IReadOnlyCollection<Variant> Variants { get; init; }

    /// <summary>
    /// Compares this instance to another <see cref="Multivariate"/> for equality.
    /// </summary>
    /// <param name="other">The other <see cref="Multivariate"/> to compare with.</param>
    /// <returns><c>true</c> if they are equal, otherwise <c>false</c>.</returns>
    public virtual bool Equals(Multivariate? other)
    {
        if (ReferenceEquals(other, null))
        {
            return false;
        }

        return ReferenceEquals(this, other) || Variants.SequenceEqual(other.Variants);
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode() => Variants.GetHashCode();
}

/// <summary>
/// A variant of a multivariate feature flag that can be served to users.
/// </summary>
internal record Variant
{
    /// <summary>
    /// The variant key.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// A description of the variant.
    /// </summary>
    /// <remarks>
    /// On PostHog.com, this is the description field in the "Variants" section of the feature flag.
    /// </remarks>
    public string? Name { get; init; }

    /// <summary>
    /// The percentage of users this variant should be served to.
    /// </summary>
    [JsonPropertyName("rollout_percentage")]
    public double RolloutPercentage { get; init; } = 100;
}

/// <summary>
/// Base class for <see cref="FilterSet"/> or <see cref="PropertyFilter"/>.
/// </summary>
[JsonConverter(typeof(FilterJsonConverter))]
internal abstract record Filter
{
    /// <summary>
    /// The type of filter. For <see cref="FilterSet"/>, it'll be "OR" or "AND".
    /// For <see cref="PropertyFilter"/> it'll be "person" or "group".
    /// </summary>
    public FilterType Type { get; init; }
}

/// <summary>
/// A grouping ("AND" or "OR")
/// </summary>
internal record FilterSet : Filter
{
    /// <summary>
    /// The collection of filters to evaluate. Allows for nesting.
    /// </summary>
    public required IReadOnlyList<Filter> Values { get; init; }

    /// <summary>
    /// Compares this instance to another <see cref="FilterSet"/> for equality.
    /// </summary>
    /// <param name="other">The other <see cref="FilterSet"/> to compare with.</param>
    /// <returns><c>true</c> if they are equal, otherwise <c>false</c>.</returns>
    public virtual bool Equals(FilterSet? other)
    {
        if (ReferenceEquals(other, null))
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return Type == other.Type
               && Values.ListsAreEqual(other.Values);
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Values);
}

/// <summary>
/// A filter that filters on a property.
/// </summary>
internal record PropertyFilter : Filter
{
    /// <summary>
    /// The key of the property to filter on.
    /// </summary>
    public required string Key { get; init; }

    /// <summary>
    /// The value of the property to filter on. This is omitted for operators such as
    /// <see cref="ComparisonOperator.IsSet"/> and <see cref="ComparisonOperator.IsNotSet"/>.
    /// </summary>
    public PropertyFilterValue? Value { get; init; }

    /// <summary>
    /// The comparison operator to use for the filter.
    /// </summary>
    public ComparisonOperator? Operator { get; init; }

    /// <summary>
    /// The index of the group type.
    /// </summary>
    [JsonPropertyName("group_type_index")]
    public int? GroupTypeIndex { get; init; }

    /// <summary>
    /// Whether to negate the filter.
    /// </summary>
    public bool Negation { get; init; }

    /// <summary>
    /// Dependency chain for flag-type properties, representing flags that must be evaluated first.
    /// If empty or null, the flag has no dependencies or has circular dependencies.
    /// </summary>
    [JsonPropertyName("dependency_chain")]
    public IReadOnlyList<string>? DependencyChain { get; init; }

    /// <summary>
    /// Compares this instance to another <see cref="PropertyFilter"/> for equality.
    /// </summary>
    /// <param name="other">The other <see cref="PropertyFilter"/> to compare with.</param>
    /// <returns><c>true</c> if they are equal, otherwise <c>false</c>.</returns>
    public virtual bool Equals(PropertyFilter? other)
    {
        if (ReferenceEquals(other, null))
        {
            return false;
        }

        if (ReferenceEquals(this, other))
        {
            return true;
        }

        return Type == other.Type
               && Key == other.Key
               && object.Equals(Value, other.Value)
               && Operator == other.Operator
               && GroupTypeIndex == other.GroupTypeIndex
               && Negation == other.Negation
               && (DependencyChain?.SequenceEqual(other.DependencyChain ?? []) ?? other.DependencyChain is not { Count: > 0 });
    }

    /// <summary>
    /// Serves as the default hash function.
    /// </summary>
    /// <returns>A hash code for the current object.</returns>
    public override int GetHashCode() => HashCode.Combine(base.GetHashCode(), Key, Value, Operator, GroupTypeIndex, Negation);
}

/// <summary>
/// The targeting filter types returned by the local feature flag definitions API.
/// </summary>
[JsonConverter(typeof(JsonStringEnumMemberNameJsonConverter<FilterType>))]
public enum FilterType
{
    /// <summary>
    /// Filters on person properties.
    /// </summary>
    [JsonStringEnumMemberName("person")]
    Person,

    /// <summary>
    /// Filters on group properties.
    /// </summary>
    [JsonStringEnumMemberName("group")]
    Group,

    /// <summary>
    /// Filters on cohort membership
    /// </summary>
    [JsonStringEnumMemberName("cohort")]
    Cohort,

    /// <summary>
    /// If any of the filters match, the group is considered a match.
    /// </summary>
    [JsonStringEnumMemberName("OR")]
    Or,

    /// <summary>
    /// If all of the filters match, the group is considered a match.
    /// </summary>
    [JsonStringEnumMemberName("AND")]
    And,

    /// <summary>
    /// Filters on how another flag was evaluated
    /// </summary>
    [JsonStringEnumMemberName("flag")]
    Flag
}
