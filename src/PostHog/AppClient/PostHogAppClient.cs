using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PostHog.Api;
using PostHog.Json;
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
    readonly ConcurrentQueue<string> _pendingEvents = new();
    readonly List<(string SessionId, string Json)> _pendingSnapshots = [];
    readonly Dictionary<(int Width, int Height), Dictionary<string, List<HeatmapPoint>>> _heatmaps = new();
#pragma warning disable CA2213 // The loop and in-flight flushes may still use these after Dispose; they hold no OS handles until waited on.
    readonly SemaphoreSlim _signal = new(0);
    readonly SemaphoreSlim _flushLock = new(1, 1);
    readonly CancellationTokenSource _stop = new();
#pragma warning restore CA2213
    readonly Task _loop;
    readonly Dictionary<string, object> _registered;

    string _anonymousId;
    string _distinctId;
    readonly string _deviceId;
    bool _identified;
    bool _optedOut;
    string? _currentScreen;
    RemoteConfig? _remoteConfig;
    string? _triggeredSessionId;
    string? _qualifiedSessionId; // the last session that reached the minimum duration; guarded by _pendingSnapshots
    DateTimeOffset _lastFlush;
    DateTimeOffset _lastHeatmapFlush;
    DateTimeOffset _retryAfter;
    TimeSpan _retryDelay = TimeSpan.FromSeconds(5);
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

        var directory = options.StorageDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "PostHog",
            _projectToken);
        _storage = options.Storage ?? new FilePostHogStorage(directory);
        _events = new FileQueue(Path.Combine(directory, "queue"), options.MaxQueueSize);
        _snapshots = new FileQueue(Path.Combine(directory, "replay-queue"), options.MaxSnapshotQueueSize);

        var now = _time.GetUtcNow();
        _anonymousId = _storage.GetValue(AnonymousIdKey) ?? Save(AnonymousIdKey, UuidV7.New(now));
        _distinctId = _storage.GetValue(DistinctIdKey) ?? Save(DistinctIdKey, _anonymousId);
        _deviceId = _storage.GetValue(DeviceIdKey) ?? Save(DeviceIdKey, _anonymousId);
        _identified = _storage.GetValue(IdentifiedKey) == "true";
        _optedOut = _storage.GetValue(OptedOutKey) == "true";
        _registered = LoadRegistered();
        _remoteConfig = TryParseRemoteConfig(_storage.GetValue(RemoteConfigKey));
        _triggeredSessionId = _storage.GetValue(ReplayTriggerKey);

        _session = new SessionManager(_time);
        _session.SessionChanged += id => SessionChanged?.Invoke(this, EventArgs.Empty);
        _session.Touch();

        _http = httpMessageHandler is null ? new HttpClient() : new HttpClient(httpMessageHandler, disposeHandler: false);
        _http.Timeout = TimeSpan.FromSeconds(30);
        _lastFlush = _lastHeatmapFlush = now;

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;
        _loop = Task.Run(RunAsync);
    }

    /// <summary>Raised after the session id changes: rotation after inactivity or 24 hours, or <see cref="Reset"/>.</summary>
    public event EventHandler? SessionChanged;

    /// <summary>Raised after <see cref="ReloadRemoteConfigAsync"/> loads a new remote config.</summary>
    public event EventHandler? RemoteConfigLoaded;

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
    /// person properties as <c>$set</c>. When already identified as <paramref name="distinctId"/>, only sends
    /// <c>$set</c> if there are person properties, as posthog-js does.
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

        string? anonymousId = null;
        lock (_sync)
        {
            if (!_identified || _distinctId != distinctId)
            {
                anonymousId = _anonymousId;
                _distinctId = distinctId;
                _identified = true;
            }
        }
        if (anonymousId is null)
        {
            if (personProperties is { Count: > 0 })
            {
                Capture("$set", new Dictionary<string, object> { ["$set"] = personProperties });
            }
            return;
        }
        Save(DistinctIdKey, distinctId);
        Save(IdentifiedKey, "true");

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
        lock (_sync)
        {
            _anonymousId = UuidV7.New(_time.GetUtcNow());
            _distinctId = _anonymousId;
            _identified = false;
            _registered.Clear();
        }
        Save(AnonymousIdKey, _anonymousId);
        Save(DistinctIdKey, _anonymousId);
        Save(IdentifiedKey, null);
        Save(RegisteredKey, null);
        _session.End();
        _session.Touch();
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
            _registered[key] = value;
            json = SerializeRegistered();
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
        if (config is null)
        {
            return SessionReplayDecision.AwaitingRemoteConfig;
        }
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
        var sessionId = SessionId;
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
            _remoteConfig = RemoteConfig.Parse(json);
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
    public bool CaptureSnapshot(IReadOnlyList<RREvent> events, string sessionId)
    {
        try
        {
            if (events is null || events.Count == 0 || string.IsNullOrEmpty(sessionId) || IsOptedOut || _disposed != 0)
            {
                return false;
            }
            if (sessionId != _session.SessionId)
            {
                return false; // recorded before a Reset or rotation: it would pair the old session with the new user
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
                DistinctId,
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
            lock (_pendingSnapshots)
            {
                _pendingSnapshots.Add((sessionId, json));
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
        if (url is null || string.IsNullOrEmpty(type) || IsOptedOut)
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
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        BoundedFlush();
        _stop.Cancel();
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
            using var timeout = new CancellationTokenSource(_options.ShutdownFlushTimeout);
            FlushHeatmaps(force: true);
            // Runs on the calling thread: FlushCoreAsync never resumes on a UI synchronization context, and a starved
            // thread pool at exit must not eat the whole timeout.
            FlushCoreAsync(force: true, timeout.Token).Wait(_options.ShutdownFlushTimeout);
        }
#pragma warning disable CA1031 // Shutdown must not throw.
        catch (Exception e)
#pragma warning restore CA1031
        {
            _logger.LogWarningNetworkError(e, "shutdown flush");
        }
    }

    void SetOptOut(bool optedOut)
    {
        lock (_sync)
        {
            _optedOut = optedOut;
        }
        Save(OptedOutKey, optedOut ? "true" : null);
        if (!optedOut)
        {
            // Replay after consent goes into a new session, never the one from before the opt-out (sdk-specs opt-in).
            _session.End();
            _session.Touch();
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
        // Apps want GeoIP, unlike servers; CapturedEvent turns it off by default.
        capturedEvent.Properties.Remove(PostHogProperties.GeoIpDisable);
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
                // Under the flush lock, so a concurrent FlushAsync or shutdown never misses events moving to disk.
                await _flushLock.WaitAsync(_stop.Token).ConfigureAwait(false);
                try
                {
                    PersistPending();
                }
                finally
                {
                    _flushLock.Release();
                }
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

    void PersistPending()
    {
        while (_pendingEvents.TryDequeue(out var json))
        {
            _events.Enqueue(json);
        }

        List<string> ready;
        lock (_pendingSnapshots)
        {
            if (_pendingSnapshots.Count == 0)
            {
                return;
            }
            var minimum = _remoteConfig?.MinimumDuration ?? TimeSpan.Zero;
            var current = _session.SessionId;
            if (current is not null && _time.GetUtcNow() - _session.StartedAt >= minimum)
            {
                _qualifiedSessionId = current;
            }
            bool Qualifies((string SessionId, string Json) s) => minimum <= TimeSpan.Zero || s.SessionId == _qualifiedSessionId;
            ready = _pendingSnapshots.Where(Qualifies).Select(s => s.Json).ToList();
            _pendingSnapshots.RemoveAll(Qualifies);
            // Snapshots of a session that ended before reaching the minimum duration are dropped.
            _pendingSnapshots.RemoveAll(s => s.SessionId != current);
        }
        foreach (var json in ready)
        {
            _snapshots.Enqueue(json);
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
        await _flushLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            PersistPending();
            _lastFlush = _time.GetUtcNow();
            var ok = await SendQueueAsync(_events, "batch", _options.MaxBatchSize, wrapInBatch: true, cancellationToken).ConfigureAwait(false)
                     && await SendQueueAsync(_snapshots, SnapshotEndpoint, _options.MaxSnapshotBatchSize, wrapInBatch: false, cancellationToken).ConfigureAwait(false);
            if (ok)
            {
                _retryDelay = TimeSpan.FromSeconds(5);
                _retryAfter = DateTimeOffset.MinValue;
            }
            else if (!force)
            {
                _retryAfter = _time.GetUtcNow() + _retryDelay;
                _retryDelay = TimeSpan.FromTicks(Math.Min(_retryDelay.Ticks * 2, TimeSpan.FromMinutes(5).Ticks));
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
                // Ingestion attributes a replay request to one session and distinct id, so never mix them.
                var attribution = SnapshotAttribution(batch[0].Json);
                batch = batch.TakeWhile(b => SnapshotAttribution(b.Json) == attribution).ToList();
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
            else if (status == 413 && size > 1)
            {
                size = Math.Max(1, size / 2); // too large: retry in smaller batches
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

    static string SnapshotAttribution(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var distinctId = root.TryGetProperty("distinct_id", out var d) ? d.GetString() : null;
        var sessionId = root.TryGetProperty("properties", out var p) && p.TryGetProperty("$session_id", out var id) ? id.GetString() : null;
        return distinctId + "\n" + sessionId;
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

    Dictionary<string, object> LoadRegistered()
    {
        try
        {
            var json = _storage.GetValue(RegisteredKey);
            return json is null
                ? new Dictionary<string, object>()
                : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!
                    .ToDictionary(p => p.Key, p => (object)p.Value);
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
        catch (JsonException e)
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
}
