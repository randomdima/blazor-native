using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Style;

namespace BlazorNative.Tests;

/// <summary>Computed styles compared slot by slot, for the oracles that restyle a document another way and expect the same.</summary>
internal static class StyleComparison
{
    /// <summary>The same style: the same object, or every group's every slot the same.</summary>
    public static bool Same(ComputedStyle a, ComputedStyle b)
    {
        if (ReferenceEquals(a, b))
            return true;
        if (a == null || b == null)
            return false;
        for (int g = 0; g < a.Groups.Length; g++)
        {
            for (int slot = 0; slot < a.Groups[g].Values.Length; slot++)
            {
                if (!a.Groups[g].SameSlot(b.Groups[g], slot))
                    return false;
            }
        }
        return true;
    }

    /// <summary>The properties whose values differ, as "name: got, expected want", for a failure's message.</summary>
    public static string Differences(ComputedStyle got, ComputedStyle want)
    {
        if (got == null || want == null)
            return got == null ? "none, expected one" : "one, expected none";
        var lines = new List<string>();
        for (int p = 0; p < CssProperties.Count; p++)
        {
            if (!got[(CssProperty)p].Equals(want[(CssProperty)p]))
                lines.Add($"{CssProperties.Name((CssProperty)p)}: {got[(CssProperty)p]}, expected {want[(CssProperty)p]}");
        }
        return string.Join("; ", lines);
    }

    /// <summary>Both documents have the same elements with the same styles, pseudo-element styles and custom properties.</summary>
    /// <param name="what">What made <paramref name="actual"/> differ from <paramref name="expected"/>, for the message.</param>
    public static void AssertSame(Document expected, Document actual, string what)
    {
        var e = Tree.Elements(expected.DocumentElement!, "html:0").ToArray();
        var a = Tree.Elements(actual.DocumentElement!, "html:0").ToArray();
        Assert.Equal(e.Length, a.Length);
        for (int i = 0; i < e.Length; i++)
        {
            (string path, Element want) = e[i];
            Element got = a[i].Element;
            Assert.True(Same(got.Style!, want.Style!), $"{what}: {path}: {Differences(got.Style, want.Style)}");
            Assert.True(got.CustomProperties!.Equivalent(want.CustomProperties!), $"{what}: {path}: custom properties");
            Assert.True(Same(got.BeforeStyle, want.BeforeStyle), $"{what}: {path}::before: {Differences(got.BeforeStyle, want.BeforeStyle)}");
            Assert.True(Same(got.AfterStyle, want.AfterStyle), $"{what}: {path}::after: {Differences(got.AfterStyle, want.AfterStyle)}");
            Assert.True(Same(got.MarkerStyle, want.MarkerStyle), $"{what}: {path}::marker: {Differences(got.MarkerStyle, want.MarkerStyle)}");
        }
    }
}
