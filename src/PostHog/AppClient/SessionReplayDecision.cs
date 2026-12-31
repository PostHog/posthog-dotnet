namespace PostHog;

/// <summary>Whether remote config and sampling allow session replay for the current session.</summary>
public enum SessionReplayDecision
{
    /// <summary>Replay may record this session.</summary>
    Permitted = 0,

    /// <summary>No remote config has been loaded yet, now or in an earlier run.</summary>
    AwaitingRemoteConfig,

    /// <summary>The project has session replay turned off.</summary>
    DisabledRemotely,

    /// <summary>The project is over its mobile recordings quota.</summary>
    QuotaLimited,

    /// <summary>Replay is linked to a feature flag, and this client does not evaluate feature flags.</summary>
    LinkedFlagNotEvaluated,

    /// <summary>The project's sample rate excluded this session.</summary>
    SampledOut,

    /// <summary>The user opted out of capture.</summary>
    OptedOut,

    /// <summary>The project only records sessions in which one of its trigger events was captured, and none has been yet.</summary>
    AwaitingEventTrigger,
}
