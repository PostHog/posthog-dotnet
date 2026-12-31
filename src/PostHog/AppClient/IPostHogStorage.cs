namespace PostHog;

/// <summary>
/// Saves the state of a <see cref="PostHogAppClient"/> between app runs: the anonymous and identified distinct ids,
/// <c>$device_id</c>, registered super properties, the opt-out flag and the last remote config.
/// Implementations must be thread-safe.
/// </summary>
public interface IPostHogStorage
{
    /// <summary>Returns the value saved for <paramref name="key"/>, or <c>null</c>.</summary>
    /// <param name="key">The key.</param>
    string? GetValue(string key);

    /// <summary>Saves <paramref name="value"/> for <paramref name="key"/>. A <c>null</c> value removes the key.</summary>
    /// <param name="key">The key.</param>
    /// <param name="value">The value, or <c>null</c> to remove it.</param>
    void SetValue(string key, string? value);
}
