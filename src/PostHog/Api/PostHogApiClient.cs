using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostHog.Json;
using PostHog.Library;
#if NETSTANDARD2_0 || NETSTANDARD2_1
#endif

namespace PostHog.Api;

/// <summary>
/// PostHog API client used to make API calls to PostHog for capturing events, feature flags, etc.
/// </summary>
internal sealed class PostHogApiClient : IDisposable
{
    internal const string LibraryName = "posthog-dotnet";

    readonly TimeProvider _timeProvider;
    readonly HttpClient _httpClient;
    readonly IOptions<PostHogOptions> _options;
    readonly ILogger<PostHogApiClient> _logger;
    readonly FeatureFlagRequestCircuitBreaker _featureFlagRequestCircuitBreaker = new();
    int _loggedUntypedFlags;

    /// <summary>
    /// Initialize a new PostHog client
    /// </summary>
    /// <param name="httpClient">The <see cref="HttpClient"/> used to make requests.</param>
    /// <param name="options">The options used to configure this client.</param>
    /// <param name="timeProvider">The time provider <see cref="TimeProvider"/> to use to determine time.</param>
    /// <param name="logger">The logger.</param>
    public PostHogApiClient(
        HttpClient httpClient,
        IOptions<PostHogOptions> options,
        TimeProvider timeProvider,
        ILogger<PostHogApiClient> logger)
    {
        _options = options;

        _timeProvider = timeProvider;

        _httpClient = httpClient;
        var framework = RuntimeInformation.FrameworkDescription;
        var os = RuntimeInformation.OSDescription;
        var arch = RuntimeInformation.ProcessArchitecture;
        _httpClient.DefaultRequestHeaders.UserAgent.ParseAdd(
            $"{_options.Value.LibraryName}/{_options.Value.LibraryVersion} ({framework}; {os}; {arch})");

        logger.LogTraceApiClientCreated(HostUrl);
        _logger = logger;
    }

    Uri HostUrl => _options.Value.HostUrl;

    string ProjectToken => _options.Value.ProjectToken
                            ?? throw new InvalidOperationException("Either ProjectToken or ProjectApiKey must be provided.");

