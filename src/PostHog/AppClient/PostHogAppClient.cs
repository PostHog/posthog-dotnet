using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PostHog.Api;
using PostHog.Json;
#if NETSTANDARD2_0 || NETSTANDARD2_1
using PostHog.Library.Polyfills;
#endif
using PostHog.Replay;

namespace PostHog;

/// <summary>
/// The client-side mode of the SDK, for desktop and mobile apps: one user per process, a saved anonymous id,
/// sessions, super properties, opt-out, an event queue on disk, session replay snapshots and heatmaps.
/// Use <see cref="PostHogClient"/> for servers.
/// </summary>
/// <remarks>
/// Public methods never throw because of network or storage errors; they log and carry on.
/// </remarks>
public sealed class PostHogAppClient : IDisposable, IAsyncDisposable
{
    internal const string AnonymousIdKey = "anonymous_id";
    internal const string DistinctIdKey = "distinct_id";
    internal const string DeviceIdKey = "device_id";
    internal const string IdentifiedKey = "identified";
    internal const string OptedOutKey = "opted_out";
    internal const string RegisteredKey = "registered_properties";
    internal const string RemoteConfigKey = "remote_config";
    internal const string ReplayTriggerKey = "replay_trigger_session";
    const string SnapshotEvent = "$snapshot";
    static readonly TimeSpan MaxRetryDelay = TimeSpan.FromMinutes(5);
    static readonly TimeSpan ShutdownGrace = TimeSpan.FromSeconds(1);

    readonly PostHogAppOptions _options;
    readonly string _projectToken;
    readonly IPostHogStorage _storage;
    readonly FileQueue _events;
    readonly FileQueue _snapshots;
    readonly SessionManager _session;
    readonly HttpClient _http;
    readonly TimeProvider _time;
    readonly ILogger _logger;
    readonly object _sync = new();
    readonly object _persistLock = new(); // every PersistPending call holds it; never held across an await
    readonly ConcurrentQueue<string> _pendingEvents = new();
    readonly List<(string SessionId, long Timestamp, string Json, bool Keyframe)> _pendingSnapshots = [];
    readonly Dictionary<string, long> _heldSince = new(); // each held session's first captured time; guarded by _pendingSnapshots
    readonly Dictionary<(int Width, int Height), Dictionary<string, List<HeatmapPoint>>> _heatmaps = new();
#pragma warning disable CA2213 // The loop and in-flight flushes may still use these after Dispose; they hold no OS handles until waited on.
    readonly SemaphoreSlim _signal = new(0);
    readonly SemaphoreSlim _flushLock = new(1, 1);
    readonly CancellationTokenSource _stop = new();
#pragma warning restore CA2213
    readonly Task _loop;
    readonly Dictionary<string, object> _registered;
    readonly Random _jitter = new(); // only used under _flushLock

    string _anonymousId;
    string _distinctId;
    readonly string _deviceId;
    bool _identified;
    bool _optedOut;
    string? _currentScreen;
    // Read by recorder threads.
    volatile RemoteConfig? _remoteConfig;
    volatile string? _triggeredSessionId;
    Task? _remoteConfigLoad; // guarded by _sync
    string? _qualifiedSessionId; // the last session that reached the minimum duration; guarded by _pendingSnapshots
    long _maskingGeneration; // bumped when held frames must not be uploaded; guarded by _pendingSnapshots
    bool _configLoading; // a remote config load hasn't applied its result yet; guarded by _pendingSnapshots
    volatile bool _hasLiveRemoteConfig;
    bool _loggedRemoteMaskAllText, _loggedRemoteMaskAllImages; // guarded by _pendingSnapshots
    DateTimeOffset _lastFlush;
    DateTimeOffset _lastHeatmapFlush;
    DateTimeOffset _retryAfter;
    TimeSpan _retryDelay = TimeSpan.FromSeconds(5);
    TimeSpan? _serverRetryAfter; // the last retryable response's Retry-After; guarded by _flushLock
    int _disposing;
    int _disposed;

    /// <summary>Creates the client and starts its background sender.</summary>
    /// <param name="options">The options. <see cref="PostHogAppOptions.ProjectToken"/> is required.</param>
    /// <param name="loggerFactory">Optional logger factory.</param>
    public PostHogAppClient(PostHogAppOptions options, ILoggerFactory? loggerFactory = null)
        : this(options, null, TimeProvider.System, loggerFactory)
    {
    }

    internal PostHogAppClient(
        PostHogAppOptions options,
        HttpMessageHandler? httpMessageHandler,
        TimeProvider timeProvider,
        ILoggerFactory? loggerFactory)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _projectToken = options.ProjectToken is { Length: > 0 } token
            ? token
            : throw new ArgumentException("ProjectToken is required.", nameof(options));
        _time = timeProvider;
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<PostHogAppClient>();

        var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        // Headless Linux can have no app data folder; never fall back to the working directory.
        var directory = options.StorageDirectory ?? Path.Combine(
            appData.Length > 0 ? appData : Path.GetTempPath(),
            "PostHog",
            _projectToken);
        _storage = options.Storage ?? new FilePostHogStorage(directory);
        _events = new FileQueue(Path.Combine(directory, "queue"), options.MaxQueueSize);
        _snapshots = new FileQueue(Path.Combine(directory, "replay-queue"), options.MaxSnapshotQueueSize);

        var now = _time.GetUtcNow();
        _anonymousId = Load(AnonymousIdKey) ?? Save(AnonymousIdKey, UuidV7.New(now));
        _distinctId = Load(DistinctIdKey) ?? Save(DistinctIdKey, _anonymousId);
        _deviceId = Load(DeviceIdKey) ?? Save(DeviceIdKey, _anonymousId);
        _identified = Load(IdentifiedKey) == "true";
        _optedOut = Load(OptedOutKey) == "true";
        _registered = LoadRegistered();
        _remoteConfig = TryParseRemoteConfig(Load(RemoteConfigKey));
        _triggeredSessionId = Load(ReplayTriggerKey);

        _session = new SessionManager(_time);
        _session.SessionChanged += id => RaiseSessionChanged();
        _session.Touch();

