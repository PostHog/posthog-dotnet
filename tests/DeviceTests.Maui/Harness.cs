using System.Text.Json;
using PostHog;
using PostHog.Maui;
using PostHog.Maui.Internal;
using UnitTests.Fakes;

namespace DeviceTests.Maui;

/// <summary>
/// One client for the whole run, hooked into the app's window the way <c>UsePostHog</c> hooks it, sending to a fake
/// HTTP handler. Session replay is driven frame by frame through <see cref="GrabAsync"/> instead of the timer.
/// </summary>
internal static class Harness
{
    static readonly Lazy<Task<(PostHogMauiClient Client, RecordingHandler Http)>> Shared = new(CreateAsync);

    public static async Task<PostHogMauiClient> Client() => (await Shared.Value).Client;

    static async Task<(PostHogMauiClient, RecordingHandler)> CreateAsync()
    {
        var http = new RecordingHandler();
        var options = new PostHogMauiOptions
        {
            ProjectToken = "phc_device_tests",
            StorageDirectory = Path.Combine(FileSystem.CacheDirectory, "posthog-device-tests", Guid.NewGuid().ToString("N")),
            CaptureApplicationLifecycleEvents = false,
        };
        options.Autocapture.Enabled = true;
        options.Autocapture.CaptureElementText = true;
        options.Heatmaps.Enabled = true;
        options.SessionReplay.MaskAllTextInputs = true;
        options.SessionReplay.ScreenshotQuality = 90;
        var client = new PostHogMauiClient(options, appOptions =>
        {
            appOptions.FlushAt = 10_000;
            appOptions.FlushInterval = appOptions.HeatmapFlushInterval = TimeSpan.FromHours(1);
            return new PostHogAppClient(appOptions, http, TimeProvider.System, null);
        });
        await OnUi(() =>
        {
#if WINDOWS
            client.Platform.AttachWindow((Microsoft.UI.Xaml.Window)Window.Handler!.PlatformView!);
#elif ANDROID
            client.Platform.OnResumed(Microsoft.Maui.ApplicationModel.Platform.CurrentActivity!);
#endif
        });
        return (client, http);
    }

    public static Window Window => Application.Current!.Windows[0];

    public static ContentPage Host => (ContentPage)Window.Page!;

    public static Task OnUi(Action action) => MainThread.InvokeOnMainThreadAsync(action);

    public static Task<T> OnUi<T>(Func<T> func) => MainThread.InvokeOnMainThreadAsync(func);

    /// <summary>Puts <paramref name="content"/> on the page and waits for it to lay out.</summary>
    public static async Task ShowAsync(View content)
    {
        await Client();
        await OnUi(() => Host.Content = content);
        await Task.Delay(1000);
    }

    /// <summary>One replay frame's shots, as the recorder would send them.</summary>
    public static async Task<IReadOnlyList<WindowShot>> GrabAsync()
    {
        var client = await Client();
        for (var attempt = 0; attempt < 5; attempt++)
        {
            if (client.Platform.Grab() is { Count: > 0 } shots)
            {
                return shots;
            }
            await Task.Delay(300);
        }
        throw new InvalidOperationException("no replay frame");
    }

    /// <summary>The events sent since the last call.</summary>
    public static async Task<List<JsonElement>> EventsAsync()
    {
        var (client, http) = await Shared.Value;
        await client.FlushAsync();
        var events = http.BatchEvents();
        lock (http.Requests)
        {
            http.Requests.Clear();
        }
        return events;
    }

    public static string? Property(JsonElement e, string name) =>
        e.GetProperty("properties").TryGetProperty(name, out var value) ? value.GetString() : null;

    /// <summary>The pixel at a point (DIPs) of a shot's JPEG.</summary>
    public static (byte R, byte G, byte B) PixelAt(WindowShot shot, double x, double y)
    {
        var base64 = shot.Base64 ?? throw new InvalidOperationException($"shot {shot.Id} has no pixels");
        var bytes = Convert.FromBase64String(base64[(base64.IndexOf(',', StringComparison.Ordinal) + 1)..]);
        return Native.DecodePixel(bytes, (int)Math.Round(x), (int)Math.Round(y));
    }

    public static bool IsBlack((byte R, byte G, byte B) p) => p.R < 25 && p.G < 25 && p.B < 25;

    /// <summary>
    /// Whether a rectangle (DIPs) of a shot is masked: a grid of points across it, inset from the edges, is all black.
    /// A single point isn't enough: dark-theme inputs are nearly black, but their text shows up somewhere on the grid.
    /// </summary>
    public static bool IsMasked(WindowShot shot, Rect area)
    {
        for (var row = 1; row <= 3; row++)
        {
            for (var column = 1; column <= 12; column++)
            {
                var x = area.X + 3 + ((area.Width - 6) * column / 13);
                var y = area.Y + 3 + ((area.Height - 6) * row / 4);
                if (!IsBlack(PixelAt(shot, x, y)))
                {
                    return false;
                }
            }
        }
        return true;
    }
}