    /// <summary>
    /// Capture an event with optional properties
    /// </summary>
    /// <param name="events">The events to send to PostHog.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    public async Task<ApiResult> CaptureBatchAsync(
        IEnumerable<CapturedEvent> events,
        CancellationToken cancellationToken)
    {
        var endpointUrl = new Uri(HostUrl, "batch");

        var payload = new Dictionary<string, object>
        {
            // PostHog's ingestion API still expects the project token under the wire name `api_key`.
            ["api_key"] = ProjectToken,
            ["historical_migration"] = false,
            ["batch"] = events.ToReadOnlyList()
        };

        return await _httpClient.PostJsonWithRetryAsync<ApiResult>(
                   endpointUrl,
                   payload,
                   _timeProvider,
                   _options.Value,
                   cancellationToken)
               ?? new ApiResult(0);
    }

    /// <summary>
    /// Method to send an event to the PostHog API's /capture endpoint. This is used for
    /// capturing events, identify, alias, etc.
    /// </summary>
    public async Task<ApiResult> SendEventAsync(
        Dictionary<string, object> payload,
        CancellationToken cancellationToken)
    {
        PrepareAndMutatePayload(payload);

        var endpointUrl = new Uri(HostUrl, "capture");

        return await _httpClient.PostJsonAsync<ApiResult>(endpointUrl, payload, cancellationToken)
               ?? new ApiResult(0);
    }

    /// <summary>
    /// Retrieves all the feature flags for the user by making a request to the <c>/flags</c> endpoint.
    /// </summary>
    /// <param name="distinctUserId">The Id of the user.</param>
    /// <param name="personProperties">Optional: What person properties are known. Used to compute flags locally, if personalApiKey is present. Not needed if using remote evaluation, but can be used to override remote values for the purposes of feature flag evaluation.</param>
    /// <param name="groupProperties">Optional: What group properties are known. Used to compute flags locally, if personalApiKey is present.  Not needed if using remote evaluation, but can be used to override remote values for the purposes of feature flag evaluation.</param>
    /// <param name="flagKeysToEvaluate">The set of flag keys to evaluate. If empty, this returns all flags.</param>
    /// <param name="disableGeoIp">Whether to disable GeoIP enrichment for the request.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <param name="personPropertyKeysKnownAbsent">Optional: Person property keys known absent. Sent only when not empty.</param>
    /// <param name="groupPropertyKeysKnownAbsent">Optional: Group property keys known absent, by group type. Sent only when a group type lists a key.</param>
    /// <param name="deviceId">Optional: The device id. Sent only when not empty.</param>
    /// <returns>A <see cref="FlagsApiResult"/>.</returns>
    public async Task<FlagsApiResult?> GetFeatureFlagsAsync(
        string distinctUserId,
        Dictionary<string, object?>? personProperties,
        GroupCollection? groupProperties,
        IReadOnlyList<string>? flagKeysToEvaluate,
        bool disableGeoIp,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? personPropertyKeysKnownAbsent = null,
        IReadOnlyDictionary<string, IReadOnlyCollection<string>>? groupPropertyKeysKnownAbsent = null,
        string? deviceId = null)
    {
        var endpointUrl = new Uri(HostUrl, "flags/?v=4");

        var payload = new Dictionary<string, object>
        {
            ["api_key"] = ProjectToken,
            ["distinct_id"] = distinctUserId,
            ["groups"] = new Dictionary<string, string>(),
            ["group_properties"] = new Dictionary<string, Dictionary<string, object?>>(),
            ["geoip_disable"] = disableGeoIp
        };

        if (deviceId is { Length: > 0 })
        {
            payload["device_id"] = deviceId;
        }

        if (personProperties is { Count: > 0 })
        {
            payload["person_properties"] = personProperties;
        }

        if (flagKeysToEvaluate is { Count: > 0 })
        {
            payload["flag_keys_to_evaluate"] = flagKeysToEvaluate;
        }

        if (personPropertyKeysKnownAbsent is { Count: > 0 })
        {
            payload["person_property_keys_known_absent"] = personPropertyKeysKnownAbsent.ToArray();
        }

        var groupKeysKnownAbsent = groupPropertyKeysKnownAbsent?
            .Where(pair => pair.Value is { Count: > 0 })
            .ToDictionary(pair => pair.Key, pair => pair.Value.ToArray(), StringComparer.Ordinal);
        if (groupKeysKnownAbsent is { Count: > 0 })
        {
            payload["group_property_keys_known_absent"] = groupKeysKnownAbsent;
        }

        if (_options.Value.EvaluationContexts is { Count: > 0 } evaluationContexts)
        {
            payload["evaluation_contexts"] = evaluationContexts;
        }

        groupProperties?.AddToPayload(payload);

        PrepareAndMutatePayload(payload);

        var result = await _httpClient.PostJsonWithNetworkRetryAsync<FlagsApiResult>(
            endpointUrl,
            payload,
            _timeProvider,
            _options.Value,
            _featureFlagRequestCircuitBreaker,
            cancellationToken);

        if (result?.HasUntypedFlags() == true && Interlocked.Exchange(ref _loggedUntypedFlags, 1) == 0)
        {
            _logger.LogDebugUntypedFlags();
        }

        return result;
    }

    /// <summary>
    /// Retrieves all the feature flags for the project by making a request to the
    /// <c>/flags/definitions</c> endpoint. This requires that a Personal API Key is set in
    /// <see cref="PostHogOptions"/>.
    /// </summary>
    /// <param name="etag">Optional ETag from a previous request for conditional fetching.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>A <see cref="LocalEvaluationResponse"/> containing the feature flags and ETag.</returns>
    /// <exception cref="ApiException">Thrown when the API returns a <c>quota_limited</c> error.</exception>
    public async Task<LocalEvaluationResponse> GetFeatureFlagsForLocalEvaluationAsync(
        string? etag,
        CancellationToken cancellationToken)
    {
        var uriBuilder = new UriBuilder(new Uri(HostUrl, "/flags/definitions"))
        {
            // PostHog's feature flag API still expects the project token in the `token` query parameter.
            Query = $"token={Uri.EscapeDataString(ProjectToken)}&send_cohorts"
        };
        try
        {
            return await GetAuthenticatedResponseWithETagAsync<LocalEvaluationApiResult>(
                uriBuilder.Uri.PathAndQuery,
                etag,
                cancellationToken);
        }
        catch (ApiException e) when (e.ErrorType is "quota_limited")
        {
            // We want the caller to handle it.
            throw;
        }
        catch (Exception e) when (e is not ArgumentException
                                       and not NullReferenceException
                                   && !(e is OperationCanceledException && cancellationToken.IsCancellationRequested))
        {
            _logger.LogErrorUnableToGetFeatureFlagsAndPayloads(e);
            return LocalEvaluationResponse.Failure();
        }
    }

    /// <summary>
    /// Retrieves a remote config payload by making a request to the <c>/remote_config/</c> endpoint.
    /// </summary>
    /// <param name="key">The config key.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns></returns>
    public async Task<JsonDocument?> GetRemoteConfigPayloadAsync(string key, CancellationToken cancellationToken)
    {
        var uriBuilder = new UriBuilder(new Uri(HostUrl, $"/api/projects/@current/feature_flags/{Uri.EscapeDataString(key)}/remote_config"))
        {
            // PostHog's remote config API still expects the project token in the `token` query parameter.
            Query = $"token={Uri.EscapeDataString(ProjectToken)}"
        };

        return await GetAuthenticatedResponseAsync<JsonDocument>(
            uriBuilder.Uri.PathAndQuery,
            cancellationToken);
    }

    async Task<T?> GetAuthenticatedResponseAsync<T>(string relativeUrl, CancellationToken cancellationToken)
    {
        var options = _options.Value ?? throw new InvalidOperationException(nameof(_options));
        var personalApiKey = options.SecretKey
                             ?? throw new InvalidOperationException(
                                 "This API requires that a SecretKey (Personal API Key or Project Secret API Key) is set.");

        var endpointUrl = new Uri(HostUrl, relativeUrl);

        using var request = new HttpRequestMessage(HttpMethod.Get, endpointUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme: "Bearer", personalApiKey);

        var response = await _httpClient.SendAsync(request, cancellationToken);

        await response.EnsureSuccessfulApiCall(cancellationToken);

        return await response.Content.ReadFromJsonAsync<T>(
            JsonSerializerHelper.Options,
            cancellationToken);
    }

    async Task<LocalEvaluationResponse> GetAuthenticatedResponseWithETagAsync<T>(
        string relativeUrl,
        string? etag,
        CancellationToken cancellationToken)
        where T : LocalEvaluationApiResult
    {
        var options = _options.Value ?? throw new InvalidOperationException(nameof(_options));
        var personalApiKey = options.SecretKey
                             ?? throw new InvalidOperationException(
                                 "This API requires that a SecretKey (Personal API Key or Project Secret API Key) is set.");

        var endpointUrl = new Uri(HostUrl, relativeUrl);

        using var request = new HttpRequestMessage(HttpMethod.Get, endpointUrl);
        request.Headers.Authorization = new AuthenticationHeaderValue(scheme: "Bearer", personalApiKey);

        // Add If-None-Match header for conditional request if we have an ETag
        if (!string.IsNullOrEmpty(etag))
        {
            request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(etag));
        }

        var response = await _httpClient.SendAsync(request, cancellationToken);

        // Get ETag from response (may be present even on 304)
        var responseETag = response.Headers.ETag?.Tag;

        // Handle 304 Not Modified - flags haven't changed
        if (response.StatusCode == System.Net.HttpStatusCode.NotModified)
        {
            _logger.LogDebugFlagsNotModified();
            // Preserve the original ETag if the server didn't return one
            return LocalEvaluationResponse.NotModified(responseETag ?? etag);
        }

        await response.EnsureSuccessfulApiCall(cancellationToken);

        var result = await response.Content.ReadFromJsonAsync<T>(
            JsonSerializerHelper.Options,
            cancellationToken);

        return LocalEvaluationResponse.Success(result, responseETag);
    }

    void PrepareAndMutatePayload(Dictionary<string, object> payload)
    {
        // PostHog's decide API still expects the project token under the wire name `api_key`.
        payload["api_key"] = ProjectToken;

        var properties = payload.GetOrAdd<string, Dictionary<string, object>>("properties");

        properties[PostHogProperties.Lib] = _options.Value.LibraryName;
        properties[PostHogProperties.LibVersion] = _options.Value.LibraryVersion;
        properties[PostHogProperties.Os] = RuntimeInformation.OSDescription;
        properties[PostHogProperties.Framework] = RuntimeInformation.FrameworkDescription;
        properties[PostHogProperties.Architecture] = RuntimeInformation.ProcessArchitecture.ToString();
        properties[PostHogProperties.GeoIpDisable] = properties.GetValueOrDefault(PostHogProperties.GeoIpDisable, true);

        properties.Merge(_options.Value.SuperProperties);

        // Stamp $is_server last so a super property can't override the SDK's server/client classification.
        if (_options.Value.IsServer)
        {
            properties[PostHogProperties.IsServer] = true;
        }

        payload["properties"] = properties;

        // Only set timestamp if one isn't already provided in properties
        if (!payload.ContainsKey("timestamp") && !properties.ContainsKey("timestamp"))
        {
            payload["timestamp"] = _timeProvider.GetUtcNow(); // ISO 8601
        }
    }

    /// <summary>
    /// Dispose of HttpClient
    /// </summary>
    public void Dispose() => _httpClient.Dispose();
}

