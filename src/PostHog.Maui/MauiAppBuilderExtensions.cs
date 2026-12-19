using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Maui.Hosting;
using Microsoft.Maui.LifecycleEvents;

namespace PostHog.Maui;

/// <summary>Registers PostHog in a MAUI app.</summary>
public static class MauiAppBuilderExtensions
{
    /// <summary>
    /// Registers <see cref="IPostHogMauiClient"/> as a singleton, starts it when the app is built, and hooks app
    /// lifecycle, screens, autocapture, heatmaps and session replay.
    /// </summary>
    /// <param name="builder">The app builder.</param>
    /// <param name="configure">Configures the options. <see cref="PostHogMauiOptions.ProjectToken"/> is required.</param>
    public static MauiAppBuilder UsePostHog(this MauiAppBuilder builder, Action<PostHogMauiOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(configure);

        var options = new PostHogMauiOptions();
        configure(options);

        builder.Services.AddSingleton<PostHogMauiClient>(sp => new PostHogMauiClient(options, sp.GetService<ILoggerFactory>()));
        builder.Services.AddSingleton<IPostHogMauiClient>(sp => sp.GetRequiredService<PostHogMauiClient>());
        builder.Services.AddSingleton<IMauiInitializeService, Initializer>();
        builder.ConfigureLifecycleEvents(events =>
        {
#if WINDOWS
            events.AddWindows(windows => windows
                .OnWindowCreated(window => PostHogMauiClient.Current?.Platform.AttachWindow(window))
                .OnVisibilityChanged((window, args) => PostHogMauiClient.Current?.Platform.OnWindowVisibilityChanged(window, args.Visible))
                .OnClosed((window, _) => PostHogMauiClient.Current?.Platform.DetachWindow(window)));
#elif ANDROID
            events.AddAndroid(android => android
                .OnResume(activity =>
                {
                    PostHogMauiClient.Current?.Platform.OnResumed(activity);
                    PostHogMauiClient.Current?.OnForeground();
                })
                .OnPause(_ => PostHogMauiClient.Current?.Platform.OnPaused())
                .OnStop(_ => PostHogMauiClient.Current?.OnBackground()));
#elif IOS || MACCATALYST
            events.AddiOS(ios => ios
                .OnActivated(_ => PostHogMauiClient.Current?.OnForeground())
                .DidEnterBackground(_ => PostHogMauiClient.Current?.OnBackground()));
#endif
        });
        return builder;
    }

#pragma warning disable CA1812 // Instantiated by dependency injection.
    sealed class Initializer : IMauiInitializeService
    {
        public void Initialize(IServiceProvider services) => services.GetRequiredService<PostHogMauiClient>().Start();
    }
#pragma warning restore CA1812
}
