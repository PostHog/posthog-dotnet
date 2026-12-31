using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Microsoft.Maui.Controls;
using PostHog;
using PostHog.Maui;
using PostHog.Maui.Internal;
using UnitTests.Fakes;

namespace PostHogMauiTests;

public sealed class TheClickHandling : IDisposable
{
    readonly RecordingHandler _handler = new();
    readonly PostHogMauiClient _client;
    readonly FakeTimeProvider _time;
    readonly Button _save = new() { AutomationId = "save", Text = "Save" };
    readonly Label _label = new() { Text = "Full name" };

    public TheClickHandling()
    {
        var options = new PostHogMauiOptions
        {
            ProjectToken = "phc_test",
            StorageDirectory = Path.Combine(Path.GetTempPath(), "posthog-maui-tests", Guid.NewGuid().ToString("N")),
        };
        options.Autocapture.Enabled = true;
        options.Heatmaps.Enabled = true;
        options.Heatmaps.UrlPrefix = new Uri("https://desktop.example.com/");
        _time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var time = _time;
        _client = new PostHogMauiClient(options, appOptions =>
        {
            appOptions.FlushAt = 10_000;
            appOptions.FlushInterval = appOptions.HeatmapFlushInterval = TimeSpan.FromHours(1);
            return new PostHogAppClient(appOptions, _handler, time, null);
        });
        var section = new VerticalStackLayout { _save, _label };
        PostHogScreen.SetName(section, "Orders");
        _ = new ContentPage { Content = section };
    }

    async Task<List<JsonElement>> Events()
    {
        await _client.FlushAsync();
        return _handler.BatchEvents();
    }

    [Fact]
    public void ExposesUuidV7SessionAndDistinctIds()
    {
        _client.Capture("e");

        UuidV7Assert.IsUuidV7At(((IPostHogMauiClient)_client).SessionId, _time.GetUtcNow());
        UuidV7Assert.IsUuidV7At(((IPostHogMauiClient)_client).DistinctId, _time.GetUtcNow());
    }

    [Fact]
    public async Task CapturesAutocaptureWithTheElementsChainAndAHeatmapPoint()
    {
        _client.OnClick(_save, 40, 50, 1280, 720, 0);

        var events = await Events();
        var autocapture = events.Single(e => e.GetProperty("event").GetString() == "$autocapture").GetProperty("properties");
        Assert.Equal("click", autocapture.GetProperty("$event_type").GetString());
        Assert.StartsWith("Button:attr__id=\"save\"", autocapture.GetProperty("$elements_chain").GetString(), StringComparison.Ordinal);
        Assert.DoesNotContain("Save", autocapture.GetProperty("$elements_chain").GetString(), StringComparison.Ordinal);
        Assert.False(autocapture.TryGetProperty("$el_text", out _));
        Assert.Equal("posthog-maui", autocapture.GetProperty("$lib").GetString());

        var heatmap = events.Single(e => e.GetProperty("event").GetString() == "$$heatmap").GetProperty("properties");
        var point = heatmap.GetProperty("$heatmap_data").GetProperty("https://desktop.example.com/Orders")[0];
        Assert.Equal((40, 50, "click"), (point.GetProperty("x").GetInt32(), point.GetProperty("y").GetInt32(), point.GetProperty("type").GetString()));
    }

    [Fact]
    public async Task SendsTouchAsTheEventTypeForTouchInput()
    {
        _client.OnClick(_save, 40, 50, 1280, 720, 0, touch: true);
        _client.OnNativeClick(DialogButton(), 40, 50, 1280, 720, 5000, touch: true);

        var autocaptures = (await Events()).Where(e => e.GetProperty("event").GetString() == "$autocapture").ToList();
        Assert.Equal(2, autocaptures.Count);
        Assert.All(autocaptures, e => Assert.Equal("touch", e.GetProperty("properties").GetProperty("$event_type").GetString()));
    }

