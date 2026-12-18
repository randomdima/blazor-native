using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;
using BlazorNative.Dom;

namespace BlazorNative.Components;

/// <summary>
/// The <see cref="IJSRuntime"/> components get here (Hosting-Model-Plan.md §3.3 C): there is no script, so every call completes
/// with its result type's default, and each name is reported once. Blazor's own two focus calls are the exception, answered
/// by the engine: <c>ElementReference.FocusAsync</c> and <c>FocusOnNavigate</c>. One per service container, as the renderer
/// it belongs to (<see cref="DomRenderer.JSRuntime"/>).
/// </summary>
/// <remarks>
/// A call whose result is an <see cref="IJSObjectReference"/> (a module's <c>import</c>) gets a reference whose calls complete
/// the same way, so an app's interop does nothing rather than fail. During a render batch a focus call's task completes when
/// the focus moves, after the batch; before the page's first layout, once it is laid out.
/// </remarks>
public sealed class UiJSRuntime : IJSRuntime
{
    /// <summary>The names the engine answers, and nothing else: Blazor's <c>DomWrapperInterop</c>.</summary>
    private const string Focus = "Blazor._internal.domWrapper.focus", FocusBySelector = "Blazor._internal.domWrapper.focusBySelector";

    /// <summary>
    /// IJSRuntime's annotation on <c>TValue</c> (Microsoft.JSInterop's internal <c>JsonSerialized</c>), which overrides must
    /// repeat or NativeAOT fails with IL2095.
    /// </summary>
    private const DynamicallyAccessedMemberTypes JsonSerialized =
        DynamicallyAccessedMemberTypes.PublicConstructors | DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties;

    private readonly HashSet<string> _reported = new HashSet<string>();
    private string _pendingSelector;
    private readonly List<Action> _whenLaidOut = new List<Action>();

    internal DomRenderer Renderer { get; private set; }

    internal void Attach(DomRenderer renderer)
    {
        if (Renderer != null && Renderer != renderer)
            throw new InvalidOperationException("a UiJSRuntime belongs to one renderer: give each DomRenderer a service container of its own");
        Renderer = renderer;
    }

    /// <summary>The renderer is gone (the app loaded again): a focus by selector waiting for it goes too; the next renderer may attach.</summary>
    internal void Detach()
    {
        Renderer = null;
        _pendingSelector = null;
        _whenLaidOut.Clear();
    }

    /// <summary>A call on an element made before the page was first laid out (<see cref="LaidOut"/>): made once it has been.</summary>
    internal void WhenLaidOut(Action call) => _whenLaidOut.Add(call);

