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

        /// <summary>Whether <paramref name="element"/> matches one of <paramref name="selectors"/>.</summary>
        public static bool Matches(Element element, Selector[] selectors)
        {
            foreach (Selector selector in selectors)
            {
                if (selector.PseudoElement == PseudoElement.None && selector.Matches(element))
                    return true;
            }
            return false;
        }

        /// <summary>The first element under <paramref name="root"/> in tree order that matches; null for none.</summary>
        public static Element First(ParentNode root, Selector[] selectors)
        {
            for (Element e = Next(root, root); e != null; e = Next(e, root))
            {
                if (Matches(e, selectors))
                    return e;
            }
            return null;
        }

        /// <summary>Every element under <paramref name="root"/> that matches, in tree order, added to <paramref name="found"/>.</summary>
        public static void All(ParentNode root, Selector[] selectors, List<Element> found)
        {
            for (Element e = Next(root, root); e != null; e = Next(e, root))
            {
                if (Matches(e, selectors))
                    found.Add(e);
            }
        }

        /// <summary><paramref name="element"/> or its nearest ancestor that matches; null for none.</summary>
        public static Element Closest(Element element, Selector[] selectors)
        {
            for (Element e = element; e != null; e = e.Parent as Element)
            {
                if (Matches(e, selectors))
                    return e;
            }
            return null;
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