    [Fact]
    public async Task CapturesButtonTextWhileReplayMasksAllTextButTrimsAndCapsIt()
    {
        _client.Options.Autocapture.CaptureElementText = true;
        Assert.True(_client.MaskAllText);
        _save.Text = "  " + new string('s', 300) + "  ";
        _client.OnClick(_save, 40, 50, 1280, 720, 0);
        _client.OnNativeClick(new NativeTarget([new NativeNode("Button", null, new string('n', 300), 1, 1)], true, false), 40, 50, 1280, 720, 5000);

        var texts = (await Events()).Where(e => e.GetProperty("event").GetString() == "$autocapture")
            .Select(e => e.GetProperty("properties").GetProperty("$el_text").GetString()).ToList();
        Assert.Equal([new string('s', 255), new string('n', 255)], texts);
    }

    [Fact]
    public async Task KeepsTheClickWhenTheScreenNameResolverThrows()
    {
        _client.Options.ScreenNameResolver = _ => throw new InvalidOperationException("app bug");
        _client.OnClick(_save, 40, 50, 1280, 720, 0);

        var events = await Events();
        Assert.Contains(events, e => e.GetProperty("event").GetString() == "$autocapture");
        var heatmap = events.Single(e => e.GetProperty("event").GetString() == "$$heatmap").GetProperty("properties");
        Assert.True(heatmap.GetProperty("$heatmap_data").TryGetProperty("https://desktop.example.com/Orders", out _));
    }

    [Fact]
    public void KeepsTheLastScreenWhenAScreenNameIsEmpty()
    {
        _client.Screen("Home");
        _client.Screen("");

        Assert.Equal("Home", _client.CurrentScreen);
    }

    [Fact]
    public async Task RecordsHeatmapsButNoAutocaptureForPlainElements()
    {
        _client.OnClick(_label, 1, 1, 100, 100, 0);

        var events = await Events();
        Assert.DoesNotContain(events, e => e.GetProperty("event").GetString() == "$autocapture");
        Assert.Contains(events, e => e.GetProperty("event").GetString() == "$$heatmap");
    }

    [Fact]
    public async Task CapturesRageClicks()
    {
        _client.OnClick(_save, 10, 10, 100, 100, 0);
        _client.OnClick(_save, 12, 10, 100, 100, 300);
        _client.OnClick(_save, 14, 12, 100, 100, 600);

        var events = await Events();
        Assert.Single(events, e => e.GetProperty("event").GetString() == "$rageclick");
        var points = events.Single(e => e.GetProperty("event").GetString() == "$$heatmap")
            .GetProperty("properties").GetProperty("$heatmap_data").GetProperty("https://desktop.example.com/Orders");
        Assert.Equal(["click", "click", "click", "rageclick"], points.EnumerateArray().Select(p => p.GetProperty("type").GetString()));
    }

    static NativeTarget DialogButton(bool masked = false) => new(
        [
            new NativeNode("Button", "PrimaryButton", " OK ", 1, 1),
            new NativeNode("Grid", null, null, 2, 1),
            new NativeNode("ContentDialog", null, null, 1, 1),
        ],
        Interactive: true,
        Masked: masked);

    [Fact]
    public async Task CapturesNativeClicksInDialogsWithTheirChainAndText()
    {
        _client.Options.Autocapture.CaptureElementText = true;
        _client.OnScreenElementVisible(_label, "Orders");
        _client.OnNativeClick(DialogButton(), 40, 50, 1280, 720, 0);

        var events = await Events();
        var autocapture = events.Single(e => e.GetProperty("event").GetString() == "$autocapture").GetProperty("properties");
        Assert.Equal(
            "Button:attr__id=\"PrimaryButton\"attr_id=\"PrimaryButton\"nth-child=\"1\"nth-of-type=\"1\"text=\"OK\";Grid:nth-child=\"2\"nth-of-type=\"1\";ContentDialog:nth-child=\"1\"nth-of-type=\"1\"",
            autocapture.GetProperty("$elements_chain").GetString());
        Assert.Equal("OK", autocapture.GetProperty("$el_text").GetString());
        var heatmap = events.Single(e => e.GetProperty("event").GetString() == "$$heatmap").GetProperty("properties");
        Assert.True(heatmap.GetProperty("$heatmap_data").TryGetProperty("https://desktop.example.com/Orders", out _));
    }

