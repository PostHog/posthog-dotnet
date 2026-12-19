using PostHog.Maui;

namespace PostHog.Maui.Sample;

public static class MauiProgram
{
    public static MauiApp CreateMauiApp()
    {
        var builder = MauiApp.CreateBuilder();
        builder.UseMauiApp<App>();
        builder.UsePostHog(o =>
        {
            // POSTHOG_PROJECT_TOKEN / POSTHOG_HOST let you point the sample at your project (or a local mock).
            o.ProjectToken = Environment.GetEnvironmentVariable("POSTHOG_PROJECT_TOKEN") ?? "phc_sample";
            // On the Android emulator 10.0.2.2 is the host machine's loopback, where the local mock listens.
            o.HostUrl = new Uri(Environment.GetEnvironmentVariable("POSTHOG_HOST")
                                ?? (OperatingSystem.IsAndroid() ? "http://10.0.2.2:8765" : "https://us.i.posthog.com"));
            o.BeforeSend = e => e;
            o.DisableFeatureFlags = true;
            o.CaptureApplicationLifecycleEvents = true;
            o.CaptureScreenViews = true;
            o.MaskResolver = element => element.AutomationId == "ssn";
            o.SessionReplay.Enabled = Environment.GetEnvironmentVariable("POSTHOG_REPLAY") != "0";
            o.SessionReplay.MaskAllTextInputs = false;
            o.SessionReplay.MaskAllImages = false;
            o.SessionReplay.ThrottleDelay = TimeSpan.FromSeconds(1);
            o.SessionReplay.ScreenshotQuality = 30;
            o.Autocapture.Enabled = true;
            o.Heatmaps.Enabled = true;
            o.Heatmaps.UrlPrefix = new Uri("https://desktop.example.com/");
        });
        return builder.Build();
    }
}
