using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using PostHog.Api;
using PostHog.Emails;
using PostHog.ErrorTracking;
using PostHog.Exceptions;
using PostHog.Features;
using PostHog.Json;
using PostHog.Library;
using PostHog.Prompts;
using PostHog.Versioning;
using static PostHog.Library.Ensure;

namespace PostHog;

/// <inheritdoc cref="IPostHogClient" />
public sealed class PostHogClient : IPostHogClient
{
    readonly AsyncBatchHandler<CapturedEvent, CapturedEventBatchContext> _asyncBatchHandler;
    readonly PostHogApiClient _apiClient;
    readonly EmailSender _emails;
    readonly HttpClient _uploadClient;
    readonly PromptFetcher _prompts;
    readonly LocalFeatureFlagsLoader _featureFlagsLoader;
    readonly IFeatureFlagCache _featureFlagsCache;
    readonly MemoryCache _featureFlagCalledEventCache;
    static readonly ApiResult NoOpApiResult = new(0);
    static readonly IReadOnlyDictionary<string, FeatureFlag> EmptyFeatureFlags = new Dictionary<string, FeatureFlag>(0);
    static readonly Func<FeatureFlag, object> FeatureFlagResponseSelector = flag => flag.ToResponseObject();
    static readonly Func<FeatureFlag, bool> FeatureFlagEnabledSelector = flag => (bool)flag;
    static readonly Func<EvaluatedFlagRecord, object> EvaluatedFlagResponseSelector = record => record.Flag.ToResponseObject();
    static readonly Func<EvaluatedFlagRecord, bool> EvaluatedFlagEnabledSelector = record => record.Enabled;

    // Strict allowlist for minimal $feature_flag_called events, shared across PostHog SDKs.
    // Everything else — including super properties, context properties, the $feature/<key>
    // enumeration, and system context — is stripped.
    static readonly string[] MinimalFeatureFlagCalledEventProperties =
    [
        "$feature_flag",
        "$feature_flag_response",
        "$feature_flag_has_experiment",
        "$feature_flag_id",
        "$feature_flag_version",
        "$feature_flag_reason",
        "$feature_flag_request_id",
        "$feature_flag_evaluated_at",
        "$feature_flag_error",
        "locally_evaluated",
        "$groups",
        PostHogProperties.ProcessPersonProfile,
        PostHogProperties.SessionId,
        PostHogProperties.Lib,
        PostHogProperties.LibVersion,
        PostHogProperties.GeoIpDisable,
        PostHogProperties.IsServer,
    ];

    readonly TimeProvider _timeProvider;
    readonly IOptions<PostHogOptions> _options;
    readonly ITaskScheduler _taskScheduler;
    readonly ILogger<PostHogClient> _logger;
    readonly bool _isDisabled;
    // Tracks exception instances already reported as unhandled so the runtime hooks don't report them again.
    readonly ConditionalWeakTable<Exception, UnhandledCaptureMarker> _capturedUnhandledExceptions = new();
    volatile bool _runtimeExceptionHandlersRegistered;
    volatile bool _processExitHandlerRegistered;
    internal bool IsDisabled => _isDisabled;
    readonly IFeatureFlagEvaluationsHost _evaluationsHost;
    int _missingFeatureFlagDistinctIdWarningLogged;

