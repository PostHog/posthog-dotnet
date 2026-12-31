using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using PostHog.Maui.Internal;

namespace PostHog.Maui;

/// <summary>The MAUI client: a <see cref="PostHogAppClient"/> plus lifecycle, screens, autocapture, heatmaps and replay.</summary>
internal sealed partial class PostHogMauiClient : IPostHogMauiClient, IDisposable
{
    const string AppVersionKey = "app_version";
    const string AppBuildKey = "app_build";

    readonly object _sync = new();
    readonly RageClickDetector _rageClicks = new();
    readonly FilePostHogStorage _storage;
    readonly ILogger _logger;
    volatile bool _replayEnabled;
    bool _started;
    bool _inBackground;
    bool _disposed;
    Application? _hookedApplication;
    string? _lastScreen;

    public PostHogMauiClient(PostHogMauiOptions options, ILoggerFactory? loggerFactory)
        : this(options, appOptions => new PostHogAppClient(appOptions, loggerFactory), loggerFactory)
    {
    }

    internal PostHogMauiClient(PostHogMauiOptions options, Func<PostHogAppOptions, PostHogAppClient> createAppClient, ILoggerFactory? loggerFactory = null)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        _logger = (loggerFactory ?? NullLoggerFactory.Instance).CreateLogger<PostHogMauiClient>();
        var directory = options.StorageDirectory ?? DefaultStorageDirectory(FileSystem.AppDataDirectory, options.ProjectToken);
        _storage = new FilePostHogStorage(directory);
        var appOptions = new PostHogAppOptions
        {
            ProjectToken = options.ProjectToken,
            HostUrl = options.HostUrl,
            StorageDirectory = directory,
            Storage = _storage,
            BeforeSend = options.BeforeSend,
            SuperProperties = AppContextProperties.Collect(),
            LibraryName = "posthog-maui",
            LibraryVersion = Versioning.VersionConstants.Version,
        };
        App = createAppClient(appOptions);
        App.LocalMasking = () => (options.SessionReplay.MaskAllTextInputs, options.SessionReplay.MaskAllImages);
        _replayEnabled = options.SessionReplay.Enabled;
        Platform = new PlatformIntegration(this);
    }

    /// <summary>The started client, for attached properties and lifecycle callbacks.</summary>
    internal static PostHogMauiClient? Current { get; private set; }

    internal PostHogMauiOptions Options { get; }

    internal PostHogAppClient App { get; }

    internal PlatformIntegration Platform { get; }

    /// <summary>The app's version and build, or nulls when the platform can't tell. Tests replace it.</summary>
    internal Func<(string? Version, string? Build)> AppVersion { get; set; } = ReadAppVersion;

    /// <summary>Whether replay should record now: turned on locally and allowed by remote config and sampling.</summary>
    /// <summary>The server can make masking stricter, never looser (sdk-specs session-replay-privacy).</summary>
    internal bool MaskAllText => Options.SessionReplay.MaskAllTextInputs || App.RemoteMaskAllText;

    internal bool MaskAllImages => Options.SessionReplay.MaskAllImages || App.RemoteMaskAllImages;

    internal bool ShouldRecord => _replayEnabled && App.GetSessionReplayDecision() == SessionReplayDecision.Permitted;

    internal string? CurrentScreen
    {
        get
        {
            lock (_sync)
            {
                return _lastScreen;
            }
        }
    }

    public string DistinctId => App.DistinctId;

    public string? SessionId => App.SessionId;

    public bool IsOptedOut => App.IsOptedOut;

    public bool IsSessionReplayActive => Platform.IsReplayRunning && ShouldRecord;

    public void Identify(string distinctId, IReadOnlyDictionary<string, object>? personProperties = null) =>
        App.Identify(distinctId, personProperties);

    public void Reset() => App.Reset();

    public void Register(string key, object value) => App.Register(key, value);

    public void Unregister(string key) => App.Unregister(key);

    public void Capture(string eventName, IReadOnlyDictionary<string, object>? properties = null) =>
        App.Capture(eventName, properties);

    public void Screen(string screenName, IReadOnlyDictionary<string, object>? properties = null)
    {
        if (!string.IsNullOrEmpty(screenName)) // App.Screen ignores empty names, so they aren't the current screen
        {
            lock (_sync)
            {
                _lastScreen = screenName;
            }
        }
        App.Screen(screenName, properties);
    }

    public void OptOut() => App.OptOut();

    public void OptIn()
    {
        RefreshRemoteConfig(); // before capture is back on, so frames are held until the live config is applied
        App.OptIn();
    }

    public void StartSessionReplay()
    {
        if (IsOptedOut)
        {
            return; // sdk-specs opt-in: a start or stop call made while opted out doesn't change the decision
        }
        RefreshRemoteConfig(); // before replay is on, so its frames are held until the live config is applied
        _replayEnabled = true;
        Platform.StartReplay();
    }

    public void StopSessionReplay()
    {
        if (IsOptedOut)
        {
            return;
        }
        _replayEnabled = false;
        Platform.StopReplay();
    }

    public Task FlushAsync() => App.FlushAsync();

    public void Dispose()
    {
        Application? application;
        lock (_sync)
        {
            if (_disposed)
            {
                return; // UsePostHog registers the client twice, so the container disposes it twice
            }
            _disposed = true;
            application = _hookedApplication;
            _hookedApplication = null;
        }
        if (application is not null)
        {
            application.PageAppearing -= OnPageAppearing;
        }
        Platform.Dispose();
        App.Dispose();
        if (Current == this)
        {
            Current = null;
        }
    }

    internal void Start()
    {
        lock (_sync)
        {
            if (_started)
            {
                return;
            }
            _started = true;
        }
        Current = this;
        if (Options.CaptureApplicationLifecycleEvents)
        {
            CaptureInstallOrUpdate();
            CaptureOpened(fromBackground: false);
        }
        if (!IsOptedOut)
        {
            RefreshRemoteConfig(); // nothing is fetched while opted out; OptIn loads it
        }
        if (Options.SessionReplay.Enabled)
        {
            Platform.StartReplay();
        }
        EnsureAppHooks();
    }

    /// <summary>
    /// Loads the live remote config once per process, as posthog-android and posthog-ios do at startup, so the cached
    /// one never decides for good. A failed load leaves the flag unset, so the next start or opt-in tries again.
    /// Callers run it before capture or replay turns on: the load holds snapshots from the moment it starts.
    /// </summary>
    void RefreshRemoteConfig()
    {
        if (!App.HasLiveRemoteConfig)
        {
            _ = App.ReloadRemoteConfigAsync();
        }
    }

    /// <summary>
    /// The default storage directory: one per project, so switching tokens never mixes identities or queued events.
    /// The token is reduced to ASCII letters, digits, <c>_</c> and <c>-</c> to make a safe directory name.
    /// </summary>
    internal static string DefaultStorageDirectory(string appDataDirectory, string? projectToken) =>
        Path.Combine(
            appDataDirectory,
            "posthog",
            string.Concat((projectToken ?? "").Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_')));

    /// <summary>
    /// Subscribes to the MAUI application once it exists (it doesn't yet while the app is built). Called on start,
    /// every foreground and by the platform hooks.
    /// </summary>
    internal void EnsureAppHooks()
    {
        Application? application;
        lock (_sync)
        {
            if (_disposed || _hookedApplication is not null || Application.Current is not { } current)
            {
                return;
            }
            application = _hookedApplication = current;
        }
        application.PageAppearing += OnPageAppearing;
    }

    void OnPageAppearing(object? sender, Page page)
    {
        // Containers appear around the page they show, which raises its own PageAppearing.
        if (Options.CaptureScreenViews && page is not (Shell or NavigationPage or TabbedPage or FlyoutPage))
        {
            ScreenIfChanged(ScreenNames.Resolve(page, Options.ScreenNameResolver));
        }
    }

    internal void OnScreenElementVisible(Element element, string name)
    {
        if (Options.CaptureScreenViews)
        {
            ScreenIfChanged(ScreenNames.Resolve(element, Options.ScreenNameResolver) ?? name);
        }
    }

    internal void OnForeground()
    {
        EnsureAppHooks(); // on iOS and Mac Catalyst the first activation is the first time the application exists
        lock (_sync)
        {
            if (!_inBackground)
            {
                return;
            }
            _inBackground = false;
        }
        if (Options.CaptureApplicationLifecycleEvents)
        {
            CaptureOpened(fromBackground: true);
        }
    }

    internal void OnBackground()
    {
        lock (_sync)
        {
            if (_inBackground)
            {
                return;
            }
            _inBackground = true;
        }
        if (Options.CaptureApplicationLifecycleEvents)
        {
            App.Capture("Application Backgrounded");
        }
        _ = App.FlushAsync();
    }

    /// <summary>
    /// A click or tap at (<paramref name="x"/>, <paramref name="y"/>) in a window's client area, in DIPs. Records
    /// heatmap points, <c>$autocapture</c> for interactive elements, and <c>$rageclick</c>.
    /// </summary>
    /// <param name="touch">Whether it came from touch input, sent as <c>$event_type</c> <c>touch</c> instead of <c>click</c>.</param>
    internal void OnClick(Element? hit, double x, double y, double viewportWidth, double viewportHeight, long timestampMs, bool touch = false) =>
        Click(
            x,
            y,
            viewportWidth,
            viewportHeight,
            timestampMs,
            ScreenNames.Resolve(hit, Options.ScreenNameResolver),
            hit is not null && ElementsChain.IsInteractive(hit),
            hit is null ? null : () => ClickProperties(hit, touch));

    /// <summary>A click on a native view outside the MAUI tree (a dialog or popup), or on nothing when null.</summary>
    internal void OnNativeClick(NativeTarget? target, double x, double y, double viewportWidth, double viewportHeight, long timestampMs, bool touch = false) =>
        Click(
            x,
            y,
            viewportWidth,
            viewportHeight,
            timestampMs,
            null,
            target?.Interactive == true,
            target is null ? null : () => NativeClickProperties(target, touch));

    void Click(double x, double y, double viewportWidth, double viewportHeight, long timestampMs, string? screen, bool interactive, Func<Dictionary<string, object>>? properties)
    {
        var autocapture = Options.Autocapture;
        var detectRage = Options.Heatmaps.Enabled || (autocapture.Enabled && autocapture.RageClicks);
        bool isRage;
        lock (_rageClicks)
        {
            isRage = detectRage && _rageClicks.IsRageClick(x, y, timestampMs);
        }

        if (Options.Heatmaps.Enabled)
        {
            var url = ScreenNames.HeatmapUrl(Options.Heatmaps.UrlPrefix, screen ?? CurrentScreen);
            App.CaptureHeatmap(url, x, y, "click", viewportWidth, viewportHeight);
            if (isRage)
            {
                App.CaptureHeatmap(url, x, y, "rageclick", viewportWidth, viewportHeight);
            }
        }

        if (!autocapture.Enabled || properties is null)
        {
            return;
        }
        if (interactive)
        {
            App.Capture("$autocapture", properties());
        }
        if (isRage && autocapture.RageClicks)
        {
            App.Capture("$rageclick", properties());
        }
    }

    /// <summary>The mouse rested for 500 ms, as posthog-js records <c>mousemove</c> heatmap points.</summary>
    internal void OnMouseRest(double x, double y, double viewportWidth, double viewportHeight)
    {
        if (Options.Heatmaps.Enabled)
        {
            App.CaptureHeatmap(ScreenNames.HeatmapUrl(Options.Heatmaps.UrlPrefix, CurrentScreen), x, y, "mousemove", viewportWidth, viewportHeight);
        }
    }

    Dictionary<string, object> ClickProperties(Element hit, bool touch)
    {
        var captureText = Options.Autocapture.CaptureElementText && !MaskRules.IsTextMaskedOrInsideMasked(hit, Options);
        var properties = new Dictionary<string, object>
        {
            ["$event_type"] = touch ? "touch" : "click",
            ["$ce_version"] = 1,
            ["$elements_chain"] = ElementsChain.Build(hit, captureText),
        };
        if (captureText && ElementsChain.ElementText(ElementsChain.GetText(hit)) is { } text)
        {
            properties["$el_text"] = text;
        }
        return properties;
    }

    Dictionary<string, object> NativeClickProperties(NativeTarget target, bool touch)
    {
        var captureText = Options.Autocapture.CaptureElementText && !target.Masked;
        var properties = new Dictionary<string, object>
        {
            ["$event_type"] = touch ? "touch" : "click",
            ["$ce_version"] = 1,
            ["$elements_chain"] = ElementsChain.Build(target.Chain, captureText),
        };
        if (captureText && target.Chain.Count > 0 && ElementsChain.ElementText(target.Chain[0].Text) is { } text)
        {
            properties["$el_text"] = text;
        }
        return properties;
    }

    void ScreenIfChanged(string? name)
    {
        if (name is null)
        {
            return;
        }
        lock (_sync)
        {
            if (name == _lastScreen)
            {
                return;
            }
            _lastScreen = name;
        }
        App.Screen(name);
    }

    void CaptureOpened(bool fromBackground) =>
        App.Capture("Application Opened", new Dictionary<string, object> { ["from_background"] = fromBackground });

    /// <summary>
    /// Application Installed or Updated. The current version rides every event as <c>$app_version</c> and
    /// <c>$app_build</c>, so these carry only the previous ones (sdk-specs application-lifecycle).
    /// </summary>
    void CaptureInstallOrUpdate()
    {
        if (App.IsOptedOut)
        {
            return; // nothing is remembered, so Application Installed still fires on a launch after opting in
        }
        var (version, build) = AppVersion();
        if (version is null && build is null)
        {
            return; // the platform can't tell, so every launch would look like an install
        }
        try
        {
            var previousVersion = _storage.GetValue(AppVersionKey);
            var previousBuild = _storage.GetValue(AppBuildKey);
            if (previousVersion is null && previousBuild is null)
            {
                App.Capture("Application Installed");
            }
            else if (previousVersion != version || previousBuild != build)
            {
                var properties = new Dictionary<string, object>();
                if (previousVersion is not null)
                {
                    properties["previous_version"] = previousVersion;
                }
                if (previousBuild is not null)
                {
                    properties["previous_build"] = previousBuild;
                }
                App.Capture("Application Updated", properties);
            }
            _storage.SetValue(AppVersionKey, version);
            _storage.SetValue(AppBuildKey, build);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            LogInstallTrackingFailed(_logger, e);
        }
    }

    static (string? Version, string? Build) ReadAppVersion()
    {
        try
        {
            return (AppInfo.Current.VersionString, AppInfo.Current.BuildString);
        }
#pragma warning disable CA1031 // AppInfo isn't implemented off-platform.
        catch (Exception)
#pragma warning restore CA1031
        {
            return (null, null);
        }
    }

    [LoggerMessage(EventId = 1500, Level = LogLevel.Warning, Message = "Saving the app version for install and update tracking failed")]
    static partial void LogInstallTrackingFailed(ILogger logger, Exception exception);
}
