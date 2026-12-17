using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PostHog.Api;
using PostHog.Library;
#if NETSTANDARD2_0 || NETSTANDARD2_1
using PostHog.Library.Polyfills;
using Timeout = System.Threading.Timeout;
#endif

namespace PostHog.Features;

/// <summary>
/// This class is responsible for loading the feature flags from the PostHog API and storing them locally.
/// It polls the API at a regular interval (set in <see cref="PostHogOptions.FeatureFlagPollInterval"/>) and stores the
/// result in memory. A <see cref="TimeSpan.Zero"/> or <see cref="Timeout.InfiniteTimeSpan"/> interval disables polling.
/// </summary>
/// <param name="postHogApiClient">The <see cref="PostHogApiClient"/> used to make requests.</param>
/// <param name="options">The options used to configure the client.</param>
/// <param name="timeProvider">The time provider <see cref="TimeProvider"/> to use to determine time.</param>
/// <param name="taskScheduler">Used to run tasks on the background.</param>
/// <param name="loggerFactory">Creates loggers used by the loader and local evaluator.</param>
internal sealed class LocalFeatureFlagsLoader(
    PostHogApiClient postHogApiClient,
    IOptions<PostHogOptions> options,
    ITaskScheduler taskScheduler,
    TimeProvider timeProvider,
    ILoggerFactory loggerFactory) : IDisposable, IAsyncDisposable
{
    volatile int _started;
    volatile int _disposed;
    volatile Task? _pollingTask;
    LocalEvaluator? _localEvaluator;
    long _flagDefinitionsLoadedAtMs; // Unix milliseconds; 0 means not yet loaded.
    volatile string? _etag; // ETag for conditional requests to reduce bandwidth
    readonly object _failedLoadLock = new();
    int _failedLoadAttempts; // Failed loads since the last success, while polling is disabled.
    DateTimeOffset _nextReadRetryAt = DateTimeOffset.MinValue;
    // Loads in flight while polling is disabled, newest last; reads await the newest that is still running.
    readonly List<Task<LocalEvaluator?>> _loadsInFlight = new();
    readonly CancellationTokenSource _cancellationTokenSource = new();
    readonly ILogger<LocalFeatureFlagsLoader> _logger = loggerFactory.CreateLogger<LocalFeatureFlagsLoader>();
    readonly PeriodicTimer? _timer = CreatePollTimer( // null when polling is disabled.
        options.Value.FeatureFlagPollInterval,
        timeProvider,
        loggerFactory.CreateLogger<LocalFeatureFlagsLoader>());
    readonly ILogger<LocalEvaluator> _localEvaluatorLogger = loggerFactory.CreateLogger<LocalEvaluator>();
    readonly object _warnedUnresolvableFlagsLock = new();
    // The definition and reason of each flag already warned about as never locally resolvable.
    Dictionary<string, (LocalFeatureFlag Definition, UnresolvedFlagReason Reason)> _warnedUnresolvableFlags = new(StringComparer.Ordinal);

    static readonly TimeSpan MinimumFeatureFlagPollInterval = TimeSpan.FromSeconds(5);
    static readonly TimeSpan InitialReadRetryBackoff = TimeSpan.FromSeconds(5);
    static readonly TimeSpan MaximumReadRetryBackoff = TimeSpan.FromSeconds(60);

    // Created once per client, so the disabled and below-minimum warnings log once at startup.
    static PeriodicTimer? CreatePollTimer(TimeSpan pollInterval, TimeProvider timeProvider, ILogger<LocalFeatureFlagsLoader> logger)
    {
        // Timeout.InfiniteTimeSpan never ticked a PeriodicTimer before the minimum existed, so it keeps disabling polling.
        if (pollInterval == TimeSpan.Zero || pollInterval == Timeout.InfiniteTimeSpan)
        {
            logger.LogWarningPollingDisabled(pollInterval);
            return null;
        }
        if (pollInterval < MinimumFeatureFlagPollInterval)
        {
            logger.LogWarningPollIntervalBelowMinimum(pollInterval, MinimumFeatureFlagPollInterval);
            pollInterval = MinimumFeatureFlagPollInterval;
        }
        return new PeriodicTimer(pollInterval, timeProvider);
    }

    void StartPollingIfNotStarted()
    {
        if (_timer is not { } timer)
        {
            return;
        }

        // If we've started polling, don't start another poll.
        if (Interlocked.CompareExchange(ref _started, 1, 0) == 1)
        {
            return;
        }
        _pollingTask = taskScheduler.Run(() => PollForFeatureFlagsAsync(timer, _cancellationTokenSource.Token));
    }

    /// <summary>
    /// Retrieves the feature flags from the local cache. If the cache is empty, it will fetch the flags from the API.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>All the feature flags.</returns>
    /// <exception cref="ApiException">Thrown when the API returns a <c>quota_limited</c> error.</exception>
    public async ValueTask<LocalEvaluator?> GetFeatureFlagsForLocalEvaluationAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.SecretKey))
        {
            // Local evaluation is not enabled since it requires a secret key.
            return null;
        }
        if (_localEvaluator is { } localEvaluator)
        {
            return localEvaluator;
        }
        if (_timer is null)
        {
            return await RetryFailedLoadAsync(cancellationToken);
        }
        return await LoadAndRecordResultAsync(cancellationToken);
    }

    // With polling disabled, a read awaits the in-flight load (startup, read or manual), or else starts one
    // only when the backoff since the last failed load has passed.
    async Task<LocalEvaluator?> RetryFailedLoadAsync(CancellationToken cancellationToken)
    {
        var startedLoad = false;
        while (true)
        {
            Task<LocalEvaluator?> load;
            lock (_failedLoadLock)
            {
                if (_localEvaluator is { } localEvaluator)
                {
                    return localEvaluator;
                }
                if (_loadsInFlight.Count > 0)
                {
                    load = _loadsInFlight[^1];
                }
                else if (startedLoad || timeProvider.GetUtcNow() < _nextReadRetryAt)
                {
                    return null;
                }
                else
                {
                    // Not tied to this read's cancellation token, because other reads may await it.
                    load = StartCurrentLoad(CancellationToken.None);
                    startedLoad = true;
                }
            }
            try
            {
                if (await load.WaitAsync(cancellationToken) is { } loaded)
                {
                    return loaded;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                // The caller of a manual reload cancelled the shared load, which is not this read's failed attempt.
                continue;
            }
#pragma warning disable CA1031 // The load's owner observes its failure; a waiting read only checks for another in-flight load.
            catch (Exception) when (!cancellationToken.IsCancellationRequested && (HasLoadInFlight() || _localEvaluator is not null))
#pragma warning restore CA1031
            {
                // Another load is still running or already loaded definitions, so use it instead of reporting this failure.
            }
            startedLoad = true;
        }
    }

    bool HasLoadInFlight()
    {
        lock (_failedLoadLock)
        {
            return _loadsInFlight.Count > 0;
        }
    }

    Task<LocalEvaluator?> StartCurrentLoad(CancellationToken cancellationToken)
    {
        lock (_failedLoadLock)
        {
            var load = LoadAndRecordResultAsync(cancellationToken);
            if (!load.IsCompleted)
            {
                _loadsInFlight.Add(load);
                _ = load.ContinueWith(
                    completed =>
                    {
                        lock (_failedLoadLock)
                        {
                            _loadsInFlight.Remove(completed);
                        }
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            return load;
        }
    }

    /// <summary>
    /// Forces a refresh of feature flags from the API. Uses ETag for conditional requests
    /// to minimize bandwidth when flags haven't changed (304 Not Modified).
    /// </summary>
    /// <param name="cancellationToken">The cancellation token that can be used to cancel the operation.</param>
    /// <returns>The local evaluator with the feature flags.</returns>
    public async ValueTask<LocalEvaluator?> RefreshAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.Value.SecretKey))
        {
            return null;
        }

        try
        {
            // Always fetches; with polling disabled, reads that arrive meanwhile await this load.
            return await (_timer is null ? StartCurrentLoad(cancellationToken) : LoadAndRecordResultAsync(cancellationToken));
        }
        catch (ApiException e) when (e.ErrorType is "quota_limited")
        {
            Interlocked.Exchange(ref _etag, null); // Clear ETag on quota limit so next request starts fresh
            throw;
        }
    }

    async Task<LocalEvaluator?> LoadAndRecordResultAsync(CancellationToken cancellationToken)
    {
        var loaded = false;
        var cancelled = false;
        try
        {
            var localEvaluator = await FetchLocalEvaluatorAsync(cancellationToken);
            loaded = localEvaluator is not null;
            return localEvaluator;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller gave up on this load, so the API never failed and the backoff must not start.
            cancelled = true;
            throw;
        }
        finally
        {
            if (_timer is null && !cancelled)
            {
                RecordLoadResult(loaded);
            }
        }
    }

    // The backoff starts at 5 seconds and doubles after each further failed load, up to 60 seconds.
    void RecordLoadResult(bool loaded)
    {
        lock (_failedLoadLock)
        {
            if (loaded)
            {
                _failedLoadAttempts = 0;
                _nextReadRetryAt = DateTimeOffset.MinValue;
                return;
            }

            var backoff = InitialReadRetryBackoff;
            for (var i = 0; i < _failedLoadAttempts && backoff < MaximumReadRetryBackoff; i++)
            {
                backoff += backoff;
            }
            if (backoff > MaximumReadRetryBackoff)
            {
                backoff = MaximumReadRetryBackoff;
            }
            _failedLoadAttempts++;
            _nextReadRetryAt = timeProvider.GetUtcNow() + backoff;
        }
    }

    async Task<LocalEvaluator?> FetchLocalEvaluatorAsync(CancellationToken cancellationToken)
    {
        StartPollingIfNotStarted();
        var response = await postHogApiClient.GetFeatureFlagsForLocalEvaluationAsync(_etag, cancellationToken);

        // If 304 Not Modified, keep using cached data (update ETag if server sent a new one)
        if (response.IsNotModified)
        {
            if (response.ETag is not null)
            {
                Interlocked.Exchange(ref _etag, response.ETag);
            }
            return _localEvaluator;
        }

        // On failure (no result), preserve existing ETag for retry
        if (response.Result is null)
        {
            return _localEvaluator;
        }

        // Success: update ETag (or clear if server stopped sending one)
        Interlocked.Exchange(ref _etag, response.ETag);

        var localEvaluator = new LocalEvaluator(response.Result, timeProvider, _localEvaluatorLogger);
        Interlocked.Exchange(ref _localEvaluator, localEvaluator);
        Interlocked.Exchange(ref _flagDefinitionsLoadedAtMs, timeProvider.GetUtcNow().ToUnixTimeMilliseconds());
        try
        {
            WarnAboutUnresolvableFlags(localEvaluator);
        }
#pragma warning disable CA1031 // The warning is diagnostic only. A definition the scan cannot read must not stop polling or fail a flag call.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogErrorUnexpectedException(e);
        }
        return localEvaluator;
    }

    // Warns once about each flag whose definition local evaluation can never resolve, until its definition changes.
    void WarnAboutUnresolvableFlags(LocalEvaluator localEvaluator)
    {
        List<string>? experienceContinuityFlags = null;
        List<string>? unsupportedDefinitionFlags = null;
        lock (_warnedUnresolvableFlagsLock)
        {
            // Rebuilt from the current definitions, so a flag that is deleted or becomes resolvable is forgotten
            // and warns again if it later returns with an unresolvable definition.
            var warnedFlags = new Dictionary<string, (LocalFeatureFlag Definition, UnresolvedFlagReason Reason)>(StringComparer.Ordinal);
            foreach (var flag in localEvaluator.LocalEvaluationApiResult.Flags)
            {
                if (flag.EvaluationRuntime is "client"
                    || localEvaluator.GetDefinitionUnresolvedReason(flag) is not { } reason)
                {
                    continue;
                }

                warnedFlags[flag.Key] = (flag, reason);
                if (_warnedUnresolvableFlags.TryGetValue(flag.Key, out var warned)
                    && warned.Reason == reason
                    && warned.Definition.Equals(flag))
                {
                    continue;
                }

                if (reason is UnresolvedFlagReason.ExperienceContinuity)
                {
                    (experienceContinuityFlags ??= []).Add(flag.Key);
                }
                else
                {
                    (unsupportedDefinitionFlags ??= []).Add(flag.Key);
                }
            }
            _warnedUnresolvableFlags = warnedFlags;
        }

        if (experienceContinuityFlags is not null)
        {
            _logger.LogWarningExperienceContinuityFlags(experienceContinuityFlags.Count, string.Join(", ", experienceContinuityFlags));
        }

        if (unsupportedDefinitionFlags is not null)
        {
            _logger.LogWarningUnsupportedDefinitionFlags(unsupportedDefinitionFlags.Count, string.Join(", ", unsupportedDefinitionFlags));
        }
    }

    async Task PollForFeatureFlagsAsync(PeriodicTimer timer, CancellationToken cancellationToken)
    {
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                try
                {
                    await LoadAndRecordResultAsync(cancellationToken);
                }
                catch (ApiException e) when (e.ErrorType is "quota_limited")
                {
                    Interlocked.Exchange(ref _etag, null); // Clear ETag on quota limit
                    _logger.LogWarningQuotaExceeded(e);
                    return;
                }
                catch (Exception e) when (e is not ArgumentException and not NullReferenceException and not OperationCanceledException)
                {
                    _logger.LogErrorUnexpectedException(e);
                }
            }
        }
        catch (OperationCanceledException)
        {
            _logger.LogTraceOperationCancelled(nameof(PollForFeatureFlagsAsync));
        }
    }

    public bool IsLoaded => _localEvaluator is not null;

    public bool IsPollingEnabled => _timer is not null;

    /// <summary>
    /// The Unix-millisecond timestamp at which the local flag definitions were last successfully loaded,
    /// or <c>null</c> if they have not yet been loaded.
    /// </summary>
    public long? FlagDefinitionsLoadedAt
    {
        get
        {
            var value = Interlocked.Read(ref _flagDefinitionsLoadedAtMs);
            return value == 0 ? null : value;
        }
    }

    public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        // Cancel the token so the polling loop exits, then wait for it to finish
        // (either by completing normally or via cancellation) before disposing resources.
        try
        {
            await _cancellationTokenSource.CancelAsync();
            await (_pollingTask ?? Task.CompletedTask);
        }
        finally
        {
            _timer?.Dispose();
            _cancellationTokenSource.Dispose();
        }
    }

    public void Clear()
    {
        Interlocked.Exchange(ref _localEvaluator, null);
        Interlocked.Exchange(ref _etag, null);
        Interlocked.Exchange(ref _flagDefinitionsLoadedAtMs, 0);
    }
}