    /// <summary>
    /// Constructs a <see cref="PostHogClient"/>. This is the main class used to interact with PostHog.
    /// </summary>
    /// <param name="options">The options used to configure the client.</param>
    /// <param name="featureFlagsCache">Caches feature flags for a duration appropriate to the environment.</param>
    /// <param name="httpClientFactory">Creates <see cref="HttpClient"/> for making requests to PostHog's API.</param>
    /// <param name="taskScheduler">Used to run tasks on the background.</param>
    /// <param name="timeProvider">The time provider <see cref="TimeProvider"/> to use to determine time.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    public PostHogClient(
        IOptions<PostHogOptions> options,
        IFeatureFlagCache? featureFlagsCache = null,
        IHttpClientFactory? httpClientFactory = null,
        ITaskScheduler? taskScheduler = null,
        TimeProvider? timeProvider = null,
        ILoggerFactory? loggerFactory = null)
        : this(NotNull(options), featureFlagsCache, httpClientFactory, taskScheduler, timeProvider, loggerFactory, uploadTransport: null)
    {
    }

    /// <summary>
    /// Constructs a <see cref="PostHogClient"/> whose attachment uploads go through <paramref name="uploadTransport"/>,
    /// so tests can stand in for the file storage. A null transport gives the SDK's own, which never follows a redirect.
    /// </summary>
    internal PostHogClient(
        IOptions<PostHogOptions> options,
        IFeatureFlagCache? featureFlagsCache,
        IHttpClientFactory? httpClientFactory,
        ITaskScheduler? taskScheduler,
        TimeProvider? timeProvider,
        ILoggerFactory? loggerFactory,
        HttpMessageHandler? uploadTransport)
    {
        _options = NotNull(options);
        _featureFlagsCache = featureFlagsCache ?? NullFeatureFlagCache.Instance;
        httpClientFactory ??= new SimpleHttpClientFactory();
        _taskScheduler = taskScheduler ?? new TaskRunTaskScheduler();
        _timeProvider = timeProvider ?? TimeProvider.System;
        loggerFactory ??= NullLoggerFactory.Instance;
        _logger = loggerFactory.CreateLogger<PostHogClient>();

        var projectTokenMissing = NormalizeOptions(_options.Value, _logger);
        _isDisabled = _options.Value.Disabled || projectTokenMissing;

        var httpClient = httpClientFactory.CreateClient(nameof(PostHogClient));
        _apiClient = new PostHogApiClient(
            httpClient,
            options,
            _timeProvider,
            loggerFactory.CreateLogger<PostHogApiClient>()
        );
        _emails = new EmailSender(
            httpClient,
            _uploadClient = EmailSender.CreateUploadClient(uploadTransport),
            _options.Value,
            _isDisabled,
            _timeProvider,
            loggerFactory.CreateLogger<EmailSender>());
        _prompts = new PromptFetcher(
            httpClient,
            _options.Value,
            _isDisabled,
            _timeProvider,
            loggerFactory.CreateLogger<PromptFetcher>());
        _asyncBatchHandler = new AsyncBatchHandler<CapturedEvent, CapturedEventBatchContext>(
            CaptureBatchAsync,
            batchContextFunc: () => new CapturedEventBatchContext(
                new FallbackFeatureFlagCache(
                    new MemoryFeatureFlagCache(_timeProvider, 10000, 0.2),
                    _featureFlagsCache)),
            options,
            _taskScheduler,
            _timeProvider,
            loggerFactory.CreateLogger<AsyncBatchHandler>());

        _featureFlagsLoader = new LocalFeatureFlagsLoader(
            _apiClient,
            options,
            _taskScheduler,
            _timeProvider,
            loggerFactory);

        _featureFlagCalledEventCache = new MemoryCache(new MemoryCacheOptions
        {
            SizeLimit = options.Value.FeatureFlagSentCacheSizeLimit,
            Clock = new TimeProviderSystemClock(_timeProvider),
            CompactionPercentage = options.Value.FeatureFlagSentCacheCompactionPercentage
        });

        _evaluationsHost = new EvaluationsHost(this);
        if (!_isDisabled)
        {
            // A client that is never disposed would otherwise lose the events still queued when the process exits.
            AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
            _processExitHandlerRegistered = true;
        }
        if (!_isDisabled && options.Value.CaptureUnhandledExceptions)
        {
            AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;
            _runtimeExceptionHandlersRegistered = true;
        }
        _logger.LogInfoClientCreated(options.Value.MaxBatchSize, options.Value.FlushInterval, options.Value.FlushAt);
    }

    /// <summary>
    /// Fetches LLM prompts managed in PostHog. Needs <see cref="PostHogOptions.SecretKey"/> set to a personal API
    /// key with the <c>llm_prompt:read</c> scope. With dependency injection, inject <see cref="IPostHogPrompts"/>
    /// instead.
    /// </summary>
    public IPostHogPrompts Prompts => _prompts;

    static bool NormalizeOptions(PostHogOptions options, ILogger<PostHogClient> logger)
    {
        if (options.HasLegacyProjectApiKey)
        {
            logger.LogWarningProjectApiKeyDeprecated();
        }

        options.Normalize();

        var projectTokenMissing = options.ProjectToken is null;
        if (projectTokenMissing && !options.Disabled)
        {
            logger.LogErrorProjectTokenRequired();
        }
        return projectTokenMissing;
    }

    bool CheckDisabledAndLog(string methodName)
    {
        if (!_isDisabled)
        {
            return false;
        }

        _logger.LogWarningClientDisabled(methodName);
        return true;
    }

    // A personal_api_key is only required for feature flag calls when callers explicitly request
    // local-only evaluation. Without it we cannot download local flag definitions, and the
    // local-only option means we must not fall back to remote /flags evaluation.
    bool RequiresMissingPersonalApiKey(AllFeatureFlagsOptions? options, string methodName)
        => options is { OnlyEvaluateLocally: true } && CheckPersonalApiKeyMissingAndLog(methodName);

    bool CheckPersonalApiKeyMissingAndLog(string methodName)
    {
        if (_options.Value.SecretKey is not null)
        {
            return false;
        }

        _logger.LogWarningPersonalApiKeyMissing(methodName);
        return true;
    }

    void LogMissingFeatureFlagDistinctIdWarningOnce()
    {
        if (Interlocked.Exchange(ref _missingFeatureFlagDistinctIdWarningLogged, 1) == 0)
        {
            _logger.LogWarningMissingFeatureFlagDistinctId();
        }
    }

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
    /// <param name="newId">The identifier for the known user. Typically a user id in your database.</param>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>An <see cref="ApiResult"/> with the result of the operation.</returns>
    public async Task<ApiResult> AliasAsync(
        string previousId,
        string newId,
        CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(AliasAsync)))
        {
            return NoOpApiResult;
        }

        try
        {
            return await _apiClient.AliasAsync(previousId, newId, cancellationToken);
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorApiCallFailed(e, nameof(AliasAsync));
            return NoOpApiResult;
        }
    }

    /// <inheritdoc/>
    public async Task<ApiResult> IdentifyAsync(
        string distinctId,
        Dictionary<string, object>? personPropertiesToSet,
        Dictionary<string, object>? personPropertiesToSetOnce,
        CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(IdentifyAsync)))
        {
            return NoOpApiResult;
        }

        try
        {
            return await _apiClient.IdentifyAsync(
                distinctId,
                personPropertiesToSet,
                personPropertiesToSetOnce,
                cancellationToken);
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorApiCallFailed(e, nameof(IdentifyAsync));
            return NoOpApiResult;
        }
    }

    /// <inheritdoc/>
    public async Task<ApiResult> GroupIdentifyAsync(
        string type,
        StringOrValue<int> key,
        Dictionary<string, object>? properties,
        CancellationToken cancellationToken)
        => await GroupIdentifyCoreAsync(type, key, properties, distinctId: null, cancellationToken);

    /// <inheritdoc/>
    public async Task<ApiResult> GroupIdentifyAsync(
        string distinctId,
        string type,
        StringOrValue<int> key,
        Dictionary<string, object>? properties,
        CancellationToken cancellationToken)
        => await GroupIdentifyCoreAsync(type, key, properties, distinctId, cancellationToken);

    async Task<ApiResult> GroupIdentifyCoreAsync(
        string type,
        StringOrValue<int> key,
        Dictionary<string, object>? properties,
        string? distinctId,
        CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(GroupIdentifyAsync)))
        {
            return NoOpApiResult;
        }

        try
        {
            return await _apiClient.GroupIdentifyAsync(type, key, properties, cancellationToken, distinctId);
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorApiCallFailed(e, nameof(GroupIdentifyAsync));
            return NoOpApiResult;
        }
    }

    /// <inheritdoc/>
    public bool Capture(
        string distinctId,
        string eventName,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        FeatureFlagEvaluations? flags,
        DateTimeOffset? timestamp = null)
        => CaptureCore(distinctId, eventName, properties, groups, sendFeatureFlags: false, flags: flags, timestamp: timestamp);

    /// <inheritdoc/>
    [Obsolete("Prefer Capture(..., flags: snapshot, ...) using a FeatureFlagEvaluations snapshot from EvaluateFlagsAsync — same payload, no extra /flags request. This overload will be removed in a future major version.", error: false)]
    public bool Capture(
        string distinctId,
        string eventName,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        bool sendFeatureFlags,
        DateTimeOffset? timestamp = null)
        => CaptureCore(distinctId, eventName, properties, groups, sendFeatureFlags, flags: null, timestamp: timestamp);

    bool CaptureCore(
        string? distinctId,
        string eventName,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        bool sendFeatureFlags,
        FeatureFlagEvaluations? flags,
        DateTimeOffset? timestamp,
        bool minimalFeatureFlagCalledEvent = false)
    {
        if (CheckDisabledAndLog(nameof(Capture)))
        {
            return false;
        }

        if (string.IsNullOrEmpty(eventName))
        {
            _logger.LogWarningEmptyEventName();
            return false;
        }

        properties = properties?.Copy();

        // If custom timestamp provided, add it to properties
        if (timestamp.HasValue)
        {
            timestamp = timestamp.Value.ToUniversalTime();
            properties = AddTimestampToProperties(properties, timestamp.Value);
        }

        var captureContext = PostHogContextHelper.ResolveCaptureContext(distinctId, properties);
        object? geoIpDisableOverride = null;
        var hasGeoIpDisableOverride = captureContext.Properties?.TryGetValue(
            PostHogProperties.GeoIpDisable,
            out geoIpDisableOverride) == true;

        var capturedEvent = new CapturedEvent(
            eventName,
            captureContext.DistinctId,
            captureContext.Properties,
            timestamp: timestamp ?? _timeProvider.GetUtcNow(),
            _options.Value.LibraryName,
            _options.Value.LibraryVersion);

        if (groups is { Count: > 0 })
        {
            capturedEvent.Properties["$groups"] = groups.ToDictionary(g => g.GroupType, g => g.GroupKey);
        }

        capturedEvent.Properties.Merge(_options.Value.SuperProperties);

        if (hasGeoIpDisableOverride)
        {
            capturedEvent.Properties[PostHogProperties.GeoIpDisable] = geoIpDisableOverride!;
        }

        // Stamp $is_server last so a super property can't override the SDK's server/client classification.
        if (_options.Value.IsServer)
        {
            capturedEvent.Properties[PostHogProperties.IsServer] = true;
        }

        if (minimalFeatureFlagCalledEvent)
        {
            capturedEvent = ToMinimalFeatureFlagCalledEvent(capturedEvent);
        }

        var batchItem = new BatchItem<CapturedEvent, CapturedEventBatchContext>(BatchTask);

        if (_asyncBatchHandler.Enqueue(batchItem))
        {
            _logger.LogTraceCaptureCalled(eventName, capturedEvent.Properties.Count, _asyncBatchHandler.Count);
            return true;
        }
        _logger.LogWarnCaptureFailed(eventName, capturedEvent.Properties.Count, _asyncBatchHandler.Count);
        return false;

        async Task<CapturedEvent> BatchTask(CapturedEventBatchContext context)
        {
            CapturedEvent enrichedEvent;
            if (flags is not null)
            {
                enrichedEvent = AddFeatureFlagsToCapturedEvent(capturedEvent, flags);
            }
            else if (!sendFeatureFlags)
            {
                enrichedEvent = capturedEvent;
            }
            else if (_featureFlagsLoader.IsLoaded)
            {
                // Prefer local evaluation when available
                enrichedEvent = await AddLocalFeatureFlagDataAsync(captureContext.DistinctId, groups, capturedEvent);
            }
            else
            {
                // Otherwise we fall back to remote /flags call
                enrichedEvent = await AddFreshFeatureFlagDataAsync(
                    context.FeatureFlagCache,
                    captureContext.DistinctId,
                    groups,
                    capturedEvent);
            }

            return enrichedEvent;
        }
    }

    // Minimal events require both the server-side gate and an explicit has_experiment == false;
    // any missing signal (gate off, has_experiment unknown) sends the full event.
    static bool ShouldSendMinimalFeatureFlagCalledEvent(bool gate, bool? hasExperiment)
        => gate && hasExperiment == false;

    // Builds the minimal event from the allowlist rather than removing properties from the full
    // set, so anything merged upstream (super properties, context properties) cannot leak in. The
    // CapturedEvent constructor re-adds distinct_id and defaults $geoip_disable to true when it
    // was not explicitly set.
    CapturedEvent ToMinimalFeatureFlagCalledEvent(CapturedEvent capturedEvent)
    {
        var properties = new Dictionary<string, object>(MinimalFeatureFlagCalledEventProperties.Length);
        foreach (var key in MinimalFeatureFlagCalledEventProperties)
        {
            if (capturedEvent.Properties.TryGetValue(key, out var value))
            {
                properties[key] = value;
            }
        }

        return new CapturedEvent(
            capturedEvent.EventName,
            capturedEvent.DistinctId,
            properties,
            capturedEvent.Timestamp,
            _options.Value.LibraryName,
            _options.Value.LibraryVersion);
    }

    async Task CaptureBatchAsync(IEnumerable<CapturedEvent> batch)
    {
        var beforeSend = _options.Value.BeforeSend;
        if (beforeSend is null)
        {
            await _apiClient.CaptureBatchAsync(batch, CancellationToken.None);
            return;
        }

        var events = batch
            .Select(ApplyBeforeSend)
            .Where(capturedEvent => capturedEvent is not null)
            .Select(capturedEvent => capturedEvent!)
            .ToArray();

        if (events.Length is 0)
        {
            return;
        }

        await _apiClient.CaptureBatchAsync(events, CancellationToken.None);
    }

    CapturedEvent? ApplyBeforeSend(CapturedEvent capturedEvent)
    {
        var beforeSend = _options.Value.BeforeSend;
        if (beforeSend is null)
        {
            return capturedEvent;
        }

        try
        {
            var result = beforeSend(capturedEvent);
            if (result is null)
            {
                _logger.LogDebugBeforeSendDropped(capturedEvent.EventName);
            }

            return result;
        }
#pragma warning disable CA1031 // Customer callbacks can throw any exception; drop just this event.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            _logger.LogErrorBeforeSendException(ex, capturedEvent.EventName);
            return null;
        }
    }

    /// <inheritdoc/>
    [Obsolete("Prefer CaptureException(..., flags: snapshot, ...) using a FeatureFlagEvaluations snapshot from EvaluateFlagsAsync — same payload, no extra /flags request. This overload will be removed in a future major version.", error: false)]
    public bool CaptureException(
        Exception exception,
        string distinctId,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        bool sendFeatureFlags,
        DateTimeOffset? timestamp = null)
        => CaptureExceptionCore(exception, distinctId, properties, groups, sendFeatureFlags, flags: null, timestamp: timestamp);

    /// <inheritdoc/>
    public bool CaptureException(
        Exception exception,
        string distinctId,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        FeatureFlagEvaluations? flags,
        DateTimeOffset? timestamp = null)
        => CaptureExceptionCore(exception, distinctId, properties, groups, sendFeatureFlags: false, flags: flags, timestamp: timestamp);

    bool CaptureExceptionCore(
        Exception exception,
        string? distinctId,
        Dictionary<string, object>? properties,
        GroupCollection? groups,
        bool sendFeatureFlags,
        FeatureFlagEvaluations? flags,
        DateTimeOffset? timestamp,
        ExceptionCaptureBoundary? boundary = null)
    {
        if (CheckDisabledAndLog(nameof(CaptureException)))
        {
            return false;
        }

        if (exception == null)
        {
            _logger.LogErrorCaptureExceptionNull();
            return false;
        }

        // Should never throw exceptions in this method to avoid re-raising exceptions to user code, log instead
        try
        {
            var host = _options.Value.HostUrl.ToString().TrimEnd('/').Replace(".i.", ".", StringComparison.Ordinal);
            properties = properties?.Copy() ?? [];
            var identity = PostHogContextHelper.ResolveIdentity(distinctId, PostHogContext.Current);
            if (identity.IsPersonless && !properties.ContainsKey(PostHogProperties.ProcessPersonProfile))
            {
                properties[PostHogProperties.ProcessPersonProfile] = false;
            }

            properties["$exception_personURL"] = $"{host}/project/{_options.Value.ProjectToken}/person/{identity.DistinctId}";
            // An SDK integration (e.g. the ASP.NET Core middleware) may have entered a boundary for this exception.
            boundary ??= ExceptionCaptureBoundary.ForException(exception);
            properties = ExceptionPropertiesBuilder.Build(properties, exception, boundary);

            var captured = CaptureCore(identity.DistinctId, "$exception", properties, groups, sendFeatureFlags, flags, timestamp);
            if (captured && boundary is { Handled: false } && _runtimeExceptionHandlersRegistered)
            {
                MarkCapturedAsUnhandled(exception);
            }

            return captured;
        }
#pragma warning disable CA1031 // Do not catch general exception types
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogErrorCaptureExceptionFailed(e);
            return false;
        }
    }

    static readonly ExceptionCaptureBoundary UnhandledExceptionBoundary = new(
        mechanismType: "onuncaughtexception",
        source: "dotnet.appdomain_unhandled_exception",
        handled: false);

    static readonly ExceptionCaptureBoundary TerminatingUnhandledExceptionBoundary = new(
        mechanismType: "onuncaughtexception",
        source: "dotnet.appdomain_unhandled_exception",
        handled: false,
        level: "fatal");

    static readonly ExceptionCaptureBoundary UnobservedTaskExceptionBoundary = new(
        mechanismType: "task",
        source: "dotnet.task_scheduler_unobserved_task_exception",
        handled: false);

    // Kept short on purpose: this blocks a process that is already crashing, on the crashing thread.
    static readonly TimeSpan TerminatingFlushTimeout = TimeSpan.FromSeconds(2);

    // Bounds how long an unreachable or retrying ingestion endpoint can hold up a normal process exit.
    static readonly TimeSpan ProcessExitFlushTimeout = TimeSpan.FromSeconds(5);

    sealed class UnhandledCaptureMarker
    {
        public int Captured;
    }

    /// <summary>
    /// Atomically claims an exception instance for a runtime hook. Returns <c>false</c> when the instance was
    /// already reported as unhandled, by this hook or by another boundary such as the request middleware.
    /// </summary>
    bool TryClaimUnhandledCapture(Exception exception)
        => Interlocked.Exchange(ref _capturedUnhandledExceptions.GetOrCreateValue(exception).Captured, 1) == 0;

    void MarkCapturedAsUnhandled(Exception exception)
        => Interlocked.Exchange(ref _capturedUnhandledExceptions.GetOrCreateValue(exception).Captured, 1);

    bool WasCapturedAsUnhandled(Exception exception)
        => _capturedUnhandledExceptions.TryGetValue(exception, out var marker)
           && Volatile.Read(ref marker.Captured) == 1;

    void CaptureRuntimeException(Exception exception, ExceptionCaptureBoundary boundary)
    {
        // Only the runtime hooks deduplicate. Explicit and middleware captures always report, because an
        // application can legitimately rethrow one cached exception instance for many separate failures.
        if (!TryClaimUnhandledCapture(exception))
        {
            return;
        }

        CaptureExceptionCore(
            exception, distinctId: null, properties: null, groups: null, sendFeatureFlags: false,
            flags: null, timestamp: null, boundary: boundary);
    }

    internal void OnUnhandledException(object sender, UnhandledExceptionEventArgs args)
    {
        if (!_runtimeExceptionHandlersRegistered || args.ExceptionObject is not Exception exception)
        {
            return;
        }

        try
        {
            CaptureRuntimeException(
                exception,
                args.IsTerminating ? TerminatingUnhandledExceptionBoundary : UnhandledExceptionBoundary);
            if (args.IsTerminating)
            {
                // The crashing thread may own a SynchronizationContext (e.g. a UI thread). Flush from the thread
                // pool so the flush continuations never need the thread that is blocked here.
                Task.Run(FlushAsync).Wait(TerminatingFlushTimeout);
            }
        }
#pragma warning disable CA1031 // Reporting a crash must not replace the original failure.
        catch
#pragma warning restore CA1031
        {
        }
    }

    internal void OnProcessExit(object? sender, EventArgs args) => FlushOnProcessExit(ProcessExitFlushTimeout);

    internal void FlushOnProcessExit(TimeSpan timeout)
    {
        if (!_processExitHandlerRegistered)
        {
            return;
        }

        try
        {
            // Flush from the thread pool so the flush continuations never need the thread that is blocked here.
            if (!Task.Run(FlushAsync).Wait(timeout))
            {
                // The process exits with the flush unfinished, so nothing else would report the lost events.
                _logger.LogWarningProcessExitFlushTimedOut(timeout.TotalSeconds);
            }
        }
#pragma warning disable CA1031 // A failed final flush must not change how the process exits.
        catch
#pragma warning restore CA1031
        {
        }
    }

    internal void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs args)
    {
        if (!_runtimeExceptionHandlersRegistered)
        {
            return;
        }

        try
        {
            // The runtime wraps the task's failure in a fresh AggregateException. Peel single-member wrappers
            // one level at a time so the event is typed by what actually failed, and check every level on the
            // way down: any of those instances may be the one another boundary already reported.
            Exception failure = args.Exception;
            while (failure is AggregateException { InnerExceptions.Count: 1 } wrapper)
            {
                if (WasCapturedAsUnhandled(wrapper))
                {
                    return;
                }

                failure = wrapper.InnerExceptions[0];
            }

            if (failure is AggregateException { InnerExceptions.Count: > 1 } failures
                && failures.InnerExceptions.All(WasCapturedAsUnhandled))
            {
                return;
            }

            CaptureRuntimeException(failure, UnobservedTaskExceptionBoundary);
        }
#pragma warning disable CA1031 // Reporting a task failure must not change task exception handling.
        catch
#pragma warning restore CA1031
        {
        }
    }



    async Task<CapturedEvent> AddFreshFeatureFlagDataAsync(
        IFeatureFlagCache featureFlagCache,
        string distinctId,
        GroupCollection? groups,
        CapturedEvent capturedEvent)
    {
        var result = await featureFlagCache.GetAndCacheFlagsAsync(
            distinctId,
            personProperties: null,
            groups: groups,
            (userId, ctx) => FetchFlagsAsync(
                userId,
                options: new AllFeatureFlagsOptions
                {
                    Groups = groups
                },
                ctx),
            CancellationToken.None);

        return AddFeatureFlagsToCapturedEvent(capturedEvent, result.Flags);
    }

    async Task<CapturedEvent> AddLocalFeatureFlagDataAsync(
        string distinctId,
        GroupCollection? groups,
        CapturedEvent capturedEvent)
    {
        var flags = await GetAllFeatureFlagsAsync(
            distinctId,
            options: new AllFeatureFlagsOptions
            {
                Groups = groups,
                OnlyEvaluateLocally = true
            },
            CancellationToken.None);

        return AddFeatureFlagsToCapturedEvent(capturedEvent, flags);
    }

    static CapturedEvent AddFeatureFlagsToCapturedEvent(
        CapturedEvent capturedEvent,
        IReadOnlyDictionary<string, FeatureFlag> flags)
        => AddFeatureFlagsToCapturedEvent(
            capturedEvent,
            flags,
            FeatureFlagResponseSelector,
            FeatureFlagEnabledSelector);

    static CapturedEvent AddFeatureFlagsToCapturedEvent(
        CapturedEvent capturedEvent,
        FeatureFlagEvaluations flags)
        => AddFeatureFlagsToCapturedEvent(
            capturedEvent,
            flags.Records,
            EvaluatedFlagResponseSelector,
            EvaluatedFlagEnabledSelector);

    static CapturedEvent AddFeatureFlagsToCapturedEvent<TFlag>(
        CapturedEvent capturedEvent,
        IReadOnlyDictionary<string, TFlag> flags,
        Func<TFlag, object> responseSelector,
        Func<TFlag, bool> enabledSelector)
    {
        // Single-pass: per-flag $feature/<key> property + $active_feature_flags collection in one
        // enumeration. The selectors are cached statically so this hot path does not allocate delegates.
        var active = new List<string>(flags.Count);
        foreach (var (key, flag) in flags)
        {
            capturedEvent.Properties[$"$feature/{key}"] = responseSelector(flag);
            if (enabledSelector(flag))
            {
                active.Add(key);
            }
        }
        capturedEvent.Properties["$active_feature_flags"] = active.ToArray();
        return capturedEvent;
    }

    /// <inheritdoc/>
    [Obsolete("Prefer EvaluateFlagsAsync(distinctId).IsEnabled(featureKey) — one /flags request powers all flag branching for the request. This method will be removed in a future major version.", error: false)]
    public async Task<bool> IsFeatureEnabledAsync(
        string featureKey,
        string distinctId,
        FeatureFlagOptions? options,
        CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(IsFeatureEnabledAsync)))
        {
            return false;
        }

        if (RequiresMissingPersonalApiKey(options, nameof(IsFeatureEnabledAsync)))
        {
            return false;
        }

