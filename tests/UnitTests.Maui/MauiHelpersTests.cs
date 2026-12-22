using Microsoft.Maui.Controls;
using Microsoft.Maui.Graphics;
using PostHog.Maui;
using PostHog;
using PostHog.Maui.Internal;
using UnitTests.Fakes;

namespace PostHogMauiTests;

public class TheElementsChain
{
    [Fact]
    public void DescribesTheTargetAndItsAncestorsLikePostHogJs()
    {
        var button = new Button { AutomationId = "save", Text = "Save \"now\"" };
        var page = new ContentPage { Content = new VerticalStackLayout { new Label(), button } };

        var chain = ElementsChain.Build(button, captureText: false);

        Assert.Equal(
            "Button:attr__id=\"save\"attr_id=\"save\"nth-child=\"2\"nth-of-type=\"1\";"
            + "VerticalStackLayout:nth-child=\"1\"nth-of-type=\"1\";"
            + "ContentPage:nth-child=\"1\"nth-of-type=\"1\"",
            chain);
        Assert.NotNull(page);
    }

    [Fact]
    public void IncludesTextOnlyWhenAllowed()
    {
        var button = new Button { Text = "Save \"now\"" };
        _ = new ContentPage { Content = new VerticalStackLayout { new Button(), button } };

        var chain = ElementsChain.Build(button, captureText: true);

        Assert.StartsWith("Button:nth-child=\"2\"nth-of-type=\"2\"text=\"Save \\\"now\\\"\";", chain, StringComparison.Ordinal);
        Assert.DoesNotContain("text=", ElementsChain.Build(button, captureText: false), StringComparison.Ordinal);
    }

    [Fact]
    public void TreatsControlsAndTapTargetsAsInteractive()
    {
        var label = new Label();
        var tappable = new Grid { label };
        tappable.GestureRecognizers.Add(new TapGestureRecognizer());
        var plain = new Label();
        _ = new ContentPage { Content = new VerticalStackLayout { tappable, plain } };

        Assert.True(ElementsChain.IsInteractive(label));
        Assert.True(ElementsChain.IsInteractive(new Button()));
        Assert.True(ElementsChain.IsInteractive(new Entry()));
        Assert.False(ElementsChain.IsInteractive(plain));
    }
}

public class TheRageClickDetector
{
    [Fact]
    public void FlagsTheThirdQuickClickInPlace()
    {
        var detector = new RageClickDetector();

        Assert.False(detector.IsRageClick(100, 100, 0));
        Assert.False(detector.IsRageClick(110, 105, 400));
        Assert.True(detector.IsRageClick(105, 110, 800));
        Assert.False(detector.IsRageClick(105, 110, 900)); // fires once, like posthog-js
    }

    [Fact]
    public void IgnoresSlowOrDistantClicks()
    {
        var slow = new RageClickDetector();
        Assert.False(slow.IsRageClick(0, 0, 0));
        Assert.False(slow.IsRageClick(0, 0, 1000));
        Assert.False(slow.IsRageClick(0, 0, 1500));

        var distant = new RageClickDetector();
        Assert.False(distant.IsRageClick(0, 0, 0));
        Assert.False(distant.IsRageClick(20, 10, 100)); // 30 px Manhattan: not within
        Assert.False(distant.IsRageClick(20, 10, 200));
    }
}

public class TheScreenNames
{
    sealed class SchedulePage : ContentPage;

    [Fact]
    public void UsesTheNearestNamedAncestorThenThePageType()
    {
        var named = new Button();
        var section = new VerticalStackLayout { named };
        PostHogScreen.SetName(section, "Schedule/Day");
        var unnamed = new Button();
        _ = new SchedulePage { Content = new VerticalStackLayout { section, unnamed } };

        Assert.Equal("Schedule/Day", ScreenNames.Resolve(named, null));
        Assert.Equal("SchedulePage", ScreenNames.Resolve(unnamed, null));
        Assert.Equal("Custom", ScreenNames.Resolve(unnamed, _ => "Custom"));
        Assert.Equal("SchedulePage", ScreenNames.Resolve(unnamed, _ => null));
    }

    [Fact]
    public void BuildsHeatmapUrlsFromThePrefix()
    {
        Assert.Equal(
            "https://desktop.example.com/Schedule%2FDay",
            ScreenNames.HeatmapUrl(new Uri("https://desktop.example.com/"), "Schedule/Day").AbsoluteUri);
    }
}

public class TheMaskRules
{
    static PostHogMauiOptions Options(bool maskInputs = false, bool maskImages = false, Func<Element, bool>? resolver = null)
    {
        var options = new PostHogMauiOptions { MaskResolver = resolver };
        options.SessionReplay.MaskAllTextInputs = maskInputs;
        options.SessionReplay.MaskAllImages = maskImages;
        return options;
    }

