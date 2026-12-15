namespace PostHog.Maui.Internal;

/// <summary>Tells taps from drags and scrolls: a press and release of the same pointer within a small slop.</summary>
internal sealed class TapTracker
{
    public const double SlopDips = 10;

    readonly Dictionary<long, (double X, double Y)> _presses = [];

    public void Press(long pointerId, double x, double y) => _presses[pointerId] = (x, y);

    /// <summary>Whether the release ends a tap. Coordinates are in DIPs.</summary>
    public bool Release(long pointerId, double x, double y) =>
        _presses.Remove(pointerId, out var press) && Math.Abs(x - press.X) + Math.Abs(y - press.Y) <= SlopDips;

    public void Cancel() => _presses.Clear();
}