#pragma warning disable CS0618 // Internal call into the deprecated path; see method docstring for the preferred API.
        var result = await GetFeatureFlagAsync(
            featureKey,
            distinctId,
            options,
            cancellationToken);
#pragma warning restore CS0618

        return result is { IsEnabled: true };
    }

    /// <inheritdoc/>
    [Obsolete("Prefer EvaluateFlagsAsync(distinctId).GetFlag(featureKey) — one /flags request powers all flag branching for the request. This method will be removed in a future major version.", error: false)]
    public async Task<FeatureFlag?> GetFeatureFlagAsync(
        string featureKey,
        string distinctId,
        FeatureFlagOptions? options,
        CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(GetFeatureFlagAsync)))
        {
            return null;
        }

        if (RequiresMissingPersonalApiKey(options, nameof(GetFeatureFlagAsync)))
        {
            return null;
        }

        KnownAbsentPropertyKeys.Validate(options);

        var resolvedDistinctId = PostHogContextHelper.ResolveDistinctId(distinctId);
        if (resolvedDistinctId is null)
        {
            LogMissingFeatureFlagDistinctIdWarningOnce();
            return null;
        }

        LocalEvaluator? localEvaluator = null;
        try
        {
            localEvaluator = await _featureFlagsLoader.GetFeatureFlagsForLocalEvaluationAsync(cancellationToken);
        }
        catch (ApiException e) when (e.ErrorType is "quota_limited")
        {
            _logger.LogWarningQuotaExceeded(e);
            return null;
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorFailedToLoadFeatureFlags(e);
        }

        FeatureFlag? response = null;
        if (localEvaluator is not null && localEvaluator.TryGetLocalFeatureFlag(featureKey, out var localFeatureFlag))
        {
            try
            {
                var value = localEvaluator.ComputeFlagLocally(
                    localFeatureFlag,
                    resolvedDistinctId,
                    options?.Groups ?? [],
                    options?.PersonProperties ?? [],
                    knownAbsent: KnownAbsentPropertyKeys.Create(options),
                    deviceId: options?.DeviceId);
                response = FeatureFlag.CreateFromLocalEvaluation(featureKey, value, localFeatureFlag, _logger);
                _logger.LogDebugSuccessLocally(featureKey, response);
            }
            catch (RequiresServerEvaluationException e)
            {
                _logger.LogDebugFailedToComputeFlag(e, featureKey);
            }
            catch (InconclusiveMatchException e)
            {
                _logger.LogDebugFailedToComputeFlag(e, featureKey);
            }
            catch (Exception e) when (e is HttpRequestException or UnauthorizedAccessException)
            {
                _logger.LogErrorFailedToComputeFlag(e, featureKey);
            }
        }

        var flagWasLocallyEvaluated = response is not null;
        string? requestId = null;
        long? evaluatedAt = null;
        var errors = new List<string>();
        FlagsResult? flagsResult = null;

        void HandleRemoteError(Exception ex, string errorType)
        {
            _logger.LogErrorUnableToGetRemotely(ex, featureKey);
            errors.Add(errorType);
            response = new FeatureFlag { Key = featureKey, IsEnabled = false };
        }

        if (!flagWasLocallyEvaluated && options is not { OnlyEvaluateLocally: true })
        {
            try
            {
                // Fallback to remote evaluation via the /flags endpoint.
                flagsResult = await FetchFlagsAsync(
                    resolvedDistinctId,
                    options ?? new FeatureFlagOptions
                    {
                        FlagKeysToEvaluate = [featureKey]
                    },
                    cancellationToken);
                requestId = flagsResult.RequestId;
                evaluatedAt = flagsResult.EvaluatedAt;

                if (flagsResult.ErrorsWhileComputingFlags)
                {
                    errors.Add(FeatureFlagError.ErrorsWhileComputingFlags);
                }

                if (flagsResult.QuotaLimited.Contains("feature_flags"))
                {
                    errors.Add(FeatureFlagError.QuotaLimited);
                }

                response = flagsResult.Flags.GetValueOrDefault(featureKey);
                if (response is null)
                {
                    errors.Add(flagsResult.FailedKeys.Contains(featureKey)
                        ? FeatureFlagError.EvaluationFailed
                        : FeatureFlagError.FlagMissing);
                    response = new FeatureFlag
                    {
                        Key = featureKey,
                        IsEnabled = false
                    };
                }

                _logger.LogDebugSuccessRemotely(featureKey, response);
            }
            catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
            {
                HandleRemoteError(e, FeatureFlagError.Timeout);
            }
            catch (HttpRequestException e)
            {
                HandleRemoteError(e, FeatureFlagError.ConnectionError);
            }
            catch (ApiException e)
            {
                HandleRemoteError(e, FeatureFlagError.ApiError((int)e.Status));
            }
            catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
            {
                HandleRemoteError(e, FeatureFlagError.UnknownError);
            }
        }

        options ??= new FeatureFlagOptions(); // We need the defaults if options is null.

        if (options.SendFeatureFlagEvents)
        {
            var properties = BuildFeatureFlagCalledProperties(
                featureKey,
                response,
                requestId,
                evaluatedAt,
                errors,
                locallyEvaluated: flagWasLocallyEvaluated,
                flagDefinitionsLoadedAt: flagWasLocallyEvaluated
                    ? _featureFlagsLoader.FlagDefinitionsLoadedAt
                    : null);

            // The gate is read from whichever source evaluated the flag.
            var minimalFlagCalledEventsGate = flagWasLocallyEvaluated
                ? localEvaluator?.MinimalFlagCalledEvents == true
                : flagsResult?.MinimalFlagCalledEvents == true;
            var minimalEvent = ShouldSendMinimalFeatureFlagCalledEvent(minimalFlagCalledEventsGate, response?.HasExperiment);

            TryCaptureDedupedFeatureFlagCalledEvent(
                resolvedDistinctId,
                featureKey,
                cacheKeyValue: (string)response,
                properties,
                options.Groups,
                minimalEvent,
                cancellationToken);
        }

        return errors.Contains(FeatureFlagError.EvaluationFailed) ? null : response;
    }

    /// <inheritdoc/>
    public async Task<JsonDocument?> GetFeatureFlagPayloadAsync(
        string featureKey,
        string distinctId,
        StringOrValue<bool>? matchValue = null,
        FeatureFlagOptions? options = null,
        CancellationToken cancellationToken = default)
    {
        if (CheckDisabledAndLog(nameof(GetFeatureFlagPayloadAsync)))
        {
            return null;
        }

        if (RequiresMissingPersonalApiKey(options, nameof(GetFeatureFlagPayloadAsync)))
        {
            return null;
        }

        if (matchValue is { } value)
        {
            var (definitionLoaded, payload) = await ReadLocalPayloadAsync(featureKey, value, cancellationToken);
            if (definitionLoaded)
            {
                return payload;
            }
        }

        // The snapshot's payload accessor records no access, so a payload-only read sends no
        // $feature_flag_called event.
        var snapshot = await EvaluateFlagsAsync(
            distinctId,
            options ?? new FeatureFlagOptions { FlagKeysToEvaluate = [featureKey] },
            cancellationToken);

        return snapshot.GetFlagPayload(featureKey);
    }

    /// <summary>
    /// Reads the payload a loaded flag definition attaches to <paramref name="matchValue"/>, without evaluating
    /// the flag. Reports whether a definition was loaded at all, so the caller can fall back to evaluating the
    /// flag when it was not.
    /// </summary>
    async Task<(bool DefinitionLoaded, JsonDocument? Payload)> ReadLocalPayloadAsync(
        string featureKey,
        StringOrValue<bool> matchValue,
        CancellationToken cancellationToken)
    {
        if (_options.Value.SecretKey is null)
        {
            return (false, null);
        }

        LocalEvaluator? localEvaluator = null;
        try
        {
            localEvaluator = await _featureFlagsLoader.GetFeatureFlagsForLocalEvaluationAsync(cancellationToken);
        }
        catch (ApiException e) when (e.ErrorType is "quota_limited")
        {
            _logger.LogWarningQuotaExceeded(e);
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorFailedToLoadFeatureFlags(e);
        }

        return localEvaluator is not null && localEvaluator.TryGetLocalFeatureFlag(featureKey, out var localFeatureFlag)
            ? (true, FeatureFlag.PayloadForValue(localFeatureFlag, featureKey, matchValue, _logger))
            : (false, null);
    }

    /// <inheritdoc/>
    public async Task<JsonDocument?> GetRemoteConfigPayloadAsync(string key, CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(GetRemoteConfigPayloadAsync)))
        {
            return null;
        }

        if (CheckPersonalApiKeyMissingAndLog(nameof(GetRemoteConfigPayloadAsync)))
        {
            return null;
        }

        // Percent-encoding leaves "." and ".." as is, and they would resolve as dot segments outside the flag route.
        if (key is "" or "." or "..")
        {
            _logger.LogErrorUnableToGetRemoteConfigPayload(
                new ArgumentException("Remote config requires a non-empty, non-dot flag key.", nameof(key)));
            return null;
        }

        try
        {
            var document = await _apiClient.GetRemoteConfigPayloadAsync(key, cancellationToken);

            // The remote config endpoint returns JSON encoded in a string.
            // For example: "{\"foo\": \"bar\",\"baz\": 42}"
            // Instead of:  {"foo": "bar","baz": 42}
            // However, we may change that in the future.
            // So this is implemented in a forward-compatible way.
            if (document is { RootElement.ValueKind: JsonValueKind.String } doc
                && doc.RootElement.GetString() is { } innerJson
                && TryParseJson(innerJson, out var parsedJson))
            {
                return parsedJson;
            }

            return document;
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException)
        {
            _logger.LogErrorUnableToGetRemoteConfigPayload(e);
            return null;
        }

        static bool TryParseJson(string json, out JsonDocument? document)
        {
            try
            {
                document = JsonDocument.Parse(json);
                return true;
            }
            catch (JsonException)
            {
                document = null;
                return false;
            }
        }
    }

    static Dictionary<string, object> BuildFeatureFlagCalledProperties(
        string featureKey,
        FeatureFlag? flag,
        string? requestId,
        long? evaluatedAt,
        List<string> errors,
        bool locallyEvaluated,
        long? flagDefinitionsLoadedAt)
    {
        var properties = new Dictionary<string, object>
        {
            ["$feature_flag"] = featureKey,
            ["$feature_flag_response"] = flag.ToResponseObject(),
            ["locally_evaluated"] = locallyEvaluated,
            [$"$feature/{featureKey}"] = flag.ToResponseObject()
        };

        // Tri-state: only sent when the server explicitly reported has_experiment; omitted when
        // unknown (older deployments, legacy response formats, or missing flags).
        if (flag?.HasExperiment is { } hasExperiment)
        {
            properties["$feature_flag_has_experiment"] = hasExperiment;
        }
        if (locallyEvaluated)
        {
            properties["$feature_flag_reason"] = "Evaluated locally";
            if (flagDefinitionsLoadedAt is not null)
            {
                properties["$feature_flag_definitions_loaded_at"] = flagDefinitionsLoadedAt;
            }
        }
        else if (flag is FeatureFlagWithMetadata featureFlag)
        {
            properties["$feature_flag_id"] = featureFlag.Id;
            properties["$feature_flag_version"] = featureFlag.Version;
            properties["$feature_flag_reason"] = featureFlag.Reason;
        }

        if (requestId is not null)
        {
            properties["$feature_flag_request_id"] = requestId;
        }

        if (evaluatedAt is not null)
        {
            properties["$feature_flag_evaluated_at"] = evaluatedAt;
        }

        if (errors.Count > 0)
        {
            properties["$feature_flag_error"] = string.Join(",", errors);
        }

        return properties;
    }

    void TryCaptureDedupedFeatureFlagCalledEvent(
        string distinctId,
        string featureKey,
        string cacheKeyValue,
        Dictionary<string, object> properties,
        GroupCollection? groups,
        bool minimalEvent,
        CancellationToken cancellationToken)
    {
        var groupsCacheKey = CanonicalGroupsCacheKey(groups);

        _featureFlagCalledEventCache.GetOrCreate(
            key: (distinctId, featureKey, cacheKeyValue, groupsCacheKey),
            // This factory only runs when the (distinctId, featureKey, cacheKeyValue, groupsCacheKey) tuple is not yet cached.
            // Group context is included so group-scoped flags fire a separate event for each group
            // a user is evaluated under, instead of dedup-ing across groups.
            factory: cacheEntry =>
            {
                cacheEntry.SetSize(1);
                cacheEntry.SetPriority(CacheItemPriority.Low);
                cacheEntry.SetSlidingExpiration(_options.Value.FeatureFlagSentCacheSlidingExpiration);

                CaptureCore(
                    distinctId,
                    eventName: "$feature_flag_called",
                    properties: properties,
                    groups: groups,
                    sendFeatureFlags: false,
                    flags: null,
                    timestamp: null,
                    minimalFeatureFlagCalledEvent: minimalEvent);
                return true;
            });

        if (_featureFlagCalledEventCache.Count >= _options.Value.FeatureFlagSentCacheSizeLimit)
        {
            // Fire-and-forget the compaction because it can be expensive.
            _taskScheduler.Run(
                () => _featureFlagCalledEventCache.Compact(
                    _options.Value.FeatureFlagSentCacheCompactionPercentage),
                cancellationToken);
        }
    }

    // Build a canonical string for the groups collection that is order-independent
    // so two equal sets of groups always produce the same dedup cache key.
    // Returns the empty string when no groups were passed, preserving the
    // no-groups dedupe shape for callers that don't pass a GroupCollection.
    static string CanonicalGroupsCacheKey(GroupCollection? groups)
    {
        if (groups is null || groups.Count == 0)
        {
            return string.Empty;
        }
        var pairs = groups
            .OrderBy(g => g.GroupType, StringComparer.Ordinal)
            .Select(g => Uri.EscapeDataString(g.GroupType) + "=" + Uri.EscapeDataString(g.GroupKey ?? string.Empty));
        return string.Join(";", pairs);
    }

    sealed class EvaluationsHost : IFeatureFlagEvaluationsHost
    {
        readonly PostHogClient _client;

        public EvaluationsHost(PostHogClient client) => _client = client;

        public void CaptureFeatureFlagCalled(
            string distinctId,
            string featureKey,
            EvaluatedFlagRecord? record,
            GroupCollection? groups,
            string? requestId,
            long? evaluatedAt,
            long? flagDefinitionsLoadedAt,
            IReadOnlyCollection<string> errors,
            bool unresolved)
        {
            // Mirror the legacy path's "missing flag" handling: append the FlagMissing error
            // and use a synthetic disabled FeatureFlag so the response shape is consistent.
            var snapshotErrors = new List<string>(errors);
            if (record is null)
            {
                snapshotErrors.Add(unresolved ? FeatureFlagError.LocalEvaluationInconclusive : FeatureFlagError.FlagMissing);
            }

            var flag = record?.Flag ?? new FeatureFlag { Key = featureKey, IsEnabled = false };
            var cacheKeyValue = record?.CacheKeyValue ?? (string)flag;

            var properties = BuildFeatureFlagCalledProperties(
                featureKey,
                flag,
                requestId,
                evaluatedAt,
                snapshotErrors,
                locallyEvaluated: record?.LocallyEvaluated ?? false,
                flagDefinitionsLoadedAt: record?.LocallyEvaluated == true ? flagDefinitionsLoadedAt : null);

            // The gate is carried on the record from the source that evaluated it.
            var minimalEvent = ShouldSendMinimalFeatureFlagCalledEvent(
                record?.MinimalFlagCalledEvents == true,
                record?.Flag.HasExperiment);

            _client.TryCaptureDedupedFeatureFlagCalledEvent(
                distinctId,
                featureKey,
                cacheKeyValue,
                properties,
                groups,
                minimalEvent,
                CancellationToken.None);
        }

        public void LogFilterWarning(string message)
        {
            if (!_client._options.Value.FeatureFlagsLogWarnings)
            {
                return;
            }
            _client._logger.LogWarningFeatureFlagFilter(message);
        }
    }

    /// <inheritdoc/>
    public async Task<FeatureFlagEvaluations> EvaluateFlagsAsync(
        string distinctId,
        AllFeatureFlagsOptions? options,
        CancellationToken cancellationToken)
    {
        var resolvedDistinctId = PostHogContextHelper.ResolveDistinctId(distinctId);
        if (CheckDisabledAndLog(nameof(EvaluateFlagsAsync)))
        {
            return FeatureFlagEvaluations.Empty(_evaluationsHost, resolvedDistinctId ?? string.Empty);
        }

        KnownAbsentPropertyKeys.Validate(options);

        if (options?.FlagKeysToEvaluate is { Count: 0 })
        {
            return FeatureFlagEvaluations.Empty(
                _evaluationsHost,
                resolvedDistinctId ?? string.Empty,
                options.Groups);
        }

        if (RequiresMissingPersonalApiKey(options, nameof(EvaluateFlagsAsync)))
        {
            return FeatureFlagEvaluations.Empty(_evaluationsHost, resolvedDistinctId ?? string.Empty);
        }

        if (resolvedDistinctId is null)
        {
            // Missing distinct ID is a safety fallback. Returning an empty snapshot avoids leaking
            // events without a usable distinct ID when the caller forgot to resolve one.
            LogMissingFeatureFlagDistinctIdWarningOnce();
            return FeatureFlagEvaluations.Empty(_evaluationsHost, string.Empty);
        }

        var records = new Dictionary<string, EvaluatedFlagRecord>(StringComparer.Ordinal);
        var requestedFlagKeys = options?.FlagKeysToEvaluate is { Count: > 0 } flagKeys
            ? new HashSet<string>(flagKeys, StringComparer.Ordinal)
            : null;
        var errors = new List<string>();
        string? requestId = null;
        long? evaluatedAt = null;
        long? flagDefinitionsLoadedAt = null;
        IReadOnlyDictionary<string, UnresolvedFlagReason>? locallyUnresolved = null;

        // 1. Local pass.
        var fallbackToRemote = true;
        if (_options.Value.SecretKey is not null)
        {
            try
            {
                var localEvaluator =
                    await _featureFlagsLoader.GetFeatureFlagsForLocalEvaluationAsync(cancellationToken);
                if (localEvaluator is not null)
                {
                    var (locallyEvaluated, needsRemote, unresolved) = localEvaluator.EvaluateAllFlags(
                        resolvedDistinctId,
                        options?.Groups,
                        options?.PersonProperties,
                        warnOnUnknownGroups: false,
                        flagKeysToEvaluate: requestedFlagKeys,
                        knownAbsent: KnownAbsentPropertyKeys.Create(options),
                        deviceId: options?.DeviceId);
                    locallyUnresolved = unresolved;

                    foreach (var (key, flag) in locallyEvaluated)
                    {
                        records[key] = ToRecord(
                            key,
                            flag,
                            locallyEvaluated: true,
                            minimalFlagCalledEvents: localEvaluator.MinimalFlagCalledEvents);
                    }

                    if (locallyEvaluated.Count > 0)
                    {
                        flagDefinitionsLoadedAt = _featureFlagsLoader.FlagDefinitionsLoadedAt;
                    }

                    fallbackToRemote = needsRemote && options is not { OnlyEvaluateLocally: true };
                }
            }
            catch (ApiException e) when (e.ErrorType is "quota_limited")
            {
                // Quota-limited from the local-evaluation endpoint. In practice this fires from
                // GetFeatureFlagsForLocalEvaluationAsync — the first call in the try, before any
                // flag has been evaluated — so `records` is empty here. We surface the error on
                // $feature_flag_called and skip the remote pass to mirror the remote-pass behavior.
                _logger.LogWarningQuotaExceeded(e);
                errors.Add(FeatureFlagError.QuotaLimited);
                fallbackToRemote = false;
            }
            catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
            {
                _logger.LogErrorFailedToLoadFeatureFlags(e);
                errors.Add(FeatureFlagError.UnknownError);
                fallbackToRemote = options is not { OnlyEvaluateLocally: true };
            }
        }

        // 2. Remote pass — only if we still need it.
        if (fallbackToRemote && options is not { OnlyEvaluateLocally: true })
        {
            try
            {
                // Scoped requests bypass the general cache because its public key contract does not
                // include FlagKeysToEvaluate. This guarantees the caller's original scope is probed
                // instead of reusing a differently scoped or inconclusive cached response.
                var flagsResult = requestedFlagKeys is null
                    ? await FetchFlagsAsync(resolvedDistinctId, options, cancellationToken)
                    : await FetchFlagsDirectAsync(resolvedDistinctId, options, cancellationToken);
                requestId = flagsResult.RequestId;
                evaluatedAt = flagsResult.EvaluatedAt;

                if (flagsResult.ErrorsWhileComputingFlags)
                {
                    errors.Add(FeatureFlagError.ErrorsWhileComputingFlags);
                }

                if (flagsResult.QuotaLimited.Contains("feature_flags"))
                {
                    errors.Add(FeatureFlagError.QuotaLimited);
                }

                foreach (var (key, flag) in flagsResult.Flags)
                {
                    if (requestedFlagKeys is not null && !requestedFlagKeys.Contains(key))
                    {
                        continue;
                    }

                    // Local-wins merge: keep the locally-evaluated record (which carries
                    // locally_evaluated=true and $feature_flag_definitions_loaded_at) and only fill
                    // in keys the local pass couldn't resolve. GetAllFeatureFlagsAsync instead
                    // gives successful remote records precedence.
                    if (!records.ContainsKey(key))
                    {
                        records[key] = ToRecord(
                            key,
                            flag,
                            locallyEvaluated: false,
                            minimalFlagCalledEvents: flagsResult.MinimalFlagCalledEvents);
                    }
                }
            }
            catch (Exception e) when (e is not ArgumentException
                                       and not NullReferenceException
                                       and not OperationCanceledException)
            {
                _logger.LogErrorUnableToGetFeatureFlagsAndPayloads(e);
                errors.Add(FeatureFlagError.UnknownError);
            }
        }

        // A flag the remote fallback resolved has a value, so it is not unresolved.
        var unresolvedFlags = locallyUnresolved?
            .Where(pair => !records.ContainsKey(pair.Key))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);

        return new FeatureFlagEvaluations(
            _evaluationsHost,
            resolvedDistinctId,
            records,
            requestId,
            evaluatedAt,
            flagDefinitionsLoadedAt,
            options?.Groups,
            errors,
            unresolvedFlags: unresolvedFlags);

        static EvaluatedFlagRecord ToRecord(string key, FeatureFlag flag, bool locallyEvaluated, bool minimalFlagCalledEvents)
            => new()
            {
                Key = key,
                Flag = flag,
                Enabled = flag.IsEnabled,
                CacheKeyValue = (string)flag,
                LocallyEvaluated = locallyEvaluated,
                MinimalFlagCalledEvents = minimalFlagCalledEvents,
            };
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, FeatureFlag>> GetAllFeatureFlagsAsync(
        string distinctId,
        AllFeatureFlagsOptions? options,
        CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(GetAllFeatureFlagsAsync)))
        {
            return EmptyFeatureFlags;
        }

        if (RequiresMissingPersonalApiKey(options, nameof(GetAllFeatureFlagsAsync)))
        {
            return EmptyFeatureFlags;
        }

        KnownAbsentPropertyKeys.Validate(options);

        var resolvedDistinctId = PostHogContextHelper.ResolveDistinctId(distinctId);
        if (resolvedDistinctId is null)
        {
            LogMissingFeatureFlagDistinctIdWarningOnce();
            return EmptyFeatureFlags;
        }

        IReadOnlyDictionary<string, FeatureFlag>? localFlags = null;
        if (_options.Value.SecretKey is not null)
        {
            // Attempt to load local feature flags.
            try
            {
                var localEvaluator =
                    await _featureFlagsLoader.GetFeatureFlagsForLocalEvaluationAsync(cancellationToken);
                if (localEvaluator is not null)
                {
                    var (localEvaluationResults, fallbackToRemote, _) = localEvaluator.EvaluateAllFlags(
                        resolvedDistinctId,
                        options?.Groups,
                        options?.PersonProperties,
                        warnOnUnknownGroups: false,
                        knownAbsent: KnownAbsentPropertyKeys.Create(options),
                        deviceId: options?.DeviceId);

                    if (!fallbackToRemote || options is { OnlyEvaluateLocally: true })
                    {
                        return localEvaluationResults;
                    }
                    localFlags = localEvaluationResults;
                }
            }
            catch (ApiException e) when (e.ErrorType is "quota_limited")
            {
                _logger.LogWarningQuotaExceeded(e);
                return EmptyFeatureFlags;
            }
            catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
            {
                _logger.LogErrorFailedToLoadFeatureFlags(e);
                if (options is { OnlyEvaluateLocally: true })
                {
                    return EmptyFeatureFlags;
                }
            }
        }

        try
        {
            var flagsResult = await FetchFlagsAsync(resolvedDistinctId, options, cancellationToken);
            if (localFlags is null || flagsResult.FailedKeys.Count == 0)
            {
                return flagsResult.Flags;
            }

            var merged = flagsResult.Flags.ToDictionary(pair => pair.Key, pair => pair.Value);
            foreach (var key in flagsResult.FailedKeys)
            {
                if (localFlags.TryGetValue(key, out var localFlag))
                {
                    merged[key] = localFlag;
                }
            }
            return merged;
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException)
        {
            _logger.LogErrorUnableToGetFeatureFlagsAndPayloads(e);
            return EmptyFeatureFlags;
        }
    }

    // Retrieves all the evaluated feature flags from the /flags endpoint.
    async Task<FlagsResult> FetchFlagsAsync(
        string distinctId,
        AllFeatureFlagsOptions? options,
        CancellationToken cancellationToken) =>
        await FetchFlagsAsync(_featureFlagsCache, distinctId, options, cancellationToken);

    async Task<FlagsResult> FetchFlagsDirectAsync(
        string distinctId,
        AllFeatureFlagsOptions? options,
        CancellationToken cancellationToken)
    {
        var result = await _apiClient.GetFeatureFlagsAsync(
            distinctId,
            options?.PersonProperties,
            options?.Groups,
            options?.FlagKeysToEvaluate,
            options?.DisableGeoIp ?? false,
            cancellationToken,
            options?.PersonPropertyKeysKnownAbsent,
            options?.GroupPropertyKeysKnownAbsent,
            options?.DeviceId);
        var flagsResult = result.ToFlagsResult(_logger);
        if (flagsResult.QuotaLimited.Contains("feature_flags"))
        {
            _logger.LogWarningQuotaExceeded();
            return new FlagsResult { QuotaLimited = flagsResult.QuotaLimited };
        }
        return flagsResult;
    }

    async Task<FlagsResult> FetchFlagsAsync(
        IFeatureFlagCache cache,
        string distinctId,
        AllFeatureFlagsOptions? options,
        CancellationToken cancellationToken)
    {
        // The cache key can't include known-absent keys or the device id, because IFeatureFlagCache only receives
        // person properties and groups. Skip the cache, so a result for one listing or device is never reused for
        // another.
        if (KnownAbsentPropertyKeys.HasAny(options) || !string.IsNullOrEmpty(options?.DeviceId))
        {
            return await FetchFlagsDirectAsync(distinctId, options, cancellationToken);
        }

        var result = await cache.GetAndCacheFlagsAsync(
            distinctId,
            personProperties: options?.PersonProperties,
            groups: options?.Groups,
            fetcher: FetchFlagsAsync,
            cancellationToken: cancellationToken);

        if (result.QuotaLimited.Contains("feature_flags"))
        {
            _logger.LogWarningQuotaExceeded();
            return new FlagsResult { QuotaLimited = result.QuotaLimited };
        }

        return result;

        async Task<FlagsResult> FetchFlagsAsync(string distId, CancellationToken ctx)
        {
            var results = await _apiClient.GetFeatureFlagsAsync(
                distId,
                options?.PersonProperties,
                options?.Groups,
                options?.FlagKeysToEvaluate,
                options?.DisableGeoIp ?? false,
                ctx);
            return results.ToFlagsResult(_logger);
        }
    }

    /// <inheritdoc/>
    public async Task LoadFeatureFlagsAsync(CancellationToken cancellationToken)
    {
        _logger.LogInfoLoadFeatureFlags();

        if (CheckDisabledAndLog(nameof(LoadFeatureFlagsAsync)))
        {
            return;
        }

        if (CheckPersonalApiKeyMissingAndLog(nameof(LoadFeatureFlagsAsync)))
        {
            return;
        }

        try
        {
            // Refresh feature flags (ETag will be used for conditional requests to minimize bandwidth)
            await _featureFlagsLoader.RefreshAsync(cancellationToken);

            // Determine polling status for logging
            var pollingStatus = !_featureFlagsLoader.IsPollingEnabled ? "disabled"
                : _featureFlagsLoader.IsLoaded ? "active" : "inactive";
            _logger.LogDebugFeatureFlagsLoaded(pollingStatus);
        }
        catch (ApiException e) when (e.ErrorType is "quota_limited")
        {
            _logger.LogWarningQuotaExceeded(e);
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorFailedToLoadFeatureFlags(e);
        }
    }

    /// <inheritdoc/>
    public async Task FlushAsync()
    {
        if (CheckDisabledAndLog(nameof(FlushAsync)))
        {
            return;
        }

        try
        {
            await _asyncBatchHandler.FlushAsync();
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorApiCallFailed(e, nameof(FlushAsync));
        }
    }

    /// <summary>
    /// Sends transactional email and reads the status of each email it sent. Needs
    /// <see cref="PostHogOptions.SecretKey"/> set to a project secret API key. With dependency injection, inject
    /// <see cref="IPostHogEmails"/> instead.
    /// </summary>
    public IPostHogEmails Emails => _emails;

    /// <inheritdoc/>
    public string Version => VersionConstants.Version;

    // HACK: Temporary hack until we come up with a better approach. This is to support Feature Management
    //       in the PostHog.AspNetCore package, which is why I don't want to make it public here.
    [Obsolete("This method is for internal use only and may go away soon.")]
    internal async Task<LocalEvaluator?> GetLocalEvaluatorAsync(CancellationToken cancellationToken)
    {
        if (CheckDisabledAndLog(nameof(GetLocalEvaluatorAsync)))
        {
            return null;
        }

        try
        {
            return await _featureFlagsLoader.GetFeatureFlagsForLocalEvaluationAsync(cancellationToken);
        }
        catch (ApiException e) when (e.ErrorType is "quota_limited")
        {
            _logger.LogWarningQuotaExceeded(e);
            return null;
        }
        catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
        {
            _logger.LogErrorFailedToLoadFeatureFlags(e);
            return null;
        }
    }

    /// <inheritdoc/>
    public void Dispose() => Task.Run(() => DisposeAsync().AsTask()).GetAwaiter().GetResult();

    /// <summary>
    /// Clears the local flags cache.
    /// </summary>
    public void ClearLocalFlagsCache()
    {
        if (CheckDisabledAndLog(nameof(ClearLocalFlagsCache)))
        {
            return;
        }

        _featureFlagsLoader.Clear();
    }

    /// <inheritdoc/>
    public async ValueTask DisposeAsync()
    {
        if (_processExitHandlerRegistered)
        {
            _processExitHandlerRegistered = false;
            AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        }
        if (_runtimeExceptionHandlersRegistered)
        {
            _runtimeExceptionHandlersRegistered = false;
            AppDomain.CurrentDomain.UnhandledException -= OnUnhandledException;
            TaskScheduler.UnobservedTaskException -= OnUnobservedTaskException;
        }
        // Stop background tasks first, while the API client is still alive.
        // The polling task in _featureFlagsLoader may call the API client during shutdown.
        try
        {
            await Task.WhenAll(_emails.CloseAsync(), _asyncBatchHandler.DisposeAsync().AsTask()).ConfigureAwait(false);
            await _featureFlagsLoader.DisposeAsync();
        }
        finally
        {
            _apiClient.Dispose();
            _uploadClient.Dispose();
            _featureFlagCalledEventCache.Dispose();
        }
    }



    static Dictionary<string, object>? AddTimestampToProperties(Dictionary<string, object>? properties, DateTimeOffset timestamp)
    {
        properties ??= new Dictionary<string, object>();
        properties["timestamp"] = timestamp;
        return properties;
    }
}

