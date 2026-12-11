using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
#if NETSTANDARD2_0 || NETSTANDARD2_1
using PostHog.Library.Polyfills;
using Convert = PostHog.Library.Polyfills.Convert;
#else
using Convert = System.Convert;
using System.Security.Cryptography;
#endif

using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PostHog.Api;
using PostHog.Exceptions;
using PostHog.Json;
using PostHog.Library;
using static PostHog.Library.Ensure;

namespace PostHog.Features;

/// <summary>
/// Class used to locally evaluate feature flags.
/// </summary>
internal sealed class LocalEvaluator
{
    readonly TimeProvider _timeProvider;
    readonly ILogger<LocalEvaluator> _logger;
    readonly ReadOnlyDictionary<string, LocalFeatureFlag> _localFeatureFlags;
    readonly ReadOnlyDictionary<long, FilterSet> _cohortFilters;
    readonly ReadOnlyDictionary<long, string> _groupTypeMapping;

    const double LongScale = 0xFFFFFFFFFFFFFFF;
    const string DeviceIdPersonProperty = "$device_id";

    // Same bounds as the other server SDKs.
    const int MaxFlagDependencyDepth = 100;
    const int MaxFlagDependencyEvaluations = 10_000;

    readonly System.Runtime.CompilerServices.ConditionalWeakTable<Dictionary<string, StringOrValue<bool>>, DependencyEvaluationState>
        _dependencyStates = new();

    // How many flag dependencies this evaluator has evaluated, so tests can check the work is bounded.
    internal long DependencyEvaluationCount;

    // Tests lower it to build chains that reach the depth limit with a few flags.
    internal int MaxDependencyDepth { get; init; } = MaxFlagDependencyDepth;

    /// <summary>
    /// Constructs a <see cref="LocalEvaluator"/> with the specified flags.
    /// </summary>
    /// <param name="flags">The flags returned from the local evaluation endpoint.</param>
    /// <param name="timeProvider">The time provider <see cref="TimeProvider"/> to use to determine time.</param>
    /// <param name="logger">The logger</param>
    public LocalEvaluator(
        LocalEvaluationApiResult flags,
        TimeProvider timeProvider,
        ILogger<LocalEvaluator> logger)
    {
        LocalEvaluationApiResult = NotNull(flags);
        _timeProvider = timeProvider;
        _logger = logger;
        _cohortFilters = (LocalEvaluationApiResult.Cohorts ?? new Dictionary<string, FilterSet>())
            .Select(pair => (ConvertIdToInt64(pair.Key), pair.Value))
            .Where(pair => pair.Item1.HasValue)
            .ToDictionary(tuple => tuple.Item1.GetValueOrDefault(), tuple => tuple.Item2)
            .AsReadOnly();

        _localFeatureFlags = flags.Flags.ToDictionary(f => f.Key).AsReadOnly();
        _groupTypeMapping = (LocalEvaluationApiResult.GroupTypeMapping ?? new Dictionary<string, string>())
            .Select(pair => (ConvertIdToInt64(pair.Key), pair.Value))
            .Where(pair => pair.Item1.HasValue)
            .ToDictionary(tuple => tuple.Item1.GetValueOrDefault(), tuple => tuple.Item2)
            .AsReadOnly();
    }

    /// <summary>
    /// Tries to retrieve a <see cref="LocalFeatureFlag"/> with the specified key.
    /// </summary>
    /// <param name="key">The feature flag key.</param>
    /// <param name="flag">The local feature flag to return if it exists.</param>
    /// <returns><c>true</c> if it exists, otherwise <c>false</c>.</returns>
    public bool TryGetLocalFeatureFlag(string key, [NotNullWhen(returnValue: true)] out LocalFeatureFlag? flag)
        => _localFeatureFlags.TryGetValue(key, out flag);

    /// <summary>
    /// The flags returned from the API.
    /// </summary>
    public LocalEvaluationApiResult LocalEvaluationApiResult { get; }

    /// <summary>
    /// Whether the server gated this project into sending minimal <c>$feature_flag_called</c> events,
    /// as reported by the local evaluation payload. <c>false</c> when the payload does not carry the field.
    /// </summary>
    public bool MinimalFlagCalledEvents => LocalEvaluationApiResult.MinimalFlagCalledEvents == true;

    /// <summary>
    /// Constructs a <see cref="LocalEvaluator"/> with the specified flags.
    /// </summary>
    /// <param name="flags">The flags returned from the local evaluation endpoint.</param>
    public LocalEvaluator(LocalEvaluationApiResult flags) : this(
        flags,
        TimeProvider.System,
        NullLogger<LocalEvaluator>.Instance)
    {
    }

    /// <summary>
    /// Evaluates whether the specified feature flag matches the specified group and person properties.
    /// </summary>
    /// <remarks>
    /// In PostHog/posthog-python, this would be equivalent to <c>_compute_flag_locally</c>
    /// </remarks>
    /// <param name="key">The feature flag key.</param>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="groups">Optional: Context of what groups are related to this event, example: { ["company"] = "id:5" }. Can be used to analyze companies instead of users.</param>
    /// <param name="personProperties">Optional: What person properties are known. Used to compute flags locally.</param>
    /// <param name="warnOnUnknownGroups">Whether to log a warning if the feature flag relies on a group type that's not in the supplied groups.</param>
    /// <param name="knownAbsent">Optional: The person and group property keys known absent.</param>
    /// <param name="deviceId">Optional: The device id that device-bucketed flags hash.</param>
    /// <returns></returns>
    public StringOrValue<bool> EvaluateFeatureFlag(
        string key,
        string distinctId,
        GroupCollection? groups = null,
        Dictionary<string, object?>? personProperties = null,
        bool warnOnUnknownGroups = true,
        KnownAbsentPropertyKeys? knownAbsent = null,
        string? deviceId = null)
    {
        var flagToEvaluate = LocalEvaluationApiResult.Flags.SingleOrDefault(f => f.Key == key);
        if (flagToEvaluate is null)
        {
            throw new ArgumentException($"Flag {key} does not exist.", nameof(key));
        }

        return ComputeFlagLocally(
            flagToEvaluate,
            distinctId,
            groups: groups ?? [],
            personProperties ?? [],
            warnOnUnknownGroups,
            knownAbsent,
            deviceId);
    }

    /// <summary>
    /// Evaluates every flag in scope.
    /// </summary>
    /// <returns>
    /// The resolved flags, whether a remote fallback is needed, and the reason for each flag in scope that local
    /// evaluation left unresolved.
    /// </returns>
    public (IReadOnlyDictionary<string, FeatureFlag>, bool, IReadOnlyDictionary<string, UnresolvedFlagReason>) EvaluateAllFlags(
        string distinctId,
        GroupCollection? groups = null,
        Dictionary<string, object?>? personProperties = null,
        bool warnOnUnknownGroups = true,
        IReadOnlyCollection<string>? flagKeysToEvaluate = null,
        KnownAbsentPropertyKeys? knownAbsent = null,
        string? deviceId = null)
    {
        Dictionary<string, FeatureFlag> results = new();
        Dictionary<string, UnresolvedFlagReason> unresolved = new(StringComparer.Ordinal);

        if (LocalEvaluationApiResult.Flags is [])
        {
            return (results, true, unresolved);
        }

        var fallbackToRemote = false;
        IEnumerable<LocalFeatureFlag> flagsToEvaluate = LocalEvaluationApiResult.Flags;
        if (flagKeysToEvaluate is { Count: > 0 })
        {
            var requestedFlagKeys = new HashSet<string>(flagKeysToEvaluate, StringComparer.Ordinal);
            fallbackToRemote = requestedFlagKeys.Any(key => !_localFeatureFlags.ContainsKey(key));
            flagsToEvaluate = flagsToEvaluate.Where(flag => requestedFlagKeys.Contains(flag.Key));
        }

        // Every flag of the pass has the same inputs, so they share one evaluation cache: a dependency resolved for
        // one flag is not evaluated again for the next, and the dependency budget bounds the whole pass.
        var evaluationCache = NewEvaluationCache(LocalEvaluationApiResult.Flags.Count);
        var context = new FlagEvaluationContext(
            distinctId,
            ResolveDeviceId(deviceId, personProperties ?? []),
            groups ?? [],
            personProperties ?? [],
            knownAbsent);
        foreach (var flag in flagsToEvaluate)
        {
            try
            {
                var flagValue = ComputeFlagLocally(flag, context, evaluationCache, warnOnUnknownGroups);

                results[flag.Key] = FeatureFlag.CreateFromLocalEvaluation(flag.Key, flagValue, flag, _logger);
            }
            catch (InconclusiveMatchException e)
            {
                // No need to log this, since it's just telling us to fall back to the `/flags` endpoint.
                fallbackToRemote = true;
                unresolved[flag.Key] = e.Reason;
            }
            catch (RequiresServerEvaluationException e)
            {
                // Same as above. The load-time warning already names the static cohort that causes this.
                fallbackToRemote = true;
                unresolved[flag.Key] = e.Reason;
            }
            catch (Exception e) when (e is not ArgumentException and not NullReferenceException)
            {
                fallbackToRemote = true;
                _logger.LogErrorUnexpectedException(e);
            }
        }

        return (results, fallbackToRemote, unresolved);
    }