    [Fact]
    public void AlwaysMasksPasswords()
    {
        Assert.True(MaskRules.IsMasked(new Entry { IsPassword = true }, Options()));
        var optedOut = new Entry { IsPassword = true };
        PostHogMask.SetIsMasked(optedOut, false);
        Assert.True(MaskRules.IsMasked(optedOut, Options()));
        Assert.False(MaskRules.IsMasked(new Entry(), Options()));
    }

    [Fact]
    public void MasksMarkedResolvedAndMaskAllElements()
    {
        var marked = new Label();
        PostHogMask.SetIsMasked(marked, true);
        var exempt = new Entry();
        PostHogMask.SetIsMasked(exempt, false);

        Assert.True(MaskRules.IsMasked(marked, Options()));
        Assert.True(MaskRules.IsMasked(new Label { AutomationId = "ssn" }, Options(resolver: e => e.AutomationId == "ssn")));
        Assert.True(MaskRules.IsMasked(new Editor(), Options(maskInputs: true)));
        Assert.False(MaskRules.IsMasked(exempt, Options(maskInputs: true)));
        Assert.True(MaskRules.IsMasked(new Image(), Options(maskImages: true)));
        Assert.False(MaskRules.IsMasked(new Image(), Options()));
    }

    [Fact]
    public void RemoteMaskAllFlagsMaskEvenWhenLocalOnesAreOff()
    {
        var options = Options();
        options.ProjectToken = "phc_test";
        options.StorageDirectory = Path.Combine(Path.GetTempPath(), "posthog-maui-tests", Guid.NewGuid().ToString("N"));
        var client = new PostHogMauiClient(options, appOptions =>
        {
            appOptions.Storage!.SetValue(PostHogAppClient.RemoteConfigKey, """{"sessionRecording": {"masking": {"mobile": {"maskAllText": true, "maskAllImages": true}}}}""");
            return new PostHogAppClient(appOptions, new RecordingHandler(), TimeProvider.System, null);
        });
        using (client)
        {
            Assert.True(client.MaskAllText);
            Assert.True(client.MaskAllImages);
            Assert.True(MaskRules.IsMasked(new Entry(), options, client.MaskAllText, client.MaskAllImages));
            Assert.True(MaskRules.IsMasked(new Image(), options, client.MaskAllText, client.MaskAllImages));
        }
    }

    [Theory]
    [InlineData((int)NativeKind.PasswordInput, false, false, true)]
    [InlineData((int)NativeKind.TextInput, false, false, false)]
    [InlineData((int)NativeKind.TextInput, true, false, true)]
    [InlineData((int)NativeKind.Image, false, false, false)]
    [InlineData((int)NativeKind.Image, false, true, true)]
    [InlineData((int)NativeKind.Other, true, true, false)]
    [InlineData((int)NativeKind.Text, false, true, false)]
    [InlineData((int)NativeKind.Text, true, false, true)]
    [InlineData((int)NativeKind.WebView, false, false, false)]
    [InlineData((int)NativeKind.WebView, true, false, true)]
    [InlineData((int)NativeKind.WebView, false, true, true)]
    public void MasksNativeViewsByKindAndTheMaskAllOptions(int kind, bool maskAllText, bool maskAllImages, bool masked) =>
        Assert.Equal(masked, MaskRules.IsMasked((NativeKind)kind, maskAllText, maskAllImages));

    [Fact]
    public void FindsMaskedAncestors()
    {
        var button = new Button { Text = "Pay 120 USD" };
        var panel = new VerticalStackLayout { button };
        PostHogMask.SetIsMasked(panel, true);

        Assert.True(MaskRules.IsMaskedOrInsideMasked(button, Options(), false, false));
        Assert.False(MaskRules.IsMaskedOrInsideMasked(new Button(), Options(), false, false));
    }

    [Fact]
    public void CollectsRectanglesOfVisibleMaskedElementsOnly()
    {
        var password = new Entry { IsPassword = true };
        var hidden = new Entry { IsPassword = true, IsVisible = false };
        var inner = new Entry { IsPassword = true };
        var maskedPanel = new VerticalStackLayout { inner };
        PostHogMask.SetIsMasked(maskedPanel, true);
        var page = new ContentPage { Content = new VerticalStackLayout { password, hidden, maskedPanel, new Label() } };
        var bounds = new Dictionary<VisualElement, Rect>
        {
            [password] = new(10, 20, 200, 30),
            [hidden] = new(0, 0, 1, 1),
            [maskedPanel] = new(0, 60, 300, 100),
            [inner] = new(0, 60, 300, 30),
        };

        var masks = new List<Rect>();
        MaskRules.Collect(page, Options(), false, false, e => bounds.TryGetValue(e, out var r) ? r : null, masks);

        Assert.Equal([new Rect(10, 20, 200, 30), new Rect(0, 60, 300, 100)], masks);
    }
}