        _http = httpMessageHandler is null ? new HttpClient() : new HttpClient(httpMessageHandler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _http.DefaultRequestHeaders.UserAgent.TryParseAdd($"{options.LibraryName}/{options.LibraryVersion}");
        _lastFlush = _lastHeatmapFlush = now;

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Raised after the session id changes: rotation after inactivity or 24 hours, or <see cref="Reset"/>.</summary>
    public event EventHandler? SessionChanged;

    /// <summary>Raised after <see cref="ReloadRemoteConfigAsync"/> loads a new remote config.</summary>
    public event EventHandler? RemoteConfigLoaded;

    /// <summary>
    /// Raised after held snapshots are dropped because a resolved mask flag turned on or the remote config no longer
    /// permits their session, or after the queue cap evicted
    /// the current segment's full snapshot. Recorders drop their own unsent frames and start a new full snapshot.
    /// </summary>
    internal event Action? FullSnapshotNeeded;

    /// <summary>Whether a live remote config was applied in this process; until then the decision uses the cached one.</summary>
    internal bool HasLiveRemoteConfig => _hasLiveRemoteConfig;

    /// <summary>The recorder's local mask settings, which the remote flags are or-ed with. Defaults to both off.</summary>
    internal Func<(bool MaskAllText, bool MaskAllImages)> LocalMasking { get; set; } = () => (false, false);

    /// <summary>
    /// Changes whenever frames captured so far must not be uploaded: a resolved mask flag (local or remote) turned on, or
    /// the remote config no longer permits replay for the current session. Recorders read it before computing a frame's masks and pass it to
    /// <see cref="CaptureSnapshot"/>, which drops frames from an older generation.
    /// </summary>
    internal long MaskingGeneration
    {
        get
        {
            lock (_pendingSnapshots)
            {
                return _maskingGeneration;
            }
        }
    }

    /// <summary>The distinct id events are sent with: the identified id, or the saved anonymous id.</summary>
    public string DistinctId
    {
        get
        {
            lock (_sync)
            {
                return _distinctId;
            }
        }
    }

    /// <summary>The <c>$device_id</c>: the first anonymous id of this install. <see cref="Reset"/> keeps it.</summary>
    public string DeviceId => _deviceId;

    /// <summary>Whether <see cref="Identify"/> was called since the last <see cref="Reset"/>.</summary>
    public bool IsIdentified
    {
        get
        {
            lock (_sync)
            {
                return _identified;
            }
        }
    }

    /// <summary>The current session id (a UUIDv7), rotated when it expired. Every event carries it as <c>$session_id</c>.</summary>
    public string? SessionId => _session.SessionId;

    /// <summary>Whether the user opted out. Opted-out clients drop every event.</summary>
    public bool IsOptedOut
    {
        get
        {
            lock (_sync)
            {
                return _optedOut;
            }
        }
    }

    /// <summary>The snapshot endpoint from remote config, <c>/s/</c> by default.</summary>
    internal string SnapshotEndpoint => _remoteConfig?.Endpoint ?? RemoteConfig.DefaultEndpoint;

    internal int QueuedEventCount => _events.Count + _pendingEvents.Count;

    internal int QueuedSnapshotCount => _snapshots.Count;

    /// <summary>
    /// Associates this install with a known user. Sends <c>$identify</c> with <c>$anon_distinct_id</c> and the
    /// person properties as <c>$set</c>. Called with the current anonymous id, it marks the user identified and sends
    /// <c>$set</c> instead. When already identified as <paramref name="distinctId"/>, only sends <c>$set</c> if there
    /// are person properties. When identified as someone else, it is ignored: call <see cref="Reset"/> first.
    /// </summary>
    /// <param name="distinctId">The user's id.</param>
    /// <param name="personProperties">Optional person properties to set.</param>
    public void Identify(string distinctId, IReadOnlyDictionary<string, object>? personProperties = null)
    {
        if (string.IsNullOrWhiteSpace(distinctId))
        {
            _logger.LogWarningIgnored("Identify", "the distinct id is empty");
            return;
        }

        // sdk-specs identify, client-side flow, as posthog-android does.
        string? anonymousId = null;
        bool wasIdentified;
        bool sameId;
        lock (_sync)
        {
            wasIdentified = _identified;
            sameId = _distinctId == distinctId;
            if (!wasIdentified)
            {
                if (!sameId)
                {
                    anonymousId = _distinctId;
                    _distinctId = distinctId;
                }
                _identified = true;
            }
        }
        if (wasIdentified)
        {
            if (!sameId)
            {
                // Merging a second user into the first install's anonymous id would join two people.
                _logger.LogWarningIgnored("Identify", "already identified as another user; call Reset first");
            }
            else if (personProperties is { Count: > 0 })
            {
                Capture("$set", new Dictionary<string, object> { ["$set"] = personProperties });
            }
            return;
        }
        Save(IdentifiedKey, "true");
        if (anonymousId is null)
        {
            // The anonymous id itself: nothing to merge, the anonymous-to-identified change is the effect.
            Capture("$set", new Dictionary<string, object> { ["$set"] = personProperties ?? new Dictionary<string, object>() });
            return;
        }
        Save(DistinctIdKey, distinctId);

        var properties = new Dictionary<string, object> { ["$anon_distinct_id"] = anonymousId };
        if (personProperties is { Count: > 0 })
        {
            properties["$set"] = personProperties;
        }
        Capture("$identify", properties);
    }

    /// <summary>
    /// Call on logout: a new anonymous id, a new session, and no registered super properties.
    /// <see cref="DeviceId"/> and the current screen stay.
    /// </summary>
    public void Reset()
    {
        FlushHeatmaps(force: true); // points recorded so far belong to the user who is logging out
        string anonymousId;
        lock (_sync)
        {
            anonymousId = _anonymousId = UuidV7.New(_time.GetUtcNow());
            _distinctId = anonymousId;
            _identified = false;
            _registered.Clear();
            // With the id switch, so CaptureSnapshot never pairs the old session with the new user.
            _session.Rotate(notify: false);
        }
        Save(AnonymousIdKey, anonymousId);
        Save(DistinctIdKey, anonymousId);
        Save(IdentifiedKey, null);
        Save(RegisteredKey, null);
        RaiseSessionChanged();
    }

    /// <summary>Adds a super property, saved and sent with every event until <see cref="Unregister"/> or <see cref="Reset"/>.</summary>
    /// <param name="key">The property name.</param>
    /// <param name="value">The property value. Must serialize to JSON.</param>
    public void Register(string key, object value)
    {
        if (string.IsNullOrEmpty(key))
        {
            return;
        }
        string json;
        lock (_sync)
        {
            var had = _registered.TryGetValue(key, out var previous);
            _registered[key] = value;
            try
            {
                json = SerializeRegistered();
            }
#pragma warning disable CA1031 // Any value can fail to serialize (cycles, unsupported types, throwing getters).
            catch (Exception e)
#pragma warning restore CA1031
            {
                // Keeping it would make every later event fail to serialize.
                if (had)
                {
                    _registered[key] = previous!;
                }
                else
                {
                    _registered.Remove(key);
                }
                _logger.LogErrorRegisterFailed(e, key);
                return;
            }
        }
        Save(RegisteredKey, json);
    }

    /// <summary>Removes a super property added with <see cref="Register"/>.</summary>
    /// <param name="key">The property name.</param>
    public void Unregister(string key)
    {
        string json;
        lock (_sync)
        {
            if (key is null || !_registered.Remove(key))
            {
                return;
            }
            json = SerializeRegistered();
        }
        Save(RegisteredKey, json);
    }

    /// <summary>Queues an event. Returns false when it was dropped (opted out, or by <see cref="PostHogAppOptions.BeforeSend"/>).</summary>
    /// <param name="eventName">The event name.</param>
    /// <param name="properties">Optional event properties.</param>
    /// <param name="timestamp">Optional timestamp. Defaults to now.</param>
    public bool Capture(string eventName, IReadOnlyDictionary<string, object>? properties = null, DateTimeOffset? timestamp = null)
    {
        try
        {
            if (string.IsNullOrEmpty(eventName) || IsOptedOut || _disposed != 0)
            {
                return false;
            }

            var capturedEvent = ApplyBeforeSend(BuildEvent(eventName, properties, timestamp));
            if (capturedEvent is null)
            {
                return false;
            }

            _pendingEvents.Enqueue(JsonSerializer.Serialize(capturedEvent, JsonSerializerHelper.Options));
            Signal();
            TrackReplayTrigger(capturedEvent);
            return true;
        }
#pragma warning disable CA1031 // Capture must never throw into the app.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogErrorCaptureFailed(e, eventName);
            return false;
        }
    }