    /// <summary>
    /// Returns the unresolved reason that comes from the flag's definition alone, so it is known when definitions
    /// load. Matches the reason local evaluation reports for the same cause.
    /// </summary>
    /// <param name="flag">The flag definition.</param>
    /// <returns>
    /// <see cref="UnresolvedFlagReason.ExperienceContinuity"/>, <see cref="UnresolvedFlagReason.UnsupportedDefinition"/>,
    /// or <c>null</c> when the definition alone does not stop local evaluation.
    /// </returns>
    public UnresolvedFlagReason? GetDefinitionUnresolvedReason(LocalFeatureFlag flag)
        => GetDefinitionUnresolvedReason(flag, ignoreFeatureEnrollment: false);

    // During evaluation, conditions are only reached once enrollment was bypassed by a known-absent enrollment key, so
    // the conditions still count there.
    UnresolvedFlagReason? GetDefinitionUnresolvedReason(LocalFeatureFlag flag, bool ignoreFeatureEnrollment)
    {
        // The flags service drops the flag when it parses the definitions, before it reads `active`.
        if (HasConditionFilterWithoutUsableType(flag))
        {
            return UnresolvedFlagReason.UnsupportedDefinition;
        }

        if (!flag.Active)
        {
            return null;
        }

        if (flag.EnsureExperienceContinuity)
        {
            return UnresolvedFlagReason.ExperienceContinuity;
        }

        // Enrollment decides the flag before its aggregation and conditions are read.
        if (!ignoreFeatureEnrollment && flag.Filters?.HasFeatureEnrollment == true)
        {
            return null;
        }

        if (flag.Filters?.AggregationGroupTypeIndex is { } aggregationGroupIndex
            && !_groupTypeMapping.ContainsKey(aggregationGroupIndex))
        {
            return UnresolvedFlagReason.UnsupportedDefinition;
        }

        var flagAggregation = flag.Filters?.AggregationGroupTypeIndex;
        var visitedCohortIds = new HashSet<long>();
        // Evaluation can't use a group placed directly in a condition, or an index-less group filter in a person
        // condition, so both count as unsupported here too.
        var usesUnsupportedFilter = (flag.Filters?.Groups ?? []).Any(condition =>
        {
            var isPersonCondition = condition.EffectiveAggregation(flagAggregation) is null;
            return (condition.Properties ?? []).Any(filter =>
                filter is not PropertyFilter
                || (isPersonCondition && filter is PropertyFilter { Type: FilterType.Group, GroupTypeIndex: null })
                || IsUnsupportedFilter(filter, visitedCohortIds, inCohort: false));
        });
        return usesUnsupportedFilter ? UnresolvedFlagReason.UnsupportedDefinition : null;
    }

    // Returns null when the definition cannot be read. The load-time warning already logs that, and a failed lookup
    // must not stop the server fallback.
    UnresolvedFlagReason? TryGetDefinitionUnresolvedReason(LocalFeatureFlag flag)
    {
        try
        {
            return GetDefinitionUnresolvedReason(flag, ignoreFeatureEnrollment: true);
        }
#pragma warning disable CA1031 // The reason is diagnostic only. A malformed definition must not fail a flag that the server can evaluate.
        catch (Exception)
#pragma warning restore CA1031
        {
            return null;
        }
    }

    // A holdout is checked before the conditions, so a missing identity it needs must not hide a higher-precedence
    // reason from the flag's definition.
    UnresolvedFlagReason WithDefinitionReason(LocalFeatureFlag flag, UnresolvedFlagReason reason)
        => TryGetDefinitionUnresolvedReason(flag) is { } definitionReason
            ? UnresolvedFlagReasonExtensions.Pick(reason, definitionReason)
            : reason;

    // Returns the server exception with a higher-precedence reason found elsewhere in the flag, so the flag still
    // falls back to the server.
    static RequiresServerEvaluationException WithReason(RequiresServerEvaluationException e, UnresolvedFlagReason reason)
        => reason == e.Reason ? e : new RequiresServerEvaluationException(e.Message, reason, e);

    // A condition filter without a usable type makes the flags service skip the whole flag when it parses the
    // definitions: its PropertyFilter requires the type, so the flag gets no value and the response reports an error.
    // The filter is never matched against a person property of the same key, and the flag can't resolve locally.
    static bool HasConditionFilterWithoutUsableType(LocalFeatureFlag flag)
        => (flag.Filters?.Groups ?? []).Any(condition =>
            (condition.Properties ?? []).Any(filter => filter is UnsupportedFilter { MissingType: true }));

    static void AssertConditionFilterTypesUsable(LocalFeatureFlag flag)
    {
        if (HasConditionFilterWithoutUsableType(flag))
        {
            throw new InconclusiveMatchException(
                $"Flag \"{flag.Key}\" has a condition filter without a usable type",
                UnresolvedFlagReason.UnsupportedDefinition);
        }
    }

    bool IsUnsupportedFilter(Filter filter, HashSet<long> visitedCohortIds, bool inCohort)
    {
        switch (filter)
        {
            case UnsupportedFilter:
                return true;
            case FilterSet filterSet:
                return (filterSet.Values ?? []).Any(child => IsUnsupportedFilter(child, visitedCohortIds, inCohort));
            case PropertyFilter property when inCohort && IsCohortRegexUnsupported(property):
                return true;
            case PropertyFilter { Type: FilterType.Flag } dependency:
                // MatchProperty cannot evaluate a flag dependency inside a cohort.
                if (inCohort)
                {
                    return true;
                }
                try
                {
                    ValidateFlagDependencyFilter(dependency);
                }
                catch (InconclusiveMatchException)
                {
                    return true;
                }
                return dependency.DependencyChain!.Any(key => !_localFeatureFlags.ContainsKey(key));
            case PropertyFilter { Type: FilterType.Cohort } cohort:
                if (cohort.Value?.CohortId is not { } cohortId || !_cohortFilters.TryGetValue(cohortId, out var cohortFilters))
                {
                    return true;
                }
                return visitedCohortIds.Add(cohortId) && IsUnsupportedFilter(cohortFilters, visitedCohortIds, inCohort: true);
            case PropertyFilter property:
                try
                {
                    AssertFilterSupported(property);
                    return false;
                }
                catch (InconclusiveMatchException)
                {
                    return true;
                }
            default:
                return false;
        }
    }

    public StringOrValue<bool> ComputeFlagLocally(
        LocalFeatureFlag flag,
        string distinctId,
        GroupCollection groups,
        Dictionary<string, object?> personProperties,
        bool warnOnUnknownGroups = true,
        KnownAbsentPropertyKeys? knownAbsent = null,
        string? deviceId = null)
    {
        return ComputeFlagLocally(
            flag,
            new FlagEvaluationContext(distinctId, ResolveDeviceId(deviceId, personProperties), groups, personProperties, knownAbsent),
            NewEvaluationCache(flagCount: 1),
            warnOnUnknownGroups);
    }

    Dictionary<string, StringOrValue<bool>> NewEvaluationCache(int flagCount)
    {
        var evaluationCache = new Dictionary<string, StringOrValue<bool>>();
        _dependencyStates.Add(evaluationCache, new DependencyEvaluationState(MaxFlagDependencyEvaluations + flagCount));
        return evaluationCache;
    }

    StringOrValue<bool> ComputeFlagLocally(
        LocalFeatureFlag flag,
        FlagEvaluationContext context,
        Dictionary<string, StringOrValue<bool>> evaluationCache,
        bool warnOnUnknownGroups)
    {
        // The flag being evaluated is in progress too, so a dependency that leads back to it is a cycle.
        var state = _dependencyStates.GetValue(evaluationCache, _ => new DependencyEvaluationState(MaxFlagDependencyEvaluations));
        state.Enter(flag.Key);
        try
        {
            return ComputeFlagLocallyWithCache(flag, context, evaluationCache, warnOnUnknownGroups);
        }
        finally
        {
            state.Exit();
        }
    }

    // The explicit device id wins. Without one, a non-empty string $device_id person property is the device id, as
    // the flags service reads it from the request. An empty string counts as no device id.
    static string? ResolveDeviceId(string? deviceId, Dictionary<string, object?> personProperties)
    {
        if (!string.IsNullOrEmpty(deviceId))
        {
            return deviceId;
        }

        var deviceProperty = personProperties.GetValueOrDefault(DeviceIdPersonProperty) switch
        {
            string value => value,
            JsonElement { ValueKind: JsonValueKind.String } value => value.GetString(),
            _ => null
        };
        return string.IsNullOrEmpty(deviceProperty) ? null : deviceProperty;
    }

    // The inputs of a top-level flag evaluation. Flag dependencies are evaluated from them, not from the calling
    // condition's bucketing identifier and properties. The evaluation cache is keyed by flag key, which holds because
    // every flag resolves to one value for the same inputs.
    readonly record struct FlagEvaluationContext(
        string DistinctId,
        string? DeviceId, /* null when the caller supplied no usable device id */
        GroupCollection Groups,
        Dictionary<string, object?> PersonProperties,
        KnownAbsentPropertyKeys? KnownAbsent);

    // An empty or null group key counts as no group key, as in the flags service: the group is never used for
    // aggregation or bucketing.
    static bool TryGetUsableGroup(GroupCollection groups, string groupType, [NotNullWhen(returnValue: true)] out Group? group)
        => groups.TryGetGroup(groupType, out group) && !string.IsNullOrEmpty(group.GroupKey);

