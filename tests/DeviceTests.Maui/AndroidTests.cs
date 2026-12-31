#if ANDROID
using System.Text.Json;
using Android.Text;
using EditText = Android.Widget.EditText;
using PostHog;
using PostHog.Maui;
using PostHog.Maui.Internal;
using UnitTests.Fakes;
using static DeviceTests.Maui.Harness;

namespace DeviceTests.Maui;

/// <summary>Android only: <c>FLAG_SECURE</c> windows and native views in dialogs.</summary>
public class TheAndroidPrivacy
{
    [Fact]
    public async Task RecordsASecureActivityAllBlack()
    {
        await ShowAsync(RedBox());
        await Native.SetActivitySecureAsync(true);
        try
        {
            var shot = await FreshGrabAsync();

            Assert.True(IsMasked(shot, new Rect(0, 0, shot.Bounds.Width, shot.Bounds.Height)), "the secure activity window is not black");
        }
        finally
        {
            await Native.SetActivitySecureAsync(false);
        }
    }

    [Fact]
    public async Task RecordsASecureDialogBlackOverANormalPage()
    {
        var box = RedBox();
        await ShowAsync(box);
        var content = await Native.ShowDialogAsync(context => Native.RedBlock(context, 200), secure: true);
        try
        {
            var dialog = await Native.BoundsInActivityAsync(content);
            var page = (await Native.BoundsInWindowAsync(box)).Center;
            for (var frame = 1; frame <= 2; frame++) // the second frame is where a failed copy would fall back to drawing
            {
                var shot = await FreshGrabAsync();

                Assert.True(IsMasked(shot, dialog), $"frame {frame}: the secure dialog is not black");
                Assert.False(IsBlack(PixelAt(shot, page.X, page.Y)), $"frame {frame}: the page behind the dialog is black too");
            }
        }
        finally
        {
            await Native.DismissDialogAsync();
        }
    }

    [Fact]
    public async Task RecordsNoTouchOrAutocaptureOnASecureWindow()
    {
        var save = new Button { Text = "Save", HorizontalOptions = LayoutOptions.Start, Margin = 20 };
        await ShowAsync(save);
        // A client of its own that records replay, so its touches can be seen.
        var http = new RecordingHandler { RemoteConfig = """{"sessionRecording": {"endpoint": "/s/"}}""" };
        var options = new PostHogMauiOptions
        {
            ProjectToken = "phc_device_tests_secure",
            StorageDirectory = Path.Combine(FileSystem.CacheDirectory, "posthog-device-tests", Guid.NewGuid().ToString("N")),
            CaptureApplicationLifecycleEvents = false,
        };
        options.Autocapture.Enabled = true;
        options.Heatmaps.Enabled = true;
        options.SessionReplay.Enabled = true;
        options.SessionReplay.MaskAllTextInputs = false; // a masked button would drop the touch for a reason other than the secure window
        using var client = new PostHogMauiClient(options, appOptions =>
        {
            appOptions.FlushAt = 10_000;
            appOptions.FlushInterval = appOptions.HeatmapFlushInterval = TimeSpan.FromHours(1);
            return new PostHogAppClient(appOptions, http, TimeProvider.System, null);
        });
        await client.App.ReloadRemoteConfigAsync();
        client.Capture("session start"); // a session to record
        await OnUi(() => client.Platform.OnResumed(Microsoft.Maui.ApplicationModel.Platform.CurrentActivity!));
        // The activity window already carries the shared client's hook, so this client's hook gets the taps directly.
        using var hook = new PlatformIntegration.TouchCallback(null, client.Platform, null);
        var center = (await Native.BoundsInWindowAsync(save)).Center;

        async Task<(bool Touch, bool Autocapture, bool Heatmap)> TapAsync()
        {
            client.Platform.ForgetHashes();
            client.Platform.Recorder.RecordFrame(); // a full snapshot first, so the touch can be placed
            await Native.TapThroughAsync(hook, center.X, center.Y);
            client.Platform.Recorder.RecordFrame();
            await client.FlushAsync();
            var events = http.BatchEvents();
            List<string> snapshots;
            lock (http.Requests)
            {
                snapshots = http.Requests.Where(r => r.Path == "/s/").Select(r => r.Body).ToList();
                http.Requests.Clear();
            }
            return (
                snapshots.Any(HasTouch),
                events.Any(e => e.GetProperty("event").GetString() == "$autocapture"),
                events.Any(e => e.GetProperty("event").GetString() == "$$heatmap"));
        }

        Assert.Equal((true, true, true), await TapAsync()); // the setup records all three from a normal window
        await Native.SetActivitySecureAsync(true);
        try
        {
            Assert.Equal((false, false, false), await TapAsync());
        }
        finally
        {
            await Native.SetActivitySecureAsync(false);
        }
    }

