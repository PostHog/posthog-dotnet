using Microsoft.Extensions.Logging;
using PostHog.Maui.Internal;

namespace PostHog.Maui;

/// <summary>The MAUI client: a <see cref="PostHogAppClient"/> plus lifecycle, screens, autocapture, heatmaps and replay.</summary>
internal sealed class PostHogMauiClient : IPostHogMauiClient, IDisposable
{
    const string AppVersionKey = "app_version";
    const string AppBuildKey = "app_build";

    readonly object _sync = new();
    readonly RageClickDetector _rageClicks = new();
    readonly FilePostHogStorage _storage;
    bool _replayEnabled;
    bool _started;
    bool _inBackground;
    bool _appHooked;
    string? _lastScreen;

    public PostHogMauiClient(PostHogMauiOptions options, ILoggerFactory? loggerFactory)
        : this(options, appOptions => new PostHogAppClient(appOptions, loggerFactory))
    {
    }

    internal PostHogMauiClient(PostHogMauiOptions options, Func<PostHogAppOptions, PostHogAppClient> createAppClient)
    {
        Options = options ?? throw new ArgumentNullException(nameof(options));
        var directory = options.StorageDirectory ?? Path.Combine(FileSystem.AppDataDirectory, "posthog");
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
        _replayEnabled = options.SessionReplay.Enabled;
        Platform = new PlatformIntegration(this);
    }

    /// <summary>The started client, for attached properties and lifecycle callbacks.</summary>
    internal static PostHogMauiClient? Current { get; private set; }

    internal PostHogMauiOptions Options { get; }

    internal PostHogAppClient App { get; }

    internal PlatformIntegration Platform { get; }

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
        lock (_sync)
        {
            _lastScreen = screenName;
        }
        App.Screen(screenName, properties);
    }

    public void OptOut() => App.OptOut();

    public void OptIn() => App.OptIn();

    public void StartSessionReplay()
    {
        _replayEnabled = true;
        if (App.GetSessionReplayDecision() == SessionReplayDecision.AwaitingRemoteConfig)
        {
            _ = App.ReloadRemoteConfigAsync();
        }
        Platform.StartReplay();
    }

    public void StopSessionReplay()
    {
        _replayEnabled = false;
        Platform.StopReplay();
    }

    public Task FlushAsync() => App.FlushAsync();

    public void Dispose()
    {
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
        if (Options.SessionReplay.Enabled)
        {
            _ = App.ReloadRemoteConfigAsync();
            Platform.StartReplay();
        }
        EnsureAppHooks();
    }

    /// <summary>Subscribes to the MAUI application once it exists (it doesn't yet while the app is built).</summary>
    internal void EnsureAppHooks()
    {
        if (_appHooked || Application.Current is not { } application)
        {
            return;
        }
        _appHooked = true;
        application.PageAppearing += (_, page) =>
        {
            if (Options.CaptureScreenViews)
            {
                ScreenIfChanged(ScreenNames.Resolve(page, Options.ScreenNameResolver));
            }
        };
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
        var captureText = Options.Autocapture.CaptureElementText
                          && !MaskRules.IsMaskedOrInsideMasked(hit, Options, MaskAllText, MaskAllImages);
        var properties = new Dictionary<string, object>
        {
            ["$event_type"] = touch ? "touch" : "click",
            ["$ce_version"] = 1,
            ["$elements_chain"] = ElementsChain.Build(hit, captureText),
        };
        if (captureText && ElementsChain.GetText(hit) is { Length: > 0 } text)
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
        if (captureText && target.Chain.Count > 0 && target.Chain[0].Text?.Trim() is { Length: > 0 } text)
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

    void CaptureOpened(bool fromBackground)
    {
        var properties = VersionProperties();
        properties["from_background"] = fromBackground;
        App.Capture("Application Opened", properties);
    }

    void CaptureInstallOrUpdate()
    {
        var previousVersion = _storage.GetValue(AppVersionKey);
        var previousBuild = _storage.GetValue(AppBuildKey);
        var properties = VersionProperties();
        var version = properties.TryGetValue("version", out var v) ? (string)v : null;
        var build = properties.TryGetValue("build", out var b) ? (string)b : null;
        if (previousVersion is null && previousBuild is null)
        {
            App.Capture("Application Installed", properties);
        }
        else if (previousVersion != version || previousBuild != build)
        {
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

    static Dictionary<string, object> VersionProperties()
    {
        var properties = new Dictionary<string, object>();
        try
        {
            properties["version"] = AppInfo.Current.VersionString;
            properties["build"] = AppInfo.Current.BuildString;
        }
#pragma warning disable CA1031 // AppInfo isn't implemented off-platform.
        catch (Exception)
#pragma warning restore CA1031
        {
        }
        return properties;
    }
}