    [Fact]
    public async Task KeepsTextOfMaskedNativeViewsOnTheDevice()
    {
        _client.Options.Autocapture.CaptureElementText = true;
        _client.OnNativeClick(DialogButton(masked: true), 40, 50, 1280, 720, 0);

        var autocapture = (await Events()).Single(e => e.GetProperty("event").GetString() == "$autocapture").GetProperty("properties");
        Assert.DoesNotContain("OK", autocapture.GetProperty("$elements_chain").GetString(), StringComparison.Ordinal);
        Assert.False(autocapture.TryGetProperty("$el_text", out _));
    }

    [Fact]
    public async Task RecordsOnlyHeatmapsForNativeClicksOnNothingInteractive()
    {
        _client.OnNativeClick(null, 1, 1, 100, 100, 0);
        _client.OnNativeClick(DialogButton() with { Interactive = false }, 1, 1, 100, 100, 5000);

        var events = await Events();
        Assert.DoesNotContain(events, e => e.GetProperty("event").GetString() == "$autocapture");
        Assert.Contains(events, e => e.GetProperty("event").GetString() == "$$heatmap");
    }

    [Fact]
    public async Task TracksScreensOnceWhileTheyStayCurrent()
    {
        _client.OnScreenElementVisible(_label, "Orders");
        _client.OnScreenElementVisible(_label, "Orders");

        var screens = (await Events()).Where(e => e.GetProperty("event").GetString() == "$screen").ToList();
        Assert.Equal("Orders", Assert.Single(screens).GetProperty("properties").GetProperty("$screen_name").GetString());
    }

    public void Dispose()
    {
        _client.Dispose();
        _handler.Dispose();
    }
}

public sealed class TheMauiClient : IDisposable
{
    readonly RecordingHandler _handler = new();
    readonly string _directory = Path.Combine(Path.GetTempPath(), "posthog-maui-tests", Guid.NewGuid().ToString("N"));
    readonly List<PostHogMauiClient> _clients = [];
    IPostHogStorage? _storage;

    PostHogMauiClient Client(Action<PostHogMauiOptions>? configure = null, string? remoteConfig = null, (string?, string?)? version = null)
    {
        var options = new PostHogMauiOptions { ProjectToken = "phc_test", StorageDirectory = _directory };
        configure?.Invoke(options);
        var client = new PostHogMauiClient(options, appOptions =>
        {
            _storage = appOptions.Storage;
            if (remoteConfig is not null)
            {
                appOptions.Storage!.SetValue(PostHogAppClient.RemoteConfigKey, remoteConfig);
            }
            appOptions.FlushAt = 10_000;
            appOptions.FlushInterval = appOptions.HeatmapFlushInterval = TimeSpan.FromHours(1);
            return new PostHogAppClient(appOptions, _handler, TimeProvider.System, null);
        });
        client.AppVersion = () => version ?? ("1.0", "100");
        _clients.Add(client);
        return client;
    }

    async Task<List<JsonElement>> Events(PostHogMauiClient client)
    {
        await client.FlushAsync();
        return _handler.BatchEvents();
    }

    static JsonElement Single(List<JsonElement> events, string name) =>
        events.Single(e => e.GetProperty("event").GetString() == name).GetProperty("properties");