internal static partial class PostHogClientLoggerExtensions
{
    [LoggerMessage(
        EventId = 1,
        Level = LogLevel.Information,
        Message = "PostHog Client created with Max Batch Size: {MaxBatchSize}, Flush Interval: {FlushInterval}, and FlushAt: {FlushAt}")]
    public static partial void LogInfoClientCreated(
        this ILogger<PostHogClient> logger,
        int maxBatchSize,
        TimeSpan flushInterval,
        int flushAt);

    [LoggerMessage(
        EventId = 2,
        Level = LogLevel.Trace,
        Message = "Capture called for event {EventName} with {PropertiesCount} properties. {Count} items in the queue")]
    public static partial void LogTraceCaptureCalled(
        this ILogger<PostHogClient> logger,
        string eventName,
        int propertiesCount,
        int count);

    [LoggerMessage(
        EventId = 3,
        Level = LogLevel.Debug,
        Message = "Failed to compute flag {Key} locally.")]
    public static partial void LogDebugFailedToComputeFlag(this ILogger<PostHogClient> logger, Exception e, string key);

    [LoggerMessage(
        EventId = 4,
        Level = LogLevel.Error,
        Message = "[FEATURE FLAGS] Error while computing variant locally for flag {Key}.")]
    public static partial void LogErrorFailedToComputeFlag(this ILogger<PostHogClient> logger, Exception e, string key);