internal static partial class LocalFeatureFlagsLoaderLoggerExtensions
{

    [LoggerMessage(
        EventId = 110,
        Level = LogLevel.Trace,
        Message = "{MethodName} exiting due to OperationCancelled exception")]
    public static partial void LogTraceOperationCancelled(
        this ILogger<LocalFeatureFlagsLoader> logger,
        string methodName);

    [LoggerMessage(
        EventId = 500,
        Level = LogLevel.Error,
        Message = "Unexpected exception occurred while loading feature flags.")]
    public static partial void LogErrorUnexpectedException(this ILogger<LocalFeatureFlagsLoader> logger, Exception exception);

    [LoggerMessage(
        EventId = 501,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] Quota exceeded, resetting feature flag data. Learn more about billing limits at https://posthog.com/docs/billing/limits-alerts")]
    public static partial void LogWarningQuotaExceeded(this ILogger<LocalFeatureFlagsLoader> logger, Exception e);

    [LoggerMessage(
        EventId = 502,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] You are using local evaluation but {Count} flag(s) have experience continuity enabled "
                  + "and cannot be resolved locally (reason: experience_continuity): {FlagKeys}. Evaluating these flags "
                  + "makes a server request, or leaves them unresolved when OnlyEvaluateLocally is true. To evaluate them "
                  + "locally, disable experience continuity on these flags in PostHog.")]
    public static partial void LogWarningExperienceContinuityFlags(
        this ILogger<LocalFeatureFlagsLoader> logger,
        int count,
        string flagKeys);

