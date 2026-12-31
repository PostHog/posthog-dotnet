namespace PostHog.Maui;

/// <summary>The PostHog client of a MAUI app. Registered as a singleton by <see cref="MauiAppBuilderExtensions.UsePostHog"/>.</summary>
public interface IPostHogMauiClient
{
    /// <summary>The distinct id events are sent with. Hand it to embedded web views (posthog-js <c>bootstrap.distinctID</c>).</summary>
    string DistinctId { get; }

    /// <summary>The current session id. Hand it to embedded web views (posthog-js <c>bootstrap.sessionID</c>).</summary>
    string? SessionId { get; }

    /// <summary>Identifies the user. Sends <c>$identify</c> with <c>$anon_distinct_id</c>.</summary>
    /// <param name="distinctId">The user's id.</param>
    /// <param name="personProperties">Optional person properties to set.</param>
    void Identify(string distinctId, IReadOnlyDictionary<string, object>? personProperties = null);

    /// <summary>Call on logout: new anonymous id, new session, no registered properties.</summary>
    void Reset();

    /// <summary>Adds a saved super property.</summary>
    /// <param name="key">The property name.</param>
    /// <param name="value">The value.</param>
    void Register(string key, object value);

    /// <summary>Removes a super property.</summary>
    /// <param name="key">The property name.</param>
    void Unregister(string key);

    /// <summary>Captures an event.</summary>
    /// <param name="eventName">The event name.</param>
    /// <param name="properties">Optional properties.</param>
    void Capture(string eventName, IReadOnlyDictionary<string, object>? properties = null);

    /// <summary>Captures <c>$screen</c>.</summary>
    /// <param name="screenName">The screen name.</param>
    /// <param name="properties">Optional properties.</param>
    void Screen(string screenName, IReadOnlyDictionary<string, object>? properties = null);

    /// <summary>Stops all capture, saved across restarts.</summary>
    void OptOut();

    /// <summary>Resumes capture.</summary>
    void OptIn();

    /// <summary>Whether the user opted out.</summary>
    bool IsOptedOut { get; }

    /// <summary>Whether screenshots are being recorded now.</summary>
    bool IsSessionReplayActive { get; }

    /// <summary>Turns session replay on. Remote config must still allow it.</summary>
    void StartSessionReplay();

    /// <summary>Turns session replay off.</summary>
    void StopSessionReplay();

    /// <summary>Sends queued events now.</summary>
    Task FlushAsync();
}
