namespace PostHog.Maui.Sample;

public sealed class App : Application
{
    protected override Window CreateWindow(IActivationState? activationState) =>
        new(new MainPage()) { Title = "PostHog MAUI Sample", Width = 1000, Height = 700 };
}