    [Fact]
    public async Task SendsInstallThenUpdateWithOnlyThePreviousVersions()
    {
        using (var first = Client())
        {
            first.Start();
            await first.App.ReloadRemoteConfigAsync(); // its save must not race the second client reading the state file
            var events = await Events(first);
            Assert.False(Single(events, "Application Installed").TryGetProperty("version", out _));
            var opened = Single(events, "Application Opened");
            Assert.False(opened.GetProperty("from_background").GetBoolean());
            Assert.False(opened.TryGetProperty("build", out _));
        }
        lock (_handler.Requests)
        {
            _handler.Requests.Clear(); // a config request from the first client may still be recording
        }

        var second = Client(version: ("1.1", "110"));
        second.Start();

        var updated = Single(await Events(second), "Application Updated");
        Assert.Equal("1.0", updated.GetProperty("previous_version").GetString());
        Assert.Equal("100", updated.GetProperty("previous_build").GetString());
        Assert.False(updated.TryGetProperty("version", out _));
        Assert.False(updated.TryGetProperty("build", out _));
    }

    [Fact]
    public void RemembersNoVersionWhileOptedOut()
    {
        var client = Client();
        client.OptOut();

        client.Start();

        Assert.Null(_storage!.GetValue("app_version"));
        Assert.Null(_storage.GetValue("app_build"));
    }

