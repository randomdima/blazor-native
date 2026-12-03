using BlazorNative.Css;
using BlazorNative.Dom;

namespace BlazorNative.Components;

/// <summary>The DOM's <c>querySelector</c> over the engine's selectors: where a root component is mounted, what Blazor's focus by selector focuses.</summary>
internal static class UiQuery
{
    /// <summary>
    /// The first element in tree order under <paramref name="root"/> that <paramref name="selector"/> (a selector list) matches;
    /// null when none does or the selector is not one the engine reads (its diagnostic printed).
    /// </summary>
    public static Element First(ParentNode root, string selector)
    {
        if (root == null || Parse(root as Document ?? root.Document, selector) is not { } selectors)
            return null;
        for (Element element = root.FirstElementChild; element != null; element = Next(element, root))
        {
            foreach (Selector each in selectors)
            {
                if (each.PseudoElement == PseudoElement.None && each.Matches(element))
                    return element;
            }
        }
        return null;
    }

    private static Selector[] Parse(Document document, string selector)
    {
        var diagnostics = new Diagnostics();
        CssSyntax syntax = CssSyntax.ParseStyleSheet(selector + " {}", "(selector)", diagnostics);
        Selector[] selectors = syntax.Rules is [{ IsAtRule: false } rule]
            ? SelectorParser.Parse(syntax, rule.PreludeStart, rule.PreludeEnd, document.Atoms, diagnostics) : null;
        if (selectors == null)
            Console.WriteLine($"razor: '{selector}' is not a selector the engine reads{(diagnostics.Count > 0 ? ": " + diagnostics[diagnostics.Count - 1] : "")}");
        return selectors;
    }

    /// <summary>The element after <paramref name="element"/> in tree order within <paramref name="root"/>; null at its end.</summary>
    private static Element Next(Element element, ParentNode root)
    {
        if (element.FirstElementChild is { } child)
            return child;
        for (Element e = element; e != null && e != root; e = e.Parent as Element)
        {
            if (e.NextElementSibling is { } next)
                return next;
            if (e.Parent == root)
                return null;
        }
        return null;
    }
}