    /// <summary>The names of the calls that completed unanswered, each once, in no order.</summary>
    public IReadOnlyCollection<string> Unanswered
    {
        get
        {
            lock (_reported)
                return [.. _reported];
        }
    }

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, object[] args) => Invoke<TValue>(identifier, args);

    public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, CancellationToken cancellationToken, object[] args) =>
        Invoke<TValue>(identifier, args);

    ValueTask<IJSObjectReference> IJSRuntime.InvokeConstructorAsync(string identifier, object[] args) => Complete<IJSObjectReference>("new " + identifier);

    ValueTask<IJSObjectReference> IJSRuntime.InvokeConstructorAsync(string identifier, CancellationToken cancellationToken, object[] args) =>
        Complete<IJSObjectReference>("new " + identifier);

    ValueTask<TValue> IJSRuntime.GetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier) => Complete<TValue>(identifier);

    ValueTask<TValue> IJSRuntime.GetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, CancellationToken cancellationToken) => Complete<TValue>(identifier);

    ValueTask IJSRuntime.SetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, TValue value) => new ValueTask(Complete<object>(identifier + " =").AsTask());

    ValueTask IJSRuntime.SetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, TValue value, CancellationToken cancellationToken) =>
        new ValueTask(Complete<object>(identifier + " =").AsTask());

    private ValueTask<TValue> Invoke<TValue>(string identifier, object[] args) => identifier switch
    {
        Focus when args is [ElementReference reference, ..] => FocusElement<TValue>(reference, preventScroll: args is [_, true, ..]),
        FocusBySelector when args is [string selector, ..] => FocusFirst<TValue>(selector),
        _ => Complete<TValue>(identifier),
    };

    private static ValueTask<TValue> FocusElement<TValue>(ElementReference reference, bool preventScroll)
    {
        var focused = new TaskCompletionSource<TValue>();
        UiElementReferenceExtensions.Focus(reference, preventScroll, _ => focused.SetResult(default));
        return new ValueTask<TValue>(focused.Task);
    }

    /// <summary>
    /// Blazor's <c>focusBySelector</c>: the first element the selector matches gets the focus without scrolling, made focusable
    /// by <c>tabindex="-1"</c> when it has no tabindex, as Blazor's script does (a page's heading after a navigation). Before
    /// the page is first laid out (the app's first render), it waits for that: only a rendered element takes the focus.
    /// </summary>
    private ValueTask<TValue> FocusFirst<TValue>(string selector)
    {
        if (!LaidOut)
        {
            _pendingSelector = selector;
            return ValueTask.FromResult<TValue>(default);
        }
        var focused = new TaskCompletionSource<TValue>();
        Renderer.AfterBatch(() =>
        {
            FocusFirst(selector);
            focused.SetResult(default);
        });
        return new ValueTask<TValue>(focused.Task);
    }

    private void FocusFirst(string selector)
    {
        Interaction interaction = Renderer?.Interaction;
        BlazorNative.Mirror.MirrorGuest mirror = Renderer?.Mirror;
        if (interaction == null && mirror == null || UiQuery.First(Renderer.Document, selector) is not { } element)
            return;
        if (element.GetAttribute(KnownAtoms.Tabindex) == null)
            element.SetAttribute(KnownAtoms.Tabindex, "-1");
        if (mirror != null)
            mirror.Focus(element, preventScroll: true);                 // the host focuses it with the batch (Mirror-Plan.md N5)
        else
            interaction.RequestFocus(element, preventScroll: true);
    }

    /// <summary>Whether the page has been laid out at a size: what its first frame does. A mirrored page's host lays it out before it focuses.</summary>
    internal bool LaidOut => Renderer?.Mirror != null || Renderer?.Interaction?.View.Layout.ViewportWidth > 0;

    /// <summary>
    /// Before each frame (the host calls it): an element's focus and a focus by selector asked for before the page was first
    /// laid out, once it has been.
    /// </summary>
    internal void RunPending()
    {
        if (_whenLaidOut.Count > 0 && LaidOut)
        {
            Action[] calls = [.. _whenLaidOut];
            _whenLaidOut.Clear();
            foreach (Action call in calls)
                call();
        }
        if (_pendingSelector is not { } selector || !LaidOut)
            return;
        _pendingSelector = null;
        FocusAfterBatch(selector);
    }

    /// <remarks>Apart from <see cref="RunPending"/>, which runs every pass: a lambda capturing a local allocates its closure
    /// where the local's scope begins, whether or not it runs.</remarks>
    private void FocusAfterBatch(string selector) => Renderer.AfterBatch(() => FocusFirst(selector));

    private ValueTask<TValue> Complete<TValue>(string identifier)
    {
        bool first;
        lock (_reported)
            first = _reported.Add(identifier);
        if (first)
            Console.WriteLine($"razor: JavaScript does not run here: '{identifier}' completed with its default value (reported once)");
        if (typeof(TValue) == typeof(IJSObjectReference))
            return ValueTask.FromResult((TValue)(object)new ObjectReference(this, identifier));
        return ValueTask.FromResult<TValue>(default);
    }

    /// <summary>What an unanswered call that makes an object (a module's <c>import</c>) gives: its calls are unanswered too, named after it.</summary>
    private sealed class ObjectReference(UiJSRuntime runtime, string name) : IJSObjectReference
    {
        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, object[] args) => runtime.Complete<TValue>(name + ": " + identifier);

        public ValueTask<TValue> InvokeAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, CancellationToken cancellationToken, object[] args) =>
            runtime.Complete<TValue>(name + ": " + identifier);

        ValueTask<IJSObjectReference> IJSObjectReference.InvokeConstructorAsync(string identifier, object[] args) => runtime.Complete<IJSObjectReference>(name + ": new " + identifier);

        ValueTask<IJSObjectReference> IJSObjectReference.InvokeConstructorAsync(string identifier, CancellationToken cancellationToken, object[] args) =>
            runtime.Complete<IJSObjectReference>(name + ": new " + identifier);

        ValueTask<TValue> IJSObjectReference.GetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier) => runtime.Complete<TValue>(name + ": " + identifier);

        ValueTask<TValue> IJSObjectReference.GetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, CancellationToken cancellationToken) =>
            runtime.Complete<TValue>(name + ": " + identifier);

        ValueTask IJSObjectReference.SetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, TValue value) =>
            new ValueTask(runtime.Complete<object>(name + ": " + identifier + " =").AsTask());

        ValueTask IJSObjectReference.SetValueAsync<[DynamicallyAccessedMembers(JsonSerialized)] TValue>(string identifier, TValue value, CancellationToken cancellationToken) =>
            new ValueTask(runtime.Complete<object>(name + ": " + identifier + " =").AsTask());

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