    StringOrValue<bool> ComputeFlagLocallyWithCache(
        LocalFeatureFlag flag,
        FlagEvaluationContext context,
        Dictionary<string, StringOrValue<bool>> evaluationCache,
        bool warnOnUnknownGroups = true)
    {
        // Check if we've already evaluated this flag to avoid infinite recursion
        if (evaluationCache.TryGetValue(flag.Key, out var cachedResult))
        {
            return cachedResult;
        }

        // The service drops a flag with a condition filter without a usable type before it reads `active`,
        // enrollment or the holdout, so none of them resolves the flag locally either.
        AssertConditionFilterTypesUsable(flag);

        var state = _dependencyStates.GetValue(evaluationCache, _ => new DependencyEvaluationState(MaxFlagDependencyEvaluations));
        if (!flag.Active)
        {
            var result = false;
            state.Cache(evaluationCache, flag.Key, result);
            return result;
        }

        if (flag.EnsureExperienceContinuity)
        {
            throw new InconclusiveMatchException(
                $"Flag \"{flag.Key}\" has experience continuity enabled",
                UnresolvedFlagReason.ExperienceContinuity);
        }

        var filters = flag.Filters;
        if (filters?.HasFeatureEnrollment == true
            && MatchFeatureEnrollment(flag, context.PersonProperties, context.KnownAbsent) is { } enrolled)
        {
            state.Cache(evaluationCache, flag.Key, enrolled);
            return enrolled;
        }

        var aggregationGroupIndex = filters?.AggregationGroupTypeIndex;
        var holdoutBucketingId = context.DistinctId;

        if (aggregationGroupIndex.HasValue)
        {
            if (!_groupTypeMapping.TryGetValue(aggregationGroupIndex.Value, out var groupType))
            {
                // Weird: We have a group type index that doesn't point to an actual group.
                _logger.LogWarnUnknownGroupType(aggregationGroupIndex.Value, flag.Key);
                throw new InconclusiveMatchException(
                    $"Flag has unknown group type index: {aggregationGroupIndex}",
                    UnresolvedFlagReason.UnsupportedDefinition);
            }

            if (TryGetUsableGroup(context.Groups, groupType, out var flagGroup))
            {
                holdoutBucketingId = flagGroup.GroupKey;
            }
            else
            {
                // The flags service evaluates a holdout before the conditions and buckets it by the flag-level group
                // key. Without one it hashes an empty identifier and may hold the flag out, so only it can answer.
                if (filters?.HoldoutExclusionPercentage > 0)
                {
                    throw new InconclusiveMatchException(
                        $"Flag \"{flag.Key}\" has a holdout but no usable {groupType} group key",
                        WithDefinitionReason(flag, UnresolvedFlagReason.MissingContext));
                }

                if (warnOnUnknownGroups)
                {
                    _logger.LogWarnGroupTypeNotPassedIn(flag.Key);
                }
                else
                {
                    _logger.LogDebugGroupTypeNotPassedIn(flag.Key);
                }
            }
        }
        else if (flag.IsDeviceBucketed)
        {
            if (context.DeviceId is not null)
            {
                holdoutBucketingId = context.DeviceId;
            }
            else if (filters?.HoldoutExclusionPercentage > 0)
            {
                // Any holdout above 0%, also a full one, needs the device id, as a group flag's holdout needs its
                // group key. A 0% holdout holds no one out.
                throw new InconclusiveMatchException(
                    $"Flag \"{flag.Key}\" has a device-bucketed holdout but no device id",
                    WithDefinitionReason(flag, UnresolvedFlagReason.MissingContext));
            }
        }

        // A holdout is resolved before the conditions and uses the flag-level bucketing identity, so per-condition
        // aggregation does not change who is held out.
        if (GetHoldoutVariant(filters, holdoutBucketingId) is { } holdoutVariant)
        {
            state.Cache(evaluationCache, flag.Key, holdoutVariant);
            return holdoutVariant;
        }

        // Each condition resolves its own aggregation. Conditions on a group without a usable key are skipped, and
        // the other conditions still decide the flag, as in the flags service.
        var cycleHits = state.CycleHits;
        var depthLimitHits = state.DepthLimitHits;
        var flagResult = MatchFeatureFlagProperties(flag, evaluationCache, context);
        // A result that ran out of depth or budget below it, or hit a cycle, only holds on its path, so it is not
        // cached.
        if (state.CycleHits == cycleHits && state.DepthLimitHits == depthLimitHits)
        {
            state.Cache(evaluationCache, flag.Key, flagResult);
        }
        return flagResult;
    }

    StringOrValue<bool> MatchFeatureFlagProperties(
        LocalFeatureFlag flag,
        Dictionary<string, StringOrValue<bool>> evaluationCache,
        FlagEvaluationContext context)
    {
        var filters = flag.Filters;
        var flagConditions = filters?.Groups ?? [];
        var flagAggregation = filters?.AggregationGroupTypeIndex;
        var earlyExit = filters?.EarlyExit ?? false;
        UnresolvedFlagReason? inconclusiveReason = null;
        var flagVariants = filters?.Multivariate?.Variants ?? [];
        var personBucketingId = flag.IsDeviceBucketed ? context.DeviceId : context.DistinctId;

        foreach (var condition in flagConditions)
        {
            // A condition uses its own aggregation when it sets one, also an explicit null (person), otherwise the
            // flag-level aggregation, as in the flags service.
            var conditionAggregation = condition.EffectiveAggregation(flagAggregation);

            Dictionary<string, object?>? effectiveProperties;
            HashSet<string>? effectiveAbsentKeys;
            string effectivePropertyId;
            // The identifier the rollout and variant hashes use. null when a device-bucketed flag has no device id.
            string? effectiveBucketingId;
            if (conditionAggregation is null)
            {
                effectiveProperties = context.PersonProperties;
                effectiveAbsentKeys = context.KnownAbsent?.Person;
                effectivePropertyId = context.DistinctId;
                effectiveBucketingId = personBucketingId;
            }
            else if (!_groupTypeMapping.TryGetValue(conditionAggregation.Value, out var groupType)
                     || !TryGetUsableGroup(context.Groups, groupType, out var group))
            {
                // Skip this condition: group type unknown, not passed in, or passed in without a usable key.
                continue;
            }
            else
            {
                effectiveProperties = group.Properties;
                effectiveAbsentKeys = context.KnownAbsent?.ForGroup(groupType);
                effectivePropertyId = group.GroupKey;
                effectiveBucketingId = group.GroupKey;
            }

            ConditionMatchResult? conditionResult = null;
            try
            {
                conditionResult = EvaluateConditionMatch(
                    flag,
                    effectivePropertyId,
                    effectiveBucketingId,
                    condition,
                    effectiveProperties,
                    effectiveAbsentKeys,
                    conditionAggregation,
                    evaluationCache,
                    context);
            }
            catch (RequiresServerEvaluationException e)
            {
                // Static cohort or other missing server-side data - must fallback to API. Evaluation stops here, so
                // the definition of the whole flag also counts, including filters and cohorts it did not reach.
                var reason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, e.Reason);
                if (TryGetDefinitionUnresolvedReason(flag) is { } definitionReason)
                {
                    reason = UnresolvedFlagReasonExtensions.Pick(reason, definitionReason);
                }
                throw WithReason(e, reason);
            }
            catch (InconclusiveMatchException e)
            {
                // Evaluation error (bad regex, invalid date, missing property, etc.)
                // Track that we had an inconclusive match, but try other conditions
                inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, e.Reason);
            }

            if (conditionResult is null)
            {
                // EvaluateConditionMatch threw InconclusiveMatchException above.
                continue;
            }

            // When early_exit is enabled and the condition's property filters matched (or
            // there were none) but the rollout excluded the user, stop evaluating later
            // condition groups and return a definitive disabled result. Mirrors the
            // server-side Rust evaluation engine. A pure property-filter mismatch always
            // falls through to the next condition group, even when early_exit is enabled.
            // This check is intentionally outside the try-catch so the throw propagates
            // to the caller and isn't re-caught as a regular inconclusive match.
            if (earlyExit && conditionResult == ConditionMatchResult.OutOfRolloutBound)
            {
                if (inconclusiveReason is { } reason)
                {
                    throw new InconclusiveMatchException("Can't determine if feature flag is enabled or not with given properties", reason);
                }
                return false;
            }

            if (conditionResult != ConditionMatchResult.Match)
            {
                continue;
            }

            var variantOverride = condition.Variant;
            var variant = variantOverride is not null
                          && flagVariants.Select(v => v.Key).Contains(variantOverride)
                ? variantOverride
                // A matched condition always has a bucketing id: without one, EvaluateConditionMatch throws.
                : GetMatchingVariant(flag, effectiveBucketingId!);

