using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using BlazorNative.Dom;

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
/// <remarks>
/// The calls that raise events (<see cref="Focus(ElementReference, bool)"/>, <see cref="Blur"/>) wait, when made during a render batch (a
/// component's <c>OnAfterRender</c>), until the batch ends: their handlers then render in a batch of their own.
/// </remarks>
public static class UiElementReferenceExtensions
{
    /// <summary>
    /// Gives the element the focus, as the DOM's <c>focus()</c>: only a focusable, rendered element takes it, and it is
    /// scrolled into view unless <paramref name="preventScroll"/>. Returns whether it has the focus; during a render batch,
    /// when the focus moves after it, true.
    /// </summary>
    public static bool Focus(this ElementReference reference, bool preventScroll = false) => Focus(reference, preventScroll, null);

    /// <summary><see cref="Focus(ElementReference, bool)"/>, then <paramref name="done"/> with its result, now or after the batch.</summary>
    internal static bool Focus(ElementReference reference, bool preventScroll, Action<bool> done)
    {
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
        if (Resolve(reference, out Element element, out Interaction interaction) && interaction.View.TryGetClientRect(element, out _))
            interaction.ScrollIntoView(element, alignToTop);
    }

    /// <summary>
    /// The bounds of the element's border box through its transforms and its ancestors', relative to the viewport, in CSS
    /// pixels, as the DOM's <c>getBoundingClientRect()</c>.
    /// </summary>
    public static UiRect GetBoundingClientRect(this ElementReference reference)
    {
        if (!Resolve(reference, out Element element, out Interaction interaction) || !interaction.View.TryGetBoundingClientRect(element, out var rect))
            return default;
        return new UiRect(rect.X, rect.Y, rect.Width, rect.Height);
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

    private static bool Resolve(ElementReference reference, out Element element, out Interaction interaction) => Resolve(reference, out element, out interaction, out _);

    private static bool Resolve(ElementReference reference, out Element element, out Interaction interaction, out DomRenderer renderer)
    {
        renderer = (reference.Context as UiElementContext)?.Renderer;
        element = renderer?.ElementOf(reference);
        interaction = renderer?.Interaction;
        return element != null && interaction != null && element.IsConnected;
    }
}

/// <summary>
/// The <see cref="IJSRuntime"/> components get here (Cross-Platform-Plan.md §3.2 B): there is no script, so only Blazor's own
/// element focus (<c>ElementReference.FocusAsync</c>) is answered, by the engine; during a render batch its task completes
/// when the focus moves, after the batch. Any other call fails at once, naming itself, so a component that needs JavaScript
/// says so rather than waiting forever.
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
            var focused = new TaskCompletionSource<TValue>();
            UiElementReferenceExtensions.Focus(reference, preventScroll: args is [_, true, ..], _ => focused.SetResult(default));
            return new ValueTask<TValue>(focused.Task);
        }
        return ValueTask.FromException<TValue>(new NotSupportedException(
            $"JavaScript interop is not available in Blazor Native ('{identifier}'): use the engine's calls (UiElementReferenceExtensions, UiWindow)."));
    }
}
#pragma warning restore BL0016
