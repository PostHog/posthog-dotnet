using PostHog.Api;
using PostHog.Versioning;

namespace PostHog;

/// <summary>
/// Options for <see cref="PostHogAppClient"/>, the client-side (desktop and mobile app) mode of the SDK.
/// </summary>
public sealed class PostHogAppOptions
{
    /// <summary>The project token (<c>phc_...</c>). Required.</summary>
    public string? ProjectToken { get; set; }

    /// <summary>The PostHog ingestion host. Defaults to <c>https://us.i.posthog.com</c>.</summary>
    public Uri HostUrl { get; set; } = new("https://us.i.posthog.com");

    /// <summary>
    /// The directory for the event queues and the default <see cref="Storage"/>.
    /// Defaults to <c>%LOCALAPPDATA%/PostHog/&lt;project token&gt;</c>.
    /// </summary>
    public string? StorageDirectory { get; set; }

    /// <summary>Where identity, super properties, opt-out and remote config are saved. Defaults to a <see cref="FilePostHogStorage"/>.</summary>
    public IPostHogStorage? Storage { get; set; }

    /// <summary>Called for every event except <c>$snapshot</c> before it is queued. Return <c>null</c> to drop the event.</summary>
    public Func<CapturedEvent, CapturedEvent?>? BeforeSend { get; set; }

    /// <summary>Properties added to every event (for example the app and device context). Not saved.</summary>
    public Dictionary<string, object> SuperProperties { get; init; } = new();

    /// <summary>The <c>$lib</c> sent with every event. Platform integrations set their own name.</summary>
    public string LibraryName { get; set; } = "posthog-dotnet";

    /// <summary>The <c>$lib_version</c> sent with every event.</summary>
    public string LibraryVersion { get; set; } = VersionConstants.Version;

    /// <summary>Queued events that trigger a flush. Defaults to 20, as in posthog-android.</summary>
    public int FlushAt { get; set; } = 20;

    /// <summary>How often queued events are sent. Defaults to 30 seconds, as in posthog-android.</summary>
    public TimeSpan FlushInterval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The most events kept on disk. When full, the oldest are dropped. Defaults to 1000.</summary>
    public int MaxQueueSize { get; set; } = 1000;

    /// <summary>The most events sent in one <c>/batch</c> request. Defaults to 50.</summary>
    public int MaxBatchSize { get; set; } = 50;

    /// <summary>The most <c>$snapshot</c> events sent in one request. Screenshots are large, so defaults to 10.</summary>
    public int MaxSnapshotBatchSize { get; set; } = 10;

    /// <summary>The most <c>$snapshot</c> events kept on disk. Defaults to 500.</summary>
    public int MaxSnapshotQueueSize { get; set; } = 500;

    /// <summary>How often buffered heatmap points are sent as one <c>$$heatmap</c> event. Defaults to 5 seconds, as in posthog-js.</summary>
    public TimeSpan HeatmapFlushInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>How long dispose and process exit may spend sending queued events. Defaults to 3 seconds.</summary>
    public TimeSpan ShutdownFlushTimeout { get; set; } = TimeSpan.FromSeconds(3);
}
