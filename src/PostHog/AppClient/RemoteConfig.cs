using System.Globalization;
using System.Text.Json;

namespace PostHog;

/// <summary>
/// The <c>sessionRecording</c> part of <c>/array/&lt;token&gt;/config</c>, the remote config posthog-js and
/// posthog-android load without evaluating feature flags.
/// </summary>
internal sealed record RemoteConfig(
    bool RecordingEnabled,
    string Endpoint,
    double? SampleRate,
    TimeSpan MinimumDuration,
    bool HasLinkedFlag,
    bool QuotaLimited,
    IReadOnlyList<string> EventTriggers,
    bool MaskAllText,
    bool MaskAllImages)
{
    public const string DefaultEndpoint = "/s/";

    public static RemoteConfig Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;

        var quotaLimited = root.TryGetProperty("quotaLimited", out var quota)
                           && quota.ValueKind == JsonValueKind.Array
                           && quota.EnumerateArray().Any(q => q.ValueKind == JsonValueKind.String && q.GetString() is "recordings" or "mobile_recordings");

        // sessionRecording is either false or an object.
        if (!root.TryGetProperty("sessionRecording", out var recording) || recording.ValueKind != JsonValueKind.Object)
        {
            return new RemoteConfig(false, DefaultEndpoint, null, TimeSpan.Zero, false, quotaLimited, [], false, false);
        }

        var endpoint = recording.TryGetProperty("endpoint", out var e) && e.ValueKind == JsonValueKind.String
                       && IsPathOnHost(e.GetString()!)
            ? e.GetString()!
            : DefaultEndpoint;

        double? sampleRate = null;
        if (recording.TryGetProperty("sampleRate", out var rate))
        {
            var parsed = double.NaN;
            if (rate.ValueKind == JsonValueKind.Number && rate.TryGetDouble(out var number))
            {
                parsed = number;
            }
            else if (rate.ValueKind == JsonValueKind.String
                     && double.TryParse(rate.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var fromText))
            {
                parsed = fromText;
            }
            // Malformed, non-finite and out-of-range values are ignored, as posthog-android does.
            sampleRate = parsed is >= 0 and <= 1 ? parsed : null;
        }

        // Capped at the longest session, so a huge value means "never long enough" instead of overflowing.
        var minimumDuration = recording.TryGetProperty("minimumDurationMilliseconds", out var min)
                              && min.ValueKind == JsonValueKind.Number
                              && min.TryGetDouble(out var ms)
                              && ms > 0
            ? TimeSpan.FromMilliseconds(Math.Min(ms, SessionManager.MaxDuration.TotalMilliseconds))
            : TimeSpan.Zero;

        var hasLinkedFlag = recording.TryGetProperty("linkedFlag", out var flag)
                            && flag.ValueKind is JsonValueKind.String or JsonValueKind.Object;

        var eventTriggers = recording.TryGetProperty("eventTriggers", out var triggers) && triggers.ValueKind == JsonValueKind.Array
            ? triggers.EnumerateArray().Where(t => t.ValueKind == JsonValueKind.String).Select(t => t.GetString()!).ToList()
            : [];

        // Only sessionRecording.masking.mobile applies to native replay, and only `true` has an effect (sdk-specs
        // session-replay-privacy): the server can make masking stricter, never looser.
        var mobileMasking = recording.TryGetProperty("masking", out var masking) && masking.ValueKind == JsonValueKind.Object
                            && masking.TryGetProperty("mobile", out var mobile) && mobile.ValueKind == JsonValueKind.Object
            ? mobile
            : default;
        var maskAllText = mobileMasking.ValueKind == JsonValueKind.Object
                          && mobileMasking.TryGetProperty("maskAllText", out var text) && text.ValueKind == JsonValueKind.True;
        var maskAllImages = mobileMasking.ValueKind == JsonValueKind.Object
                            && mobileMasking.TryGetProperty("maskAllImages", out var images) && images.ValueKind == JsonValueKind.True;

        return new RemoteConfig(true, endpoint, sampleRate, minimumDuration, hasLinkedFlag, quotaLimited, eventTriggers, maskAllText, maskAllImages);
    }

    /// <summary>
    /// Whether a remote snapshot endpoint is a path on the configured host. An absolute URL, a backslash or a path
    /// that becomes absolute once its leading slashes are trimmed would send snapshots and the token elsewhere.
    /// </summary>
    static bool IsPathOnHost(string endpoint) =>
        endpoint.Length > 0
        && endpoint[0] == '/'
        && endpoint.IndexOfAny(['\\']) < 0
        && Uri.TryCreate(endpoint.TrimStart('/'), UriKind.Relative, out _);

    /// <summary>
    /// posthog-js <c>sampleOnProperty</c>: a deterministic per-session decision, so every SDK sharing a session
    /// agrees.
    /// </summary>
    public static bool Sample(string sessionId, double rate)
    {
        var hash = 0;
        foreach (var c in sessionId)
        {
            hash = unchecked((hash << 5) - hash + c);
        }
        var positive = Math.Abs((long)hash);
        return positive % 100 < Math.Min(Math.Max(rate * 100, 0), 100);
    }
}