            return variant is not null
                ? new StringOrValue<bool>(variant)
                : true;
        }

        if (inconclusiveReason is { } unresolvedReason)
        {
            throw new InconclusiveMatchException("Can't determine if feature flag is enabled or not with given properties", unresolvedReason);
        }

        // We can only return False when either all conditions are False, or
        // no condition was inconclusive.
        return false;
    }

    /// <summary>
    /// The tri-state outcome of evaluating a single condition group, mirroring the server-side
    /// Rust evaluation engine. Used to distinguish a property-filter mismatch from a
    /// rollout-percentage exclusion so that the <c>early_exit</c> behavior can short-circuit
    /// only on the latter.
    /// </summary>
    enum ConditionMatchResult
    {
        /// <summary>
        /// Property filters matched (or there were none) AND the rollout included the user.
        /// </summary>
        Match,

        /// <summary>
        /// A property filter did not match. Always falls through to the next condition group,
        /// even when <c>early_exit</c> is enabled.
        /// </summary>
        NoMatch,

        /// <summary>
        /// Property filters matched (or there were none) but the rollout excluded the user.
        /// When <c>early_exit</c> is enabled, this produces a definitive disabled result.
        /// </summary>
        OutOfRolloutBound
    }

    ConditionMatchResult EvaluateConditionMatch(
        LocalFeatureFlag flag,
        string distinctId,
        string? bucketingId, /* the identifier to hash, or null when a device-bucketed flag has no device id */
        FeatureFlagGroup condition,
        Dictionary<string, object?>? properties,
        HashSet<string>? absentKeys,
        int? absentKeysGroupTypeIndex, /* the group type index the absent keys belong to, or null for person keys */
        Dictionary<string, StringOrValue<bool>> evaluationCache,
        FlagEvaluationContext context)
    {
        var rolloutPercentage = condition.RolloutPercentage;
        if (condition.Properties is not null)
        {
            // Filters in a condition have no defined order, so an inconclusive filter does not stop the loop:
            // a later filter can still rule the condition out or carry a higher-precedence reason.
            UnresolvedFlagReason? inconclusiveReason = null;
            RequiresServerEvaluationException? serverEvaluationException = null;
            foreach (var filter in condition.Properties)
            {
                bool isMatch;
                if (filter is not PropertyFilter property)
                {
                    // A filter type this SDK can't evaluate. Never match it against a caller property, and check it
                    // before known absence, so a listing can't resolve it either.
                    inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, UnresolvedFlagReason.UnsupportedDefinition);
                    continue;
                }

                if (property is { Type: FilterType.Group, GroupTypeIndex: null } && absentKeysGroupTypeIndex is null)
                {
                    // In a person condition, the flags service reads no properties for this filter, so its result can
                    // differ from any local read. Checked before known absence, so a listing can't resolve it either.
                    inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, UnresolvedFlagReason.UnsupportedDefinition);
                    continue;
                }

                var (filterProperties, filterAbsentKeys, filterAbsentKeysGroupTypeIndex) =
                    ResolveFilterContext(property, properties, absentKeys, absentKeysGroupTypeIndex, context);
                try
                {
                    if (IsKnownAbsent(property, filterAbsentKeys, filterAbsentKeysGroupTypeIndex))
                    {
                        AssertOperatorSupported(property);
                        isMatch = MatchesKnownAbsentProperty(property);
                    }
                    else if (property.Type is not (FilterType.Cohort or FilterType.Flag) && IsPropertyMissing(property, filterProperties))
                    {
                        // Same result as MatchProperty for an absent key, without the cost of throwing for every
                        // missing filter.
                        AssertFilterSupported(property);
                        inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, UnresolvedFlagReason.MissingContext);
                        continue;
                    }
                    else
                    {
                        isMatch = property.Type switch
                        {
                            FilterType.Cohort => MatchCohort(property, distinctId, properties, absentKeys, absentKeysGroupTypeIndex, context),
                            FilterType.Flag => MatchFlagDependencyFilter(property, evaluationCache, context),
                            FilterType.Person => MatchProperty(property, context.DistinctId, filterProperties) ?? false,
                            _ => MatchProperty(property, distinctId, filterProperties) ?? false
                        };
                    }
                }
                catch (RequiresServerEvaluationException e)
                {
                    // Fall back to the server only when this is the first filter that could not be checked, as when
                    // the loop stopped there. After another inconclusive filter, later conditions must still be able
                    // to resolve the flag locally.
                    if (inconclusiveReason is null)
                    {
                        serverEvaluationException ??= e;
                    }
                    inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, e.Reason);
                    continue;
                }
                catch (InconclusiveMatchException e)
                {
                    inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, e.Reason);
                    continue;
                }
#pragma warning disable CA1031 // An earlier filter already left the condition inconclusive. Stop at that reason, so an unexpected error here cannot fail a flag that a later condition can still resolve.
                catch (Exception) when (inconclusiveReason is not null)
