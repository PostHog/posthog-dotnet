namespace PostHog.Maui.Internal;

/// <summary>posthog-js <c>RageClick</c>: 3 clicks, each within 1 second and 30 pixels (Manhattan) of the last.</summary>
internal sealed class RageClickDetector
{
    const double ThresholdPx = 30;
    const long TimeoutMs = 1000;
    const int ClickCount = 3;

    readonly List<(double X, double Y, long Timestamp)> _clicks = [];

    public bool IsRageClick(double x, double y, long timestampMs)
    {
        if (_clicks.Count > 0)
        {
            var last = _clicks[^1];
            if (Math.Abs(x - last.X) + Math.Abs(y - last.Y) < ThresholdPx && timestampMs - last.Timestamp < TimeoutMs)
            {
                _clicks.Add((x, y, timestampMs));
                return _clicks.Count == ClickCount;
            }
        }
        _clicks.Clear();
        _clicks.Add((x, y, timestampMs));
        return false;
    }
}
