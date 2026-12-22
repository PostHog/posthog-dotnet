namespace PostHog.Maui.Internal;

/// <summary>What a native (non-MAUI) view is, for masking views in dialogs and popups.</summary>
internal enum NativeKind
{
    Other,
    TextInput,
    PasswordInput,
    Image,

    /// <summary>Displayed text: a label, button or list item.</summary>
    Text,

    /// <summary>A web view, whose content can hold any text or image.</summary>
    WebView,
}

internal static class MaskRules
{
    /// <summary>
    /// Masking for native views outside the MAUI tree (dialogs, popups). <see cref="PostHogMask"/> and the mask
    /// resolver can't reach them, so only the mask-all options and passwords apply. As in posthog-android and
    /// posthog-ios, masking text masks all text, and a web view is masked when either option is on.
    /// </summary>
    public static bool IsMasked(NativeKind kind, bool maskAllText, bool maskAllImages) => kind switch
    {
        NativeKind.PasswordInput => true,
        NativeKind.TextInput or NativeKind.Text => maskAllText,
        NativeKind.Image => maskAllImages,
        NativeKind.WebView => maskAllText || maskAllImages,
        _ => false,
    };

    public static bool IsMasked(Element element, PostHogMauiOptions options)
        => IsMasked(element, options, options.SessionReplay.MaskAllTextInputs, options.SessionReplay.MaskAllImages);

    /// <param name="element">The element.</param>
    /// <param name="options">The options holding the explicit mask resolver.</param>
    /// <param name="maskAllText">The local MaskAllTextInputs, or-ed with the remote config's mobile maskAllText.</param>
    /// <param name="maskAllImages">The local MaskAllImages, or-ed with the remote config's mobile maskAllImages.</param>
    public static bool IsMasked(Element element, PostHogMauiOptions options, bool maskAllText, bool maskAllImages)
    {
        if (element is Entry { IsPassword: true })
        {
            return true;
        }
        if (element.IsSet(PostHogMask.IsMaskedProperty))
        {
            // An explicit false opts the element out of the mask-all options below.
            return PostHogMask.GetIsMasked(element) || options.MaskResolver?.Invoke(element) == true;
        }
        return options.MaskResolver?.Invoke(element) == true
               || (maskAllText && element is InputView)
               || (maskAllImages && element is Image or ImageButton);
    }

    /// <summary>Whether the element or any of its ancestors is masked, so its text must not leave the device.</summary>
    public static bool IsMaskedOrInsideMasked(Element element, PostHogMauiOptions options, bool maskAllText, bool maskAllImages)
    {
        for (var current = element; current is not null; current = current.Parent)
        {
            if (IsMasked(current, options, maskAllText, maskAllImages))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Adds the bounds of every visible masked element under <paramref name="root"/>. A masked element covers its
    /// children, so they are not visited.
    /// </summary>
    public static void Collect(IVisualTreeElement root, PostHogMauiOptions options, bool maskAllText, bool maskAllImages, Func<VisualElement, Rect?> bounds, List<Rect> masks)
    {
        if (root is VisualElement { IsVisible: false })
        {
            return;
        }
        if (root is VisualElement element && IsMasked(element, options, maskAllText, maskAllImages))
        {
            if (bounds(element) is { } rect)
            {
                masks.Add(rect);
            }
            return;
        }
        foreach (var child in root.GetVisualChildren())
        {
            Collect(child, options, maskAllText, maskAllImages, bounds, masks);
        }
    }
}