    /// <summary>
    /// Sends <c>$screen</c> with <c>$screen_name</c>. Later events carry <c>$screen_name</c> too, as in the mobile SDKs.
    /// </summary>
    /// <param name="screenName">The screen name.</param>
    /// <param name="properties">Optional event properties.</param>
    public void Screen(string screenName, IReadOnlyDictionary<string, object>? properties = null)
    {
        if (string.IsNullOrEmpty(screenName))
        {
            return;
        }
        lock (_sync)
        {
            _currentScreen = screenName;
        }
        var all = properties is null ? new Dictionary<string, object>() : properties.ToDictionary(p => p.Key, p => p.Value);
        all["$screen_name"] = screenName;
        Capture("$screen", all);
    }

    /// <summary>Stops all capture, saved across restarts.</summary>
    public void OptOut() => SetOptOut(true);

    /// <summary>Resumes capture after <see cref="OptOut"/>.</summary>
    public void OptIn() => SetOptOut(false);

    /// <summary>
    /// Whether remote config and sampling allow replay for the current session. Sampling is posthog-js's
    /// deterministic hash of the session id, so the web SDK sharing the session makes the same choice.
    /// </summary>
    public SessionReplayDecision GetSessionReplayDecision()
    {
        if (IsOptedOut)
        {
            return SessionReplayDecision.OptedOut;
        }
        var config = _remoteConfig;
        return config is null ? SessionReplayDecision.AwaitingRemoteConfig : Decide(config, SessionId);
    }

    /// <summary>The remote config's replay decision for a session, opt-out aside.</summary>
    SessionReplayDecision Decide(RemoteConfig config, string? sessionId)
    {
        if (config.QuotaLimited)
        {
            return SessionReplayDecision.QuotaLimited;
        }
        if (!config.RecordingEnabled)
        {
            return SessionReplayDecision.DisabledRemotely;
        }
        if (config.HasLinkedFlag)
        {
            return SessionReplayDecision.LinkedFlagNotEvaluated;
        }
        if (config.SampleRate is { } rate && sessionId is not null && !RemoteConfig.Sample(sessionId, rate))
        {
            return SessionReplayDecision.SampledOut;
        }
        if (config.EventTriggers.Count > 0 && (sessionId is null || sessionId != _triggeredSessionId))
        {
            return SessionReplayDecision.AwaitingEventTrigger;
        }
        return SessionReplayDecision.Permitted;
    }

    /// <summary>
    /// Whether the project's remote config asks native replay to mask all text inputs
    /// (<c>sessionRecording.masking.mobile.maskAllText</c>). Recorders combine it with their local setting.
    /// </summary>
    public bool RemoteMaskAllText => _remoteConfig?.MaskAllText == true;

    /// <summary>
    /// Whether the project's remote config asks native replay to mask all images
    /// (<c>sessionRecording.masking.mobile.maskAllImages</c>). Recorders combine it with their local setting.
    /// </summary>
    public bool RemoteMaskAllImages => _remoteConfig?.MaskAllImages == true;

    /// <summary>The first event matching a remote <c>eventTriggers</c> name, after BeforeSend, starts replay for its session.</summary>
    void TrackReplayTrigger(CapturedEvent capturedEvent)
    {
        if (_remoteConfig is { EventTriggers.Count: > 0 } config
            && config.EventTriggers.Contains(capturedEvent.EventName)
            && capturedEvent.Properties.TryGetValue("$session_id", out var value)
            && value is string sessionId
            && sessionId != _triggeredSessionId)
        {
            _triggeredSessionId = sessionId;
            Save(ReplayTriggerKey, sessionId);
        }
    }

