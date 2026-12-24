#if WINDOWS
using PostHog;
using PostHog.Maui;
using PostHog.Maui.Internal;
using PostHog.Replay;
using UnitTests.Fakes;
using static DeviceTests.Maui.Harness;

namespace DeviceTests.Maui;

/// <summary>Windows only: popup windows in the replay scene, and the UI thread surviving SDK failures.</summary>
public class TheWindowsIntegration
{
    [Fact]
    public async Task SendsAFullSnapshotOfBothWindowsWhenADropDownOpens()
    {
        var picker = new Picker { Title = "Plan", ItemsSource = new[] { "Free", "Pro", "Team" }, WidthRequest = 300, HorizontalOptions = LayoutOptions.Start, Margin = 20 };
        await ShowAsync(picker);
        (await Client()).Platform.ForgetHashes();
        var scene = new ReplayScene();
        Assert.NotEmpty(scene.Update(await GrabAsync(), 1, "h"));

        await Native.OpenDropDownAsync(picker);
        try
        {
            var events = scene.Update(await GrabAsync(), 2, "h");

            // An incremental add of the drop-down would make PostHog's player drop the app window.
            Assert.Equal(new[] { RREventType.Meta, RREventType.FullSnapshot }, events.Select(e => e.Type));
            var wireframes = (IReadOnlyList<RRWireframe>)((Dictionary<string, object>)events[1].Data!)["wireframes"];
            Assert.True(wireframes.Count >= 2, $"expected the app window and the drop-down, got {wireframes.Count} wireframe(s)");
            Assert.All(wireframes, w => Assert.False(string.IsNullOrEmpty(w.Base64)));
        }
        finally
        {
            await Native.CloseDropDownAsync(picker);
            await Task.Delay(800);
        }
    }

    [Fact]
    public async Task SurvivesThrowingResolversDuringAClick()
    {
        var client = await Client();
        var save = new Button { Text = "Save", AutomationId = "save", HorizontalOptions = LayoutOptions.Start, Margin = 20 };
        await ShowAsync(save);
        var center = (await Native.BoundsInWindowAsync(save)).Center;
        await EventsAsync();

        try
        {
            // Throws while the click is described: the heatmap point is recorded before that.
            client.Options.MaskResolver = _ => throw new InvalidOperationException("mask resolver failed");
            await Native.TapAsync(center.X, center.Y);
            Assert.Contains(await EventsAsync(), e => e.GetProperty("event").GetString() == "$$heatmap");

            client.Options.MaskResolver = null;
            client.Options.ScreenNameResolver = _ => throw new InvalidOperationException("screen name resolver failed");
            await Native.TapAsync(center.X, center.Y);
            await EventsAsync();
        }
        finally
        {
            client.Options.MaskResolver = null;
            client.Options.ScreenNameResolver = null;
        }

        // Still running, and still capturing.
        await Task.Delay(1000); // past the rage click window
        await Native.TapAsync(center.X, center.Y);
        Assert.Single(await EventsAsync(), e => e.GetProperty("event").GetString() == "$autocapture");
    }

    [Fact]
    public async Task DisposesFromABackgroundThread()
    {
        await Client();
        var save = new Button { Text = "Save", AutomationId = "save", HorizontalOptions = LayoutOptions.Start, Margin = 20 };
        await ShowAsync(save);
        var options = new PostHogMauiOptions
        {
            ProjectToken = "phc_device_tests_dispose",
            StorageDirectory = Path.Combine(FileSystem.CacheDirectory, "posthog-device-tests", Guid.NewGuid().ToString("N")),
            CaptureApplicationLifecycleEvents = false,
        };
        options.Autocapture.Enabled = true;
        var clicksSeen = 0;
        options.ScreenNameResolver = _ =>
        {
            Interlocked.Increment(ref clicksSeen);
            return null;
        };
        var other = new PostHogMauiClient(options, appOptions => new PostHogAppClient(appOptions, new RecordingHandler(), TimeProvider.System, null));
        await OnUi(() => other.Platform.AttachWindow((Microsoft.UI.Xaml.Window)Harness.Window.Handler!.PlatformView!));

        await Task.Run(other.Dispose);
        await Task.Delay(500); // the window is unhooked on its UI thread
        await EventsAsync();

        var center = (await Native.BoundsInWindowAsync(save)).Center;
        await Native.TapAsync(center.X, center.Y);
        Assert.Single(await EventsAsync(), e => e.GetProperty("event").GetString() == "$autocapture");
        Assert.Equal(0, clicksSeen); // the disposed client's pointer hooks are gone
    }
}
#endif