    [Fact]
    public async Task MasksAVisiblePasswordInADialog()
    {
        await ShowAsync(new Label { Text = "Password", Margin = 20 });
        var options = (await Client()).Options.SessionReplay;
        options.MaskAllTextInputs = false; // only the password rule masks it
        try
        {
            var field = await Native.ShowDialogAsync(context => new EditText(context)
            {
                InputType = InputTypes.ClassText | InputTypes.TextVariationVisiblePassword,
                Text = "hunter2",
                TextSize = 32,
            });
            var shot = await FreshGrabAsync();

            Assert.True(IsMasked(shot, await Native.BoundsInActivityAsync(field)), "the visible password is not masked");
        }
        finally
        {
            options.MaskAllTextInputs = true;
            await Native.DismissDialogAsync();
        }
    }

    [Fact]
    public async Task SendsNoTypedTextForATapOnADialogField()
    {
        await ShowAsync(new Label { Text = "Prompt", Margin = 20 });
        var options = (await Client()).Options.SessionReplay;
        options.MaskAllTextInputs = false; // nothing masks the field, so only the input rule keeps its text out
        try
        {
            var field = await Native.ShowDialogAsync(context => new EditText(context) { Text = "secret@example.com" });
            await EventsAsync();

            await Native.TapInDialogAsync(field);

            var autocapture = Assert.Single(await EventsAsync(), e => e.GetProperty("event").GetString() == "$autocapture");
            Assert.Equal("touch", Property(autocapture, "$event_type"));
            Assert.Null(Property(autocapture, "$el_text"));
            Assert.StartsWith("EditText", Property(autocapture, "$elements_chain"), StringComparison.Ordinal);
            Assert.DoesNotContain("secret", Property(autocapture, "$elements_chain"), StringComparison.Ordinal);
        }
        finally
        {
            options.MaskAllTextInputs = true;
            await Native.DismissDialogAsync();
        }
    }

    static BoxView RedBox() =>
        new() { Color = Colors.Red, WidthRequest = 200, HeightRequest = 80, HorizontalOptions = LayoutOptions.Start, VerticalOptions = LayoutOptions.Start, Margin = 20 };

    /// <summary>A frame with its pixels, even when it looks like the last one.</summary>
    static async Task<WindowShot> FreshGrabAsync()
    {
        (await Client()).Platform.ForgetHashes();
        return (await GrabAsync())[0];
    }

    /// <summary>Whether a <c>/s/</c> body holds a replay touch (an rrweb mouse interaction).</summary>
    static bool HasTouch(string body)
    {
        using var document = JsonDocument.Parse(body);
        return document.RootElement.EnumerateArray()
            .SelectMany(e => e.GetProperty("properties").GetProperty("$snapshot_data").EnumerateArray())
            .Any(d => d.GetProperty("type").GetInt32() == 3 && d.GetProperty("data").GetProperty("source").GetInt32() == 2);
    }
}

/// <summary>Android only: tearing down after replay has used the PixelCopy thread.</summary>
public class TheAndroidDispose
{
    [Fact]
    public async Task DisposingTwiceAfterAReplayFrameIsANoOp()
    {
        await ShowAsync(new Label { Text = "Dispose", Margin = 20 });
        var http = new RecordingHandler { RemoteConfig = """{"sessionRecording": {"endpoint": "/s/"}}""" };
        var options = new PostHogMauiOptions
        {
            ProjectToken = "phc_device_tests_dispose",
            StorageDirectory = Path.Combine(FileSystem.CacheDirectory, "posthog-device-tests", Guid.NewGuid().ToString("N")),
            CaptureApplicationLifecycleEvents = false,
        };
        options.SessionReplay.Enabled = true;
        var client = new PostHogMauiClient(options, appOptions => new PostHogAppClient(appOptions, http, TimeProvider.System, null));
        await client.App.ReloadRemoteConfigAsync();
        client.Capture("session start");
        await OnUi(() => client.Platform.OnResumed(Microsoft.Maui.ApplicationModel.Platform.CurrentActivity!));
        client.Platform.Recorder.RecordFrame(); // starts the PixelCopy thread

        client.Dispose();
        // UsePostHog registers the client under two services, so the container disposes it twice.
        Assert.Null(Record.Exception(client.Dispose));
    }
}

/// <summary>Android only: a bitmap a timed-out PixelCopy may still write into.</summary>
public class TheCopyListener
{
    [Fact]
    public void DisposesAnAdoptedBitmapOnlyOnceTheCopyEnds()
    {
        var listener = new PlatformIntegration.CopyListener();
        using var bitmap = Android.Graphics.Bitmap.CreateBitmap(1, 1, Android.Graphics.Bitmap.Config.Argb8888!)!;

        listener.Adopt(bitmap);
        Assert.NotEqual(IntPtr.Zero, bitmap.Handle);
        listener.OnPixelCopyFinished((int)Android.Views.PixelCopyResult.Success);

        Assert.Equal(IntPtr.Zero, bitmap.Handle);
    }

    [Fact]
    public void DisposesABitmapAdoptedAfterTheCopyEndedAtOnce()
    {
        var listener = new PlatformIntegration.CopyListener();
        using var bitmap = Android.Graphics.Bitmap.CreateBitmap(1, 1, Android.Graphics.Bitmap.Config.Argb8888!)!;
        listener.OnPixelCopyFinished((int)Android.Views.PixelCopyResult.Success);

        listener.Adopt(bitmap);

        Assert.Equal(IntPtr.Zero, bitmap.Handle);
    }
}
#endif