    [LoggerMessage(
        EventId = 5,
        Level = LogLevel.Error,
        Message = "[FEATURE FLAGS] Unable to get flag {Key} remotely")]
    public static partial void LogErrorUnableToGetRemotely(this ILogger<PostHogClient> logger, Exception e, string key);

    [LoggerMessage(
        EventId = 6,
        Level = LogLevel.Debug,
        Message = "Successfully computed flag locally: {Key} -> {Result}.")]
    public static partial void LogDebugSuccessLocally(this ILogger<PostHogClient> logger, string key, FeatureFlag? result);

    [LoggerMessage(
        EventId = 7,
        Level = LogLevel.Debug,
        Message = "Successfully computed flag remotely: {Key} -> {Result}.")]
    public static partial void LogDebugSuccessRemotely(this ILogger<PostHogClient> logger, string key, FeatureFlag? result);

    [LoggerMessage(
        EventId = 8,
        Level = LogLevel.Warning,
        Message = "Capture failed for event {EventName} with {PropertiesCount} properties. {Count} items in the queue")]
    public static partial void LogWarnCaptureFailed(
        this ILogger<PostHogClient> logger,
        string eventName,
        int propertiesCount,
        int count);

    [LoggerMessage(
        EventId = 9,
        Level = LogLevel.Error,
        Message = "[FEATURE FLAGS] Error while fetching remote config payload.")]
    public static partial void LogErrorUnableToGetRemoteConfigPayload(
        this ILogger<PostHogClient> logger,
        Exception exception);

