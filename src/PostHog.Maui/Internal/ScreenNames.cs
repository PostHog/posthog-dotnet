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
        try
        {
            if (resolver?.Invoke(element) is { Length: > 0 } custom)
            {
                return custom;
            }
        }
#pragma warning disable CA1031 // App code must not drop the click or screen; the default name is used instead.
        catch (Exception)
#pragma warning restore CA1031
        {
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

    public static Uri HeatmapUrl(Uri prefix, string? screenName)
    {
        // Resolving against "https://app.local/mobile" would replace "mobile", so the prefix gets a trailing slash.
        var root = prefix.AbsolutePath.EndsWith('/') ? prefix : new Uri(prefix.GetLeftPart(UriPartial.Path) + "/");
        return new(root, Uri.EscapeDataString(screenName ?? "unknown"));
    }
}