    /// <summary>
    /// Loads <c>/array/&lt;token&gt;/config</c> (the remote config, no feature flag evaluation) and saves it, so the
    /// replay decision is known at the next start even when offline.
    /// </summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task ReloadRemoteConfigAsync(CancellationToken cancellationToken = default)
    {
        // One load at a time (sdk-specs remote-config); later callers wait for the one in flight.
        Task load;
        lock (_sync)
        {
            if (_remoteConfigLoad is not { IsCompleted: false })
            {
                lock (_pendingSnapshots)
                {
                    _configLoading = true; // before the task exists, so PersistPending can't miss it
                }
                // Shared by every caller, so only shutdown cancels it; Task.Run keeps its callbacks out of this lock.
                _remoteConfigLoad = Task.Run(() => LoadRemoteConfigAsync(_stop.Token), CancellationToken.None);
                // Every caller may stop waiting before it fails; observing it keeps UnobservedTaskException quiet.
                // The signal lets the loop move the snapshots held during the load to disk.
                _ = _remoteConfigLoad.ContinueWith(
                    t =>
                    {
                        _ = t.Exception;
                        Signal();
                    },
                    CancellationToken.None,
                    TaskContinuationOptions.ExecuteSynchronously,
                    TaskScheduler.Default);
            }
            load = _remoteConfigLoad;
        }
        try
        {
            await load.WaitAsync(cancellationToken); // each caller's token cancels only its own wait
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            // Dispose cancelled the shared load; that's not the caller's cancellation, so return as offline would.
        }
    }

    async Task LoadRemoteConfigAsync(CancellationToken cancellationToken)
    {
        try
        {
            await ApplyRemoteConfigAsync(cancellationToken);
        }
        finally
        {
            lock (_pendingSnapshots)
            {
                _configLoading = false; // a failed load keeps the cached config, so what it held may go out
            }
        }
    }

    async Task ApplyRemoteConfigAsync(CancellationToken cancellationToken)
    {
        try
        {
            var host = _options.HostUrl.Host switch
            {
                "us.i.posthog.com" => new Uri("https://us-assets.i.posthog.com/"),
                "eu.i.posthog.com" => new Uri("https://eu-assets.i.posthog.com/"),
                _ => _options.HostUrl,
            };
            var url = Endpoint(host, $"array/{Uri.EscapeDataString(_projectToken)}/config");
            using var response = await _http.GetAsync(url, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                _logger.LogWarningRequestFailed(url.AbsolutePath, (int)response.StatusCode);
                return;
            }
            var json = await response.Content.ReadAsStringAsync(cancellationToken);
            var config = RemoteConfig.Parse(json);
            var local = LocalMasking();
            bool tightened, logText, logImages;
            int dropped = 0;
            lock (_pendingSnapshots)
            {
                var previous = _remoteConfig;
                // Resolved flags are local || remote; with the local flag on, the remote one changes nothing.
                tightened = (config.MaskAllText && !local.MaskAllText && previous?.MaskAllText != true)
                    || (config.MaskAllImages && !local.MaskAllImages && previous?.MaskAllImages != true);
                _remoteConfig = config;
                // Held and in-flight frames were masked under looser flags, or the config no longer permits their
                // session (sampled out, linked flag, trigger, off); never upload them (sdk-specs session-replay-privacy,
                // session-replay-ingestion-controls). Frames are held while this load is in flight, so this covers startup.
                // CurrentId, not SessionId: rotating here would raise SessionChanged under this lock.
                var current = _session.CurrentId;
                if (tightened || Decide(config, current) != SessionReplayDecision.Permitted)
                {
                    _maskingGeneration++;
                }
                dropped = _pendingSnapshots.RemoveAll(s => tightened || Decide(config, s.SessionId) != SessionReplayDecision.Permitted);
                foreach (var gone in _heldSince.Keys.Where(k => !_pendingSnapshots.Any(s => s.SessionId == k)).ToList())
                {
                    _heldSince.Remove(gone);
                }
                _configLoading = false; // applied: a RemoteConfigLoaded handler's flush may move what's left
                _hasLiveRemoteConfig = true;
                logText = config.MaskAllText && !local.MaskAllText && !_loggedRemoteMaskAllText;
                logImages = config.MaskAllImages && !local.MaskAllImages && !_loggedRemoteMaskAllImages;
                _loggedRemoteMaskAllText |= logText;
                _loggedRemoteMaskAllImages |= logImages;
            }
            if (logText)
            {
                _logger.LogDebugRemoteMaskOn("maskAllText", dropped);
            }
            if (logImages)
            {
                _logger.LogDebugRemoteMaskOn("maskAllImages", dropped);
            }
            if (tightened || dropped > 0)
            {
                FullSnapshotNeeded?.Invoke(); // the recorder's next frame must be a full snapshot again
            }
            Save(RemoteConfigKey, json);
            RemoteConfigLoaded?.Invoke(this, EventArgs.Empty);
        }
#pragma warning disable CA1031 // Network errors never reach the app.
        catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
#pragma warning restore CA1031
        {
            _logger.LogWarningNetworkError(e, "remote config");
        }
    }