    [LoggerMessage(
        EventId = 503,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] You are using local evaluation but {Count} flag(s) use something local evaluation "
                  + "does not support, such as a static cohort, an unknown operator, or a missing or circular flag "
                  + "dependency (reason: unsupported_definition): {FlagKeys}. Evaluating these flags falls back to a "
                  + "server request when evaluation reaches that part, or leaves them unresolved when "
                  + "OnlyEvaluateLocally is true. To evaluate them locally, change these flags in PostHog or upgrade "
                  + "the PostHog .NET SDK.")]
    public static partial void LogWarningUnsupportedDefinitionFlags(
        this ILogger<LocalFeatureFlagsLoader> logger,
        int count,
        string flagKeys);

    [LoggerMessage(
        EventId = 504,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] FeatureFlagPollInterval {PollInterval} is below the minimum and was raised to {MinimumPollInterval}. "
                  + "Set it to TimeSpan.Zero to disable polling.")]
    public static partial void LogWarningPollIntervalBelowMinimum(
        this ILogger<LocalFeatureFlagsLoader> logger,
        TimeSpan pollInterval,
        TimeSpan minimumPollInterval);

    [LoggerMessage(
        EventId = 505,
        Level = LogLevel.Warning,
        Message = "[FEATURE FLAGS] FeatureFlagPollInterval is {PollInterval}, so automatic flag definition polling is disabled. "
                  + "Flag definitions refresh only when you call LoadFeatureFlagsAsync.")]
    public static partial void LogWarningPollingDisabled(
        this ILogger<LocalFeatureFlagsLoader> logger,
        TimeSpan pollInterval);
}