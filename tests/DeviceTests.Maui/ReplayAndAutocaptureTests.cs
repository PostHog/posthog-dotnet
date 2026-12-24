using static DeviceTests.Maui.Harness;

namespace DeviceTests.Maui;

/// <summary>Screenshot replay on a real window: capture, masks, dialogs and popup windows.</summary>
public class TheReplayCapture
{
    [Fact]
    public async Task CapturesTheWindowWithItsInputsMasked()
    {
        var box = new BoxView { Color = Colors.Red, WidthRequest = 200, HeightRequest = 80, HorizontalOptions = LayoutOptions.Start };
        var password = new Entry { IsPassword = true, Text = "hunter2", WidthRequest = 300, HorizontalOptions = LayoutOptions.Start };
        var name = new Entry { Text = "Jane Doe", WidthRequest = 300, HorizontalOptions = LayoutOptions.Start };
        await ShowAsync(new VerticalStackLayout { Padding = 20, Spacing = 20, Children = { box, password, name } });

        var main = (await GrabAsync())[0];

        var red = PixelAt(main, (await Native.BoundsInWindowAsync(box)).Center.X, (await Native.BoundsInWindowAsync(box)).Center.Y);
        Assert.True(red.R > 180 && red.G < 90 && red.B < 90, $"expected red, got {red}");
        Assert.True(IsMasked(main, await Native.BoundsInWindowAsync(password)), "password not masked");
        Assert.True(IsMasked(main, await Native.BoundsInWindowAsync(name)), "text input not masked with MaskAllTextInputs");
    }

    [Fact]
    public async Task CapturesThePromptDialogWithItsInputMasked()
    {
        await ShowAsync(new Label { Text = "Prompt", Margin = 20 });
        await OnUi(() => _ = Host.DisplayPromptAsync("Rename", "New name", initialValue: "Jane Doe"));
        await Task.Delay(1500);
        try
        {
            var shots = await GrabAsync();
            var input = await Native.DialogInputAsync();

            Assert.True(IsMasked(shots[0], input), "dialog text input not masked");
        }
        finally
        {
            await Native.DismissDialogAsync();
        }
    }

    [Fact]
    public async Task CapturesHardwareDrawnContentInADialog()
    {
        await ShowAsync(new Label { Text = "Texture", Margin = 20 });
        if (await Native.ShowHardwareContentDialogAsync() is not { } content)
        {
            return; // Android only: there, dialogs are captured apart from the activity window
        }
        try
        {
            var shots = await GrabAsync();

            var red = PixelAt(shots[0], content.Center.X, content.Center.Y);
            Assert.True(red.R > 180 && red.G < 90 && red.B < 90, $"expected the TextureView's red, got {red}");
        }
        finally
        {
            await Native.DismissDialogAsync();
        }
    }

    [Fact]
    public async Task CapturesTheDropDownWindowOfAPicker()
    {
        var picker = new Picker { Title = "Plan", ItemsSource = new[] { "Free", "Pro", "Team" }, WidthRequest = 300, HorizontalOptions = LayoutOptions.Start, Margin = 20 };
        await ShowAsync(picker);
        var options = (await Client()).Options.SessionReplay;
        options.MaskAllTextInputs = false; // this checks the window crop; masked item text would read as black margin
        await Native.OpenDropDownAsync(picker);
        try
        {
            var shots = await GrabAsync();

            if (await Native.CompositedDropDownAsync() is { } list)
            {
                // Android: the picker dialog is drawn onto the activity frame, over the page the window manager dims.
                Assert.Single(shots);
                var inside = PixelAt(shots[0], list.Center.X, list.Center.Y);
                var outside = PixelAt(shots[0], list.X / 2, list.Center.Y);
                Assert.True(inside.R + inside.G + inside.B > outside.R + outside.G + outside.B + 60, $"the dialog is not in the frame: {inside} inside, {outside} beside it");
            }
            else
            {
                Assert.True(shots.Count >= 2, $"expected the drop-down window next to the app window, got {shots.Count} shot(s)");
                Assert.NotNull(shots[^1].Base64);
                var dropDown = shots[^1];
                Assert.True(dropDown.Bounds.Height > 20, "the drop-down window has no size");
                // Cropped to the drop-down: the window's black margin (room for a shadow) isn't sent.
                double w = dropDown.Bounds.Width, h = dropDown.Bounds.Height;
                foreach (var (x, y) in new[] { (2.0, h / 2), (w - 3, h / 2), (w / 2, 2.0), (w / 2, h - 3) })
                {
                    Assert.False(IsBlack(PixelAt(dropDown, x, y)), $"black margin at ({x:F0}, {y:F0}) of the {w:F0}x{h:F0} drop-down");
                }
            }
        }
        finally
        {
            options.MaskAllTextInputs = true;
            await Native.CloseDropDownAsync(picker);
            await Task.Delay(800);
        }
    }
}

/// <summary>Taps and clicks through the platform's input path into <c>$autocapture</c>.</summary>
public class TheAutocapture
{
    [Fact]
    public async Task CapturesTapsOnPageElements()
    {
        var save = new Button { Text = "Save", AutomationId = "save", HorizontalOptions = LayoutOptions.Start, Margin = 20 };
        await ShowAsync(save);
        await EventsAsync();

        var center = (await Native.BoundsInWindowAsync(save)).Center;
        await Native.TapAsync(center.X, center.Y);

        var autocapture = Assert.Single(await EventsAsync(), e => e.GetProperty("event").GetString() == "$autocapture");
        Assert.StartsWith("Button:attr__id=\"save\"", Property(autocapture, "$elements_chain"), StringComparison.Ordinal);
        Assert.Equal("Save", Property(autocapture, "$el_text"));
    }

    [Fact]
    public async Task CapturesTapsOnDialogButtons()
    {
        await ShowAsync(new Label { Text = "Alert", Margin = 20 });
        await EventsAsync();
        var closed = await OnUi(() => Host.DisplayAlertAsync("Saved", "Your changes were saved.", "OK"));
        await Task.Delay(1500);

        await Native.TapDialogButtonAsync("OK");
        await closed.WaitAsync(TimeSpan.FromSeconds(5));

        var autocapture = Assert.Single(await EventsAsync(), e => e.GetProperty("event").GetString() == "$autocapture");
        Assert.Equal("OK", Property(autocapture, "$el_text"), StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Button", Property(autocapture, "$elements_chain"), StringComparison.Ordinal);
    }
}
