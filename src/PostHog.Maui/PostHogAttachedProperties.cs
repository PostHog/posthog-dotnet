namespace PostHog.Maui;

/// <summary>Masks an element and its children in session replay: <c>posthog:PostHogMask.IsMasked="True"</c>.</summary>
public static class PostHogMask
{
    /// <summary>
    /// <c>true</c> masks the element. An explicit <c>false</c> exempts it from <c>MaskAllTextInputs</c> and
    /// <c>MaskAllImages</c> (password entries stay masked).
    /// </summary>
    public static readonly BindableProperty IsMaskedProperty =
        BindableProperty.CreateAttached("IsMasked", typeof(bool), typeof(PostHogMask), false);

    /// <summary>Gets <see cref="IsMaskedProperty"/>.</summary>
    /// <param name="view">The element.</param>
    public static bool GetIsMasked(BindableObject view) => (bool)(view ?? throw new ArgumentNullException(nameof(view))).GetValue(IsMaskedProperty);

    /// <summary>Sets <see cref="IsMaskedProperty"/>.</summary>
    /// <param name="view">The element.</param>
    /// <param name="value">Whether to mask it.</param>
    public static void SetIsMasked(BindableObject view, bool value) => (view ?? throw new ArgumentNullException(nameof(view))).SetValue(IsMaskedProperty, value);
}

/// <summary>
/// Names the screen an element and its children belong to: <c>posthog:PostHogScreen.Name="Orders"</c>. To rename a page's
/// own <c>$screen</c>, set it on the <c>Page</c>; on a child element it sends a second <c>$screen</c> when that element appears.
/// </summary>
public static class PostHogScreen
{
    /// <summary>The screen name, used for <c>$screen</c> events and heatmap URLs.</summary>
    public static readonly BindableProperty NameProperty =
        BindableProperty.CreateAttached("Name", typeof(string), typeof(PostHogScreen), null, propertyChanged: OnNameChanged);

    /// <summary>Gets <see cref="NameProperty"/>.</summary>
    /// <param name="view">The element.</param>
    public static string? GetName(BindableObject view) => (string?)(view ?? throw new ArgumentNullException(nameof(view))).GetValue(NameProperty);

    /// <summary>Sets <see cref="NameProperty"/>.</summary>
    /// <param name="view">The element.</param>
    /// <param name="value">The screen name.</param>
    public static void SetName(BindableObject view, string? value) => (view ?? throw new ArgumentNullException(nameof(view))).SetValue(NameProperty, value);

    static void OnNameChanged(BindableObject bindable, object oldValue, object newValue)
    {
        if (bindable is not VisualElement element)
        {
            return;
        }
        element.Loaded -= OnLoaded;
        element.PropertyChanged -= OnPropertyChanged;
        if (newValue is string { Length: > 0 })
        {
            element.Loaded += OnLoaded;
            element.PropertyChanged += OnPropertyChanged;
            if (element.IsLoaded)
            {
                OnLoaded(element, EventArgs.Empty);
            }
        }
    }

    static void OnLoaded(object? sender, EventArgs e)
    {
        if (sender is VisualElement { IsVisible: true } element && GetName(element) is { Length: > 0 } name)
        {
            PostHogMauiClient.Current?.OnScreenElementVisible(element, name);
        }
    }

    static void OnPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == VisualElement.IsVisibleProperty.PropertyName && sender is VisualElement { IsLoaded: true })
        {
            OnLoaded(sender, EventArgs.Empty);
        }
    }
}