#pragma warning restore CA1031
                {
                    break;
                }

                if (!isMatch)
                {
                    return ConditionMatchResult.NoMatch;
                }
            }

            if (inconclusiveReason is { } reason)
            {
                // Throw the server exception again, so MatchFeatureFlagProperties stops at it and falls back to the
                // server instead of trying later conditions.
                if (serverEvaluationException is not null)
                {
                    throw WithReason(serverEvaluationException, reason);
                }
                throw new InconclusiveMatchException($"Can't determine if a condition of flag {flag.Key} matches", reason);
            }
        }

        // Property filters matched (or there were none). Now check the rollout percentage.
        if (bucketingId is null)
        {
            // A device-bucketed person condition needs the device id whatever its rollout or variants, so the
            // condition is inconclusive rather than hashed with the distinct id.
            throw new InconclusiveMatchException(
                $"Flag \"{flag.Key}\" buckets on the device id but no device id was supplied",
                UnresolvedFlagReason.MissingContext);
        }

        if (rolloutPercentage is 100)
        {
            return ConditionMatchResult.Match;
        }

        var hashValue = Hash(flag.Key, bucketingId);
        return hashValue > rolloutPercentage / 100.0
            ? ConditionMatchResult.OutOfRolloutBound
            : ConditionMatchResult.Match;
    }

    // A person filter reads the person properties and person known-absent keys, also in a group condition. A group
    // filter that sets its own group type index reads that group type's properties and known-absent keys, never the
    // condition's person or group context. Without a supplied group of that type, it has no properties, so the filter
    // stays inconclusive with missing context.
    (Dictionary<string, object?>? Properties, HashSet<string>? AbsentKeys, int? AbsentKeysGroupTypeIndex) ResolveFilterContext(
        PropertyFilter property,
        Dictionary<string, object?>? properties,
        HashSet<string>? absentKeys,
        int? absentKeysGroupTypeIndex,
        FlagEvaluationContext context)
    {
        if (IsPersonFilterInGroupCondition(property, absentKeysGroupTypeIndex))
        {
            return (context.PersonProperties, context.KnownAbsent?.Person, null);
        }

        if (property is not { Type: FilterType.Group, GroupTypeIndex: { } filterGroupTypeIndex }
            || filterGroupTypeIndex == absentKeysGroupTypeIndex)
        {
            return (properties, absentKeys, absentKeysGroupTypeIndex);
        }

        if (_groupTypeMapping.TryGetValue(filterGroupTypeIndex, out var groupType)
            && context.Groups.TryGetGroup(groupType, out var group))
        {
            return (group.Properties, context.KnownAbsent?.ForGroup(groupType), filterGroupTypeIndex);
        }

        return ([], null, filterGroupTypeIndex);
    }

    // Like the flags service in PropertyContext::resolve_for_filter, a person filter or person cohort leaf in a
    // condition aggregated on a group reads the person, not the group.
    static bool IsPersonFilterInGroupCondition(PropertyFilter property, int? absentKeysGroupTypeIndex)
        => property.Type is FilterType.Person && absentKeysGroupTypeIndex is not null;

    static string? GetMatchingVariant(LocalFeatureFlag flag, string distinctId)
    {
        var hashValue = Hash(flag.Key, distinctId, salt: "variant");
        return CreateVariantLookupTable(flag)
            .FirstOrDefault(variant => hashValue >= variant.MinValue && hashValue < variant.MaxValue)
            ?.Key;
    }

    record VariantRange(string Key, double MinValue, double MaxValue);

    static List<VariantRange> CreateVariantLookupTable(LocalFeatureFlag flag)
    {
        List<VariantRange> results = [];
        var multivariateVariants = flag.Filters?.Multivariate?.Variants;
        if (multivariateVariants is null)
        {
            return results;
        }
        double minValue = 0;
        foreach (var variant in multivariateVariants)
        {
            var maxValue = minValue + variant.RolloutPercentage / 100.0;
            results.Add(new VariantRange(variant.Key, minValue, maxValue));
            minValue = maxValue;
        }

        return results;
    }

    bool MatchCohort(
        PropertyFilter filter,
        string distinctId,
        Dictionary<string, object?>? propertyValues,
        HashSet<string>? absentKeys,
        int? absentKeysGroupTypeIndex,
        FlagEvaluationContext context)
    {
        // Cohort properties are in the form of property groups like this:
        // {
        //     "cohort_id": {
        //         "type": "AND|OR",
        //         "values": [{
        //            "key": "property_name", "value": "property_value"
        //        }]
        //     }
        // }
        var cohortId = filter.Value?.CohortId;
        if (cohortId is null || !_cohortFilters.TryGetValue(cohortId.Value, out var conditions))
        {
            throw new RequiresServerEvaluationException(
                $"cohort {cohortId} not found in local cohorts - likely a static cohort that requires server evaluation");
        }

        return MatchPropertyGroup(conditions, distinctId, propertyValues, absentKeys, absentKeysGroupTypeIndex, context);
    }

    bool MatchPropertyGroup(
        FilterSet? filterSet,
        string distinctId,
        Dictionary<string, object?>? propertyValues,
        HashSet<string>? absentKeys,
        int? absentKeysGroupTypeIndex,
        FlagEvaluationContext context)
    {
        if (filterSet is null)
        {
            return true;
        }

        var filters = filterSet.Values;
        if (filters is null or [])
        {
            // Empty groups are no-ops, always match
            return true;
        }

        UnresolvedFlagReason? inconclusiveReason = null;

        foreach (var filter in filters)
        {
            var (leafDistinctId, leafValues, leafAbsentKeys, leafAbsentKeysGroupTypeIndex) =
                filter is PropertyFilter leaf && IsPersonFilterInGroupCondition(leaf, absentKeysGroupTypeIndex)
                    ? (context.DistinctId, context.PersonProperties, context.KnownAbsent?.Person, (int?)null)
                    : (distinctId, propertyValues, absentKeys, absentKeysGroupTypeIndex);
            try
            {
                bool isMatch;
                var negation = false;
                if (filter is FilterSet childFilterSet)
                {
                    isMatch = MatchPropertyGroup(childFilterSet, distinctId, propertyValues, absentKeys, absentKeysGroupTypeIndex, context);
                }
                else if (filter is PropertyFilter knownAbsentFilter
                         && IsKnownAbsent(knownAbsentFilter, leafAbsentKeys, leafAbsentKeysGroupTypeIndex))
                {
                    AssertOperatorSupported(knownAbsentFilter);
                    // The known-absent result comes before the leaf's negation, as for a present value.
                    isMatch = MatchesKnownAbsentProperty(knownAbsentFilter);
                    negation = knownAbsentFilter.Negation;
                }
                else if (filter is PropertyFilter propertyFilter)
                {
                    if (filter.Type is not (FilterType.Cohort or FilterType.Flag) && IsPropertyMissing(propertyFilter, leafValues))
                    {
                        // Same result as MatchProperty for an absent key, without the cost of throwing for every
                        // missing filter.
                        AssertFilterSupported(propertyFilter);
                        if (IsCohortRegexUnsupported(propertyFilter))
                        {
                            throw new InconclusiveMatchException(
                                "Invalid regex cohort property requires server evaluation",
                                UnresolvedFlagReason.UnsupportedDefinition);
                        }
                        inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, UnresolvedFlagReason.MissingContext);
                        continue;
                    }

                    isMatch = filter.Type is FilterType.Cohort
                        ? MatchCohort(propertyFilter, distinctId, propertyValues, absentKeys, absentKeysGroupTypeIndex, context)
                        : MatchProperty(propertyFilter, leafDistinctId, leafValues)
                            ?? throw new InconclusiveMatchException(
                                "Invalid regex cohort property requires server evaluation",
                                UnresolvedFlagReason.UnsupportedDefinition);
                    negation = propertyFilter.Negation;
                }
                else
                {
                    throw new InconclusiveMatchException("Unsupported cohort filter", UnresolvedFlagReason.UnsupportedDefinition);
                }

                if (filterSet.Type is FilterType.And)
                {
                    switch (isMatch)
                    {
                        case false when !negation:
                        case true when negation:
                            // If negated property, do the inverse
                            return false;
                    }
                }
                else // OR Group
                {
                    switch (isMatch)
                    {
                        case true when !negation:
                        case false when negation:
                            return true;
                    }
                }

            }
            catch (InconclusiveMatchException e)
            {
                _logger.LogDebugFailedToComputeProperty(e, filter);
                inconclusiveReason = UnresolvedFlagReasonExtensions.Pick(inconclusiveReason, e.Reason);
            }
        }

        if (inconclusiveReason is { } unresolvedReason)
        {
            throw new InconclusiveMatchException("Can't match cohort without a given cohort property value", unresolvedReason);
        }

        // if we get here, all matched in AND case, or none matched in OR case
        return filterSet.Type is FilterType.And;
    }

    /// <summary>
    /// Evaluates a feature flag for a given set of properties.
    /// </summary>
    /// <remarks>
    /// Only looks for matches where the key exists in properties.
    /// </remarks>
    /// <param name="propertyFilter">The <see cref="PropertyFilter"/> to evaluate.</param>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="properties">The overriden values that describe the user/group.</param>
    /// <returns>A match result, or <c>null</c> for an invalid regex, which must not be negated by a cohort.</returns>
    bool? MatchProperty(PropertyFilter propertyFilter, string distinctId, Dictionary<string, object?>? properties)
    {
        // Handle flag dependencies
        if (propertyFilter.Type is FilterType.Flag)
        {
            // Flag dependencies can't be evaluated from this context, throw inconclusive
            throw new InconclusiveMatchException(
                $"Flag dependency '{propertyFilter.Key}' cannot be evaluated without evaluation context",
                UnresolvedFlagReason.UnsupportedDefinition);
        }

        var key = NotNull(propertyFilter.Key);

        // The overrideValue is the value that the user or group has set for the property. It's called "override value"
        // because when passing it to the `/flags` endpoint, it overrides the values stored in PostHog. For local
        // evaluation, it's a bit of a misnomer because this is the *only* value we're concerned with. I thought about
        // naming this to comparand but wanted to keep the naming consistent with the other client libraries.
        // @haacked
        object? overrideValue;

        // distinct_id is a special property that should be available but not necessarily present in properties.
        if (string.Equals(key, PostHogProperties.DistinctId, StringComparison.Ordinal))
        {
            overrideValue = distinctId;
        }
        // Check all remaining properties.
        else if (NotNull(properties).TryGetValue(key, out var propValue))
        {
            overrideValue = propValue;
        }
        else
        {
            // An unusable filter outranks missing context, so check the filter before blaming the properties.
            AssertFilterSupported(propertyFilter);
            throw new InconclusiveMatchException(
                "Can't match properties without a given property value",
                UnresolvedFlagReason.MissingContext);
        }

        if (propertyFilter.Operator is ComparisonOperator.IsSet or ComparisonOperator.IsNotSet)
        {
            return propertyFilter.Operator is ComparisonOperator.IsSet;
        }

        if (propertyFilter.Value is not { } value)
        {
            throw new InconclusiveMatchException("The filter property value is null", UnresolvedFlagReason.UnsupportedDefinition);
        }

        if (overrideValue is null
            && propertyFilter.Operator is not (
                ComparisonOperator.Exact
                or ComparisonOperator.IsNot
                or ComparisonOperator.ContainsIgnoreCase
                or ComparisonOperator.DoesNotContainIgnoreCase
                or ComparisonOperator.StartsWith
                or ComparisonOperator.NotStartsWith
                or ComparisonOperator.EndsWith
                or ComparisonOperator.NotEndsWith
                or ComparisonOperator.Regex
                or ComparisonOperator.NotRegex))
        {
            // The backend stringifies null for string operators and exact matching. Other value operators keep the
            // existing null non-match behavior.
            return false;
        }

        // NaN and +/-Infinity serialize as null, so they never satisfy a numeric comparison. Double.CompareTo
        // would otherwise order them below every finite value and make "less than" rules match.
        if (propertyFilter.Operator is ComparisonOperator.GreaterThan
                or ComparisonOperator.GreaterThanOrEquals
                or ComparisonOperator.LessThan
                or ComparisonOperator.LessThanOrEquals
            && overrideValue is float or double
            && !IsFinite(overrideValue))
        {
            return false;
        }

        // A new operator here also needs an arm in AssertOperatorSupported.
        return propertyFilter.Operator switch
        {
            ComparisonOperator.Exact => value.IsExactMatch(overrideValue, LocalEvaluationApiResult.PropertyMatchingVersion),
            ComparisonOperator.IsNot => !value.IsExactMatch(overrideValue, LocalEvaluationApiResult.PropertyMatchingVersion),
            ComparisonOperator.GreaterThan => value < overrideValue,
            ComparisonOperator.GreaterThanOrEquals => value <= overrideValue,
            ComparisonOperator.LessThan => value > overrideValue,
            ComparisonOperator.LessThanOrEquals => value >= overrideValue,
            ComparisonOperator.ContainsIgnoreCase => value.IsContainedByAsciiIgnoreCase(overrideValue),
            ComparisonOperator.DoesNotContainIgnoreCase => !value.IsContainedByAsciiIgnoreCase(overrideValue),
            ComparisonOperator.StartsWith => value.IsPrefixOfAsciiIgnoreCase(overrideValue),
            ComparisonOperator.NotStartsWith => !value.IsPrefixOfAsciiIgnoreCase(overrideValue),
            ComparisonOperator.EndsWith => value.IsSuffixOfAsciiIgnoreCase(overrideValue),
            ComparisonOperator.NotEndsWith => !value.IsSuffixOfAsciiIgnoreCase(overrideValue),
            ComparisonOperator.Regex => value.MatchFeatureFlagRegex(overrideValue),
            ComparisonOperator.NotRegex => !value.MatchFeatureFlagRegex(overrideValue),
            ComparisonOperator.IsDateBefore => value.CompareDate(overrideValue, _timeProvider.GetUtcNow()) < 0,
            ComparisonOperator.IsDateAfter => value.CompareDate(overrideValue, _timeProvider.GetUtcNow()) > 0,
            ComparisonOperator.SemverEquals => value.CompareSemver(overrideValue) == 0,
            ComparisonOperator.SemverNotEquals => value.CompareSemver(overrideValue) != 0,
            ComparisonOperator.SemverGreaterThan => value.CompareSemver(overrideValue) > 0,
            ComparisonOperator.SemverGreaterThanOrEquals => value.CompareSemver(overrideValue) >= 0,
            ComparisonOperator.SemverLessThan => value.CompareSemver(overrideValue) < 0,
            ComparisonOperator.SemverLessThanOrEquals => value.CompareSemver(overrideValue) <= 0,
            ComparisonOperator.SemverTilde => value.IsSemverTildeMatch(overrideValue),
            ComparisonOperator.SemverCaret => value.IsSemverCaretMatch(overrideValue),
            ComparisonOperator.SemverWildcard => value.IsSemverWildcardMatch(overrideValue),
            null => true, // If no operator is specified, just return true.
            _ => throw new InconclusiveMatchException($"Unknown operator: {propertyFilter.Operator}", UnresolvedFlagReason.UnsupportedDefinition)
        };
    }

    // A cohort reports a regex it cannot run as UnsupportedDefinition. At flag level the same regex
    // resolves locally as no match, so this check stays out of AssertFilterSupported.
    static bool IsCohortRegexUnsupported(PropertyFilter propertyFilter)
        => propertyFilter is { Operator: ComparisonOperator.Regex or ComparisonOperator.NotRegex, Value: { } value }
           && (value.StringValue is not { } pattern || !RegexHelpers.CanMatchLocally(pattern));

    // Person keys apply only to person filters, and group keys only to group filters of their own group type. Like the
    // flags service, a group filter without its own index reads the group type it is evaluated in. No other filter
    // type resolves from a listing.
    static bool IsKnownAbsent(PropertyFilter propertyFilter, HashSet<string>? absentKeys, int? absentKeysGroupTypeIndex)
        => absentKeys is not null
           && propertyFilter.Type switch
           {
               FilterType.Person => absentKeysGroupTypeIndex is null,
               FilterType.Group => absentKeysGroupTypeIndex is not null
                                   && (propertyFilter.GroupTypeIndex is null || propertyFilter.GroupTypeIndex == absentKeysGroupTypeIndex),
               _ => false
           }
           && propertyFilter.Key is { } key
           && absentKeys.Contains(key);

    // The result for a property listed as known absent. Run AssertOperatorSupported first, so an operator local
    // evaluation can't run, or a missing filter value, stays inconclusive.
    static bool MatchesKnownAbsentProperty(PropertyFilter propertyFilter)
        => propertyFilter.Operator is ComparisonOperator.IsNotSet
            or ComparisonOperator.IsNot
            or ComparisonOperator.DoesNotContainIgnoreCase
            or ComparisonOperator.NotStartsWith
            or ComparisonOperator.NotEndsWith
            or ComparisonOperator.NotRegex;

    static bool IsPropertyMissing(PropertyFilter propertyFilter, Dictionary<string, object?>? properties)
        => properties is not null
           && !string.Equals(propertyFilter.Key, PostHogProperties.DistinctId, StringComparison.Ordinal)
           && !properties.ContainsKey(propertyFilter.Key);

    /// <summary>
    /// Throws an <see cref="InconclusiveMatchException"/> with the <see cref="UnresolvedFlagReason.UnsupportedDefinition"/>
    /// reason when local evaluation cannot use the filter, whatever the properties hold: an unknown operator, or a
    /// filter value that the operator cannot parse.
    /// </summary>
    // Keep the operator list in sync with the switch in MatchProperty. An operator missing here is reported as
    // unsupported when the property is absent, and in the load-time warning.
    void AssertFilterSupported(PropertyFilter propertyFilter)
    {
        AssertOperatorSupported(propertyFilter);
        if (propertyFilter.Value is not { } value)
        {
            return;
        }

        switch (propertyFilter.Operator)
        {
            case ComparisonOperator.Regex or ComparisonOperator.NotRegex:
                if (value.StringValue is { } pattern && !RegexHelpers.IsCompatiblePattern(pattern))
                {
                    throw new InconclusiveMatchException("Regex syntax requires server evaluation", UnresolvedFlagReason.UnsupportedDefinition);
                }
                return;
            case ComparisonOperator.IsDateBefore or ComparisonOperator.IsDateAfter:
                // Resolve it against the clock, as MatchProperty does: 1D and 3000y parse but have no date.
                value.ResolveFilterDate(_timeProvider.GetUtcNow());
                return;
            case ComparisonOperator.SemverEquals
                or ComparisonOperator.SemverNotEquals
                or ComparisonOperator.SemverGreaterThan
                or ComparisonOperator.SemverGreaterThanOrEquals
                or ComparisonOperator.SemverLessThan
                or ComparisonOperator.SemverLessThanOrEquals
                or ComparisonOperator.SemverTilde
                or ComparisonOperator.SemverCaret:
                value.ParseFilterSemver();
                return;
            case ComparisonOperator.SemverWildcard:
                value.ParseFilterWildcard();
                return;
        }
    }

    // The part of AssertFilterSupported that does not read the filter value: the operator must be one MatchProperty
    // runs, and a value-requiring operator must have a value. A property listed as known absent resolves after this
    // check alone, as the flags service decides a missing property before it reads the condition value.
    // Keep the operator list in sync with the switch in MatchProperty. An operator missing here is reported as
    // unsupported when the property is absent, and in the load-time warning.
    static void AssertOperatorSupported(PropertyFilter propertyFilter)
    {
        if (propertyFilter.Operator is ComparisonOperator.IsSet or ComparisonOperator.IsNotSet)
        {
            return;
        }

        if (propertyFilter.Value is null)
        {
            throw new InconclusiveMatchException("The filter property value is null", UnresolvedFlagReason.UnsupportedDefinition);
        }

        switch (propertyFilter.Operator)
        {
            case null
                or ComparisonOperator.Exact
                or ComparisonOperator.IsNot
                or ComparisonOperator.GreaterThan
                or ComparisonOperator.GreaterThanOrEquals
                or ComparisonOperator.LessThan
                or ComparisonOperator.LessThanOrEquals
                or ComparisonOperator.ContainsIgnoreCase
                or ComparisonOperator.DoesNotContainIgnoreCase
                or ComparisonOperator.StartsWith
                or ComparisonOperator.NotStartsWith
                or ComparisonOperator.EndsWith
                or ComparisonOperator.NotEndsWith
                or ComparisonOperator.Regex
                or ComparisonOperator.NotRegex
                or ComparisonOperator.IsDateBefore
                or ComparisonOperator.IsDateAfter
                or ComparisonOperator.SemverEquals
                or ComparisonOperator.SemverNotEquals
                or ComparisonOperator.SemverGreaterThan
                or ComparisonOperator.SemverGreaterThanOrEquals
                or ComparisonOperator.SemverLessThan
                or ComparisonOperator.SemverLessThanOrEquals
                or ComparisonOperator.SemverTilde
                or ComparisonOperator.SemverCaret
                or ComparisonOperator.SemverWildcard:
                return;
            default:
                throw new InconclusiveMatchException($"Unknown operator: {propertyFilter.Operator}", UnresolvedFlagReason.UnsupportedDefinition);
        }
    }

    /// <summary>
    /// Evaluates a flag dependency property filter.
    /// </summary>
    /// <param name="propertyFilter">The <see cref="PropertyFilter"/> to evaluate.</param>
    /// <param name="evaluationCache">The cache of already evaluated flags.</param>
    /// <param name="context">The inputs of the top-level flag evaluation.</param>
    /// <returns><c>true</c> if the current user/group matches the flag dependency. Otherwise <c>false</c>.</returns>
    bool MatchFlagDependencyFilter(
        PropertyFilter propertyFilter,
        Dictionary<string, StringOrValue<bool>> evaluationCache,
        FlagEvaluationContext context)
    {
        Debug.Assert(propertyFilter.Type == FilterType.Flag);

        // Validate inputs and dependencies
        var (flagKey, propertyValue) = ValidateFlagDependencyFilter(propertyFilter);

        // Check that the chain is loaded and evaluate the referenced flag
        var immediateDependencyValue = EvaluateDependencyChain(propertyFilter.DependencyChain!, flagKey, evaluationCache, context);

        // Match the value against expectations
        return MatchesDependencyValue(propertyValue, immediateDependencyValue);
    }

    static bool IsFinite(object value) => value switch
    {
        float f => !float.IsNaN(f) && !float.IsInfinity(f),
        double d => !double.IsNaN(d) && !double.IsInfinity(d),
        _ => true
    };

    static (string flagKey, PropertyFilterValue propertyValue) ValidateFlagDependencyFilter(PropertyFilter propertyFilter)
    {
        var flagKey = NotNull(propertyFilter.Key);

        if (propertyFilter.Value is not { } propertyValue)
        {
            throw new InconclusiveMatchException("The filter property value is null", UnresolvedFlagReason.UnsupportedDefinition);
        }

        // Check if dependency_chain is present - it should always be provided for flag dependencies
        if (propertyFilter.DependencyChain is null)
        {
            throw new InconclusiveMatchException(
                $"Flag dependency property for '{flagKey}' is missing required 'dependency_chain' field",
                UnresolvedFlagReason.UnsupportedDefinition);
        }

        // Handle circular dependency (empty chain means circular)
        if (propertyFilter.DependencyChain.Count == 0)
        {
            // Circular dependencies should evaluate to inconclusive as per PostHog API design
            throw new InconclusiveMatchException(
                $"Flag dependency property for '{flagKey}' has an empty 'dependency_chain' field indicating a circular dependency",
                UnresolvedFlagReason.UnsupportedDefinition);
        }

        // The last item in the dependency chain should be the value in the current property filter.
        if (propertyFilter.DependencyChain[^1] != flagKey)
        {
            throw new InconclusiveMatchException(
                $"Flag dependency property for '{flagKey}' has an invalid 'dependency_chain' field - last item should be the flag key itself",
                UnresolvedFlagReason.UnsupportedDefinition);
        }

        return (flagKey, propertyValue);
    }

    // Checks that every flag in the dependency chain has a loaded definition, then evaluates only the referenced flag.
    StringOrValue<bool> EvaluateDependencyChain(IReadOnlyList<string> dependencyChain,
        string flagKey,
        Dictionary<string, StringOrValue<bool>> evaluationCache,
        FlagEvaluationContext context)
    {
        // A dependency with no definition outranks one that is only inconclusive, so check the whole chain before
        // evaluating any of it.
        var missingDependency = dependencyChain.FirstOrDefault(
            depFlagKey => !evaluationCache.ContainsKey(depFlagKey) && !_localFeatureFlags.ContainsKey(depFlagKey));
        if (missingDependency is not null)
        {
            throw new InconclusiveMatchException(
                $"Cannot evaluate flag dependency '{missingDependency}' - flag not found in local flags",
                UnresolvedFlagReason.UnsupportedDefinition);
        }

        // Like the flags service, only the referenced flag is evaluated, with full flag evaluation. Its own
        // conditions evaluate the flags they depend on, so a flag it skips, such as the release conditions of an
        // enrollment flag, never decides the comparison.
        if (evaluationCache.TryGetValue(flagKey, out var cachedResult))
        {
            return cachedResult;
        }

        // The cache is shared by every flag of one evaluation, so the in-progress keys and the dependencies that
        // could not be evaluated are tracked per cache.
        var state = _dependencyStates.GetValue(evaluationCache, _ => new DependencyEvaluationState(MaxFlagDependencyEvaluations));
        if (state.Failures.TryGetValue(flagKey, out var failure))
        {
            throw failure;
        }

        // A malformed chain that leads back to a flag still being evaluated is a cycle. Every flag on the cycle has
        // a circular definition.
        if (state.IsInProgress(flagKey))
        {
            state.MarkCycleFrom(flagKey);
            throw new InconclusiveMatchException(
                $"Flag dependency '{flagKey}' leads back to itself",
                UnresolvedFlagReason.UnsupportedDefinition);
        }

        // Deeper chains are inconclusive, so a long chain can't exhaust the stack, which would end the process. The
        // path holds the top-level flag too, so the depth counts dependency edges.
        var entryDepth = state.Depth;
        if (entryDepth > MaxDependencyDepth)
        {
            state.CutOff(flagKey);
            throw new InconclusiveMatchException(
                $"Flag dependency chain for '{flagKey}' is deeper than {MaxDependencyDepth}",
                UnresolvedFlagReason.UnresolvedDependency);
        }

        // Cycle failures are not cached and results limited by depth are evaluated again, so a shallower reference
        // can still resolve the flag. The budget bounds the work that re-evaluating them takes.
        if (state.Evaluations >= state.MaxEvaluations)
        {
            state.CutOff(flagKey);
            throw new InconclusiveMatchException(
                $"Flag dependency '{flagKey}' exceeds the budget of {state.MaxEvaluations} dependency evaluations",
                UnresolvedFlagReason.UnresolvedDependency);
        }

        // A result that ran out of depth or budget below it only holds on its path. A value is reused only at the
        // exact same depth, where evaluating it again would give the same result. A failure is reused at the same
        // depth or deeper, which stays conservatively inconclusive and keeps the work linear: a deeper cut-off could
        // hide what failed, so the flag is left to the server. Either holds only until a flag that ran out of depth or
        // budget is resolved, such as the tail of the chain that ran out, so the flag is evaluated again after that.
        if (state.TryGetDepthLimitedValue(flagKey, entryDepth, out var depthLimitedValue))
        {
            state.DepthLimitHits++;
            return depthLimitedValue;
        }
        if (state.TryGetDepthLimitedFailure(flagKey, entryDepth, out var depthLimitedFailure))
        {
            state.DepthLimitHits++;
            throw depthLimitedFailure;
        }

        state.Evaluations++;
        Interlocked.Increment(ref DependencyEvaluationCount);
        var parentKey = state.CurrentFlag;
        var cycleHits = state.CycleHits;
        var depthLimitHits = state.DepthLimitHits;
        var resolutionVersion = state.ResolutionVersion;
        state.Enter(flagKey);
        try
        {
            var result = EvaluateSingleDependency(_localFeatureFlags[flagKey], evaluationCache, context);
            // A value computed while a cycle was in progress only holds while it is, so it is not stored.
            if (state.CycleHits == cycleHits)
            {
                if (state.DepthLimitHits == depthLimitHits)
                {
                    state.Cache(evaluationCache, flagKey, result);
                }
                else
                {
                    state.StoreDepthLimitedValue(flagKey, entryDepth, resolutionVersion, result);
                }
            }
            return result;
        }
        catch (Exception e) when (e is InconclusiveMatchException or RequiresServerEvaluationException)
        {
            // A failure that does not depend on the path, such as missing context, fails the same way again, so it
            // is not evaluated again: a graph of shared dependencies would otherwise take exponential time.
            if (state.CycleHits == cycleHits)
            {
                if (state.DepthLimitHits == depthLimitHits)
                {
                    state.RecordFailure(flagKey, e);
                }
                else
                {
                    state.StoreDepthLimitedFailure(flagKey, entryDepth, resolutionVersion, e);
                }
            }

            // A flag whose dependency leads back to it has a circular definition itself.
            if (e is InconclusiveMatchException && state.IsCycleEdge(parentKey, flagKey))
            {
                throw new InconclusiveMatchException(e.Message, UnresolvedFlagReason.UnsupportedDefinition, e);
            }
            throw;
        }
        finally
        {
            state.Exit();
        }
    }

    // A dependency failure computed while the depth limit or the budget cut off a branch below it and no cycle was
    // hit, with the depth it was reached at and the resolution version from before it was evaluated.
    readonly record struct DepthLimitedFailure(int Depth, int ResolutionVersion, Exception Failure);

    sealed class DependencyEvaluationState(int maxEvaluations)
    {
        readonly List<string> _path = [];
        readonly HashSet<string> _inProgress = new(StringComparer.Ordinal);
        readonly HashSet<(string From, string To)> _cycleEdges = [];
        // The flags cut off by the depth limit or the budget, or with a depth-limited result, that are not resolved yet.
        // Created on first use, since most evaluations never hit the depth limit or the budget.
        HashSet<string>? _depthLimitedKeys;

        public Dictionary<string, Exception> Failures { get; } = new(StringComparer.Ordinal);
        // The results of flags that ran out of depth or budget below them. These are not in the evaluation cache,
        // since they only hold on their path. A value is kept for each depth it was reached at, with the resolution
        // version from before it was evaluated, so references from different depths don't evict each other's value.
        Dictionary<(string FlagKey, int Depth), (int ResolutionVersion, StringOrValue<bool> Value)>? _depthLimitedValues;
        // A failure is kept for the shallowest depth it was reached at in its resolution version, as it is reused at
        // that depth or deeper.
        Dictionary<string, DepthLimitedFailure>? _depthLimitedFailures;
        // Changes whenever a flag that was cut off or has a depth-limited result is resolved, which can change the
        // depth-limited results recorded before. Resolving any other flag leaves them as they are.
        public int ResolutionVersion { get; private set; }
        public int CycleHits { get; set; }
        public int DepthLimitHits { get; set; }
        public int Evaluations { get; set; }
        public int MaxEvaluations { get; } = maxEvaluations;
        public int Depth => _path.Count;
        public string? CurrentFlag => _path.Count > 0 ? _path[^1] : null;

        public bool IsInProgress(string flagKey) => _inProgress.Contains(flagKey);

        public void CutOff(string flagKey)
        {
            DepthLimitHits++;
            AddDepthLimitedKey(flagKey);
        }

        public bool TryGetDepthLimitedValue(string flagKey, int depth, out StringOrValue<bool> value)
        {
            if (_depthLimitedValues is not null
                && _depthLimitedValues.TryGetValue((flagKey, depth), out var stored)
                && stored.ResolutionVersion == ResolutionVersion)
            {
                value = stored.Value;
                return true;
            }
            value = default;
            return false;
        }

        public bool TryGetDepthLimitedFailure(string flagKey, int depth, [NotNullWhen(returnValue: true)] out Exception? failure)
        {
            if (_depthLimitedFailures is not null
                && _depthLimitedFailures.TryGetValue(flagKey, out var stored)
                && stored.ResolutionVersion == ResolutionVersion
                && depth >= stored.Depth)
            {
                failure = stored.Failure;
                return true;
            }
            failure = null;
            return false;
        }

        public void StoreDepthLimitedValue(string flagKey, int depth, int resolutionVersion, StringOrValue<bool> value)
        {
            _depthLimitedValues ??= [];
            _depthLimitedValues[(flagKey, depth)] = (resolutionVersion, value);
            AddDepthLimitedKey(flagKey);
        }

        public void StoreDepthLimitedFailure(string flagKey, int depth, int resolutionVersion, Exception failure)
        {
            // A failure from a newer resolution version replaces the old one, and otherwise the shallowest is kept.
            _depthLimitedFailures ??= new(StringComparer.Ordinal);
            if (!_depthLimitedFailures.TryGetValue(flagKey, out var stored)
                || stored.ResolutionVersion != resolutionVersion
                || depth < stored.Depth)
            {
                _depthLimitedFailures[flagKey] = new DepthLimitedFailure(depth, resolutionVersion, failure);
            }
            AddDepthLimitedKey(flagKey);
        }

        void AddDepthLimitedKey(string flagKey) => (_depthLimitedKeys ??= new(StringComparer.Ordinal)).Add(flagKey);

        public void Cache(Dictionary<string, StringOrValue<bool>> evaluationCache, string flagKey, StringOrValue<bool> result)
        {
            evaluationCache[flagKey] = result;
            Resolve(flagKey);
        }

        public void RecordFailure(string flagKey, Exception failure)
        {
            Failures[flagKey] = failure;
            Resolve(flagKey);
        }

        void Resolve(string flagKey)
        {
            if (_depthLimitedKeys is not null && _depthLimitedKeys.Remove(flagKey))
            {
                ResolutionVersion++;
            }
        }

        public void Enter(string flagKey)
        {
            _path.Add(flagKey);
            _inProgress.Add(flagKey);
        }

        public void Exit()
        {
            _inProgress.Remove(_path[^1]);
            _path.RemoveAt(_path.Count - 1);
        }

        public void MarkCycleFrom(string flagKey)
        {
            CycleHits++;
            for (var i = _path.LastIndexOf(flagKey); i < _path.Count - 1; i++)
            {
                _cycleEdges.Add((_path[i], _path[i + 1]));
            }
        }

        public bool IsCycleEdge(string? parentKey, string flagKey)
            => parentKey is not null && _cycleEdges.Contains((parentKey, flagKey));
    }

    // Evaluates a single flag dependency like a standalone flag with the top-level inputs, so it uses its own
    // aggregation, properties and bucketing identifier, as the flags service does.
    StringOrValue<bool> EvaluateSingleDependency(
        LocalFeatureFlag depFlag,
        Dictionary<string, StringOrValue<bool>> evaluationCache,
        FlagEvaluationContext context)
    {
        // Recursively evaluate the dependency
        try
        {
            // Checked before the active check, as in ComputeFlagLocallyWithCache: a dependency the service can't
            // parse leaves the flag that depends on it unresolved, even when the dependency is inactive.
            AssertConditionFilterTypesUsable(depFlag);

            // Check if the dependency flag is active (same check as in ComputeFlagLocallyWithCache)
            if (!depFlag.Active)
            {
                return false;
            }

            var depResult = ComputeFlagLocallyWithCache(
                depFlag,
                context,
                evaluationCache,
                false);
            return depResult;
        }
        catch (InconclusiveMatchException e)
        {
            // If we can't evaluate a dependency, propagate the error. The dependency's own reason belongs to the
            // dependency, not to the flag that depends on it.
            throw new InconclusiveMatchException(
                $"Cannot evaluate flag dependency '{depFlag.Key}': {e.Message}",
                UnresolvedFlagReason.UnresolvedDependency,
                e);
        }
        catch (RequiresServerEvaluationException e)
        {
            // Keep the server exception, so the dependent flag also falls back to the server, which has the data.
            throw new RequiresServerEvaluationException(
                $"Cannot evaluate flag dependency '{depFlag.Key}': {e.Message}",
                UnresolvedFlagReason.UnresolvedDependency,
                e);
        }
    }

    internal static bool MatchesDependencyValue(PropertyFilterValue expectedValue, StringOrValue<bool> actualValue)
    {
        return actualValue switch
        {
            // String variant case - check for exact match or boolean true
            { IsString: true, StringValue: { Length: > 0 } stringValue } =>
                expectedValue switch
                {
                    { BooleanValue: { } booleanValue } => booleanValue, // Any variant matches boolean true
                    { StringValue: { } expectedString } => string.Equals(stringValue, expectedString, StringComparison.Ordinal),
                    _ => false
                },

            // Boolean case - must match expected boolean value
            { IsValue: true, Value: { } boolValue } when expectedValue.BooleanValue.HasValue =>
                expectedValue.BooleanValue.Value == boolValue,

            _ => false
        };
    }

    long? ConvertIdToInt64(string id)
    {
        if (long.TryParse(id, out var intId))
        {
            return intId;
        }

        _logger.LogErrorInvalidGroupIdSkipped(id);
        return null;
    }

    static byte[] HashData(string key)
    {
        var keyBytes = Encoding.UTF8.GetBytes(key);
#pragma warning disable CA5350 // This SHA is not used for security purposes
#if NETSTANDARD2_0 || NETSTANDARD2_1
        using var sha1 = new System.Security.Cryptography.SHA1Managed();
        return sha1.ComputeHash(keyBytes);
#else
        return SHA1.HashData(keyBytes);
#endif
#pragma warning restore
    }

    // An early access feature returns the person's enrollment before the holdout and conditions, also for a group
    // flag. Returns null when the enrollment key is listed as known absent, so evaluation continues as for a person
    // without the property.
    static bool? MatchFeatureEnrollment(
        LocalFeatureFlag flag,
        Dictionary<string, object?> personProperties,
        KnownAbsentPropertyKeys? knownAbsent)
    {
        var enrollmentKey = $"$feature_enrollment/{flag.Key}";
        if (knownAbsent?.Person?.Contains(enrollmentKey) == true)
        {
            return null;
        }

        if (!personProperties.TryGetValue(enrollmentKey, out var enrollment))
        {
            // Omitted properties don't prove the person has no stored enrollment, so only the flags service knows.
            throw new InconclusiveMatchException(
                $"Flag \"{flag.Key}\" has feature enrollment and '{enrollmentKey}' was not passed",
                UnresolvedFlagReason.MissingContext);
        }

        return IsEnrolled(enrollment);
    }

    // Like the flags service, only the boolean true and the string "true" mean enrolled.
    static bool IsEnrolled(object? value) => value switch
    {
        JsonDocument document => IsEnrolled(document.RootElement),
        JsonValue jsonValue => jsonValue.TryGetValue<JsonElement>(out var element)
            ? IsEnrolled(element)
            : (jsonValue.TryGetValue<bool>(out var b) && b) || (jsonValue.TryGetValue<string>(out var s) && s == "true"),
        bool b => b,
        string s => s == "true",
        JsonElement { ValueKind: JsonValueKind.True } => true,
        JsonElement { ValueKind: JsonValueKind.String } element => element.GetString() == "true",
        _ => false,
    };

    static string? GetHoldoutVariant(FeatureFlagFilters? filters, string bucketingId)
    {
        if (filters?.HoldoutId is not { } holdoutId || filters.HoldoutExclusionPercentage is not { } rawPercentage)
        {
            return null;
        }

        var percentage = Math.Min(Math.Max(rawPercentage, 0), 100);
        // The flags service hashes "holdout-<value>", not the dot-separated flag hash.
        if (percentage < 100 && HashValue($"holdout-{bucketingId}") > percentage / 100)
        {
            return null;
        }

        return "holdout-" + holdoutId.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    // This function takes a distinct_id and a feature flag key and returns a float between 0 and 1.
    // Given the same distinct_id and key, it'll always return the same float. These floats are
    // uniformly distributed between 0 and 1, so if we want to show this feature to 20% of traffic
    // we can do _hash(key, distinct_id) < 0.2
    // Ported from https://github.com/PostHog/posthog-python/blob/master/posthog/feature_flags.py#L23C1-L30
    static double Hash(string key, string distinctId, string salt = "")
        => HashValue($"{key}.{distinctId}{salt}");

    static double HashValue(string value)
    {
        var hashBytes = HashData(value);

#pragma warning restore CA5350

        // Convert the first 15 characters of the hex representation to an integer
        var hexString = Convert.ToHexString(hashBytes)[..15];
        var hashVal = Convert.ToUInt64(hexString, 16);

        // Ensure the value is within the correct range (60 bits)
        hashVal &= 0xFFFFFFFFFFFFFFF;

        return hashVal / LongScale;
    }
}

