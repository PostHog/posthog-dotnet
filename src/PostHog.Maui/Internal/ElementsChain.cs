using System.Globalization;
using System.Text;

namespace PostHog.Maui.Internal;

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
        var attributes = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (element is VisualElement { AutomationId: { Length: > 0 } id })
        {
            attributes["attr__id"] = id;
            attributes["attr_id"] = id;
        }

        var (nthChild, nthOfType) = Position(element);
        attributes["nth-child"] = nthChild.ToString(CultureInfo.InvariantCulture);
        attributes["nth-of-type"] = nthOfType.ToString(CultureInfo.InvariantCulture);

        if (includeText && GetText(element)?.Trim() is { Length: > 0 } text)
        {
            attributes["text"] = text.Length > MaxTextLength ? text.Substring(0, MaxTextLength) : text;
        }

        var builder = new StringBuilder(element.GetType().Name).Append(':');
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
