using System.Text.Json;
using PostHog.Api;
using PostHog.Features;
using PostHog.Json;

namespace PostHog;

/// <summary>
/// Interface for the PostHog client. This is the main interface for interacting with PostHog.
/// Use this to identify users and capture events.
/// </summary>
public interface IPostHogClient : IDisposable, IAsyncDisposable
{
    /// <summary>
    /// To marry up whatever a user does before they sign up or log in with what they do after you need to make an
    /// alias call. This will allow you to answer questions like "Which marketing channels leads to users churning
    /// after a month? or "What do users do on our website before signing up? In a purely back-end implementation, this
    /// means whenever an anonymous user does something, you'll want to send a session ID with the capture call.
    /// Then, when that users signs up, you want to do an alias call with the session ID and the newly created user ID.
    /// The same concept applies for when a user logs in. If you're using PostHog in the front-end and back-end,
    ///  doing the identify call in the frontend will be enough.
    /// </summary>
    /// <param name="previousId">The anonymous or temporary identifier you were using for the user.</param>
    /// <param name="newId">The identifier for the known user. This is usually a user id in your database.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>An <see cref="ApiResult"/> with the result of the operation.</returns>
    Task<ApiResult> AliasAsync(string previousId, string newId, CancellationToken cancellationToken);

    /// <summary>
    /// Identifies a user with the specified distinct ID and user properties.
    /// See <seealso href="https://posthog.com/docs/getting-started/identify-users"/>.
    /// </summary>
    /// <remarks>
    /// When you call Identify for a user, PostHog creates a
    /// <see href="https://posthog.com/docs/data/persons">Person Profile</see> of that user. You can use these person
    /// properties to better capture, analyze, and utilize user data. Whenever possible, we recommend passing in all
    /// person properties you have available each time you call identify, as this ensures their person profile on
    /// PostHog is up to date.
    /// </remarks>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="personPropertiesToSet">
    /// Key value pairs to store as a property of the user. Any key value pairs in this dictionary that match
    /// existing property keys will overwrite those properties.
    /// </param>
    /// <param name="personPropertiesToSetOnce">User properties to set only once (ex: Sign up date). If a property already exists, then the
    /// value in this dictionary is ignored.
    /// </param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>An <see cref="ApiResult"/> with the result of the operation.</returns>
    Task<ApiResult> IdentifyAsync(
        string distinctId,
        Dictionary<string, object>? personPropertiesToSet,
        Dictionary<string, object>? personPropertiesToSetOnce,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets a groups properties, which allows asking questions like "Who are the most active companies"
    /// using my product in PostHog.
    /// </summary>
    /// <param name="type">Type of group (ex: 'company'). Limited to 5 per project</param>
    /// <param name="key">Unique identifier for that type of group (ex: 'id:5')</param>
    /// <param name="properties">Additional information about the group.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>An <see cref="ApiResult"/> with the result of the operation.</returns>
    Task<ApiResult> GroupIdentifyAsync(
        string type,
        StringOrValue<int> key,
        Dictionary<string, object>? properties,
        CancellationToken cancellationToken);

    /// <summary>
    /// Sets a groups properties, which allows asking questions like "Who are the most active companies"
    /// using my product in PostHog.
    /// </summary>
    /// <param name="distinctId">The identifier you use for the current user.</param>
    /// <param name="type">Type of group (ex: 'company'). Limited to 5 per project</param>
    /// <param name="key">Unique identifier for that type of group (ex: 'id:5')</param>
    /// <param name="properties">Additional information about the group.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>An <see cref="ApiResult"/> with the result of the operation.</returns>
    Task<ApiResult> GroupIdentifyAsync(
        string distinctId,
        string type,
        StringOrValue<int> key,
        Dictionary<string, object>? properties,
        CancellationToken cancellationToken);

    /// <summary>
    /// Captures an event.
    /// </summary>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="eventName">Human friendly name of the event. Recommended format [object] [verb] such as "Project created" or "User signed up".</param>
    /// <param name="properties">Optional: The properties to send along with the event.</param>
    /// <param name="groups">Optional: Context of what groups are related to this event, example: { ["company"] = "id:5" }. Can be used to analyze companies instead of users.</param>
    /// <param name="sendFeatureFlags">Default: <c>false</c>. If <c>true</c>, feature flags are sent with the captured event.</param>
    /// <param name="timestamp">Optional: Custom timestamp when the event occurred. UTC is preferred; non-UTC input is converted to the equivalent UTC instant. If not provided, uses current time.</param>
    /// <returns><c>true</c> if the event was successfully enqueued. Otherwise <c>false</c>.</returns>
    [Obsolete("Prefer Capture(..., flags: snapshot, ...) using a FeatureFlagEvaluations snapshot from EvaluateFlagsAsync — same payload, no extra /flags request. This overload will be removed in a future major version.", error: false)]
    bool Capture(
        string distinctId,
        string eventName,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        bool sendFeatureFlags,
        DateTimeOffset? timestamp = null);

    /// <summary>
    /// Captures an event and attaches feature flag properties from a previously-evaluated snapshot.
    /// Prefer this over <c>sendFeatureFlags: true</c> when you have already called
    /// <see cref="EvaluateFlagsAsync"/>; it avoids a second <c>/flags</c> request and guarantees the
    /// event reflects the same flag values the caller branched on.
    /// </summary>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="eventName">Human friendly name of the event. Recommended format [object] [verb] such as "Project created" or "User signed up".</param>
    /// <param name="properties">Optional: The properties to send along with the event.</param>
    /// <param name="groups">Optional: Context of what groups are related to this event, example: { ["company"] = "id:5" }. Can be used to analyze companies instead of users.</param>
    /// <param name="flags">A snapshot of feature flag evaluations. When non-null, <c>$feature/&lt;key&gt;</c> and <c>$active_feature_flags</c> are attached from the snapshot — no <c>/flags</c> call is made.</param>
    /// <param name="timestamp">Optional: Custom timestamp when the event occurred. UTC is preferred; non-UTC input is converted to the equivalent UTC instant. If not provided, uses current time.</param>
    /// <returns><c>true</c> if the event was successfully enqueued. Otherwise <c>false</c>.</returns>
    bool Capture(
        string distinctId,
        string eventName,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        FeatureFlagEvaluations? flags,
        DateTimeOffset? timestamp = null)
#if !NETSTANDARD2_0
#pragma warning disable CS0618 // Default delegates to the legacy overload; concrete PostHogClient overrides this with a snapshot-aware path.
        => Capture(distinctId, eventName, properties, groups, sendFeatureFlags: false, timestamp: timestamp)
#pragma warning restore CS0618
#endif
        ;

    /// <summary>
    /// Capture an exception as an event.
    /// </summary>
    /// <param name="exception">The exception to capture.</param>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="properties">Optional: The properties to send along with the event.</param>
    /// <param name="groups">Optional: Context of what groups are related to this event, example: { ["company"] = "id:5" }. Can be used to analyze companies instead of users.</param>
    /// <param name="sendFeatureFlags">Default: <c>false</c>. If <c>true</c>, feature flags are sent with the captured event.</param>
    /// <param name="timestamp">Optional: Custom timestamp when the event occurred. UTC is preferred; non-UTC input is converted to the equivalent UTC instant. If not provided, uses current time.</param>
    /// <returns><c>true</c> if the exception event was successfully enqueued. Otherwise <c>false</c>.</returns>
    [Obsolete("Prefer CaptureException(..., flags: snapshot, ...) using a FeatureFlagEvaluations snapshot from EvaluateFlagsAsync — same payload, no extra /flags request. This overload will be removed in a future major version.", error: false)]
    bool CaptureException(
        Exception exception,
        string distinctId,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        bool sendFeatureFlags,
        DateTimeOffset? timestamp = null);

    /// <summary>
    /// Capture an exception as an event, attaching feature flag properties from a snapshot.
    /// </summary>
    /// <param name="exception">The exception to capture.</param>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="properties">Optional: The properties to send along with the event.</param>
    /// <param name="groups">Optional: Context of what groups are related to this event.</param>
    /// <param name="flags">A snapshot of feature flag evaluations. When non-null, <c>$feature/&lt;key&gt;</c> and <c>$active_feature_flags</c> are attached from the snapshot — no <c>/flags</c> call is made.</param>
    /// <param name="timestamp">Optional: Custom timestamp when the event occurred. UTC is preferred; non-UTC input is converted to the equivalent UTC instant.</param>
    /// <returns><c>true</c> if the exception event was successfully enqueued. Otherwise <c>false</c>.</returns>
    bool CaptureException(
        Exception exception,
        string distinctId,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        FeatureFlagEvaluations? flags,
        DateTimeOffset? timestamp = null)
#if !NETSTANDARD2_0
#pragma warning disable CS0618 // Default delegates to the legacy overload; concrete PostHogClient overrides this with a snapshot-aware path.
        => CaptureException(exception, distinctId, properties, groups, sendFeatureFlags: false, timestamp: timestamp)
#pragma warning restore CS0618
#endif
        ;

    /// <summary>
    /// Determines whether a feature is enabled for the specified user.
    /// </summary>
    /// <param name="featureKey">The name of the feature flag.</param>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="options">Optional: Options used to control feature flag evaluation.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>
    /// <c>true</c> if the feature is enabled for the user; otherwise <c>false</c>.
    /// </returns>
    [Obsolete("Prefer EvaluateFlagsAsync(distinctId).IsEnabled(featureKey) — one /flags request powers all flag branching for the request. This method will be removed in a future major version.", error: false)]
    Task<bool> IsFeatureEnabledAsync(
        string featureKey,
        string distinctId,
        FeatureFlagOptions? options,
        CancellationToken cancellationToken);

    /// <summary>
    /// Retrieves a feature flag.
    /// </summary>
    /// <param name="featureKey">The name of the feature flag.</param>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="options">Optional: Options used to control feature flag evaluation.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>The feature flag result, or <c>null</c> when the SDK cannot evaluate it.</returns>
    [Obsolete("Prefer EvaluateFlagsAsync(distinctId).GetFlag(featureKey) — one /flags request powers all flag branching for the request. This method will be removed in a future major version.", error: false)]
    Task<FeatureFlag?> GetFeatureFlagAsync(
        string featureKey,
        string distinctId,
        FeatureFlagOptions? options,
        CancellationToken cancellationToken);

    /// <summary>
    /// Retrieves the payload attached to the value a feature flag matched for the user.
    /// </summary>
    /// <remarks>
    /// A payload-only read does not send <c>$feature_flag_called</c>. Use
    /// <c>EvaluateFlagsAsync(distinctId).GetFlag(featureKey)</c> when the read should also be reported as an
    /// exposure. A malformed, empty, or whitespace-only serialized payload is logged and read as no payload.
    /// </remarks>
    /// <param name="featureKey">The name of the feature flag.</param>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="matchValue">
    /// Optional: the flag value to read the payload for. When supplied and the flag has a local definition, the
    /// payload is read for that value and the flag is not evaluated. Otherwise the flag is evaluated and the
    /// payload for the matched value is returned.
    /// </param>
    /// <param name="options">Optional: Options used to control feature flag evaluation.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>
    /// The payload for the matched value, or <c>null</c> when the flag is unknown, has no payload for that value,
    /// or its payload could not be decoded.
    /// </returns>
    Task<JsonDocument?> GetFeatureFlagPayloadAsync(
        string featureKey,
        string distinctId,
        StringOrValue<bool>? matchValue = null,
        FeatureFlagOptions? options = null,
        CancellationToken cancellationToken = default)
#if !NETSTANDARD2_0
        => throw new NotSupportedException(
            "GetFeatureFlagPayloadAsync requires PostHogClient. Custom IPostHogClient implementers must override this member.")
#endif
        ;

    /// <summary>
    /// Retrieves a remote config payload.
    /// </summary>
    /// <remarks>
    /// Requires <see cref="PostHogOptions.SecretKey"/>. Returns <c>null</c> when the client is disabled,
    /// the secret key is missing, the payload is missing, or the request fails.
    /// </remarks>
    /// <param name="key">The remote config key.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>The <see cref="JsonDocument"/> payload for the remote config setting, or <c>null</c>.</returns>
    Task<JsonDocument?> GetRemoteConfigPayloadAsync(string key, CancellationToken cancellationToken);

    /// <summary>
    /// Retrieves all the feature flags.
    /// </summary>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="options">Optional: Options used to control feature flag evaluation.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>
    /// A dictionary containing all the feature flags. The key is the feature flag key and the value is the feature flag.
    /// </returns>
    Task<IReadOnlyDictionary<string, FeatureFlag>> GetAllFeatureFlagsAsync(
        string distinctId,
        AllFeatureFlagsOptions? options,
        CancellationToken cancellationToken);

    /// <summary>
    /// Evaluates all feature flags for the given user and returns a <see cref="FeatureFlagEvaluations"/>
    /// snapshot. The snapshot can be used for branching (<c>IsEnabled</c>, <c>GetFlag</c>) and
    /// forwarded to <c>Capture(..., flags: snapshot, ...)</c> to attach flag properties to events
    /// without a second <c>/flags</c> request. <c>$feature_flag_called</c> events are fired lazily
    /// on first access of each flag, deduplicated against the SDK's per-distinct-id cache.
    /// </summary>
    /// <param name="distinctId">The identifier you use for the user.</param>
    /// <param name="options">
    /// Optional: Options used to control feature flag evaluation. <see cref="AllFeatureFlagsOptions.FlagKeysToEvaluate"/>
    /// scopes local evaluation, the underlying <c>/flags</c> request, and the returned snapshot. This differs from
    /// <see cref="FeatureFlagEvaluations.Only(System.Collections.Generic.IEnumerable{string})"/>, which
    /// filters in memory.
    /// </param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>A snapshot of feature flag evaluations.</returns>
    /// <remarks>
    /// <see cref="AllFeatureFlagsOptions.FlagKeysToEvaluate"/> scopes local evaluation, the underlying
    /// <c>/flags</c> request, and the returned snapshot. Requested keys missing from local definitions
    /// trigger remote fallback unless <see cref="AllFeatureFlagsOptions.OnlyEvaluateLocally"/> is
    /// <c>true</c>. <see cref="FeatureFlagEvaluations.Only(System.Collections.Generic.IEnumerable{string})"/>
    /// filters an already-evaluated snapshot in memory. Flags with a loaded local definition that neither local
    /// evaluation nor the fallback resolved are absent from the snapshot and listed with a reason in
    /// <see cref="FeatureFlagEvaluations.UnresolvedFlags"/>.
    /// </remarks>
    Task<FeatureFlagEvaluations> EvaluateFlagsAsync(
        string distinctId,
        AllFeatureFlagsOptions? options,
        CancellationToken cancellationToken)
#if !NETSTANDARD2_0
        => throw new NotSupportedException(
            "EvaluateFlagsAsync requires PostHogClient. Custom IPostHogClient implementers must override this member.")
#endif
        ;

    /// <summary>
    /// Loads (or reloads) feature flag definitions for local evaluation.
    /// </summary>
    /// <remarks>
    /// This method forces a reload of feature flag definitions from the PostHog API and ensures
    /// that the polling mechanism is started for automatic updates. A personal API key is required
    /// for local evaluation. If no personal API key is configured, a warning will be logged.
    /// </remarks>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>A <see cref="Task"/> representing the asynchronous operation.</returns>
    Task LoadFeatureFlagsAsync(CancellationToken cancellationToken);

    /// <summary>
    /// Flushes the event queue and sends all queued events to PostHog.
    /// </summary>
    /// <returns>A <see cref="Task"/>.</returns>
    Task FlushAsync();

    /// <summary>
    /// The version of this library.
    /// </summary>
    string Version { get; }
}