internal static partial class LocalEvaluatorLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] Unknown group type index {AggregationGroupIndex} for feature flag {FlagKey}")]
    public static partial void LogWarnUnknownGroupType(this ILogger<LocalEvaluator> logger, int aggregationGroupIndex, string flagKey);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Debug,
        Message = "[FEATURE FLAGS] Can't compute group feature flag: {FlagKey} without group types passed in")]
    public static partial void LogDebugGroupTypeNotPassedIn(this ILogger<LocalEvaluator> logger, string flagKey);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] Can't compute group feature flag: {FlagKey} without group types passed in")]
    public static partial void LogWarnGroupTypeNotPassedIn(this ILogger<LocalEvaluator> logger, string flagKey);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Debug,
        Message = "Failed to compute property {Property} locally")]
    public static partial void LogDebugFailedToComputeProperty(this ILogger<LocalEvaluator> logger, Exception e, Filter property);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Error,
        Message = "Group Type mapping has an invalid group type id: {GroupTypeId}. Skipping it.")]
    public static partial void LogErrorInvalidGroupIdSkipped(this ILogger<LocalEvaluator> logger, string groupTypeId);

    [LoggerMessage(
        EventId = 7,
        Level = LogLevel.Error,
        Message = "[FEATURE FLAGS] Unable to get feature flags and payloads")]
    public static partial void LogErrorUnableToGetFeatureFlagsAndPayloads(this ILogger<LocalEvaluator> logger, Exception exception);

    [LoggerMessage(
        EventId = 500,
        Level = LogLevel.Error,
        Message = "Unexpected exception occurred during local evaluation.")]
    public static partial void LogErrorUnexpectedException(this ILogger<LocalEvaluator> logger, Exception exception);
}