    /// <summary>
    /// Queues one <c>$snapshot</c> event with these rrweb events, as posthog-android does: <c>$snapshot_data</c>,
    /// <c>$snapshot_source: "mobile"</c>, <c>$session_id</c> and <c>$window_id</c>. Snapshots skip
    /// <see cref="PostHogAppOptions.BeforeSend"/>, go to their own queue and are sent to the remote config's snapshot
    /// endpoint in small batches. While the session is shorter than the remote config's minimum duration they are
    /// held in memory, and dropped if the session ends first.
    /// </summary>
    /// <param name="events">The rrweb events.</param>
    /// <param name="sessionId">The session the events were recorded in.</param>
    /// <param name="maskingGeneration">The <see cref="MaskingGeneration"/> read before the frame's masks were computed.</param>
    internal bool CaptureSnapshot(IReadOnlyList<RREvent> events, string sessionId, long? maskingGeneration = null)
    {
        try
        {
            if (events is null || events.Count == 0 || string.IsNullOrEmpty(sessionId) || IsOptedOut || _disposed != 0)
            {
                return false;
            }
            // Recorded before a Reset or rotation: it would pair the old session with the new user. SessionId rotates
            // an expired session; the check under _sync pairs the session with the distinct id Reset switched with it.
            if (sessionId != _session.SessionId)
            {
                return false;
            }
            string distinctId;
            lock (_sync)
            {
                if (sessionId != _session.CurrentId)
                {
                    return false;
                }
                distinctId = _distinctId;
            }

            var properties = new Dictionary<string, object>
            {
                ["$snapshot_data"] = events,
                ["$snapshot_source"] = "mobile",
                ["$session_id"] = sessionId,
                ["$window_id"] = sessionId,
            };
            var capturedEvent = new CapturedEvent(
                SnapshotEvent,
                distinctId,
                properties,
                DateTimeOffset.FromUnixTimeMilliseconds(events[0].Timestamp),
                _options.LibraryName,
                _options.LibraryVersion);
            capturedEvent.Properties.Remove(PostHogProperties.GeoIpDisable);

            // The snapshot endpoint takes an array of events, each carrying the token (posthog-android PostHogApi.snapshot).
            var json = JsonSerializer.Serialize(capturedEvent, JsonSerializerHelper.Options);
#pragma warning disable CA1845 // Span-based Concat isn't available on netstandard2.0.
            json = "{\"api_key\":" + JsonSerializer.Serialize(_projectToken) + "," + json.Substring(1);
#pragma warning restore CA1845
            var keyframeLost = false;
            lock (_pendingSnapshots)
            {
                if (maskingGeneration is { } generation && generation != _maskingGeneration)
                {
                    return false; // masked under flags that have since got stricter (sdk-specs session-replay-privacy)
                }
                if (_remoteConfig is { } config && Decide(config, sessionId) != SessionReplayDecision.Permitted)
                {
                    return false; // the recorder checked a config that has since been replaced (session-replay-ingestion-controls)
                }
                if (!_heldSince.ContainsKey(sessionId))
                {
                    _heldSince[sessionId] = events[0].Timestamp;
                }
                _pendingSnapshots.Add((sessionId, events[events.Count - 1].Timestamp, json, events.Any(e => e is RRFullSnapshotEvent)));
                if (_pendingSnapshots.Count > _options.MaxSnapshotQueueSize)
                {
                    var evicted = _pendingSnapshots[0];
                    _pendingSnapshots.RemoveAt(0); // the oldest, as the disk queue does
                    keyframeLost = evicted.Keyframe && evicted.SessionId == sessionId;
                }
            }
            if (keyframeLost)
            {
                FullSnapshotNeeded?.Invoke(); // the rest of the segment can't be replayed without its full snapshot
            }
            Signal();
            return true;
        }
#pragma warning disable CA1031 // Capture must never throw into the app.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogErrorCaptureFailed(e, SnapshotEvent);
            return false;
        }
    }

    /// <summary>
    /// Buffers a heatmap point. Points are sent every <see cref="PostHogAppOptions.HeatmapFlushInterval"/> as one
    /// <c>$$heatmap</c> event per viewport, with <c>$heatmap_data: { url: [{x, y, target_fixed, type}] }</c>,
    /// <c>$viewport_width</c> and <c>$viewport_height</c>, the format PostHog stores from posthog-js.
    /// </summary>
    /// <param name="url">The page the point belongs to.</param>
    /// <param name="x">X in device-independent pixels from the viewport's left edge.</param>
    /// <param name="y">Y in device-independent pixels from the viewport's top edge.</param>
    /// <param name="type"><c>click</c>, <c>rageclick</c> or <c>mousemove</c>.</param>
    /// <param name="viewportWidth">The viewport width in device-independent pixels.</param>
    /// <param name="viewportHeight">The viewport height in device-independent pixels.</param>
    public void CaptureHeatmap(Uri url, double x, double y, string type, double viewportWidth, double viewportHeight)
    {
        if (url is null || string.IsNullOrEmpty(type) || IsOptedOut || _disposed != 0)
        {
            return;
        }
        lock (_heatmaps)
        {
            var key = ((int)Math.Round(viewportWidth), (int)Math.Round(viewportHeight));
            if (!_heatmaps.TryGetValue(key, out var byUrl))
            {
                _heatmaps[key] = byUrl = new Dictionary<string, List<HeatmapPoint>>();
            }
            var urlString = url.ToString();
            if (!byUrl.TryGetValue(urlString, out var points))
            {
                byUrl[urlString] = points = [];
            }
            points.Add(new HeatmapPoint((int)Math.Round(x), (int)Math.Round(y), false, type));
        }
    }

    /// <summary>Sends everything queued now: events, heatmaps and snapshots. Network errors are logged, not thrown.</summary>
    public Task FlushAsync() => FlushAsync(CancellationToken.None);

    /// <summary>Sends everything queued now: events, heatmaps and snapshots. Network errors are logged, not thrown.</summary>
    /// <param name="cancellationToken">The cancellation token.</param>
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        FlushHeatmaps(force: true);
        await FlushCoreAsync(force: true, cancellationToken);
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposing, 1) != 0)
        {
            return;
        }
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        FlushHeatmaps(force: true); // before Capture starts refusing the $$heatmap events
        Interlocked.Exchange(ref _disposed, 1);
        BoundedFlush();
        _stop.Cancel();
        try
        {
            _loop.Wait(ShutdownGrace); // the loop ends on _stop; don't dispose _http under a send
        }
        catch (AggregateException)
        {
        }
        _http.Dispose();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        Dispose();
        return default;
    }

    void OnProcessExit(object? sender, EventArgs e) => BoundedFlush();

    void BoundedFlush()
    {
        try
        {
            FlushHeatmaps(force: true);
            // Disk first, without _flushLock: a send stuck under it must not cost what is still in memory.
            PersistPendingNow();
            using var timeout = new CancellationTokenSource(_options.ShutdownFlushTimeout);
            // Runs on the calling thread: FlushCoreAsync never resumes on a UI synchronization context, and a starved
            // thread pool at exit must not eat the whole timeout.
            var flush = FlushCoreAsync(force: true, timeout.Token);
            if (!flush.Wait(_options.ShutdownFlushTimeout))
            {
                // Let the cancelled send unwind before the token source and the HttpClient are disposed.
                timeout.Cancel();
                flush.Wait(ShutdownGrace);
            }
        }
#pragma warning disable CA1031 // Shutdown must not throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogWarningNetworkError(e, "shutdown flush");
        }
    }

    /// <summary>A throwing subscriber must not stop the persist, flush or capture that rotated the session.</summary>
    void RaiseSessionChanged()
    {
        try
        {
            SessionChanged?.Invoke(this, EventArgs.Empty);
        }
#pragma warning disable CA1031 // Customer callbacks can throw any exception.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogErrorHandlerFailed(e, nameof(SessionChanged));
        }
    }

    void SetOptOut(bool optedOut)
    {
        if (optedOut)
        {
            FlushHeatmaps(force: true); // points recorded while opted in stay deliverable (sdk-specs opt-in)
        }
        bool changed;
        lock (_sync)
        {
            changed = _optedOut != optedOut;
            if (changed && !optedOut)
            {
                // Before capture is back on: nothing after consent may land in the session from before the opt-out (sdk-specs opt-in).
                _session.Rotate(notify: false);
            }
            _optedOut = optedOut;
        }
        if (!changed)
        {
            return; // repeated calls are no-ops: a second OptIn must not split the session
        }
        Save(OptedOutKey, optedOut ? "true" : null);
        if (!optedOut)
        {
            RaiseSessionChanged();
        }
    }

    /// <summary>Joins a path under the host, keeping a reverse proxy's base path.</summary>
    static Uri Endpoint(Uri host, string path)
    {
        var baseUri = host.AbsoluteUri[host.AbsoluteUri.Length - 1] == '/' ? host : new Uri(host.AbsoluteUri + "/");
        return new Uri(baseUri, path.TrimStart('/'));
    }

    CapturedEvent BuildEvent(string eventName, IReadOnlyDictionary<string, object>? properties, DateTimeOffset? timestamp)
    {
        var all = new Dictionary<string, object>(_options.SuperProperties);
        string distinctId;
        bool identified;
        string? screen;
        lock (_sync)
        {
            foreach (var pair in _registered)
            {
                all[pair.Key] = pair.Value;
            }
            distinctId = _distinctId;
            identified = _identified;
            screen = _currentScreen;
        }
        if (properties is not null)
        {
            foreach (var pair in properties)
            {
                all[pair.Key] = pair.Value;
            }
        }

        all["$session_id"] = _session.Touch();
        all["$device_id"] = _deviceId;
        if (!identified)
        {
            // posthog-js and posthog-android default to identified_only person profiles.
            all["$process_person_profile"] = false;
        }
        if (screen is not null && !all.ContainsKey("$screen_name"))
        {
            all["$screen_name"] = screen;
        }

        var capturedEvent = new CapturedEvent(
            eventName,
            distinctId,
            all,
            timestamp ?? _time.GetUtcNow(),
            _options.LibraryName,
            _options.LibraryVersion);
        // Apps want GeoIP, unlike servers; CapturedEvent turns it off unless the caller set it.
        if (!all.ContainsKey(PostHogProperties.GeoIpDisable))
        {
            capturedEvent.Properties.Remove(PostHogProperties.GeoIpDisable);
        }
        return capturedEvent;
    }

    CapturedEvent? ApplyBeforeSend(CapturedEvent capturedEvent)
    {
        var beforeSend = _options.BeforeSend;
        if (beforeSend is null)
        {
            return capturedEvent;
        }
        try
        {
            return beforeSend(capturedEvent);
        }
#pragma warning disable CA1031 // Customer callbacks can throw any exception; drop just this event.
        catch (Exception e)
#pragma warning restore CA1031
        {
            // The message could hold the data the hook was there to remove, so log only the exception type.
            _logger.LogErrorBeforeSendFailed(capturedEvent.EventName, e.GetType().FullName ?? e.GetType().Name);
            return null;
        }
    }

    void Signal()
    {
        if (_signal.CurrentCount == 0)
        {
            _signal.Release();
        }
    }

    async Task RunAsync()
    {
        var wake = _options.HeatmapFlushInterval < _options.FlushInterval ? _options.HeatmapFlushInterval : _options.FlushInterval;
        while (!_stop.IsCancellationRequested)
        {
            try
            {
                await _signal.WaitAsync(wake, _stop.Token);
                FlushHeatmaps();
                PersistPendingNow();
                var now = _time.GetUtcNow();
                var due = _events.Count >= _options.FlushAt
                          || (now - _lastFlush >= _options.FlushInterval && _events.Count + _snapshots.Count > 0)
                          || _snapshots.Count >= _options.MaxSnapshotBatchSize;
                if (due && now >= _retryAfter)
                {
                    await FlushCoreAsync(force: false, _stop.Token);
                }
            }
            catch (OperationCanceledException) when (_stop.IsCancellationRequested)
            {
                break;
            }
#pragma warning disable CA1031 // The background sender must keep running.
            catch (Exception e)
#pragma warning restore CA1031
            {
                _logger.LogWarningNetworkError(e, "background flush");
            }
        }
    }

    /// <summary>
    /// Persists without <c>_flushLock</c>. An expired session is rotated first, before any lock is held, because
    /// rotating raises the public <see cref="SessionChanged"/>.
    /// </summary>
    void PersistPendingNow()
    {
        _ = _session.SessionId;
        lock (_persistLock)
        {
            PersistPending();
        }
    }

    /// <summary>Moves captured events and snapshots to the disk queues. Callers hold _persistLock.</summary>
    void PersistPending()
    {
        try
        {
            // Peek first, so a failed write leaves the event in memory for the next attempt.
            while (_pendingEvents.TryPeek(out var json))
            {
                _events.Enqueue(json);
                _pendingEvents.TryDequeue(out _);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarningNetworkError(e, "event queue");
            while (_pendingEvents.Count > _options.MaxQueueSize && _pendingEvents.TryDequeue(out _))
            {
            }
        }

        List<string> ready;
        lock (_pendingSnapshots)
        {
            if (_pendingSnapshots.Count == 0)
            {
                return;
            }
            if (_configLoading) // read here, under this lock, so a load starting during the event writes is seen
            {
                return; // held until the config in flight is applied: it may drop them (sdk-specs session-replay-privacy)
            }
            var minimum = _remoteConfig?.MinimumDuration ?? TimeSpan.Zero;
            var current = _session.CurrentId; // not SessionId: rotating here would raise SessionChanged under these locks
            // The minimum is the span of the session's captured activity, as posthog-android's buffer measures it. Each
            // held session is checked, so one that rotated away before this flush still goes out if it qualified.
            var qualified = new HashSet<string>();
            if (_qualifiedSessionId is not null)
            {
                qualified.Add(_qualifiedSessionId);
            }
            foreach (var session in _pendingSnapshots.GroupBy(s => s.SessionId))
            {
                if (_heldSince.TryGetValue(session.Key, out var since)
                    && session.Max(s => s.Timestamp) - since >= minimum.TotalMilliseconds)
                {
                    qualified.Add(session.Key);
                }
            }
            if (current is not null && qualified.Contains(current))
            {
                _qualifiedSessionId = current;
            }
            bool Qualifies((string SessionId, long Timestamp, string Json, bool Keyframe) s) => minimum <= TimeSpan.Zero || qualified.Contains(s.SessionId);
            ready = _pendingSnapshots.Where(Qualifies).Select(s => s.Json).ToList();
            _pendingSnapshots.RemoveAll(Qualifies);
            // Snapshots of a session that ended before reaching the minimum duration are dropped.
            _pendingSnapshots.RemoveAll(s => s.SessionId != current);
            foreach (var ended in _heldSince.Keys.Where(k => k != current).ToList())
            {
                _heldSince.Remove(ended);
            }
        }
        try
        {
            foreach (var json in ready)
            {
                _snapshots.Enqueue(json);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarningNetworkError(e, "replay queue"); // snapshots are too large to keep piling up in memory
        }
    }

    void FlushHeatmaps(bool force = false)
    {
        var now = _time.GetUtcNow();
        List<KeyValuePair<(int Width, int Height), Dictionary<string, List<HeatmapPoint>>>> batches;
        lock (_heatmaps)
        {
            if (_heatmaps.Count == 0 || (!force && now - _lastHeatmapFlush < _options.HeatmapFlushInterval))
            {
                return;
            }
            batches = _heatmaps.ToList();
            _heatmaps.Clear();
            _lastHeatmapFlush = now;
        }
        foreach (var batch in batches)
        {
            Capture("$$heatmap", new Dictionary<string, object>
            {
                ["$heatmap_data"] = batch.Value,
                ["$viewport_width"] = batch.Key.Width,
                ["$viewport_height"] = batch.Key.Height,
            });
        }
    }

    async Task FlushCoreAsync(bool force, CancellationToken cancellationToken)
    {
        _ = _session.SessionId; // rotates an expired session, raising SessionChanged, before any lock is held
        await _flushLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_persistLock)
            {
                PersistPending();
            }
            _lastFlush = _time.GetUtcNow();
            _serverRetryAfter = null;
            var ok = await SendQueueAsync(_events, "batch", _options.MaxBatchSize, wrapInBatch: true, cancellationToken).ConfigureAwait(false)
                     && await SendQueueAsync(_snapshots, SnapshotEndpoint, _options.MaxSnapshotBatchSize, wrapInBatch: false, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                _retryDelay = TimeSpan.FromSeconds(5);
                _retryAfter = DateTimeOffset.MinValue;
            }
            else if (!force)
            {
#pragma warning disable CA5394 // Retry jitter is not security sensitive.
                _retryAfter = _time.GetUtcNow() + RetryWait(_retryDelay, _serverRetryAfter, _jitter.NextDouble());
#pragma warning restore CA5394
                _retryDelay = TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, MaxRetryDelay.Ticks));
            }
        }
        finally
        {
            _flushLock.Release();
        }
    }

    /// <summary>Sends a queue until it is empty. Returns false when a retryable failure stopped it.</summary>
    async Task<bool> SendQueueAsync(FileQueue queue, string path, int batchSize, bool wrapInBatch, CancellationToken cancellationToken)
    {
        var size = Math.Max(1, batchSize);
        while (true)
        {
            var batch = queue.Peek(size);
            if (batch.Count == 0)
            {
                return true;
            }
            if (!wrapInBatch)
            {
                // A torn or hand-edited file must not block the replay queue forever.
                var attributions = batch.Select(b => SnapshotAttribution(b.Json)).ToList();
                var corrupt = batch.Where((_, i) => attributions[i] is null).Select(b => b.Path).ToList();
                if (corrupt.Count > 0)
                {
                    _logger.LogWarningCorruptQueueItems(path, corrupt.Count);
                    queue.Remove(corrupt);
                    continue;
                }
                // Ingestion attributes a replay request to one session and distinct id, so never mix them.
                batch = batch.TakeWhile((_, i) => attributions[i] == attributions[0]).ToList();
            }

            var items = string.Join(",", batch.Select(b => b.Json));
            var body = wrapInBatch
                ? "{\"api_key\":" + JsonSerializer.Serialize(_projectToken)
                  + ",\"historical_migration\":false,\"sent_at\":\""
                  + _time.GetUtcNow().ToString("o", CultureInfo.InvariantCulture)
                  + "\",\"batch\":[" + items + "]}"
                : "[" + items + "]";

            int status;
            try
            {
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var response = await _http.PostAsync(Endpoint(_options.HostUrl, path), content, cancellationToken).ConfigureAwait(false);
                status = (int)response.StatusCode;
                _serverRetryAfter = ReadRetryAfter(response.Headers.RetryAfter, _time.GetUtcNow());
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                return false;
            }
#pragma warning disable CA1031 // Offline: keep the events for the next attempt.
            catch (Exception e)
#pragma warning restore CA1031
            {
                _logger.LogWarningNetworkError(e, path);
                return false;
            }

            if (status is >= 200 and < 300)
            {
                queue.Remove(batch.Select(b => b.Path));
            }
            else if (status == 413 && batch.Count > 1)
            {
                size = Math.Max(1, batch.Count / 2); // too large: retry in smaller batches; one event too large is dropped below
            }
            else if (status is >= 400 and < 500 and not 429 and not 408)
            {
                _logger.LogWarningRequestFailed(path, status);
                queue.Remove(batch.Select(b => b.Path)); // the server will never accept these
            }
            else
            {
                _logger.LogWarningRequestFailed(path, status);
                return false;
            }
        }
    }

    /// <summary>
    /// The wait before the next background retry: the backoff delay times a jitter factor in [0.75, 1.25], raised to
    /// the server's Retry-After, capped at <see cref="MaxRetryDelay"/> (sdk-specs retry-queue).
    /// </summary>
    internal static TimeSpan RetryWait(TimeSpan delay, TimeSpan? retryAfter, double random)
    {
        var wait = TimeSpan.FromTicks((long)(delay.Ticks * (0.75 + (random * 0.5))));
        if (retryAfter > wait)
        {
            wait = retryAfter.Value;
        }
        return wait > MaxRetryDelay ? MaxRetryDelay : wait;
    }

    internal static TimeSpan? ReadRetryAfter(System.Net.Http.Headers.RetryConditionHeaderValue? retryAfter, DateTimeOffset now)
    {
        TimeSpan? wait = retryAfter switch
        {
            { Delta: { } delta } => delta,
            { Date: { } date } => date - now,
            _ => null,
        };
        return wait < TimeSpan.Zero ? TimeSpan.Zero : wait;
    }

    /// <summary>The distinct id and session of a queued snapshot, or null when the file is not a snapshot event.</summary>
    static string? SnapshotAttribution(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            var distinctId = root.TryGetProperty("distinct_id", out var d) ? d.GetString() : null;
            var sessionId = root.TryGetProperty("properties", out var p) && p.TryGetProperty("$session_id", out var id) ? id.GetString() : null;
            return distinctId + "\n" + sessionId;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            return null;
        }
    }

    string Save(string key, string? value)
    {
        try
        {
            _storage.SetValue(key, value);
        }
#pragma warning disable CA1031 // A full disk must not crash the app; the value stays in memory.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogWarningNetworkError(e, "storage");
        }
        return value!;
    }

    string? Load(string key)
    {
        try
        {
            return _storage.GetValue(key);
        }
#pragma warning disable CA1031 // Custom storage can throw anything; start with fresh state for this key.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogWarningNetworkError(e, "storage");
            return null;
        }
    }

    Dictionary<string, object> LoadRegistered()
    {
        try
        {
            var json = Load(RegisteredKey);
            return (json is null ? null : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json))
                   ?.ToDictionary(p => p.Key, p => (object)p.Value)
                   ?? new Dictionary<string, object>();
        }
        catch (JsonException)
        {
            return new Dictionary<string, object>();
        }
    }

    string SerializeRegistered() => JsonSerializer.Serialize(_registered, JsonSerializerHelper.Options);

    RemoteConfig? TryParseRemoteConfig(string? json)
    {
        try
        {
            return json is null ? null : RemoteConfig.Parse(json);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or OverflowException)
        {
            _logger.LogWarningNetworkError(e, "saved remote config");
            return null;
        }
    }

    internal sealed record HeatmapPoint(
        [property: System.Text.Json.Serialization.JsonPropertyName("x")] int X,
        [property: System.Text.Json.Serialization.JsonPropertyName("y")] int Y,
        [property: System.Text.Json.Serialization.JsonPropertyName("target_fixed")] bool TargetFixed,
        [property: System.Text.Json.Serialization.JsonPropertyName("type")] string Type);
}