    [LoggerMessage(
        EventId = 10,
        Level = LogLevel.Error,
        Message = "[FEATURE FLAGS] Unable to get feature flags and payloads")]
    public static partial void LogErrorUnableToGetFeatureFlagsAndPayloads(this ILogger<PostHogClient> logger, Exception exception);

    [LoggerMessage(
        EventId = 11,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] Quota exceeded, resetting feature flag data. Learn more about billing limits at https://posthog.com/docs/billing/limits-alerts")]
    public static partial void LogWarningQuotaExceeded(this ILogger<PostHogClient> logger);

    [LoggerMessage(
        EventId = 12,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] Quota exceeded, resetting feature flag data. Learn more about billing limits at https://posthog.com/docs/billing/limits-alerts")]
    public static partial void LogWarningQuotaExceeded(this ILogger<PostHogClient> logger, Exception e);

    [LoggerMessage(
        EventId = 13,
        Level = LogLevel.Warning,
        Message = "ProjectApiKey is deprecated and will be removed in the next major version. Use ProjectToken instead.")]
    public static partial void LogWarningProjectApiKeyDeprecated(this ILogger<PostHogClient> logger);

    [LoggerMessage(
        EventId = 14,
        Level = LogLevel.Error,
        Message = "Either ProjectToken or ProjectApiKey must be provided.")]
    public static partial void LogErrorProjectTokenRequired(this ILogger<PostHogClient> logger);

    [LoggerMessage(
        EventId = 15,
        Level = LogLevel.Information,
        Message = "[FEATURE FLAGS] Loading feature flags for local evaluation")]
    public static partial void LogInfoLoadFeatureFlags(this ILogger<PostHogClient> logger);

    [LoggerMessage(
        EventId = 16,
        Level = LogLevel.Debug,
        Message = "[FEATURE FLAGS] Feature flags loaded successfully, polling {PollingStatus}")]
    public static partial void LogDebugFeatureFlagsLoaded(this ILogger<PostHogClient> logger, string pollingStatus);

    [LoggerMessage(
        EventId = 17,
        Level = LogLevel.Error,
        Message = "[FEATURE FLAGS] Failed to load feature flags")]
    public static partial void LogErrorFailedToLoadFeatureFlags(this ILogger<PostHogClient> logger, Exception exception);

    [LoggerMessage(
        EventId = 18,
        Level = LogLevel.Error,
        Message = "CaptureException called with null exception")]
    public static partial void LogErrorCaptureExceptionNull(this ILogger<PostHogClient> logger);

    [LoggerMessage(
        EventId = 19,
        Level = LogLevel.Error,
        Message = "CaptureException failed with an exception")]
    public static partial void LogErrorCaptureExceptionFailed(this ILogger<PostHogClient> logger, Exception exception);

    [LoggerMessage(
        EventId = 20,
        Level = LogLevel.Warning,
        Message = "PostHog SDK is disabled; {MethodName} is a no-op.")]
    public static partial void LogWarningClientDisabled(this ILogger<PostHogClient> logger, string methodName);

    [LoggerMessage(
        EventId = 21,
        Level = LogLevel.Warning,
        Message = "PostHog secret_key is not configured; {MethodName} is a no-op.")]
    public static partial void LogWarningPersonalApiKeyMissing(this ILogger<PostHogClient> logger, string methodName);

    [LoggerMessage(
        EventId = 22,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] {Message}")]
    public static partial void LogWarningFeatureFlagFilter(this ILogger<PostHogClient> logger, string message);

    [LoggerMessage(
        EventId = 23,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] distinctId is required to evaluate feature flags. Pass a distinctId explicitly or use PostHog request context for the current request.")]
    public static partial void LogWarningMissingFeatureFlagDistinctId(this ILogger<PostHogClient> logger);

    [LoggerMessage(
        EventId = 24,
        Level = LogLevel.Error,
        Message = "PostHog API call failed in {MethodName}; returning a no-op result.")]
    public static partial void LogErrorApiCallFailed(this ILogger<PostHogClient> logger, Exception exception, string methodName);

    [LoggerMessage(
        EventId = 25,
        Level = LogLevel.Debug,
        Message = "Event {EventName} was dropped by the before send callback")]
    public static partial void LogDebugBeforeSendDropped(this ILogger<PostHogClient> logger, string eventName);

    [LoggerMessage(
        EventId = 26,
        Level = LogLevel.Error,
        Message = "Error in before send callback for event {EventName}; dropping event")]
    public static partial void LogErrorBeforeSendException(this ILogger<PostHogClient> logger, Exception exception, string eventName);

    [LoggerMessage(
        EventId = 27,
        Level = LogLevel.Warning,
        Message = "The final flush at process exit did not finish within {TimeoutSeconds} seconds; queued events may be lost.")]
    public static partial void LogWarningProcessExitFlushTimedOut(this ILogger<PostHogClient> logger, double timeoutSeconds);

    [LoggerMessage(
        EventId = 28,
        Level = LogLevel.Warning,
        Message = "Capture requires a non-empty event name; the event was dropped.")]
    public static partial void LogWarningEmptyEventName(this ILogger<PostHogClient> logger);
}
