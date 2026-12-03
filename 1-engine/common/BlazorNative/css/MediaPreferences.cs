namespace BlazorNative.Css
{
    /// <summary>The colour scheme a person prefers (Media Queries 5, <c>prefers-color-scheme</c>).</summary>
    public enum PreferredColorScheme : byte
    {
        Light,
        Dark,
    }

    /// <summary>The contrast a person prefers (Media Queries 5, <c>prefers-contrast</c>).</summary>
    public enum PreferredContrast : byte
    {
        NoPreference,
        More,
        Less,

        /// <summary>A palette of the person's own that is neither more nor less (forced colours, say).</summary>
        Custom,
    }

    /// <summary>
    /// What a document's user-preference media features see (Media Queries 5, Mirror-Plan.md N3): the platform's
    /// settings by default, a host's choice for a nested document. The default value is light, no motion preference, no
    /// contrast preference: what Chromium reports on a desktop that sets nothing.
    /// </summary>
    /// <param name="ColorScheme"><c>prefers-color-scheme</c>.</param>
    /// <param name="ReducedMotion"><c>prefers-reduced-motion: reduce</c>; false is <c>no-preference</c>.</param>
    /// <param name="Contrast"><c>prefers-contrast</c>.</param>
    public readonly record struct MediaPreferences(PreferredColorScheme ColorScheme, bool ReducedMotion = false, PreferredContrast Contrast = PreferredContrast.NoPreference)
    {
        public static MediaPreferences Default => default;
    }
}
