namespace PostHog.Maui.Internal;

internal static class ScreenNames
{
    /// <summary>
    /// The custom resolver's name, else the nearest ancestor with <see cref="PostHogScreen.NameProperty"/>, else the
    /// nearest page's type name.
    /// </summary>
    public static string? Resolve(Element? element, Func<Element, string?>? resolver)
    {
        if (element is null)
        {
            return null;
        }
        if (resolver?.Invoke(element) is { Length: > 0 } custom)
        {
            return custom;
        }
        for (var e = element; e is not null; e = e.Parent)
        {
            if (PostHogScreen.GetName(e) is { Length: > 0 } name)
            {
                return name;
            }
        }
        for (var e = element; e is not null; e = e.Parent)
        {
            if (e is Page page)
            {
                return page.GetType().Name;
            }
        }
        return null;
    }

    public static Uri HeatmapUrl(Uri prefix, string? screenName) =>
        new(prefix, Uri.EscapeDataString(screenName ?? "unknown"));
}
