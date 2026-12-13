using BlazorNative.Dom;

namespace BlazorNative.Tests;

/// <summary>A document's elements, walked as the tests address them.</summary>
internal static class Tree
{
    /// <summary>
    /// <paramref name="element"/> and its descendants in document order, each with its path as the Chromium references
    /// write it: <c>html:0&gt;body:0&gt;div:2</c>, the index counting same-tag siblings; an inline <c>svg</c>'s descendants are not walked.
    /// </summary>
    public static IEnumerable<(string Path, Element Element)> Elements(Element element, string path)
    {
        yield return (path, element);
        if (element.Namespace == ElementNamespace.Svg)
            yield break;                                    // an inline svg is one picture; the references stop there too
        var counts = new Dictionary<int, int>();
        for (Element child = element.FirstElementChild; child != null; child = child.NextElementSibling)
        {
            counts[child.Tag] = counts.GetValueOrDefault(child.Tag) + 1;
            foreach (var item in Elements(child, $"{path}>{element.Document.Atoms.Name(child.Tag)}:{counts[child.Tag] - 1}"))
                yield return item;
        }
    }

    /// <summary>The one element with the id, found by walking the tree; throws unless exactly one has it.</summary>
    public static Element ById(Document document, string id)
        => Elements(document.DocumentElement!, "html:0").Select(e => e.Element).Single(e => e.Id == document.Atoms.Intern(id));
}
