using System;
using System.Collections.Generic;
using BlazorNative.Css;

namespace BlazorNative.Dom
{
    /// <summary>
    /// Selectors given as text (Browser-Requirements.md WR24, DOM §4.2.6 and §4.9): <c>matches</c>, <c>closest</c>,
    /// <c>querySelector</c> and <c>querySelectorAll</c> over the style engine's own parser and matcher, so a query
    /// understands exactly the selectors the engine's sheets do (Design.md §3.4); state pseudo-classes test the elements'
    /// current state, and a selector with a pseudo-element matches nothing.
    /// </summary>
    public static class SelectorQuery
    {
        /// <summary>The selector list in <paramref name="text"/>, its names in <paramref name="atoms"/>; null when it is not one the engine reads (DOM's SyntaxError).</summary>
        public static Selector[] Parse(string text, AtomTable atoms)
        {
            ArgumentNullException.ThrowIfNull(text);
            var diagnostics = new Diagnostics();
            CssSyntax syntax = CssSyntax.ParseComponents(text, "selector", diagnostics);
            int end = syntax.Tokens.Length - 1;
            int start = 0;
            while (start < end && syntax.Tokens[start].Kind == CssTokenKind.Whitespace)
                start++;
            return start == end ? null : SelectorParser.Parse(syntax, start, end, atoms, diagnostics);
        }

        /// <summary>Whether <paramref name="element"/> matches one of <paramref name="selectors"/>, <c>:scope</c> being the element itself.</summary>
        public static bool Matches(Element element, Selector[] selectors)
        {
            Element previous = Selector.QueryScope;
            Selector.QueryScope = element;
            try
            {
                return MatchesInScope(element, selectors);
            }
            finally
            {
                Selector.QueryScope = previous;
            }
        }

        private static bool MatchesInScope(Element element, Selector[] selectors)
        {
            foreach (Selector selector in selectors)
            {
                if (selector.PseudoElement == PseudoElement.None && selector.Matches(element))
                    return true;
            }
            return false;
        }

        /// <summary>The first element under <paramref name="root"/> in tree order that matches (<c>:scope</c> the root); null for none.</summary>
        public static Element First(ParentNode root, Selector[] selectors)
        {
            Element previous = Selector.QueryScope;
            Selector.QueryScope = root as Element;
            try
            {
                for (Element e = Next(root, root); e != null; e = Next(e, root))
                {
                    if (MatchesInScope(e, selectors))
                        return e;
                }
                return null;
            }
            finally
            {
                Selector.QueryScope = previous;
            }
        }

        /// <summary>Every element under <paramref name="root"/> that matches (<c>:scope</c> the root), in tree order, added to <paramref name="found"/>.</summary>
        public static void All(ParentNode root, Selector[] selectors, List<Element> found)
        {
            Element previous = Selector.QueryScope;
            Selector.QueryScope = root as Element;
            try
            {
                for (Element e = Next(root, root); e != null; e = Next(e, root))
                {
                    if (MatchesInScope(e, selectors))
                        found.Add(e);
                }
            }
            finally
            {
                Selector.QueryScope = previous;
            }
        }

        /// <summary><paramref name="element"/> or its nearest ancestor that matches (<c>:scope</c> the element); null for none.</summary>
        public static Element Closest(Element element, Selector[] selectors)
        {
            Element previous = Selector.QueryScope;
            Selector.QueryScope = element;
            try
            {
                for (Element e = element; e != null; e = e.Parent as Element)
                {
                    if (MatchesInScope(e, selectors))
                        return e;
                }
                return null;
            }
            finally
            {
                Selector.QueryScope = previous;
            }
        }

        /// <summary>The element after <paramref name="node"/> in tree order within <paramref name="root"/>: preorder over elements.</summary>
        public static Element Next(ParentNode node, ParentNode root)
        {
            if (node.FirstElementChild is { } child)
                return child;
            for (ParentNode n = node; n != null && n != root; n = n.Parent)
            {
                if (n.NextElementSibling is { } sibling)
                    return sibling;
            }
            return null;
        }
    }
}
