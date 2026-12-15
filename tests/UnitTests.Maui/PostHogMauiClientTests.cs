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
        PostHogScreen.SetName(section, "Schedule");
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
        var point = heatmap.GetProperty("$heatmap_data").GetProperty("https://desktop.example.com/Schedule")[0];
        Assert.Equal((40, 50, "click"), (point.GetProperty("x").GetInt32(), point.GetProperty("y").GetInt32(), point.GetProperty("type").GetString()));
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
            .GetProperty("properties").GetProperty("$heatmap_data").GetProperty("https://desktop.example.com/Schedule");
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
        _client.OnScreenElementVisible(_label, "Schedule");
        _client.OnNativeClick(DialogButton(), 40, 50, 1280, 720, 0);

        var events = await Events();
        var autocapture = events.Single(e => e.GetProperty("event").GetString() == "$autocapture").GetProperty("properties");
        Assert.Equal(
            "Button:attr__id=\"PrimaryButton\"attr_id=\"PrimaryButton\"nth-child=\"1\"nth-of-type=\"1\"text=\"OK\";Grid:nth-child=\"2\"nth-of-type=\"1\";ContentDialog:nth-child=\"1\"nth-of-type=\"1\"",
            autocapture.GetProperty("$elements_chain").GetString());
        Assert.Equal("OK", autocapture.GetProperty("$el_text").GetString());
        var heatmap = events.Single(e => e.GetProperty("event").GetString() == "$$heatmap").GetProperty("properties");
        Assert.True(heatmap.GetProperty("$heatmap_data").TryGetProperty("https://desktop.example.com/Schedule", out _));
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
        _client.OnScreenElementVisible(_label, "Schedule");
        _client.OnScreenElementVisible(_label, "Schedule");

        var screens = (await Events()).Where(e => e.GetProperty("event").GetString() == "$screen").ToList();
        Assert.Equal("Schedule", Assert.Single(screens).GetProperty("properties").GetProperty("$screen_name").GetString());
    }

    public void Dispose()
    {
        _client.Dispose();
        _handler.Dispose();
    }
}
