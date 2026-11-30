using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using BlazorNative.Dom;
using BlazorNative.Layout;

namespace BlazorNative.Components;

/// <summary>
/// The context every <c>@ref</c> a <see cref="DomRenderer"/> captures carries: it leads the element calls
/// (<see cref="UiElementReferenceExtensions"/>) to the renderer's element and page. It is a
/// <see cref="WebElementReferenceContext"/>, so Blazor's own <c>FocusAsync</c> reaches <see cref="UiJSRuntime"/>.
/// </summary>
public sealed class UiElementContext(DomRenderer renderer) : WebElementReferenceContext(UiJSRuntime.Instance)
{
    public DomRenderer Renderer { get; } = renderer;
}

/// <summary>
/// A rectangle in CSS pixels relative to the viewport, as the DOM's <c>DOMRect</c>; empty (all zeros) for an element that is
/// removed or not rendered, as browsers give.
/// </summary>
public readonly record struct UiRect(double X, double Y, double Width, double Height)
{
    public double Left => X;
    public double Top => Y;
    public double Right => X + Width;
    public double Bottom => Y + Height;
}

/// <summary>
/// The engine's calls on an element a component holds by <c>@ref</c> (Cross-Platform-Plan.md §3.2 A, X3), in place of
/// JavaScript interop. They are synchronous, on the UI thread, and bring style and layout up to date first. Names follow
/// the DOM's. An element that is removed, or a reference not yet captured, gives an empty result and changes nothing.
/// </summary>
public static class UiElementReferenceExtensions
{
    /// <summary>
    /// Gives the element the focus, as the DOM's <c>focus()</c>: only a focusable, rendered element takes it, and it is
    /// scrolled into view unless <paramref name="preventScroll"/>. Returns whether it has the focus.
    /// </summary>
    public static bool Focus(this ElementReference reference, bool preventScroll = false)
        => Resolve(reference, out Element element, out Interaction interaction) && interaction.RequestFocus(element, preventScroll);

    /// <summary>Takes the focus from the element, as the DOM's <c>blur()</c>; nothing when it does not have it.</summary>
    public static void Blur(this ElementReference reference)
    {
        if (Resolve(reference, out Element element, out Interaction interaction))
            interaction.Blur(element);
    }

    /// <summary>
    /// Scrolls every scroller around the element, innermost first, so it shows: its top at the top of each
    /// (<paramref name="alignToTop"/>, as the DOM's default), else by the least scroll that brings it into view.
    /// </summary>
    public static void ScrollIntoView(this ElementReference reference, bool alignToTop = true)
    {
        if (Resolve(reference, out Element element, out Interaction interaction))
        {
            interaction.View.EnsureLayout();
            if (interaction.View.Layout.BoxFor(element) != null)
                interaction.ScrollIntoView(element, alignToTop);
        }
    }

    /// <summary>The element's border box relative to the viewport, in CSS pixels, as the DOM's <c>getBoundingClientRect()</c>; transforms are not applied.</summary>
    public static UiRect GetBoundingClientRect(this ElementReference reference)
    {
        if (!Resolve(reference, out Element element, out Interaction interaction) || !interaction.View.TryGetClientRect(element, out LayoutRect rect))
            return default;
        const double unit = LayoutUnits.PerPixel;
        return new UiRect(rect.X / unit, rect.Y / unit, rect.Width / unit, rect.Height / unit);
    }

    /// <summary>A text field's or text area's selection, in UTF-16 positions (start = end: the caret); (0, 0) for anything else.</summary>
    public static (int Start, int End) GetSelection(this ElementReference reference)
        => Resolve(reference, out Element element, out _) && element.Control is { IsText: true } control ? (control.SelectionStart, control.SelectionEnd) : (0, 0);

    /// <summary>Selects from <paramref name="start"/> to <paramref name="end"/> in a text field or text area, clamped to its value, as the DOM's <c>setSelectionRange</c>.</summary>
    public static void SetSelectionRange(this ElementReference reference, int start, int end)
    {
        if (!Resolve(reference, out Element element, out _) || element.Control is not { IsText: true } control)
            return;
        int length = control.Value.Length;
        start = Math.Clamp(start, 0, length);
        control.SelectRange(start, Math.Clamp(end, start, length));
    }

    /// <summary>Selects a text control's whole value, as the DOM's <c>select()</c>.</summary>
    public static void Select(this ElementReference reference) => reference.SetSelectionRange(0, int.MaxValue);

    private static bool Resolve(ElementReference reference, out Element element, out Interaction interaction)
    {
        DomRenderer renderer = (reference.Context as UiElementContext)?.Renderer;
        element = renderer?.ElementOf(reference);
        interaction = renderer?.Interaction;
        return element != null && interaction != null && element.IsConnected;
    }
}

/// <summary>
/// The <see cref="IJSRuntime"/> components get here (Cross-Platform-Plan.md §3.2 B): there is no script, so only Blazor's own
/// element focus (<c>ElementReference.FocusAsync</c>) is answered, by the engine. Any other call fails at once, naming
/// itself, so a component that needs JavaScript says so rather than waiting forever.
/// </summary>
#pragma warning disable BL0016 // the analyser takes this runtime's own methods for unguarded calls into one
public sealed class UiJSRuntime : IJSRuntime
{
    /// <summary>What <c>ElementReference.FocusAsync</c> invokes (ASP.NET Core's <c>DomWrapperInterop.Focus</c>).</summary>
    private const string FocusIdentifier = "Blazor._internal.domWrapper.focus";

    /// <summary>
    /// IJSRuntime's annotation on <c>TValue</c> (Microsoft.JSInterop's internal <c>JsonSerialized</c>), which overrides must
    /// repeat or NativeAOT fails with IL2095.
    /// </summary>
    private const DynamicallyAccessedMemberTypes JsonSerialized =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties;

    public static readonly UiJSRuntime Instance = new UiJSRuntime();

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, object[] args) =>
        Invoke<TValue>(identifier, args);

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, CancellationToken cancellationToken, object[] args) =>
        Invoke<TValue>(identifier, args);

    private static ValueTask<TValue> Invoke<TValue>(string identifier, object[] args)
    {
        if (identifier == FocusIdentifier && args is [ElementReference reference, ..])
        {
            reference.Focus(preventScroll: args is [_, true, ..]);
            return ValueTask.FromResult<TValue>(default);
        }
        return ValueTask.FromException<TValue>(new NotSupportedException(
            $"JavaScript interop is not available in Blazor Native ('{identifier}'): use the engine's calls (UiElementReferenceExtensions, UiWindow)."));
    }
}
#pragma warning restore BL0016
