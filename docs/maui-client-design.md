# Client-side support for .NET desktop and mobile apps (PostHog.Maui)

Status: working prototype, for discussion on issue #210. Windows (WinUI 3) and Android work end to end. iOS and Mac Catalyst build, but only the platform-neutral parts run there.

## Goals

- Give .NET MAUI apps what posthog-js, posthog-android and posthog-ios give their platforms, as far as a native app allows:
  - client identity and sessions;
  - lifecycle events and `$screen`;
  - tap autocapture with `$elements_chain`;
  - rage clicks and heatmaps;
  - screenshot session replay, the same model as Android.
- Keep `PostHogClient` and its server behaviour exactly as they are. Everything here is additive and opt-in.
- Give the app client runtime opt-out (#197) and keep its queued events on disk across exits, so nothing is lost at shutdown.
- Replay must be cheap enough to leave on: a static screen should cost close to nothing.

Out of scope for this first version:

- feature flags in client mode;
- surveys, `$exception` autocapture, groups and alias;
- iOS and Mac Catalyst replay and tap hooks;
- WPF and WinForms. The core is UI-neutral, so a thin package for those later is possible.

## Layering

```
PostHog (netstandard2.0 / 2.1 / net8.0)        PostHog.Maui (net10.0 + windows / android / ios / maccatalyst)
  PostHogClient      server mode, unchanged      UsePostHog(...) + IPostHogMauiClient
  PostHogAppClient   new client mode   <──────── PostHogMauiClient (lifecycle, screens, autocapture, heatmaps)
  Replay/RR*         rrweb mobile model          Platforms/Windows: PrintWindow capture, pointer hooks, masking
                                                 Platforms/Android: PixelCopy capture, Window.Callback touch hook
  IPostHogStorage    file-backed default         Internal: ElementsChain, RageClickDetector, MaskRules, ReplayScene
```

- **Core (`PostHog`)**: `PostHogAppClient` holds everything that has no UI dependency:
  - identity, sessions, super properties and opt-out;
  - the disk queue and sending;
  - remote config and the replay decision;
  - the `$snapshot` and `$$heatmap` pipelines.
  
  It can be used from WPF, WinForms, Avalonia or a console app today. It does not share code paths with `PostHogClient`, so server users see no change.
- **`PostHog.Maui`**: hooks MAUI and the platform UI, and decides what to capture. It never talks HTTP itself.

`PostHog.Maui` needs the MAUI workloads, so it is in its own `src/PostHog.Maui.sln`, not `PostHog.sln`. The `maui` CI job builds it and runs its unit tests.

## Public API

### Core

```csharp
var client = new PostHogAppClient(new PostHogAppOptions
{
    ProjectToken = "phc_...",
    HostUrl = new Uri("https://us.i.posthog.com"),
    StorageDirectory = null,          // default %LOCALAPPDATA%/PostHog/<token>
    Storage = null,                   // or any IPostHogStorage
    BeforeSend = e => e,              // null drops; never sees $snapshot
    SuperProperties = { ["$app_version"] = "1.2.3" },
    // FlushAt 20, FlushInterval 30 s, MaxQueueSize 1000, MaxBatchSize 50,
    // MaxSnapshotBatchSize 10, MaxSnapshotQueueSize 500, HeatmapFlushInterval 5 s, ShutdownFlushTimeout 3 s
});

client.DistinctId; client.DeviceId; client.IsIdentified; client.SessionId; client.IsOptedOut;
client.Identify("user-42", personProperties);
client.Reset();
client.Register("tier", "pro"); client.Unregister("tier");
bool queued = client.Capture("event", properties, timestamp: null);
client.Screen("Checkout", properties);
client.OptOut(); client.OptIn();
SessionReplayDecision d = client.GetSessionReplayDecision();
await client.ReloadRemoteConfigAsync();
client.CaptureSnapshot(IReadOnlyList<RREvent> events, string sessionId);   // internal: PostHog.Maui uses it via InternalsVisibleTo
client.CaptureHeatmap(new Uri("https://app.local/Checkout"), x, y, "click", viewportWidth, viewportHeight);
await client.FlushAsync();
client.SessionChanged += ...; client.RemoteConfigLoaded += ...;
```

`IPostHogStorage` is two methods, `GetValue(key)` and `SetValue(key, value?)`. The default `FilePostHogStorage` keeps one JSON file and writes it atomically.

`SessionReplayDecision` is one of:

- `Permitted`
- `AwaitingRemoteConfig`
- `DisabledRemotely`
- `QuotaLimited`
- `LinkedFlagNotEvaluated`
- `SampledOut`
- `OptedOut`
- `AwaitingEventTrigger`

`RemoteMaskAllText` and `RemoteMaskAllImages` expose the remote config's `sessionRecording.masking.mobile` flags, so any recorder can combine them with its local settings.

The `RREvent` family (`RRMetaEvent`, `RRFullSnapshotEvent`, `RRIncrementalSnapshotEvent`, `RRIncrementalMouseInteractionEvent`, `RRCustomEvent`, `RRWireframe` and others) is internal, shared with `PostHog.Maui` through `InternalsVisibleTo`.

### MAUI

```csharp
builder.UsePostHog(o =>
{
    o.ProjectToken = "phc_...";
    o.HostUrl = new Uri("https://us.i.posthog.com");
    o.BeforeSend = e => e;
    o.CaptureApplicationLifecycleEvents = true;   // default true
    o.CaptureScreenViews = true;                  // default true
    o.ScreenNameResolver = element => null;       // Func<Element, string?>
    o.MaskResolver = element => false;            // Func<Element, bool>
    o.SessionReplay.Enabled = true;               // default false
    o.SessionReplay.MaskAllTextInputs = true;     // default true; masks all text, not only inputs
    o.SessionReplay.MaskAllImages = true;         // default true
    o.SessionReplay.ThrottleDelay = TimeSpan.FromSeconds(1);
    o.SessionReplay.ScreenshotQuality = 30;       // JPEG 1-100
    o.SessionReplay.CaptureTouches = true;
    o.Autocapture.Enabled = true;                 // default false
    o.Autocapture.CaptureElementText = true;
    o.Autocapture.RageClicks = true;
    o.Heatmaps.Enabled = true;                    // default false
    o.Heatmaps.UrlPrefix = new Uri("https://app.local/");
    o.StorageDirectory = null;                    // default FileSystem.AppDataDirectory/posthog/<token>
});

public interface IPostHogMauiClient
{
    string DistinctId { get; }
    string? SessionId { get; }
    void Identify(string distinctId, IReadOnlyDictionary<string, object>? personProperties = null);
    void Reset();
    void Register(string key, object value);
    void Unregister(string key);
    void Capture(string eventName, IReadOnlyDictionary<string, object>? properties = null);
    void Screen(string screenName, IReadOnlyDictionary<string, object>? properties = null);
    void OptOut();
    void OptIn();
    bool IsOptedOut { get; }
    bool IsSessionReplayActive { get; }
    void StartSessionReplay();
    void StopSessionReplay();
    Task FlushAsync();
}
```

Attached properties, in namespace `PostHog.Maui`:

- `PostHogMask.IsMasked` (bool). `True` masks the element and everything inside it. An explicit `False` exempts the element from the mask-all options. Password entries stay masked regardless.
- `PostHogScreen.Name` (string). When the element becomes visible, a `$screen` with that name is sent. Heatmaps use the name as the page.

## Behaviour and wire formats

### Identity

| Item | Behaviour |
|---|---|
| Anonymous id | UUIDv7, saved, reused across launches. |
| `$device_id` | UUIDv7, saved, never rotated (survives `Reset`). Sent on every event. |
| `Identify(id, props)`, anonymous user | Sends `$identify` with `distinct_id = id`, `$anon_distinct_id = <anonymous id>` and `$set = props`. |
| `Identify` with the current anonymous id | Marks the user identified and sends `$set` (even if empty), not a self-`$identify`. |
| `Identify` with the same id again | Sends `$set` only if `props` is non-empty. |
| `Identify` with a different id while identified | Logged and ignored until `Reset`. |
| `$process_person_profile` | `false` while anonymous, so anonymous traffic creates no person profiles. Omitted after identify. |
| `Reset()` | New anonymous id. Sends buffered heatmap points under the old id first. Clears registered properties, keeps the current screen. Ends the session and starts a new one. |

### Property order

From lowest to highest precedence:

1. `SuperProperties`: app context, set by MAUI.
2. `Register`ed properties: saved across launches.
3. Per-call properties.
4. SDK fields: `$session_id`, `$device_id`, `$screen_name` (last screen), `$lib`, `$lib_version`.

`$geoip_disable` is removed, so the server resolves GeoIP from the client's IP.

### App context

MAUI sends these on every event:

- `$app_name`, `$app_version`, `$app_build`, `$app_namespace`;
- `$os`, `$os_version`;
- `$device_manufacturer`, `$device_model`, `$device_type` (`Mobile`, `Tablet` or `Desktop`);
- `$screen_width` and `$screen_height` in device-independent pixels;
- `$lib = posthog-maui`.

### Sessions

These follow posthog-js and posthog-android:

- Session ids, the anonymous distinct id and `$device_id` are UUIDv7. They are stamped with the client's clock when created, so posthog-js accepts a desktop session id when bootstrapping an embedded web view into the same session.
- A new session starts after 30 min without an event, or 24 h after the session started.
- Every captured event touches the session.
- `SessionChanged` fires on rotation. Replay listens to it and sends a new full snapshot.

### Lifecycle events

Sent when `CaptureApplicationLifecycleEvents` is on:

| Event | Properties |
|---|---|
| `Application Installed` | (none). Sent once, when no version is stored yet. |
| `Application Updated` | `previous_version`, `previous_build`. |
| `Application Opened` | `from_background`. |
| `Application Backgrounded` | (none) |

The current version and build are in `$app_version` and `$app_build` on every event. Install and update tracking is skipped while opted out, and when the platform reports no version.

Background and foreground come from window visibility on Windows, and from activity or scene events elsewhere. Going to the background also flushes the queue.

### `$screen`

`$screen` is sent with `$screen_name`. A screen is detected from, in order:

1. `ScreenNameResolver`;
2. the nearest `PostHogScreen.Name`;
3. the `Page` type name.

It fires on `Application.PageAppearing` and on visibility of a `PostHogScreen.Name` element. Container pages (`Shell`, `NavigationPage`, `TabbedPage`, `FlyoutPage`) are skipped: the page they show raises its own `PageAppearing`. To rename a page's own `$screen`, set `PostHogScreen.Name` on the `Page`; on a child element it sends a second `$screen` for that section. Repeats of the same name are de-duplicated. `$current_url` is not set (see "Deviations").

### Autocapture

A tap is a pointer press and release within 10 DIP. It is hit-tested against the MAUI visual tree.

- **Windows**: pointer events on each window's content, with `handledEventsToo`.
- **Android**: a `Window.Callback` wrapper on the MAUI activity, as posthog-android does. It sees every touch, even ones a button consumes, and forwards everything to the activity's own callback.

Taps inside dialogs and popups don't reach the MAUI tree, so they are described from the native views:

- **Windows**: the content of every open popup (`VisualTreeHelper.GetOpenPopupsForXamlRoot`: `ContentDialog`, flyouts, drop-downs) gets the same pointer handlers. The target is the event's `OriginalSource`.
- **Android**: dialog windows get the same callback wrapper. They are found when the activity window loses focus and on every replay frame. The target is the deepest visible view under the tap.
- The chain starts at the nearest interactive native element (a button, list item or input), not the text block inside it. Each tag is the native type name. `attr__id` comes from the automation id or `x:Name` on Windows, and from the resource entry name on Android. The text comes from the button or text view.
- Heatmap points from dialogs are relative to the app window, the same as other clicks.

The control counts as interactive if it is one of:

- `Button`, `ImageButton`, `RadioButton`, `CheckBox`, `Switch`;
- any `InputView`, `Picker`, `DatePicker`, `TimePicker`, `Slider`, `Stepper`;
- an `ItemsView` or `SwipeView`;
- any `View` with a `TapGestureRecognizer`.

Taps on interactive controls send `$autocapture` with:

- `$event_type`: `touch` for touch input, `click` otherwise;
- `$ce_version = 1`;
- `$el_text`: the target's text, trimmed and at most 255 characters. Only sent with `CaptureElementText`. Never sent for inputs, or for elements masked with `PostHogMask` or `MaskResolver`. The mask-all replay options don't remove it, so a button's label still names the click.
- `$elements_chain`, in posthog-js `elementsToString` format, from the target up to the page:
  - each element's tag is its MAUI type name;
  - its attributes are `attr__id` and `attr_id` (from `AutomationId`), `nth-child`, `nth-of-type`, and `text` (target only);
  - keys are sorted, quotes are escaped, and elements are joined by `;`.

Example:

```
Button:attr__id="save"attr_id="save"nth-child="1"nth-of-type="1";HorizontalStackLayout:nth-child="4"nth-of-type="1";VerticalStackLayout:...;MainPage:...
```

A `$rageclick` (with the same properties) fires on exactly the third tap when every tap is within 1 s and 30 px (Manhattan distance) of the previous one. This is posthog-js's rule. Rage clicks count on any element, not only interactive ones.

### Heatmaps

Points are sent as `$$heatmap` events. The format is the one PostHog's ingestion (`extract-heatmap-data-step.ts`) reads:

```json
{ "event": "$$heatmap", "properties": {
    "$heatmap_data": { "https://app.local/ProfileForm": [ { "x": 412, "y": 233, "target_fixed": false, "type": "click" } ] },
    "$viewport_width": 1000, "$viewport_height": 700, "$session_id": "..." } }
```

- The page URL is `Heatmaps.UrlPrefix` plus the escaped screen name.
- Coordinates are in DIPs relative to the window.
- Types are `click`, `rageclick` and `mousemove`. A mouse move counts after the pointer rests for 500 ms.
- Points are buffered per viewport size and URL. They are flushed every 5 s and on `FlushAsync`.
- Clicks on non-interactive elements still count for heatmaps.

### Session replay

This uses the Android SDK's screenshot model, so the existing mobile replay player works unchanged:

- **Windows** grabs each window with `PrintWindow(PW_RENDERFULLCONTENT)` and scales to DIP size when encoding.
- **Android** (API 26+) grabs the activity window with `PixelCopy`, scaled by the GPU straight into a DIP-sized bitmap that is reused across frames. It includes WebView and SurfaceView content. Below API 26 replay stays off; autocapture still works.
- **Dialogs and popups** are captured too:
  - On Windows, in-window dialogs (`ContentDialog`) are part of the window's own capture. Popup windows the app window owns (menus, combo box drop-downs) are found by their root owner and captured as wireframes of their own, drawn above it. A popup window is larger than its content (room for a shadow) and `PrintWindow` returns the rest as opaque black, so each capture is cropped to the box of pixels that aren't pure black, before masks are painted.
  - On Android, the activity's dialog and popup windows are found through the window manager's root views (`WindowManagerGlobal.mViews`, the approach of posthog-android's Curtains). Dialogs are copied with `PixelCopy` from their own window, like the activity window. Popups have no `Window`, so they are drawn with `View.Draw`, and so is a dialog whose copy failed once. Each is composited onto the activity frame at its position, its own masks painted first, with the page behind dimmed by the window's dim amount. Replay keeps one wireframe: a dialog window sent alone carries transparent margins that JPEG turns black. Touches in a dialog are mapped into the activity window's coordinates.
- The first frame, or a change of the window layout, sends an `RRMetaEvent` (type 4, `width`, `height`, `href`) and an `RRFullSnapshotEvent` (type 2). The full snapshot holds one wireframe per window: `{id, x, y, width, height, type:"screenshot", base64:"data:image/jpeg;base64,..."}`.
- After that, a single window whose position and size are unchanged goes as an incremental mutation (type 3, source 0) with `updates` for its changed pixels. Any other change (a window opened, closed, moved or resized, or more than one window) goes as a new meta event and full snapshot, because the replay player turns an incremental `adds` of a screenshot into a full snapshot holding only that image.
- Touches go as incremental mouse interactions (type 3, source 2, `pointerType` 2): `TouchStart` (7) and `TouchEnd` (9) with scene coordinates. Touches inside masked areas are dropped.
- Multiple windows are laid out in one scene: the bounding box of all visible windows on the desktop.
- Each batch is a `$snapshot` event with `$snapshot_data`, `$snapshot_source = "mobile"`, `$session_id` and `$window_id = <session id>`.
- Batches are POSTed as a JSON array (each with `api_key`) to the remote config's `endpoint`, default `/s/`, as posthog-android does. They do not go through `/batch`.
- One request never mixes sessions or distinct ids, because ingestion attributes a whole replay request to one of each.
- Snapshots skip `BeforeSend`.
- They stay in memory until the session's captured activity spans `minimumDurationMilliseconds` (newest minus the session's first captured time, as posthog-android's buffer measures it). Each held session is checked at flush, so a session that qualified just before it rotated away is still sent; one that ended short of the minimum is dropped. At most `MaxSnapshotQueueSize` are held; the oldest go first, and if that was the current segment's full snapshot the recorder starts a new segment.
- Masking is resolved as local `||` remote. If a remote config reload turns a resolved flag on (`maskAllText` or `maskAllImages`), the masking generation goes up: held snapshots are dropped, a frame whose masks were computed under the older generation is dropped by the recorder or by `CaptureSnapshot`, and the recorder starts a new segment under the new masking. When the local flag was already on, nothing is dropped. A debug log is written once per flag when only the server turned a mask on.
- While a remote config load is in flight (at startup, the first live load starts before replay), snapshots stay in memory instead of moving to the disk queue. If the loaded config turns a resolved mask on, or no longer permits a held session (replay off, quota limited, sampled out, linked flag, or waiting for an event trigger), those snapshots are dropped and the recorder starts a new full snapshot; if the load fails, the cached config stands and they drain.

Replay runs only when the local `SessionReplay.Enabled` is set and the decision is `Permitted`. The decision comes from the remote config (`GET https://{us|eu}-assets.i.posthog.com/array/<token>/config`, self-hosted: the host itself). The config is cached on disk, so the last known decision applies at the next launch before the network answers. `PostHogMauiClient` loads the live config once per process, at start (or at the first opt-in or `StartSessionReplay()` while none has loaded), as posthog-android and posthog-ios do, so a cached config never decides for good. `CaptureSnapshot` also rejects frames of a session the current config doesn't permit, in case the recorder decided under the previous config.

| Remote config | Decision |
|---|---|
| no config yet | `AwaitingRemoteConfig` |
| `sessionRecording: false` | `DisabledRemotely` |
| `quotaLimited` contains `recordings` or `mobile_recordings` | `QuotaLimited` |
| `linkedFlag` set | `LinkedFlagNotEvaluated` (client mode has no flags yet) |
| `sampleRate` set and the session is sampled out | `SampledOut` |
| `eventTriggers` set and no matching event (after `BeforeSend`) captured in this session yet | `AwaitingEventTrigger` |
| opted out | `OptedOut` |

Sampling uses posthog-js's `simpleHash(sessionId) % 100 < rate * 100`, so a session gets the same decision as in other SDKs. Rates outside 0–1 are ignored.

### Queue, sending and shutdown

- `Capture` serialises the event on the caller's thread. It returns `false` if the event was dropped by opt-out or `BeforeSend`.
- A background loop writes each event as its own file under the storage directory. When full (`MaxQueueSize`), the oldest file is dropped. Snapshots have a separate queue (`MaxSnapshotQueueSize`).
- Events are sent to `/batch` as `{"api_key","historical_migration":false,"sent_at","batch":[...]}`, up to `MaxBatchSize` at a time.
- A send happens when:
  - `FlushAt` events are queued;
  - `FlushInterval` has passed;
  - `MaxSnapshotBatchSize` snapshots are waiting;
  - `FlushAsync` is called;
  - the app goes to the background.
- Responses:
  - 2xx removes the batch;
  - 413 halves the batch size and retries;
  - other 4xx (except 408 and 429) drops the batch;
  - anything else, or a network error, keeps it and retries with backoff from 5 s to 5 min.
- Network errors never throw to the app.
- `Dispose` and `AppDomain.ProcessExit` flush for up to `ShutdownFlushTimeout` (3 s). Whatever is not sent stays on disk for the next launch.

### Opt-out

- `OptOut()` is saved across launches.
- While opted out, `Capture` drops events and replay stops.
- Events already queued are kept and sent.
- `OptIn()` resumes capture in a new session, so replay after consent never joins the session from before the opt-out. This is the runtime switch asked for in #197.

## Threading and performance

### Threading

- **UI thread**: per frame it only collects the window handle, rasterization scale and mask rectangles. That work runs through `DispatcherQueue` at low priority and gives up after 2 s.
- **Capture, hashing and encoding**: run on one dedicated thread at `ThreadPriority.Lowest`.
- **Pointer hooks**: use `AddHandler(..., handledEventsToo: true)`, so controls that mark events handled are still seen. They do no allocation-heavy work.

### Measured on Windows 11

Setup: 2000×1400 physical px window at 200% DPI, net10 unpackaged self-contained, Release.

| Step | Cost |
|---|---|
| `PrintWindow(PW_RENDERFULLCONTENT)` | 27–42 ms |
| Mask paint and hash | about 2.5 ms |
| JPEG encode (only when the hash changes; WinRT `BitmapEncoder`, Fant scaling to DIP size) | about 30 ms |
| Frame size at quality 30, 1000×700 DIP | 12–28 KB |
| CPU over 30 s, static screen, 1 s throttle | 2.92% of one core with replay vs 0.62% without, so about 2.3% for replay |

The pixel buffer is reused per window. Unchanged frames allocate almost nothing and send nothing.

### Measured on the Android emulator

Setup: API 36 x86_64 emulator (WHPX), 1080×2400 at 420 dpi (411×914 DIP), Debug build.

| Measure | Result |
|---|---|
| Frame size at quality 30 | 7–17 KB |
| CPU over 30 s, static screen, 1 s throttle | 81–118 ticks with replay vs 11–14 without, so about 2–3.5% of one core for replay |
| Changed frames sent over 30 s of idle | 0 |

The first version copied the window at full resolution and downscaled on the CPU. That cost about 11% of one core, so the GPU now scales during the copy. Emulator numbers are only a guide; a real phone has not been measured.

## Privacy and masking

- Masking happens on the device, in the pixels, before hashing and encoding. Masked areas are painted opaque black. Nothing unmasked leaves the process.
- The defaults are the safe side: `MaskAllTextInputs` and `MaskAllImages` are on, and password entries are always masked.
- The remote `sessionRecording.masking.mobile.maskAllText` and `maskAllImages` flags are or-ed with the local ones. The server can make masking stricter, never looser.
- Masks come from:
  - `PostHogMask.IsMasked`;
  - `MaskResolver`;
  - the mask-all options.
  
  A masked container masks everything inside it. Invisible elements are skipped.
- Mask-all-text masks every control that shows text: `Label`, `Button`, `RadioButton`, any `InputView`, `Picker`, `DatePicker`, `TimePicker`, and the native-cell `ListView` and `TableView`. `WebView` and `HybridWebView` are masked when either mask-all option is on. `PostHogMask.IsMasked = false` opts a single element out.
- A throwing `MaskResolver` masks the element.
- Android windows with `FLAG_SECURE` (the activity, a dialog or a popup) are recorded as solid black, and touches on them are not recorded or autocaptured.
- Dialogs and popups are native views outside the MAUI tree, so `PostHogMask` and `MaskResolver` can't reach them. Native rules apply there instead:
  - password inputs are always masked;
  - text inputs and text views (`TextBox`, `RichEditBox`, `TextBlock`, or `EditText`, `TextView`) are masked with mask-all-text;
  - images are masked with mask-all-images;
  - web views (`WebView2`, `WebView`) are masked with either.
- Touches inside masked areas are not recorded. `$el_text` and the chain's `text` are never sent for an input, or for an element that is explicitly masked or inside an explicitly masked container. Typed text is never read from native inputs.
- `$geoip_disable` is not sent. The app can set `$ip` or use `BeforeSend` if it wants to avoid GeoIP.

Known gaps:

- Mask rectangles are collected on the UI thread just before the capture. Content that moves in between (for example during an animation) can be unmasked for one frame. Android has the same race.
- Android popups (and dialogs whose `PixelCopy` failed) are drawn in software, where hardware-only content such as a `TextureView` comes out blank. Video on its own `SurfaceView` is blank in any dialog. Window animations and blur behind a dialog aren't shown.
- Windows has no event for a popup opening, so popups are checked 4 times a second. A tap within 250 ms of a dialog opening can be missed by autocapture. The replay frame itself always checks.
- Windows popup content that is pure black at its edges is cropped off with the margin.
- On mixed-DPI multi-monitor setups the scene uses each window's own scale. Positions between windows are approximate.

## WebView and capture method findings

| Method | Result |
|---|---|
| `PrintWindow(hwnd, 0)` | Fully black for WinUI 3: its content is composed by DirectComposition. |
| `PrintWindow(hwnd, PW_RENDERFULLCONTENT)` | Captures everything, including WebView2 and other composition content. Used. |
| `RenderTargetBitmap` | Not used. It is UI-thread bound and documented to skip WebView2, swap chains and popups. Not measured here. |
| Android `PixelCopy` (window) | Captures the whole activity window, including the Android WebView. Used. |
| Android `PixelCopy` (dialog window) | Copies a dialog's own window (its surface insets are handled by `PixelCopy`), keeping transparency, shadows and hardware-drawn content. Used for dialogs. |
| Android `View.Draw` (popup roots) | Software draw of a root view tree. It works for windows that `PixelCopy` can't be pointed at without more hidden API (popups have no `Window`). It draws the Android WebView but skips `TextureView` and other hardware-only content. Used for popups, and for a dialog whose copy failed. |
| Windows.Graphics.Capture | Not tested. It draws a yellow border on Windows 10, needs an access request to go borderless, and needs D3D interop. It may be worth it later for lower capture cost on large windows. |

## Deviations from other SDKs and from the brief

- **Snapshots go to `/s/`** (from remote config), not `/batch`, the same as posthog-android. posthog-js sends them to `/s/` as well.
- **`Identify` with the same id and new properties** sends `$set`. posthog-android ignores this call.
- **Mask-all defaults are on.** posthog-android defaults them to on as well; posthog-js masks inputs only.
- **A `linkedFlag` turns replay off** (`LinkedFlagNotEvaluated`), because flags are not evaluated.
- **URL triggers and trigger groups (`version: 2`) are not implemented.** Event triggers are.
- **`$current_url` is not set.** The heatmap URL lives only inside `$heatmap_data`.
- **The remote `heatmaps` setting is ignored.** Only the local option counts.
- **Dialogs and popups use only the native mask rules** (see "Privacy and masking").
- **Android reads hidden API by reflection** (`WindowManagerGlobal.mViews`, `DecorView.mWindow`), as posthog-android's Curtains does. Both are on Android's unsupported-but-accessible list. If a future Android blocks them, dialogs and popups are just not captured or hooked.

## sdk-specs conformance

The behaviour was checked against the [PostHog/sdk-specs](https://github.com/PostHog/sdk-specs) specs for the following:

- session manager;
- identify, reset, register and unregister;
- screen, autocapture and application lifecycle;
- opt-in, consent gating, persistent storage and device id;
- remote config and the replay specs (ingestion controls, privacy, start/stop);
- before-send, the event batcher, the retry queue, flush and shutdown.

The prototype was changed to match these specs:

- replay batches carry a single session and distinct id;
- event triggers;
- the remote mobile masking flags;
- a new session on opt-in;
- reverse-proxy base paths;
- logging when `BeforeSend` throws names only the event and exception type.

Known divergences that remain:

| Spec | Divergence |
|---|---|
| identify | No `$set_once`, and repeated `$set` is not de-duplicated. |
| autocapture | There is no remote `autocapture_opt_out` and no no-capture marker apart from masking. |
| session-manager | Only captured events count as activity. Replay frames and pointer input do not, so a user who is active but sends no events gets a new session after 30 min. |
| retry-queue | There is no offline pause. |
| session-replay-ingestion-controls | A `linkedFlag` turns replay off, because flags are not evaluated. |
| missing | alias, groups, `$set_once`, `setPersonProperties`, `personProfiles` option, feature flags, `register_once`, opt-out by default, before-send chains. |

## Testing

- **Core** (`tests/UnitTests/AppClient`, 58 tests on net10.0, net8.0 and netcoreapp3.1), using a recording HTTP handler and a fake clock. Covered:
  - identity, reset, register and super property order;
  - session rotation at 30 min and 24 h;
  - opt-out persistence;
  - disk-backed queue across restarts;
  - status handling and `BeforeSend`;
  - every remote config decision, and sampling against posthog-js hash vectors;
  - exact JSON for the RR events;
  - snapshot batching and endpoint, minimum duration;
  - heatmap aggregation and `$screen`.
- **MAUI** (`tests/UnitTests.Maui`, 43 tests on net10.0):
  - the elements chain format, for MAUI elements and native views;
  - rage click rules and tap detection;
  - screen name resolution, and mask rules for MAUI elements and native views;
  - replay scene full and incremental logic;
  - the shared recorder: session segments, skipped frames, recovery after a failed grab, touches in scene coordinates and on masks;
  - pixel masking and change detection;
  - tap to `$autocapture`, `$rageclick` and heatmap, including native clicks in dialogs.
- **Device** (`tests/DeviceTests.Maui`, 6 tests): a MAUI app that runs its tests in its own window through the same entry points `UsePostHog` hooks, and exits with the result. Run on Windows 11 with real mouse input, and on the API 36 emulator with touches dispatched through the window callback. Checked:
  - the captured frame shows the page, with password and text inputs masked;
  - a prompt dialog is captured and its text input masked;
  - a picker's drop-down is captured: on Windows as its own window next to the app window, cropped to the list; on Android composited onto the activity frame;
  - on Android, hardware-drawn content in a dialog (a `TextureView`) is in the frame;
  - taps on page buttons and on dialog buttons send `$autocapture` with the right chain and text.

  Each check was also run against a broken build, and failed there: with the dialog masking removed (both platforms), with the popup crop removed (Windows), with dialogs drawn in software instead of copied, and with dialogs not composited (Android).
- **Manual**: the Windows sample was run against a mock server, unpackaged and self-contained, on both net10 and net11. Checked:
  - lifecycle events, `$screen` and `$autocapture`;
  - `$rageclick` and heatmap points;
  - `$identify` and the person profile flag;
  - `$snapshot` batches to `/s/`, with frames showing WebView2 content and masked fields.
- **Manual, Android**: the same sample on an API 36 emulator. Checked:
  - lifecycle events, including backgrounding and returning;
  - `$screen`, `$autocapture`, `$rageclick` and heatmap clicks;
  - `$identify` and Reset;
  - `$snapshot` batches with masked fields, WebView content and touches;
  - no upload mixing sessions or users across Reset;
  - idle CPU cost.
- The platform code's pure logic (recorder loop, tap detection, pixel masking) lives in shared classes with unit tests. What stays platform-specific (capture, window and popup discovery, hooks) is covered by the device tests and the manual runs. The device tests are not in CI yet (see "Open questions").

## Open questions for maintainers

1. **CI.** `main.yaml` now has a `maui` job on `windows-latest` that builds `PostHog.Maui`, runs `UnitTests.Maui` and checks formatting. The MAUI workload is pinned to a workload set for the `DOTNET_VERSION` band. The job runs on every non-Markdown PR, because core changes can break `PostHog.Maui`; maintainers may prefer a path filter. The device tests still need an interactive Windows session and an Android emulator job.
2. **Release.** Should `PostHog.Maui` get a `package.json` and join the Changesets release flow now, or stay preview-only until the mobile platforms exist?
3. **Public API size.** The RR model (`PostHog.Replay`) and `CaptureSnapshot` are internal for now, shared with `PostHog.Maui` through `InternalsVisibleTo`. Should they become public once a second recorder (WPF, Avalonia) exists? No changeset is included until the API is agreed on #210.
4. **`$lib` naming.** `posthog-maui` for MAUI and `posthog-dotnet` for the core client mode. Does PostHog want a different name for analytics and replay player detection?
5. **`/s/` for desktop.** Is the mobile snapshot endpoint and `$snapshot_source = "mobile"` right for desktop windows, or should desktop get its own source value?
6. **Image format.** JPEG now. WebP would be smaller, but there is no built-in WebP encoder on Windows 10.
7. **Feature flags in client mode.** Should flags in client mode reuse `PostHogClient`'s `/flags` code with a saved distinct id? This would also unlock `linkedFlag` for replay.
8. **sdk-specs.** The specs describe client SDKs in general. Should desktop .NET have its own conformance tag in the acceptance harness?
