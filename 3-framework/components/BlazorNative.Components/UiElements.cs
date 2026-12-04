using Microsoft.AspNetCore.Components;
using BlazorNative.Dom;

namespace BlazorNative.Components;

/// <summary>
/// The context every <c>@ref</c> a <see cref="DomRenderer"/> captures carries: it leads the element calls
/// (<see cref="UiElementReferenceExtensions"/>) to the renderer's element and page. It is a
/// <see cref="WebElementReferenceContext"/>, so Blazor's own <c>FocusAsync</c> reaches the renderer's <see cref="UiJSRuntime"/>.
/// </summary>
public sealed class UiElementContext(DomRenderer renderer) : WebElementReferenceContext(renderer.JSRuntime)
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
/// <remarks>
/// The calls that raise events (<see cref="Focus(ElementReference, bool)"/>, <see cref="Blur"/>) wait, when made during a render batch (a
/// component's <c>OnAfterRender</c>), until the batch ends: their handlers then render in a batch of their own.
/// </remarks>
public static class UiElementReferenceExtensions
{
    /// <summary>
    /// Gives the element the focus, as the DOM's <c>focus()</c>: only a focusable, rendered element takes it, and it is
    /// scrolled into view unless <paramref name="preventScroll"/>. Returns whether it has the focus; during a render batch,
    /// when the focus moves after it, and before the page's first layout, when it moves once the page is laid out, true.
    /// </summary>
    public static bool Focus(this ElementReference reference, bool preventScroll = false) => Focus(reference, preventScroll, null);

    /// <summary><see cref="Focus(ElementReference, bool)"/>, then <paramref name="done"/> with its result, now or after the batch.</summary>
    internal static bool Focus(ElementReference reference, bool preventScroll, Action<bool> done)
    {
        if (Mirrored(reference, out Element mirrored, out DomRenderer guest))
        {
            // Shown in another app's page: the host focuses it once the batch that brings it is applied (Mirror-Plan.md N5, ER14).
            guest.AfterBatch(() =>
            {
                guest.Mirror.Focus(mirrored, preventScroll);
                done?.Invoke(true);
            });
            return true;
        }
        DomRenderer owner = (reference.Context as UiElementContext)?.Renderer;
        if (owner != null && !owner.JSRuntime.LaidOut && owner.ElementOf(reference) != null)
        {
            // Before the page's first layout (an app's first render; a whole-document component's comes before the page and its
            // interaction exist) nothing is rendered to take the focus: it is given once the page is laid out.
            owner.JSRuntime.WhenLaidOut(() => Focus(reference, preventScroll, done));
            return true;
        }
        if (!Resolve(reference, out _, out _, out DomRenderer renderer))
        {
            done?.Invoke(false);
            return false;
        }
        bool focused = false;
        bool now = renderer.AfterBatch(() =>
        {
            focused = Resolve(reference, out Element element, out Interaction interaction) && interaction.RequestFocus(element, preventScroll);
            done?.Invoke(focused);
        });
        return !now || focused;
    }

    /// <summary>Takes the focus from the element, as the DOM's <c>blur()</c>; nothing when it does not have it.</summary>
    public static void Blur(this ElementReference reference)
    {
        if (Mirrored(reference, out Element mirrored, out DomRenderer guest))
        {
            guest.AfterBatch(() => guest.Mirror.Blur(mirrored));
            return;
        }
        if (!Resolve(reference, out _, out _, out DomRenderer renderer))
            return;
        renderer.AfterBatch(() =>
        {
            if (Resolve(reference, out Element element, out Interaction interaction))
                interaction.Blur(element);
        });
    }

    /// <summary>
    /// Scrolls every scroller around the element, innermost first, so it shows: its top at the top of each
    /// (<paramref name="alignToTop"/>, as the DOM's default), else by the least scroll that brings it into view.
    /// </summary>
    public static void ScrollIntoView(this ElementReference reference, bool alignToTop = true)
    {
        if (Mirrored(reference, out Element mirrored, out DomRenderer guest))
            guest.Mirror.ScrollIntoView(mirrored, alignToTop);
        else if (Resolve(reference, out Element element, out Interaction interaction) && interaction.View.TryGetClientRect(element, out _))
            interaction.ScrollIntoView(element, alignToTop);
    }

    /// <summary>
    /// The bounds of the element's border box through its transforms and its ancestors', relative to the viewport, in CSS
    /// pixels, as the DOM's <c>getBoundingClientRect()</c>.
    /// </summary>
    /// <remarks>Shown in another app's page, the host's measurement as of its last frame: a frame late, and empty until the host has measured it (Mirror-Plan.md N5, ER14).</remarks>
    public static UiRect GetBoundingClientRect(this ElementReference reference)
    {
        if (Mirrored(reference, out Element mirrored, out DomRenderer guest))
            return guest.Mirror.TryGetBoundingClientRect(mirrored, out float x, out float y, out float width, out float height) ? new UiRect(x, y, width, height) : default;
        if (!Resolve(reference, out Element element, out Interaction interaction) || !interaction.View.TryGetBoundingClientRect(element, out var rect))
            return default;
        return new UiRect(rect.X, rect.Y, rect.Width, rect.Height);
    }

    /// <summary>A text field's or text area's selection, in UTF-16 positions (start = end: the caret); (0, 0) for anything else.</summary>
    public static (int Start, int End) GetSelection(this ElementReference reference)
        => (Resolve(reference, out Element element, out _) || Mirrored(reference, out element, out _)) && element.Control is { IsText: true } control
            ? (control.SelectionStart, control.SelectionEnd) : (0, 0);

    /// <summary>Selects from <paramref name="start"/> to <paramref name="end"/> in a text field or text area, clamped to its value, as the DOM's <c>setSelectionRange</c>.</summary>
    public static void SetSelectionRange(this ElementReference reference, int start, int end)
    {
        if (!(Resolve(reference, out Element element, out _) || Mirrored(reference, out element, out _)) || element.Control is not { IsText: true } control)
            return;
        int length = control.Value.Length;
        start = Math.Clamp(start, 0, length);
        control.SelectRange(start, Math.Clamp(end, start, length));
    }

    /// <summary>Selects a text control's whole value, as the DOM's <c>select()</c>.</summary>
    public static void Select(this ElementReference reference) => reference.SetSelectionRange(0, int.MaxValue);

    private static bool Resolve(ElementReference reference, out Element element, out Interaction interaction) => Resolve(reference, out element, out interaction, out _);

    /// <summary>The element, when its renderer's document is shown through a mirror: its calls then go to the host.</summary>
    private static bool Mirrored(ElementReference reference, out Element element, out DomRenderer renderer)
    {
        renderer = (reference.Context as UiElementContext)?.Renderer;
        element = renderer?.Mirror != null ? renderer.ElementOf(reference) : null;
        return element != null && element.IsConnected;
    }

    private static bool Resolve(ElementReference reference, out Element element, out Interaction interaction, out DomRenderer renderer)
    {
        renderer = (reference.Context as UiElementContext)?.Renderer;
        element = renderer?.ElementOf(reference);
        interaction = renderer?.Interaction;
        return element != null && interaction != null && element.IsConnected;
    }
}
