using PostHog.Api;

namespace PostHog.Maui;

/// <summary>Options for <see cref="MauiAppBuilderExtensions.UsePostHog"/>.</summary>
public sealed class PostHogMauiOptions
{
    /// <summary>The project token (<c>phc_...</c>). Required.</summary>
    public string? ProjectToken { get; set; }

    /// <summary>The PostHog ingestion host. Defaults to <c>https://us.i.posthog.com</c>.</summary>
    public Uri HostUrl { get; set; } = new("https://us.i.posthog.com");

    /// <summary>Called for every event except <c>$snapshot</c>. Return <c>null</c> to drop the event.</summary>
    public Func<CapturedEvent, CapturedEvent?>? BeforeSend { get; set; }

    /// <summary>
    /// Feature flags are never evaluated. This version does not evaluate flags at all, so this only documents intent;
    /// remote config for session replay still loads. Replay linked to a flag stays off.
    /// </summary>
    public bool DisableFeatureFlags { get; set; } = true;

    /// <summary>Capture <c>Application Opened</c>, <c>Application Backgrounded</c>, <c>Application Installed</c> and <c>Application Updated</c>.</summary>
    public bool CaptureApplicationLifecycleEvents { get; set; } = true;

    /// <summary>Capture <c>$screen</c> when a page or an element with <see cref="PostHogScreen.NameProperty"/> appears.</summary>
    public bool CaptureScreenViews { get; set; } = true;

    /// <summary>
    /// Names the screen an element belongs to. Return <c>null</c> to use the default: the nearest ancestor with
    /// <see cref="PostHogScreen.NameProperty"/>, else the nearest page's type name.
    /// </summary>
    public Func<Element, string?>? ScreenNameResolver { get; set; }

    /// <summary>Return <c>true</c> to mask an element (and its children) in session replay.</summary>
    public Func<Element, bool>? MaskResolver { get; set; }

    /// <summary>Session replay options.</summary>
    public PostHogSessionReplayOptions SessionReplay { get; } = new();

    /// <summary>Autocapture options.</summary>
    public PostHogAutocaptureOptions Autocapture { get; } = new();

    /// <summary>Heatmap options.</summary>
    public PostHogHeatmapOptions Heatmaps { get; } = new();

    /// <summary>Where the SDK saves state and queued events. Defaults to <c>FileSystem.AppDataDirectory/posthog</c>.</summary>
    public string? StorageDirectory { get; set; }
}

/// <summary>Session replay options. Replay also needs the project to enable it in remote config.</summary>
public sealed class PostHogSessionReplayOptions
{
    /// <summary>Record screenshots of the app's windows. Defaults to <c>false</c>.</summary>
    public bool Enabled { get; set; }

    /// <summary>Mask every text input (<see cref="InputView"/>). Password entries are always masked.</summary>
    public bool MaskAllTextInputs { get; set; } = true;

    /// <summary>Mask every <see cref="Image"/> and <see cref="ImageButton"/>.</summary>
    public bool MaskAllImages { get; set; } = true;

    /// <summary>The least time between screenshots. Defaults to 1 second.</summary>
    public TimeSpan ThrottleDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>JPEG quality, 1 to 100. Defaults to 30.</summary>
    public int ScreenshotQuality { get; set; } = 30;

    /// <summary>Record pointer down and up as touches. Touches inside masked areas are not recorded.</summary>
    public bool CaptureTouches { get; set; } = true;
}

/// <summary>Autocapture options.</summary>
public sealed class PostHogAutocaptureOptions
{
    /// <summary>Capture <c>$autocapture</c> for taps and clicks on interactive elements.</summary>
    public bool Enabled { get; set; }

    /// <summary>Include element text in <c>$elements_chain</c> and <c>$el_text</c>. Off by default.</summary>
    public bool CaptureElementText { get; set; }

    /// <summary>Capture <c>$rageclick</c>: 3 clicks within 1 second inside 30 pixels, as posthog-js does.</summary>
    public bool RageClicks { get; set; } = true;
}

/// <summary>Heatmap options.</summary>
public sealed class PostHogHeatmapOptions
{
    /// <summary>Capture click, rage click and mouse-rest points as <c>$$heatmap</c> events.</summary>
    public bool Enabled { get; set; }

    /// <summary>The heatmap URL is this prefix plus the screen name.</summary>
    public Uri UrlPrefix { get; set; } = new("https://app.local/");
}