    [Fact]
    public async Task StartsDespiteStorageErrors()
    {
        var client = Client();
        Directory.CreateDirectory(Path.Combine(_directory, "posthog-state.json.tmp")); // every save now fails

        client.Start();

        Assert.Contains(await Events(client), e => e.GetProperty("event").GetString() == "Application Installed");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task KeepsTheReplayDecisionWhenStartedOrStoppedWhileOptedOut(bool enabled)
    {
        const string config = """{"sessionRecording": {"endpoint": "/s/"}}""";
        _handler.RemoteConfig = config; // OptIn loads the live config; the same one keeps the decision about the local switch
        var client = Client(o => o.SessionReplay.Enabled = enabled, remoteConfig: config);
        Assert.Equal(enabled, client.ShouldRecord);

        client.OptOut();
        if (enabled)
        {
            client.StopSessionReplay();
        }
        else
        {
            client.StartSessionReplay();
        }
        client.OptIn();
        await client.App.ReloadRemoteConfigAsync(); // joins the load OptIn started

        Assert.Equal(enabled, client.ShouldRecord);
    }

    [Theory]
    [InlineData("""{"sessionRecording": false}""")]
    [InlineData("""{"sessionRecording": {"masking": {"mobile": {"maskAllText": true}}}}""")]
    public async Task OptInHoldsSnapshotsUntilTheLiveConfigIsApplied(string live)
    {
        var gate = new TaskCompletionSource<bool>();
        _handler.Gate = gate.Task;
        _handler.RemoteConfig = live;
        var client = Client(
            o =>
            {
                o.SessionReplay.Enabled = true;
                o.SessionReplay.MaskAllTextInputs = false; // with the local flag on, the remote one changes nothing
            },
            remoteConfig: """{"sessionRecording": {}}""");
        client.OptOut();
        client.Start();
        var loaded = new TaskCompletionSource();
        client.App.RemoteConfigLoaded += (_, _) => loaded.TrySetResult();
        Task flushDuringOptIn = Task.CompletedTask;
        client.App.SessionChanged += (_, _) =>
        {
            // A frame recorded under the cached config as soon as capture is back on.
            client.App.CaptureSnapshot([new PostHog.Replay.RRMetaEvent(1, 1, 1, "")], client.SessionId!, client.App.MaskingGeneration);
            flushDuringOptIn = client.FlushAsync();
        };

        client.OptIn();
        await Task.WhenAny(flushDuringOptIn, Task.Delay(TimeSpan.FromMilliseconds(200))); // bounded: sends wait on the gate
        _handler.Gate = null;
        gate.SetResult(true);
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await flushDuringOptIn.WaitAsync(TimeSpan.FromSeconds(5));
        await client.FlushAsync();

        Assert.DoesNotContain(_handler.Requests, r => r.Path == "/s/");
    }

    [Theory]
    [InlineData("""{"sessionRecording": false}""", """{"sessionRecording": {}}""", true, false)]
    [InlineData("""{"sessionRecording": {}}""", """{"sessionRecording": false}""", false, false)]
    [InlineData("""{"sessionRecording": {}}""", """{"sessionRecording": {"masking": {"mobile": {"maskAllText": true}}}}""", true, true)]
    public async Task ReplacesTheCachedRemoteConfigWithTheLiveOneAtStart(string cached, string live, bool shouldRecord, bool remoteMaskAllText)
    {
        _handler.RemoteConfig = live;
        var client = Client(remoteConfig: cached); // replay off by default, started at runtime
        var loaded = new TaskCompletionSource();
        client.App.RemoteConfigLoaded += (_, _) => loaded.TrySetResult();

        client.Start();
        client.StartSessionReplay();
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(shouldRecord, client.ShouldRecord);
        Assert.Equal(remoteMaskAllText, client.App.RemoteMaskAllText);
        Assert.Single(_handler.Requests, r => r.Path == "/array/phc_test/config"); // once per process
    }

    [Fact]
    public void LoadsNoRemoteConfigWhileOptedOut()
    {
        var client = Client();
        client.OptOut();

        client.Start();
        client.StartSessionReplay();

        Assert.DoesNotContain(_handler.Requests, r => r.Path == "/array/phc_test/config");
    }

    [Fact]
    public async Task SendsNoScreenForContainerPages()
    {
        var previous = Application.Current;
        var application = new Application();
        Application.Current = application;
        try
        {
            var client = Client();
            client.Start();

            RaisePageAppearing(application, new Shell());
            RaisePageAppearing(application, new NavigationPage());
            RaisePageAppearing(application, new FlyoutPage { Flyout = new ContentPage { Title = "Menu" }, Detail = new ContentPage() });
            RaisePageAppearing(application, new CheckoutPage());

            var screens = (await Events(client)).Where(e => e.GetProperty("event").GetString() == "$screen");
            Assert.Equal([nameof(CheckoutPage)], screens.Select(e => e.GetProperty("properties").GetProperty("$screen_name").GetString()));
        }
        finally
        {
            Application.Current = previous;
        }
    }

    [Fact]
    public void HooksScreensOnceTheApplicationExistsAndUnhooksOnDispose()
    {
        var previous = Application.Current;
        Application.Current = null;
        try
        {
            var client = Client();
            client.Start(); // during app build, before the application exists
            var application = new Application();
            Application.Current = application;

            client.OnForeground(); // iOS and Mac Catalyst activation
            RaisePageAppearing(application, new CheckoutPage());
            Assert.Equal(nameof(CheckoutPage), client.CurrentScreen);

            client.Dispose();
            RaisePageAppearing(application, new ContentPage());
            Assert.Equal(nameof(CheckoutPage), client.CurrentScreen);
        }
        finally
        {
            Application.Current = previous;
        }
    }

    [Fact]
    public void NamespacesTheDefaultStorageDirectoryByASafeProjectToken()
    {
        var root = Path.Combine("data");

        Assert.Equal(Path.Combine(root, "posthog", "phc_abc-1"), PostHogMauiClient.DefaultStorageDirectory(root, "phc_abc-1"));
        Assert.Equal(Path.Combine(root, "posthog", "_____x"), PostHogMauiClient.DefaultStorageDirectory(root, "../\\:x"));
        Assert.NotEqual(PostHogMauiClient.DefaultStorageDirectory(root, "phc_a"), PostHogMauiClient.DefaultStorageDirectory(root, "phc_b"));
    }

    sealed class CheckoutPage : ContentPage;

    // Application raises PageAppearing from internal code when a page appears; there is no public way to raise it.
    static void RaisePageAppearing(Application application, Page page) =>
        typeof(Application).GetMethod("OnPageAppearing", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(application, [page]);

    public void Dispose()
    {
        foreach (var client in _clients)
        {
            client.Dispose();
        }
        _handler.Dispose();
    }
}
