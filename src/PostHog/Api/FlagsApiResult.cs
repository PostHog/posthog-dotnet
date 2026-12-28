using Microsoft.Extensions.Logging;
using PostHog.Features;
using PostHog.Json;
using PostHog.Library;

namespace PostHog.Api;

/// <summary>
/// The API result for the <c>/flags</c> endpoint. Some properties are omitted because they are not necessary
/// for server-side scenarios.
/// </summary>
internal record FlagsApiResult
{
    /// <summary>
    /// The feature flags that are enabled for the user.
    /// </summary>
    public IReadOnlyDictionary<string, StringOrValue<bool>>? FeatureFlags { get; init; }

    /// <summary>
    /// The payloads of the feature flags.
    /// </summary>
    public IReadOnlyDictionary<string, string>? FeatureFlagPayloads { get; init; }

    /// <summary>
    /// Details about the active feature flags.
    /// </summary>
    public IReadOnlyDictionary<string, FeatureFlagResult>? Flags { get; init; }

    /// <summary>
    /// Whether there were errors while computing the feature flags.
    /// </summary>
    public bool ErrorsWhileComputingFlags { get; init; }

    /// <summary>
    /// The name of the features that are limited by quota.
    /// </summary>
    public IReadOnlyList<string>? QuotaLimited { get; init; }

    /// <summary>
    /// The request Id of the API request.
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// The timestamp when the feature flags were evaluated (milliseconds since Unix epoch).
    /// </summary>
    public long? EvaluatedAt { get; init; }

    /// <summary>
    /// Whether the server gated this project into sending minimal <c>$feature_flag_called</c> events.
    /// <c>null</c> when the server does not report the field (older deployments and legacy response formats).
    /// </summary>
    public bool? MinimalFlagCalledEvents { get; init; }

    /// <summary>
    /// Whether a flag has no typed value, so the response is from a server that does not support <c>/flags?v=4</c>.
    /// </summary>
    public bool HasUntypedFlags() => Flags is { } flags
        ? flags.Values.Any(record => !record.HasTypedValue)
        : FeatureFlags is { Count: > 0 };
}

/// <summary>
/// Normalized feature flag evaluation results returned by the <c>/flags</c> endpoint.
/// </summary>
/// <remarks>
/// This is a transformation of the raw flags API response into a shape that is easier for SDK callers and caches to consume.
/// </remarks>
public record FlagsResult
{
    /// <summary>
    /// The flags the server reported as failed. They are not in <see cref="Flags"/>.
    /// </summary>
    internal IReadOnlyCollection<string> FailedKeys { get; init; } = [];

    /// <summary>
    /// The flags whose record could not be read. They are disabled in <see cref="Flags"/>.
    /// </summary>
    internal IReadOnlyCollection<string> UnreadableKeys { get; init; } = [];

    /// <summary>
    /// A dictionary of feature flags returned by the API.
    /// </summary>
    public IReadOnlyDictionary<string, FeatureFlag> Flags { get; init; } = new Dictionary<string, FeatureFlag>();

    /// <summary>
    /// Whether there were errors while computing the feature flags.
    /// </summary>
    public bool ErrorsWhileComputingFlags { get; init; }

    /// <summary>
    /// The request Id of the API request.
    /// </summary>
    public string? RequestId { get; init; }

    /// <summary>
    /// The timestamp when the feature flags were evaluated (milliseconds since Unix epoch).
    /// </summary>
    public long? EvaluatedAt { get; init; }

    /// <summary>
    /// The list of feature flags that are limited by quota.
    /// </summary>
    public IReadOnlyList<string> QuotaLimited { get; init; } = [];

    /// <summary>
    /// Whether the server gated this project into sending minimal <c>$feature_flag_called</c> events.
    /// <c>false</c> when the response does not carry the field.
    /// </summary>
    public bool MinimalFlagCalledEvents { get; init; }
}

/// <summary>
/// A flag result with more metadata about the flag.
/// </summary>
internal record FeatureFlagWithMetadata : FeatureFlag
{
    /// <summary>
    /// The database id of the flag.
    /// </summary>
    public required int Id { get; init; }

    /// <summary>
    /// The version of the flag.
    /// </summary>
    public required int Version { get; init; }

    /// <summary>
    /// The description of why the flag evaluated as it did. <c>null</c> when the server sends none.
    /// </summary>
    public required string? Reason { get; init; }
}

internal static class FlagsApiResultExtensions
{
    public static FlagsResult ToFlagsResult(this FlagsApiResult? results, ILogger? logger = null)
    {
        if (results is null)
        {
            return new FlagsResult();
        }

        var normalized = results.NormalizeResult();

        // Failed status lives on Flags; filter the parallel FeatureFlags dict by the same keys.
        var failedKeys = normalized.Flags is { } flags
            ? new HashSet<string>(flags.Where(kvp => kvp.Value.Failed == true).Select(kvp => kvp.Key))
            : new HashSet<string>();

        var unreadableKeys = new HashSet<string>();
        foreach (var (key, record) in normalized.Flags ?? new Dictionary<string, FeatureFlagResult>())
        {
            if (record.UnreadableField is { } field)
            {
                unreadableKeys.Add(key);
                logger?.LogWarnUnreadableFeatureFlagRecord(key, field);
            }
        }

        return new FlagsResult
        {
            Flags = normalized.FeatureFlags is { } featureFlags
                ? featureFlags
                    .Where(kvp => !failedKeys.Contains(kvp.Key))
                    .ToReadOnlyDictionary(
                        kvp => kvp.Key,
                        kvp => FeatureFlag.CreateFromFlagsApi(kvp.Key, kvp.Value, normalized, logger))
                : new Dictionary<string, FeatureFlag>(),
            FailedKeys = failedKeys,
            UnreadableKeys = unreadableKeys,
            ErrorsWhileComputingFlags = results.ErrorsWhileComputingFlags,
            RequestId = results.RequestId,
            EvaluatedAt = results.EvaluatedAt,
            QuotaLimited = results.QuotaLimited ?? [],
            MinimalFlagCalledEvents = results.MinimalFlagCalledEvents == true
        };
    }
}