internal static partial class PostHogApiClientLoggerExtensions
{
    [LoggerMessage(
        EventId = 1000,
        Level = LogLevel.Trace,
        Message = "Api Client Created: {HostUrl}")]
    public static partial void LogTraceApiClientCreated(this ILogger<PostHogApiClient> logger, Uri hostUrl);

    [LoggerMessage(
        EventId = 1001,
        Level = LogLevel.Error,
        Message = "Unable to retrieve remote config payload")]
    public static partial void LogErrorUnableToGetRemoteConfigPayload(
        this ILogger<PostHogApiClient> logger, Exception exception);

    [LoggerMessage(
        EventId = 1002,
        Level = LogLevel.Error,
        Message = "[FEATURE FLAGS] Unable to get feature flags and payloads")]
    public static partial void LogErrorUnableToGetFeatureFlagsAndPayloads(
        this ILogger<PostHogApiClient> logger,
        Exception exception);

    [LoggerMessage(
        EventId = 1003,
        Level = LogLevel.Debug,
        Message = "[FEATURE FLAGS] Flags not modified (304), using cached data")]
    public static partial void LogDebugFlagsNotModified(this ILogger<PostHogApiClient> logger);

    [LoggerMessage(
        EventId = 1004,
        Level = LogLevel.Debug,
        Message = "[FEATURE FLAGS] The /flags response has no typed flag values, so the server may not support /flags?v=4. Its flags are read as config version 1.")]
    public static partial void LogDebugUntypedFlags(this ILogger<PostHogApiClient> logger);
}