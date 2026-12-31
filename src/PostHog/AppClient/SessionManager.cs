namespace PostHog;

/// <summary>
/// Session ids as posthog-js and posthog-android define them: a UUIDv7 that rotates after 30 minutes without
/// activity or 24 hours after the session started.
/// </summary>
internal sealed class SessionManager(TimeProvider timeProvider)
{
    internal static readonly TimeSpan InactivityTimeout = TimeSpan.FromMinutes(30);
    internal static readonly TimeSpan MaxDuration = TimeSpan.FromHours(24);

    readonly object _sync = new();
    string? _sessionId;
    DateTimeOffset _startedAt;
    DateTimeOffset _lastActivity;

    /// <summary>Raised with the new session id after the session changes.</summary>
    public event Action<string?>? SessionChanged;

    /// <summary>The current session id, rotated first when it expired. Null only before the first activity.</summary>
    public string? SessionId => Resolve(markActivity: false);

    /// <summary>Returns the session id for an event, starting or rotating the session as needed, and marks activity.</summary>
    public string Touch() => Resolve(markActivity: true)!;

    /// <summary>The current session id without rotating an expired one.</summary>
    public string? CurrentId
    {
        get
        {
            lock (_sync)
            {
                return _sessionId;
            }
        }
    }

    /// <summary>Replaces the current session with a new one now, so the id is never null in between.</summary>
    /// <param name="notify">False when the caller raises the change itself, for example after releasing its own lock.</param>
    public void Rotate(bool notify = true)
    {
        string sessionId;
        lock (_sync)
        {
            var now = timeProvider.GetUtcNow();
            sessionId = _sessionId = UuidV7.New(now);
            _startedAt = now;
            _lastActivity = now;
        }
        if (notify)
        {
            SessionChanged?.Invoke(sessionId);
        }
    }

    string? Resolve(bool markActivity)
    {
        string? changedTo = null;
        var changed = false;
        string? result;
        lock (_sync)
        {
            var now = timeProvider.GetUtcNow();
            var expired = _sessionId is not null
                          && (now - _lastActivity >= InactivityTimeout || now - _startedAt >= MaxDuration);
            if ((_sessionId is null && markActivity) || expired)
            {
                _sessionId = UuidV7.New(now);
                _startedAt = now;
                _lastActivity = now;
                changed = true;
                changedTo = _sessionId;
            }
            else if (markActivity)
            {
                _lastActivity = now;
            }
            result = _sessionId;
        }
        if (changed)
        {
            SessionChanged?.Invoke(changedTo);
        }
        return result;
    }
}
