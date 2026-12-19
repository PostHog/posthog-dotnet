#if !WINDOWS && !ANDROID
namespace PostHog.Maui.Internal;

#pragma warning disable CA1822 // Same instance surface as the Windows implementation.

/// <summary>
/// Platforms without screenshot replay or pointer capture yet (iOS, Mac Catalyst): events, identity,
/// lifecycle and screens work; replay, autocapture and heatmaps don't capture.
/// </summary>
internal sealed class PlatformIntegration(PostHogMauiClient client)
{
    public bool IsReplayRunning => false;

    public void StartReplay() => _ = client;

    public void StopReplay()
    {
    }

    public void Dispose()
    {
    }
}
#pragma warning restore CA1822
#endif
