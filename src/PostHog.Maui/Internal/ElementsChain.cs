using System.Globalization;
using System.Text;

namespace PostHog.Maui.Internal;

/// <summary>A native view in a click's elements chain, for clicks outside the MAUI tree (dialogs, popups).</summary>
/// <param name="Tag">The native type name.</param>
/// <param name="Id">The automation id or name, when set.</param>
/// <param name="Text">The view's text, when it has one.</param>
/// <param name="NthChild">The 1-based position among its parent's children.</param>
/// <param name="NthOfType">The 1-based position among its parent's children of the same type.</param>
internal sealed record NativeNode(string Tag, string? Id, string? Text, int NthChild, int NthOfType);

/// <summary>A click on a native view.</summary>
/// <param name="Chain">The clicked view first, then its ancestors.</param>
/// <param name="Interactive">Whether the view or an ancestor reacts to clicks, so the click is worth an <c>$autocapture</c>.</param>
/// <param name="Masked">Whether the view or an ancestor is masked, so its text must not leave the device.</param>
internal sealed record NativeTarget(IReadOnlyList<NativeNode> Chain, bool Interactive, bool Masked);

/// <summary>Builds posthog-js's <c>$elements_chain</c> from a MAUI element and its ancestors.</summary>
internal static class ElementsChain
{
    const int MaxTextLength = 255;

    /// <summary>
    /// The chain from <paramref name="target"/> up to its page, in posthog-js <c>elementsToString</c> format:
    /// <c>tag:attr="value"...</c> joined by <c>;</c>, attributes sorted by name.
    /// </summary>
    public static string Build(Element target, bool captureText)
    {
        var parts = new List<string>();
        for (var element = target; element is not null and not Window and not Application; element = element.Parent)
        {
            parts.Add(Describe(element, captureText && element == target));
        }
        return string.Join(";", parts);
    }

    /// <summary>The chain for a native click, in the same format. Only the clicked view's text is included.</summary>
    public static string Build(IReadOnlyList<NativeNode> chain, bool captureText) =>
        string.Join(";", chain.Select((node, i) => Format(node.Tag, node.Id, node.NthChild, node.NthOfType, captureText && i == 0 ? node.Text : null)));

    /// <summary>Whether a click on <paramref name="element"/> or a parent is worth an <c>$autocapture</c>.</summary>
    public static bool IsInteractive(Element element)
    {
        for (var e = element; e is not null and not Page; e = e.Parent)
        {
            if (e is Button or ImageButton or RadioButton or CheckBox or Switch or InputView or Picker or DatePicker
                or TimePicker or Slider or Stepper or ItemsView or SwipeView
                || (e is View view && view.GestureRecognizers.OfType<TapGestureRecognizer>().Any()))
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>Trimmed text capped at 255 characters, as posthog-js sends it, or null when blank.</summary>
    public static string? ElementText(string? text) =>
        text?.Trim() is { Length: > 0 } trimmed ? (trimmed.Length > MaxTextLength ? trimmed.Substring(0, MaxTextLength) : trimmed) : null;

    /// <summary>The visible text of an element, when it has one.</summary>
    public static string? GetText(Element element) => element switch
    {
        Button b => b.Text,
        Label l => l.Text,
        RadioButton r => r.Content as string,
        SearchBar s => s.Placeholder,
        _ => null,
    };

    static string Describe(Element element, bool includeText)
    {
        var (nthChild, nthOfType) = Position(element);
        return Format(
            element.GetType().Name,
            element is VisualElement { AutomationId: { Length: > 0 } id } ? id : null,
            nthChild,
            nthOfType,
            includeText ? GetText(element) : null);
    }

    static string Format(string tag, string? id, int nthChild, int nthOfType, string? text)
    {
        var attributes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (id is { Length: > 0 })
        {
            attributes["attr__id"] = id;
            attributes["attr_id"] = id;
        }
        attributes["nth-child"] = nthChild.ToString(CultureInfo.InvariantCulture);
        attributes["nth-of-type"] = nthOfType.ToString(CultureInfo.InvariantCulture);
        if (ElementText(text) is { } elementText)
        {
            attributes["text"] = elementText;
        }

        var builder = new StringBuilder(tag).Append(':');
        foreach (var pair in attributes)
        {
            builder.Append(Escape(pair.Key)).Append("=\"").Append(Escape(pair.Value)).Append('"');
        }
        return builder.ToString();
    }

    static (int NthChild, int NthOfType) Position(Element element)
    {
        if (element.Parent is not IVisualTreeElement parent)
        {
            return (1, 1);
        }
        int index = 0, ofType = 0;
        foreach (var sibling in parent.GetVisualChildren())
        {
            index++;
            if (sibling.GetType() == element.GetType())
            {
                ofType++;
            }
            if (ReferenceEquals(sibling, element))
            {
                return (index, ofType);
            }
        }
        return (1, 1);
    }

    static string Escape(string value) => value.Replace("\"", "\\\"", StringComparison.Ordinal);
}
