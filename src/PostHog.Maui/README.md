# PostHog.Maui

Product analytics and session replay for .NET MAUI apps, built on the `PostHogAppClient` client mode in the `PostHog` package.

> Alpha. Windows (WinUI 3) and Android (API 26+ for replay) have been tested, Android on an emulator only. iOS and Mac Catalyst build, but their replay and autocapture hooks are not written yet: on those platforms only events, identity, sessions and lifecycle events work.

## Setup

```csharp
builder
    .UseMauiApp<App>()
    .UsePostHog(o =>
    {
        o.ProjectToken = "phc_...";
        o.HostUrl = new Uri("https://us.i.posthog.com");
        o.CaptureApplicationLifecycleEvents = true;
        o.CaptureScreenViews = true;
        o.SessionReplay.Enabled = true;
        o.Autocapture.Enabled = true;
        o.Heatmaps.Enabled = true;
    });
```

Then inject `IPostHogMauiClient`:

```csharp
public MainPage(IPostHogMauiClient posthog)
{
    posthog.Identify("user-42", new Dictionary<string, object> { ["plan"] = "pro" });
    posthog.Capture("report_opened");
}
```

## What it captures

| Feature | Option | Default |
|---|---|---|
| `Application Installed`, `Updated`, `Opened`, `Backgrounded` | `CaptureApplicationLifecycleEvents` | on |
| `$screen` when a page appears or an element with `PostHogScreen.Name` becomes visible | `CaptureScreenViews` | on |
| `$autocapture` taps on interactive controls, with `$elements_chain` | `Autocapture.Enabled` | off |
| `$rageclick` (3 clicks within 1 s, under 30 px apart) | `Autocapture.RageClicks` | on |
| `$$heatmap` click, rage click and mouse-rest points | `Heatmaps.Enabled` | off |
| Session replay (screenshots, like the Android SDK) | `SessionReplay.Enabled` | off |

Replay also needs session replay turned on for the project in PostHog. It follows the project's sampling rate, minimum duration and quota.

## Privacy

Replay masks before anything leaves the device. Masked areas are painted black in the captured frame, and touches inside them are dropped.

- Password entries are always masked.
- `SessionReplay.MaskAllTextInputs` (default on) masks all text: every `Label`, `Button`, `Entry`, `Editor` and other control that shows text. Web views are masked when either mask-all option is on.
- `SessionReplay.MaskAllImages` (default on) masks every `Image` and `ImageButton`.
- `PostHogMask.IsMasked="True"` masks an element and everything inside it. `False` exempts it from the two mask-all options.
- `MaskResolver` lets code decide per element. If it throws, the element is masked.
- The project's remote `maskAllText` and `maskAllImages` replay settings turn the mask-all options on even when the app turns them off. When that happens mid-session, frames recorded under the looser setting are dropped, never uploaded.
- Dialogs and popups (alerts, prompts, picker lists, menus) are native views outside the MAUI tree, so `PostHogMask` and `MaskResolver` can't reach them. In them, password fields are always masked, text and images follow the two mask-all options, and web views are masked with either.
- On Android, windows with `FLAG_SECURE` are recorded as solid black, and touches on them are ignored.
- Autocapture never sends what was typed into an input. A button's label is still sent as `$el_text` when `CaptureElementText` is on, even with mask-all-text.

```xml
<Entry posthog:PostHogMask.IsMasked="True" />
<ContentView posthog:PostHogScreen.Name="Checkout" />
```

with `xmlns:posthog="clr-namespace:PostHog.Maui;assembly=PostHog.Maui"`. To rename a page's own `$screen`, set `PostHogScreen.Name` on the `Page`; on a child element it sends a second `$screen` when that element appears.

`BeforeSend` sees every event except `$snapshot` and can change it or return `null` to drop it. `OptOut()` stops all capture and replay, and the choice is saved across restarts.

## Android notes

- Taps come from a `Window.Callback` wrapper on the MAUI activity, so controls that consume touches are still seen.
- Replay grabs the activity window with `PixelCopy` (API 26+), which includes the Android WebView. The GPU scales it straight to device-independent size.
- On the emulator, a static screen costs about 2–3.5% of one core at the default 1 s throttle.
- Dialogs and popup menus are separate windows. They are captured and hooked for taps too. The SDK finds them through Android's window manager by reflection, as posthog-android does. They are composited onto the activity's frame: dialogs are copied with `PixelCopy`, popups drawn in software (where a `TextureView` comes out blank).

## Windows notes

- Frames are captured with `PrintWindow(PW_RENDERFULLCONTENT)` on a low-priority background thread. This includes WebView2 content.
- Unchanged frames are skipped by hash. Changed frames are encoded as JPEG at device-independent size.
- A static screen costs about 2% of one core at the default 1 s throttle.
- Dialogs (`ContentDialog`) are captured with their window. Menus and drop-downs open in popup windows of their own; those are captured as well and drawn above the window in the replay. Clicks in both are autocaptured.
