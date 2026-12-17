using BlazorNative.Css;

namespace BlazorNative.Tests;

/// <summary>CSS Color 4 and 5's spaces, <c>color-mix()</c> and <c>light-dark()</c>, converted to sRGB.</summary>
public class CssColorTests
{
    private static uint Parse(string color)
    {
        var diagnostics = new Diagnostics();
        CssDeclaration[] declarations = CssStyleSheet.ParseStyleAttribute("color: " + color, "test", new AtomTable(), diagnostics);
        Assert.True(declarations.Length == 1, $"'{color}' did not parse: {(diagnostics.Count > 0 ? diagnostics[0].Message : "")}");
        return declarations[0].Value.Rgba;
    }

    /// <summary>Each channel within one step of the expected, as conversions round.</summary>
    private static void Near(uint expected, string color)
    {
        uint actual = Parse(color);
        for (int shift = 0; shift < 32; shift += 8)
            Assert.True(Math.Abs((int)(expected >> shift & 0xFF) - (int)(actual >> shift & 0xFF)) <= 1, $"{color}: {actual:X8}, not {expected:X8}");
    }

    [Theory]
    [InlineData(0xFF0000FFu, "oklch(62.8% 0.2577 29.23)")]
    [InlineData(0xFF0000FFu, "oklab(0.628 0.2249 0.1258)")]
    [InlineData(0xFF0000FFu, "lab(54.29 80.82 69.88)")]
    [InlineData(0xFF0000FFu, "lch(54.29% 106.84 40.85)")]
    [InlineData(0x00FF00FFu, "hwb(120 0% 0%)")]
    [InlineData(0x808080FFu, "hwb(0 50% 50%)")]
    [InlineData(0xFFFFFFFFu, "oklch(100% 0 none)")]
    [InlineData(0x00000080u, "oklab(0 0 0 / 50%)")]
    [InlineData(0x636363FFu, "oklch(50% 0 0deg)")]
    [InlineData(0xFF000080u, "oklch(calc(62.8% * 1) calc(0.2577 * 1) 29.23 / 0.5)")]
    public void SpacesConvertToSrgb(uint expected, string color) => Near(expected, color);

    [Theory]
    [InlineData(0x800080FFu, "color-mix(in srgb, red, blue)")]
    [InlineData(0x3300CCFFu, "color-mix(in srgb, red 20%, blue)")]
    [InlineData(0x3300CCFFu, "color-mix(in srgb, 80% blue, red)")]
    [InlineData(0xCCCCCCFFu, "color-mix(in srgb, #000 20%, white)")]
    [InlineData(0xFF000080u, "color-mix(in srgb, red 50%, transparent)")]
    [InlineData(0x80008066u, "color-mix(in srgb, red 20%, blue 20%)")]
    [InlineData(0x636363FFu, "color-mix(in oklab, white, black)")]
    [InlineData(0xBC0000FFu, "color-mix(in srgb-linear, red, black)")]
    [InlineData(0xFF0000FFu, "color-mix(in oklch, red 100%, blue)")]
    [InlineData(0x00000000u, "color-mix(in srgb, transparent, transparent)")]
    public void ColorMixInterpolatesWithPremultipliedAlpha(uint expected, string color) => Near(expected, color);

    [Fact]
    public void OklchMixesTheHueTheShorterWay()
    {
        // red (hue 29) and blue (hue 264) meet across 0°/360°, through magenta, not through green.
        uint mixed = Parse("color-mix(in oklch, red, blue)");
        Assert.True((mixed >> 24) > 0x80 && (mixed >> 8 & 0xFF) > 0x80 && (mixed >> 16 & 0xFF) < 0x40, $"{mixed:X8}");
    }

    /// <summary>A declaration with <c>light-dark()</c> is checked when its sheet is read and chosen per element, as var() is (<c>ThemeTests</c>).</summary>
    [Fact]
    public void LightDarkIsCheckedThenKeptForTheElement()
    {
        CssDeclaration[] declarations = CssStyleSheet.ParseStyleAttribute("color: light-dark(red, color-mix(in srgb, blue, white))", "test", new AtomTable(), new Diagnostics());
        Assert.Equal(CssValueKind.Unresolved, Assert.Single(declarations).Value.Kind);
    }

    [Theory]
    [InlineData("oklch(from red l c h)")]
    [InlineData("oklch(50% 0.1)")]
    [InlineData("color-mix(in hsl longer hue, red, blue)")]
    [InlineData("color-mix(in srgb, red -10%, blue)")]
    [InlineData("light-dark(red)")]
    [InlineData("light-dark(red, 10px)")]
    public void WhatIsNotReadIsRefused(string color)
    {
        CssDeclaration[] declarations = CssStyleSheet.ParseStyleAttribute("color: " + color, "test", new AtomTable(), new Diagnostics());
        Assert.Empty(declarations);
    }
}