internal static partial class PostHogAppClientLoggerExtensions
{
    [LoggerMessage(EventId = 1400, Level = LogLevel.Warning, Message = "{Operation} ignored: {Reason}")]
    public static partial void LogWarningIgnored(this ILogger logger, string operation, string reason);

    [LoggerMessage(EventId = 1401, Level = LogLevel.Error, Message = "Capturing {EventName} failed")]
    public static partial void LogErrorCaptureFailed(this ILogger logger, Exception exception, string eventName);

    [LoggerMessage(EventId = 1404, Level = LogLevel.Error, Message = "BeforeSend threw {ExceptionType} for {EventName}; the event was dropped")]
    public static partial void LogErrorBeforeSendFailed(this ILogger logger, string eventName, string exceptionType);

    [LoggerMessage(EventId = 1402, Level = LogLevel.Warning, Message = "Request to {Path} failed with status {Status}")]
    public static partial void LogWarningRequestFailed(this ILogger logger, string path, int status);

    [LoggerMessage(EventId = 1403, Level = LogLevel.Warning, Message = "{Operation} failed; will retry")]
    public static partial void LogWarningNetworkError(this ILogger logger, Exception exception, string operation);

    [LoggerMessage(EventId = 1405, Level = LogLevel.Error, Message = "Register({Key}) ignored: the value does not serialize to JSON")]
    public static partial void LogErrorRegisterFailed(this ILogger logger, Exception exception, string key);

    [LoggerMessage(EventId = 1406, Level = LogLevel.Warning, Message = "Removed {Count} unreadable items from the {Path} queue")]
    public static partial void LogWarningCorruptQueueItems(this ILogger logger, string path, int count);

    [LoggerMessage(EventId = 1407, Level = LogLevel.Debug, Message = "Remote config turned on {Flag}, which the local setting has off; dropped {Count} held replay snapshots")]
    public static partial void LogDebugRemoteMaskOn(this ILogger logger, string flag, int count);

    [LoggerMessage(EventId = 1408, Level = LogLevel.Error, Message = "A {Event} handler threw")]
    public static partial void LogErrorHandlerFailed(this ILogger logger, Exception exception, string @event);
}
