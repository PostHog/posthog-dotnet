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

    /// <summary>
    /// Whether a native view's text must stay on the device in autocapture: text inputs, whatever the options. The
    /// mask-all options hide pixels in replay; they don't stop <see cref="PostHogAutocaptureOptions.CaptureElementText"/>.
    /// </summary>
    public static bool IsTextMasked(NativeKind kind) => kind is NativeKind.TextInput or NativeKind.PasswordInput;

    public static bool IsMasked(Element element, PostHogMauiOptions options)
        => IsMasked(element, options, options.SessionReplay.MaskAllTextInputs, options.SessionReplay.MaskAllImages);

    /// <summary>
    /// Whether replay masks the element. As in posthog-android and posthog-ios, masking text masks every control that
    /// shows text, and a web view is masked when either option is on.
    /// </summary>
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
            return PostHogMask.GetIsMasked(element) || ResolvesMasked(element, options);
        }
        return ResolvesMasked(element, options)
               || (maskAllText && ShowsText(element))
               || (maskAllImages && element is Image or ImageButton)
               || ((maskAllText || maskAllImages) && element is WebView or HybridWebView);
    }

    /// <summary>
    /// Whether autocapture must keep the element's text on the device: an input (its value is what the user typed),
    /// or masked with <see cref="PostHogMask"/> or the mask resolver. Unlike <see cref="IsMasked(Element, PostHogMauiOptions, bool, bool)"/>
    /// it ignores the mask-all options: they hide pixels in replay, while element text is its own opt-in
    /// (<see cref="PostHogAutocaptureOptions.CaptureElementText"/>), so a button's label stays capturable.
    /// </summary>
    public static bool IsTextMasked(Element element, PostHogMauiOptions options) =>
        element is InputView
        || (element.IsSet(PostHogMask.IsMaskedProperty) && PostHogMask.GetIsMasked(element))
        || ResolvesMasked(element, options);

    /// <summary>Whether the element or any of its ancestors keeps its text on the device (<see cref="IsTextMasked(Element, PostHogMauiOptions)"/>).</summary>
    public static bool IsTextMaskedOrInsideMasked(Element element, PostHogMauiOptions options)
    {
        for (var current = element; current is not null; current = current.Parent)
        {
            if (IsTextMasked(current, options))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Adds the bounds of every visible masked element under <paramref name="root"/>. A masked element masks its whole
    /// subtree, and children are still visited: a layout that doesn't clip lets them draw outside its bounds, and an
    /// element without bounds covers nothing. A child inside the rectangle already added is skipped.
    /// </summary>
    public static void Collect(IVisualTreeElement root, PostHogMauiOptions options, bool maskAllText, bool maskAllImages, Func<VisualElement, Rect?> bounds, List<Rect> masks)
        => Collect(root, options, maskAllText, maskAllImages, bounds, masks, insideMasked: false, cover: null);

    /// <summary>The app's mask resolver. One that throws masks the element: capture goes on, on the safe side.</summary>
    static bool ResolvesMasked(Element element, PostHogMauiOptions options)
    {
        try
        {
            return options.MaskResolver?.Invoke(element) == true;
        }
#pragma warning disable CA1031 // App code must not break replay or autocapture.
        catch (Exception)
#pragma warning restore CA1031
        {
            return true;
        }
    }

    // ListView and TableView draw their cells natively, outside the visual tree, so the whole list is masked.
    // They are deprecated but still in apps.
#pragma warning disable CS0618
    static bool ShowsText(Element element) =>
        element is InputView or Label or Button or RadioButton or Picker or DatePicker or TimePicker or ListView or TableView;
#pragma warning restore CS0618

    static void Collect(IVisualTreeElement root, PostHogMauiOptions options, bool maskAllText, bool maskAllImages, Func<VisualElement, Rect?> bounds, List<Rect> masks, bool insideMasked, Rect? cover)
    {
        if (root is VisualElement { IsVisible: false })
        {
            return;
        }
        if (root is VisualElement element && (insideMasked || IsMasked(element, options, maskAllText, maskAllImages)))
        {
            insideMasked = true;
            if (bounds(element) is { } rect && !(cover is { } covered && covered.Contains(rect)))
            {
                masks.Add(rect);
                cover = rect;
            }
        }
        foreach (var child in root.GetVisualChildren())
        {
            Collect(child, options, maskAllText, maskAllImages, bounds, masks, insideMasked, cover);
        }
    }
}
