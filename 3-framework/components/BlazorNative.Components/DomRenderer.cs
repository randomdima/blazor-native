using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using BlazorNative.Dom;
using BlazorNative.Mirror;
using BlazorNative.Parsing;

namespace BlazorNative.Components;

/// <summary>
/// Razor components rendered into the engine's DOM (Components-Plan.md §3.3, §4.4): a <see cref="Renderer"/> whose render
/// batches become DOM edits, as Blazor's browser renderer applies them. Components, regions and markup have no element of
/// their own, so a logical tree mirrors Razor's (its children by sibling index) and maps it onto the DOM. Event attributes
/// become listeners that hand the engine's events to <see cref="Renderer.DispatchEventAsync"/>.
/// </summary>
/// <remarks>
/// <para>
/// As in the browser, <c>value</c> and <c>checked</c> set a control's state, not only its attribute, and
/// <c>@on…:preventDefault</c> and <c>@on…:stopPropagation</c> act on the engine's event while it is dispatched.
/// </para>
/// <para>
/// Not here: JS interop (there is no script: <see cref="UiJSRuntime"/> completes every call with a default and answers only
/// Blazor's two focus calls), and navigation, the head and the error UI, which the host adds (<see cref="BlazorNativeHost"/>).
/// Every render mode resolves to the component itself, rendered here. A handler that awaits is
/// not waited for: the UI thread goes on, and its continuation runs when the host pumps (<see cref="Pump"/>).
/// </para>
/// </remarks>
public sealed class DomRenderer : Renderer
{
    private const string PreventDefaultPrefix = "__internal_preventDefault_", StopPropagationPrefix = "__internal_stopPropagation_";

    private readonly List<Logical> _components = new List<Logical>();               // by component id, which the renderer counts up from 0
    private readonly Dictionary<string, Element> _references = new Dictionary<string, Element>();
    private readonly List<(int To, Logical Node)> _moves = new List<(int, Logical)>();     // a permutation's entries until its end
    private readonly Logical _run = new Logical { Children = new List<Logical>() };        // InsertRun's nodes, built outside the tree
    private bool _runInDocument;                                                            // whether they go into the document itself

    /// <summary>
    /// Markup frames parsed, by their text, copied for each use: a row's static HTML comes again with every row. Emptied
    /// when full, as markup made at run time (a <see cref="MarkupString"/>) need not repeat.
    /// </summary>
    private readonly Dictionary<string, Element> _markup = new Dictionary<string, Element>();
    private const int MarkupKept = 256;
    private readonly UiDispatcher _dispatcher = new UiDispatcher();
    private readonly Document _document;
    private readonly ServiceProvider _ownServices;                                  // made here when none were given: disposed with the renderer

    /// <summary>Element calls made during a render batch (<see cref="AfterBatch"/>), run once it ends.</summary>
    private readonly List<Action> _afterBatch = new List<Action>(), _afterNextBatch = new List<Action>();
    private int _batchDepth;

    /// <param name="document">What the components render into.</param>
    /// <param name="services">
    /// What components inject; its <see cref="UiWindow"/> and <see cref="UiJSRuntime"/>, if any, become this renderer's, and
    /// its <see cref="ILoggerFactory"/> the renderer's logging.
    /// </param>
    public DomRenderer(Document document, IServiceProvider services = null)
        : base(Services(services, out ServiceProvider own), (services ?? own).GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance)
    {
        _ownServices = own;
        services ??= own;
        _document = document;
        JSRuntime = services.GetService<UiJSRuntime>() ?? new UiJSRuntime();
        JSRuntime.Attach(this);
        ElementReferenceContext = new UiElementContext(this);
        Window = services.GetService<UiWindow>() ?? new UiWindow();
        Window.Attach(this);
        UnhandledSynchronizationException += (_, e) => HandleException((Exception)e.ExceptionObject);
    }

    private static IServiceProvider Services(IServiceProvider given, out ServiceProvider own)
    {
        own = given == null ? new ServiceCollection().AddUiComponents().BuildServiceProvider() : null;
        return given ?? own;
    }

    /// <summary>The window the components see (<c>@inject UiWindow</c>): the service container's, else one of its own.</summary>
    public UiWindow Window { get; }

    /// <summary>The <see cref="Microsoft.JSInterop.IJSRuntime"/> the components see: the service container's, else one of its own.</summary>
    public UiJSRuntime JSRuntime { get; }

    /// <summary>What the components render into.</summary>
    public Document Document => _document;

    /// <summary>
    /// What drives the document's input and focus: the element calls (<see cref="UiElementReferenceExtensions"/>) go
    /// through it. Null until the host gives it (<c>UiPage.Interaction</c>); the calls then change nothing, but for a focus by
    /// selector, which waits for it.
    /// </summary>
    public Interaction Interaction
    {
        get => _interaction;
        set
        {
            _interaction = value;
            if (value != null)
                JSRuntime.RunPending();
        }
    }

    private Interaction _interaction;

    /// <summary>
    /// The mirror that shows the document in another app's page (Mirror-Plan.md N5), or null in a window of its own. Set
    /// before the first render: each element's event attributes are then written into the DOM too, as Razor's frames name
    /// them (<c>onclick</c>, <c>__internal_preventDefault_onclick</c>, <c>__internal_stopPropagation_onclick</c>), so the
    /// host knows which events to send back and which defaults to prevent at once; the element calls go to the host.
    /// </summary>
    public MirrorGuest Mirror { get; set; }

    /// <summary>
    /// Whether each element's event attributes are written into the DOM, as Razor's frames name them: always for a
    /// <see cref="Mirror"/>, and from when the host turns it on for a window whose document browsers mirror
    /// (Web-Mirror-Plan.md WM3), so they send only what the document listens to. Turned on after renders, it writes the
    /// attributes of every element rendered so far.
    /// </summary>
    public bool MarksEvents
    {
        get => _marksEvents || Mirror != null;
        set
        {
            if (value == MarksEvents)
                return;
            _marksEvents = value;
            if (!value)
                return;
            foreach (Logical component in _components)
            {
                if (component != null)
                    Mark(component);
            }
        }
    }

    private bool _marksEvents;

    /// <summary>The event attributes of <paramref name="node"/> and what it holds, but for other components' nodes, which are marked from their own.</summary>
    private void Mark(Logical node)
    {
        if (node.Events != null)
        {
            var element = (Element)node.Dom;
            foreach ((string name, EventBinding binding) in node.Events)
            {
                if (binding.Handler != 0)
                    element.SetAttribute(name, "");
                if (binding.PreventDefault)
                    element.SetAttribute(PreventDefaultPrefix + name, "");
                if (binding.StopPropagation)
                    element.SetAttribute(StopPropagationPrefix + name, "");
            }
        }
        if (node.Children == null)
            return;
        foreach (Logical child in node.Children)
        {
            if (child.Dom != null || Component(child.Component) != child)
                Mark(child);
        }
    }

    /// <summary>
    /// An exception no error boundary caught: from a component's lifecycle or render, an event handler, or work queued for
    /// the components. Raised on the UI thread after it is printed (the host shows Blazor's error UI).
    /// </summary>
    public event Action<Exception> UnhandledException;

    /// <summary>
    /// Every component resolves to itself, rendered interactively here, whatever its render mode (<c>@rendermode</c>,
    /// <c>InteractiveServer</c>, <c>InteractiveWebAssembly</c>, <c>InteractiveAuto</c>): a native app is its own server and
    /// client (Hosting-Model-Plan.md §2, contract 4). The base renderer refuses any mode.
    /// </summary>
    protected override IComponent ResolveComponentForRenderMode([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType, int? parentComponentId,
        IComponentActivator componentActivator, IComponentRenderMode renderMode) => componentActivator.CreateInstance(componentType);

    /// <summary>Interactive, as Blazor Server's, WebAssembly's and Hybrid's renderers are; named for this host.</summary>
    protected override RendererInfo RendererInfo { get; } = new RendererInfo("Native", isInteractive: true);

    /// <summary>
    /// What components' <c>@Assets["css/app.css"]</c> maps (<see cref="ComponentBase.Assets"/>): labels to fingerprinted
    /// routes, from the app's endpoints manifest (Hosting-Model-Plan.md HM3); null, Blazor's empty collection, which gives
    /// each label back as it is.
    /// </summary>
    public ResourceAssetCollection ResourceAssets { get; set; }

    protected override ResourceAssetCollection Assets => ResourceAssets ?? base.Assets;

    /// <summary>A node of the logical tree: an element or text with its DOM node; or a component or markup (no DOM node of its own).</summary>
    private sealed class Logical
    {
        public Node Dom;
        public Logical Parent;
        public List<Logical> Children;                                  // null while it has none: every text node and most leaves
        public int Index;                                               // where it was among Parent's children when last set; see IndexIn
        public int Component;                                           // the component whose render made it
        public Dictionary<string, EventBinding> Events;                 // an element's events, by attribute name ("onclick")
        public string Reference;                                        // an element's @ref id

        public int Count => Children?.Count ?? 0;
    }

    /// <summary>What an element's event attribute asks: its current handler (0 for none) and the event's flags.</summary>
    /// <param name="name">The DOM event's type, as the attribute names it ("click", "mousedown", "pointerdown").</param>
    private sealed class EventBinding(DomRenderer renderer, Element element, Logical node, string name)
    {
        public readonly string Name = name;
        public ulong Handler;
        public bool PreventDefault, StopPropagation;

        /// <summary>The engine's listener: one delegate on the binding, no closure.</summary>
        public void Raise(UiEventArgs e) => renderer.Dispatch(e, element, node, this);
    }

    public override Dispatcher Dispatcher => _dispatcher;

    /// <summary>The last event's cost to the UI thread: the handler, Razor's re-render and diff, and the DOM edits; these four are 0 without <see cref="PerformanceDiagnostics"/>.</summary>
    public double LastEventMilliseconds { get; private set; }
    public long LastEventAllocated { get; private set; }

    /// <summary>The components the last event's handler rendered again (a component whose <c>ShouldRender</c> said no is not one).</summary>
    public int LastEventComponentsRendered { get; private set; }

    /// <summary>The DOM edits the last event's renders made: nodes inserted, removed or moved, attributes set or removed, texts changed.</summary>
    public int LastEventEdits { get; private set; }

    private int _componentsRendered, _edits, _events;
    private long _eventTicks, _eventBytes, _applyTicks, _applyBytes;
    private UiEventArgs _dispatching;

    /// <summary>
    /// Every event's cost since the renderer started, summed as <see cref="LastEventMilliseconds"/> and the others are for
    /// one, with what applying the renders' edits to the DOM took of it (Performance-Plan.md P17); a reader takes the
    /// difference of two readings. All 0 without <see cref="PerformanceDiagnostics"/>.
    /// </summary>
    public RazorCosts Totals => new RazorCosts(_events, Milliseconds(_eventTicks), _eventBytes, _componentsRendered, _edits, Milliseconds(_applyTicks), _applyBytes);

    private static double Milliseconds(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

    /// <summary>
    /// Cancels the engine's default action for the event a handler is running for, as the DOM's <c>preventDefault()</c> in the
    /// handler; nothing outside one. For components, Razor's <c>@on…:preventDefault</c> bound to a flag the handler sets does
    /// the same and runs in a browser too (<see cref="Dispatch"/>).
    /// </summary>
    /// <remarks>Only in a handler's synchronous part: after an await, the engine has already acted.</remarks>
    public void PreventDefault() => _dispatching?.PreventDefault();

    /// <summary>
    /// Before each frame (the host calls it): runs work other threads queued for the components (async handlers'
    /// continuations), then the window's frame callbacks.
    /// </summary>
    public void Pump()
    {
        RunQueued();
        using (_dispatcher.Enter())
            Window.BeforeFrame();
    }

    /// <summary>Runs work other threads queued for the components, and nothing that waits for a frame: the host calls it while the window is hidden.</summary>
    public void RunQueued() => _dispatcher.Drain();

    /// <summary>The element an <c>@ref</c> captured, or null once it is gone.</summary>
    public Element ElementOf(ElementReference reference) => reference.Id != null && _references.TryGetValue(reference.Id, out Element element) ? element : null;

    /// <summary>Renders a new <typeparamref name="T"/> as the content of <paramref name="container"/>.</summary>
    public Task AddComponentAsync<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] T>(Element container, ParameterView? parameters = null) where T : IComponent
        => AddComponentAsync(typeof(T), container, parameters);

    /// <summary>
    /// Renders a new <paramref name="componentType"/> after what <paramref name="container"/> holds: an element's content, or
    /// the document's when the component renders the whole document (<c>html</c>, <c>head</c>, <c>body</c>).
    /// </summary>
    public Task AddComponentAsync([DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.All)] Type componentType, ParentNode container, ParameterView? parameters = null)
    {
        IComponent component = InstantiateComponent(componentType);
        int id = AssignRootComponentId(component);
        var host = new Logical { Dom = container };
        var root = new Logical { Component = id };
        Insert(host, 0, root);
        Track(id, root);
        using UiDispatcher.Scope scope = _dispatcher.Enter();
        return RenderRootComponentAsync(id, parameters ?? ParameterView.Empty);
    }

    internal UiDispatcher UiDispatcher => _dispatcher;

    protected override void HandleException(Exception exception)
    {
        Console.WriteLine($"razor: {exception}");
        UnhandledException?.Invoke(exception);
    }

    /// <remarks>Counts the batches in progress, for <see cref="AfterBatch"/>, and runs what waits for them to end.</remarks>
    protected override void ProcessPendingRender()
    {
        _batchDepth++;
        try
        {
            base.ProcessPendingRender();
        }
        finally
        {
            _batchDepth--;
        }
        if (_batchDepth == 0)
            RunAfterBatch();
    }

    /// <summary>
    /// Runs <paramref name="call"/> now, or, during a render batch (a component's <c>OnAfterRender</c>), once the batch
    /// ends; whether it ran now. A call that raises events (focus) inside the batch would dispatch them, and render, inside
    /// Razor's batch.
    /// </summary>
    internal bool AfterBatch(Action call)
    {
        if (_batchDepth == 0)
        {
            call();
            return true;
        }
        _afterBatch.Add(call);
        return false;
    }

    /// <summary>
    /// Runs <paramref name="call"/> once the next batch is in the document, before what that batch's components ask for
    /// after it (their <c>OnAfterRender</c>): where Blazor's script resets the scroll after a navigation's batch.
    /// </summary>
    internal void AfterNextBatch(Action call) => _afterNextBatch.Add(call);

    private void RunAfterBatch()
    {
        // In order; a call may render, and its batch's components queue more.
        while (_afterBatch.Count > 0)
        {
            Action call = _afterBatch[0];
            _afterBatch.RemoveAt(0);
            call();
        }
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing)
            _ownServices?.Dispose();
    }

    protected override Task UpdateDisplayAsync(in RenderBatch batch)
    {
        bool measured = PerformanceDiagnostics.Enabled;
        long start = measured ? Stopwatch.GetTimestamp() : 0, allocated = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
        if (measured)
            _componentsRendered += batch.UpdatedComponents.Count;
        for (int i = 0; i < batch.UpdatedComponents.Count; i++)
        {
            RenderTreeDiff diff = batch.UpdatedComponents.Array[i];
            if (Component(diff.ComponentId) is { } component)
                Apply(batch, diff, component);
        }
        for (int i = 0; i < batch.DisposedComponentIDs.Count; i++)
            _components[batch.DisposedComponentIDs.Array[i]] = null;
        if (measured)
        {
            _applyTicks += Stopwatch.GetTimestamp() - start;
            _applyBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
        }
        if (_afterNextBatch.Count > 0)
        {
            Action[] calls = [.. _afterNextBatch];
            _afterNextBatch.Clear();
            foreach (Action call in calls)
                call();
        }
        return Task.CompletedTask;
    }

    private Logical Component(int id) => id < _components.Count ? _components[id] : null;

    private void Track(int id, Logical node)
    {
        while (_components.Count <= id)
            _components.Add(null);
        _components[id] = node;
    }

    // ---- edits (Blazor's applyEdits) ----

    private void Apply(in RenderBatch batch, RenderTreeDiff diff, Logical component)
    {
        RenderTreeFrame[] frames = batch.ReferenceFrames.Array;
        RenderTreeEdit[] edits = diff.Edits.Array;
        int end = diff.Edits.Offset + diff.Edits.Count;
        Logical parent = component;
        for (int e = diff.Edits.Offset; e < end; e++)
        {
            ref RenderTreeEdit edit = ref edits[e];
            int index = edit.SiblingIndex, first = e;
            switch (edit.Type)
            {
                case RenderTreeEditType.PrependFrame:
                    if (e + 1 < end && edits[e + 1].Type == RenderTreeEditType.PrependFrame)
                        e = InsertRun(parent, edits, e, end, frames, diff.ComponentId);
                    else
                        InsertFrame(parent, index, frames, edit.ReferenceFrameIndex, diff.ComponentId);
                    break;
                case RenderTreeEditType.RemoveFrame:
                    // A run of removals at one index (a list emptied or cut) is one range: removing each alone moves the rest each time.
                    int count = 1;
                    while (e + count < end && edits[e + count].Type == RenderTreeEditType.RemoveFrame && edits[e + count].SiblingIndex == index)
                        count++;
                    Remove(parent, index, count);
                    e += count - 1;
                    break;
                case RenderTreeEditType.SetAttribute:
                    SetAttribute(parent.Children[index], frames[edit.ReferenceFrameIndex]);
                    break;
                case RenderTreeEditType.RemoveAttribute:
                    RemoveAttribute(parent.Children[index], edit.RemovedAttributeName);
                    break;
                case RenderTreeEditType.UpdateText:
                    if (parent.Children[index].Dom is TextNode text)              // none beside a whole document's root
                        text.Data = frames[edit.ReferenceFrameIndex].TextContent;
                    break;
                case RenderTreeEditType.UpdateMarkup:
                    Remove(parent, index, 1);
                    InsertFrame(parent, index, frames, edit.ReferenceFrameIndex, diff.ComponentId);
                    break;
                case RenderTreeEditType.StepIn:
                    parent = parent.Children[index];
                    break;
                case RenderTreeEditType.StepOut:
                    parent = parent.Parent;
                    break;
                case RenderTreeEditType.PermutationListEntry:
                    _moves.Add((edit.MoveToSiblingIndex, parent.Children[index]));
                    break;
                case RenderTreeEditType.PermutationListEnd:
                    Permute(parent);
                    break;
            }
            // A run applied at once (inserts, removals) is its edits each.
            if (PerformanceDiagnostics.Enabled && edit.Type is not (RenderTreeEditType.StepIn or RenderTreeEditType.StepOut or RenderTreeEditType.PermutationListEnd))
                _edits += e - first + 1;
        }
    }

    /// <summary>
    /// Applies the insertions from <paramref name="e"/> that follow one another (each at the index after the last's
    /// children) as one range: inserting each alone moves the siblings after it each time, which is quadratic for a list
    /// filled at its start. Returns the last edit applied.
    /// </summary>
    private int InsertRun(Logical parent, RenderTreeEdit[] edits, int e, int end, RenderTreeFrame[] frames, int component)
    {
        int index = edits[e].SiblingIndex;
        List<Logical> run = _run.Children;
        _runInDocument = InDocument(parent);
        try
        {
            for (; e < end && edits[e].Type == RenderTreeEditType.PrependFrame && edits[e].SiblingIndex == index + run.Count; e++)
                InsertFrame(_run, run.Count, frames, edits[e].ReferenceFrameIndex, component);
            (parent.Children ??= new List<Logical>(run.Count)).InsertRange(index, run);
            foreach (Logical node in run)
                node.Parent = parent;
            // Last first: each goes before what follows it, which is in the DOM by then.
            for (int i = run.Count - 1; i >= 0; i--)
            {
                run[i].Index = index + i;
                Attach(run[i], index + i);
            }
        }
        finally
        {
            run.Clear();                                    // also after a failed edit, so the next run starts empty
        }
        return e - 1;
    }

    /// <summary>Puts each of <see cref="_moves"/> at its new index among <paramref name="parent"/>'s children: the entries are a permutation of their indices.</summary>
    private void Permute(Logical parent)
    {
        foreach ((_, Logical node) in _moves)
            RemoveDom(node);
        foreach ((int to, Logical node) in _moves)
        {
            parent.Children[to] = node;
            node.Index = to;
        }
        // Last first: each goes before what follows it, which is in the DOM by then.
        _moves.Sort(static (a, b) => b.To.CompareTo(a.To));
        foreach ((int to, Logical node) in _moves)
            Attach(node, to);
        _moves.Clear();
    }

    /// <summary>Inserts the frame at <paramref name="frameIndex"/> as logical children of <paramref name="parent"/> from <paramref name="index"/>; returns how many.</summary>
    private int InsertFrame(Logical parent, int index, RenderTreeFrame[] frames, int frameIndex, int component)
    {
        ref RenderTreeFrame frame = ref frames[frameIndex];
        switch (frame.FrameType)
        {
            case RenderTreeFrameType.Element:
            {
                var element = new Logical { Dom = _document.CreateElement(frame.ElementName), Component = component };
                int end = frameIndex + frame.ElementSubtreeLength, child = frameIndex + 1;
                for (; child < end && frames[child].FrameType == RenderTreeFrameType.Attribute; child++)
                    SetAttribute(element, frames[child]);
                if (child < end)
                {
                    int count = 0;                                      // a region's children counted as one: the list grows if they are more
                    for (int i = child; i < end; i += Subtree(frames[i]))
                        count++;
                    element.Children = new List<Logical>(count);
                }
                Insert(parent, index, element);
                InsertRange(element, 0, frames, child, end, component);
                return 1;
            }
            case RenderTreeFrameType.Text:
                // Text beside a whole document's root element (the line breaks around <html>) is in no element: HTML drops it.
                Insert(parent, index, new Logical { Dom = InDocument(parent) ? null : _document.CreateText(frame.TextContent), Component = component });
                return 1;
            case RenderTreeFrameType.Markup:
                Insert(parent, index, Markup(frame.MarkupContent, component, InDocument(parent)));
                return 1;
            case RenderTreeFrameType.Component:
            {
                var child = new Logical { Component = frame.ComponentId };
                Insert(parent, index, child);
                Track(frame.ComponentId, child);
                return 1;
            }
            case RenderTreeFrameType.Region:
                return InsertRange(parent, index, frames, frameIndex + 1, frameIndex + frame.RegionSubtreeLength, component);
            case RenderTreeFrameType.ElementReferenceCapture:
                parent.Reference = frame.ElementReferenceCaptureId;      // a child frame of the element it names
                _references[frame.ElementReferenceCaptureId] = (Element)parent.Dom;
                return 0;
            default:
                return 0;                                               // a component reference capture: the renderer's own
        }
    }

    private int InsertRange(Logical parent, int index, RenderTreeFrame[] frames, int start, int end, int component)
    {
        int inserted = 0;
        for (int i = start; i < end; i += Subtree(frames[i]))
            inserted += InsertFrame(parent, index + inserted, frames, i, component);
        return inserted;
    }

    private static int Subtree(in RenderTreeFrame frame) => frame.FrameType switch
    {
        RenderTreeFrameType.Element => frame.ElementSubtreeLength,
        RenderTreeFrameType.Component => frame.ComponentSubtreeLength,
        RenderTreeFrameType.Region => frame.RegionSubtreeLength,
        _ => 1,
    };

    /// <summary>Whether the children of <paramref name="parent"/> land in the document itself, outside its root element.</summary>
    private bool InDocument(Logical parent)
    {
        if (parent == _run)
            return _runInDocument;
        while (parent.Dom == null && parent.Parent != null)
            parent = parent.Parent;
        return parent.Dom is Document;
    }

    /// <summary>
    /// A markup frame (Razor's static HTML) as the nodes it describes; as text if it does not parse. In the document itself
    /// (<paramref name="inDocument"/>), a whole document's doctype and the text around it are dropped: the doctype is the
    /// parser's, and text there is in no element.
    /// </summary>
    private Logical Markup(string markup, int component, bool inDocument)
    {
        var node = new Logical { Component = component, Children = new List<Logical>() };
        if (inDocument)
        {
            ReadOnlySpan<char> rest = markup.AsSpan().TrimStart();
            if (rest.StartsWith("<!DOCTYPE", StringComparison.OrdinalIgnoreCase))
                markup = rest[(rest.IndexOf('>') + 1)..].ToString();
            if (string.IsNullOrWhiteSpace(markup))
                return node;
        }
        if (!_markup.TryGetValue(markup, out Element parsed))
        {
            var diagnostics = new Diagnostics();
            parsed = MarkupParser.ParseFragment(markup, "(razor markup)", _document, diagnostics);
            if (parsed == null)
            {
                Console.WriteLine($"razor: markup not parsed, shown as text: {diagnostics[diagnostics.Count - 1]}");
                node.Children.Add(new Logical { Dom = _document.CreateText(markup), Parent = node, Component = component });
                return node;
            }
            if (_markup.Count == MarkupKept)
                _markup.Clear();
            _markup[markup] = parsed;
        }
        for (Node child = parsed.FirstChild; child != null; child = child.NextSibling)
        {
            if (inDocument && child is not Element)
                continue;
            node.Children.Add(new Logical { Dom = Copy(child), Parent = node, Index = node.Children.Count, Component = component });
        }
        return node;
    }

    private Node Copy(Node node)
    {
        switch (node)
        {
            case Element element:
                Element copy = _document.CreateElement(element.Tag);
                for (int i = 0; i < element.AttributeCount; i++)
                    copy.SetAttribute(element.AttributeName(i), element.AttributeValue(i));
                for (Node child = element.FirstChild; child != null; child = child.NextSibling)
                    copy.AppendChild(Copy(child));
                return copy;
            case TextNode text:
                return _document.CreateText(text.Data);
            default:
                return _document.CreateComment(((Comment)node).Data);
        }
    }

    // ---- the logical tree onto the DOM ----

    /// <summary>Puts <paramref name="child"/> at <paramref name="index"/> among <paramref name="parent"/>'s children, and its DOM nodes where that falls in the DOM.</summary>
    private static void Insert(Logical parent, int index, Logical child)
    {
        (parent.Children ??= new List<Logical>()).Insert(index, child);
        child.Parent = parent;
        child.Index = index;
        Attach(child, index);
    }

    /// <summary>Puts the DOM nodes of <paramref name="node"/>, the child at <paramref name="index"/> of its parent, into the DOM.</summary>
    private static void Attach(Logical node, int index)
    {
        if (node.Dom == null)
        {
            // Last first: each child goes before what follows it, which is in the DOM by then.
            for (int i = node.Count - 1; i >= 0; i--)
                Attach(node.Children[i], i);
            return;
        }
        Logical host = node.Parent;
        while (host != null && host.Dom == null)
            host = host.Parent;
        if (host == null)
            return;                                         // under InsertRun's nodes, which are attached once in place
        var dom = (ParentNode)host.Dom;
        dom.InsertBefore(node.Dom, NextDom(dom, node.Parent, index));
    }

    /// <summary>
    /// The DOM node that follows, within <paramref name="host"/>, the place of the child at <paramref name="index"/> of
    /// <paramref name="parent"/> in logical order; null at the end.
    /// </summary>
    /// <remarks>
    /// Looked for behind first: when the nearest DOM node before the place is in the DOM, what follows it there follows the
    /// place. Siblings that have no DOM node yet are passed over on the way, and there are many of them ahead while a batch
    /// renders a list of new components in order (each component's content comes in a diff of its own), few behind. A node
    /// behind not in the DOM (moved, or attached last first) sends the search ahead, where everything found is in the DOM.
    /// </remarks>
    private static Node NextDom(ParentNode host, Logical parent, int index)
    {
        if (PreviousDom(parent, index) is { } previous && previous.Parent == host)
            return previous.NextSibling;
        for (;;)
        {
            for (int i = index + 1; i < parent.Count; i++)
            {
                if (FirstDom(parent.Children[i]) is { } found)
                    return found;
            }
            if (parent.Dom != null || parent.Parent == null)
                return null;                                // the end of the DOM parent
            index = IndexIn(parent);
            parent = parent.Parent;
        }
    }

    /// <summary>The last DOM node before the place of the child at <paramref name="index"/> of <paramref name="parent"/> within their DOM parent, in logical order; null if none.</summary>
    private static Node PreviousDom(Logical parent, int index)
    {
        for (;;)
        {
            for (int i = index - 1; i >= 0; i--)
            {
                if (LastDom(parent.Children[i]) is { } found)
                    return found;
            }
            if (parent.Dom != null || parent.Parent == null)
                return null;
            index = IndexIn(parent);
            parent = parent.Parent;
        }
    }

    private static Node FirstDom(Logical node)
    {
        if (node.Dom != null)
            return node.Dom;
        for (int i = 0; i < node.Count; i++)
        {
            if (FirstDom(node.Children[i]) is { } found)
                return found;
        }
        return null;
    }

    private static Node LastDom(Logical node)
    {
        if (node.Dom != null)
            return node.Dom;
        for (int i = node.Count - 1; i >= 0; i--)
        {
            if (LastDom(node.Children[i]) is { } found)
                return found;
        }
        return null;
    }

    /// <summary>
    /// <paramref name="node"/>'s index among its parent's children. Inserts and removes before it leave <see cref="Logical.Index"/>
    /// stale without renumbering what follows; a stale one renumbers all the siblings at once, so a run of lookups after an
    /// edit costs one pass, not one search each.
    /// </summary>
    private static int IndexIn(Logical node)
    {
        List<Logical> siblings = node.Parent.Children;
        if (node.Index < siblings.Count && siblings[node.Index] == node)
            return node.Index;
        for (int i = 0; i < siblings.Count; i++)
            siblings[i].Index = i;
        return node.Index;
    }

    /// <summary>Takes <paramref name="count"/> children of <paramref name="parent"/> from <paramref name="index"/> out of the logical tree, and their DOM nodes out of the DOM.</summary>
    private void Remove(Logical parent, int index, int count)
    {
        for (int i = index; i < index + count; i++)
        {
            Logical node = parent.Children[i];
            RemoveDom(node);
            Forget(node);
        }
        parent.Children.RemoveRange(index, count);
    }

    private static void RemoveDom(Logical node)
    {
        if (node.Dom != null)
            node.Dom.Parent?.RemoveChild(node.Dom);
        else
        {
            for (int i = 0; i < node.Count; i++)
                RemoveDom(node.Children[i]);
        }
    }

    /// <summary>Drops what a removed subtree's elements were known by: their <c>@ref</c>s.</summary>
    private void Forget(Logical node)
    {
        if (node.Reference != null)
            _references.Remove(node.Reference);
        // Razor disposes a removed element's handlers; the engine may still raise an event at it (a pointerleave).
        if (node.Events != null)
        {
            foreach (EventBinding binding in node.Events.Values)
                binding.Handler = 0;
        }
        for (int i = 0; i < node.Count; i++)
            Forget(node.Children[i]);
    }

    // ---- attributes and events ----

    private void SetAttribute(Logical node, in RenderTreeFrame frame)
    {
        var element = (Element)node.Dom;
        string name = frame.AttributeName;
        if (frame.AttributeEventHandlerId != 0)
        {
            EventBinding binding = Binding(node, element, name);
            if (binding.Handler == 0 && MarksEvents)
                element.SetAttribute(name, "");
            binding.Handler = frame.AttributeEventHandlerId;
            return;
        }
        object value = frame.AttributeValue;
        if (name.StartsWith(PreventDefaultPrefix, StringComparison.Ordinal))
        {
            Binding(node, element, name, PreventDefaultPrefix.Length).PreventDefault = value is true;
            MirrorFlag(element, name, value is true);
            return;
        }
        if (name.StartsWith(StopPropagationPrefix, StringComparison.Ordinal))
        {
            Binding(node, element, name, StopPropagationPrefix.Length).StopPropagation = value is true;
            MirrorFlag(element, name, value is true);
            return;
        }
        if (value is null or false)
        {
            RemoveAttribute(node, name);
            return;
        }
        string text = value is true ? "" : value.ToString();
        if (name is "value" or "checked" && element.Control is { } control)
        {
            if (name == "value" && (control.IsText || control.Kind == ControlKind.Select) && control.Value != text)
                control.Value = text;                                   // a bound field's value shown, not only its attribute; a select's option chosen
            else if (name == "checked" && control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                control.Checked = true;
        }
        element.SetAttribute(name, text);
    }

    /// <summary>A flag's attribute in the DOM while it is set, for a mirror's host (<see cref="MarksEvents"/>).</summary>
    private void MirrorFlag(Element element, string name, bool on)
    {
        if (!MarksEvents)
            return;
        if (on)
            element.SetAttribute(name, "");
        else
            element.RemoveAttribute(name);
    }

    private void RemoveAttribute(Logical node, string name)
    {
        bool prevent = name.StartsWith(PreventDefaultPrefix, StringComparison.Ordinal);
        if (prevent || name.StartsWith(StopPropagationPrefix, StringComparison.Ordinal))
        {
            EventBinding flagged = Binding(node, (Element)node.Dom, name, prevent ? PreventDefaultPrefix.Length : StopPropagationPrefix.Length);
            if (prevent)
                flagged.PreventDefault = false;
            else
                flagged.StopPropagation = false;
            MirrorFlag((Element)node.Dom, name, false);
            return;
        }
        if (node.Events != null && node.Events.TryGetValue(name, out EventBinding binding))
        {
            if (binding.Handler != 0 && MarksEvents)
                ((Element)node.Dom).RemoveAttribute(name);
            binding.Handler = 0;                                        // its listener stays, finding no handler
            return;
        }
        var element = (Element)node.Dom;
        if (name is "value" or "checked" && element.Control is { } control)
        {
            if (name == "value" && (control.IsText || control.Kind == ControlKind.Select))
                control.Value = "";
            else if (name == "checked" && control.Kind is ControlKind.Checkbox or ControlKind.Radio)
                control.Checked = false;
        }
        element.RemoveAttribute(name);
    }

    /// <summary>The element's binding for the event attribute <paramref name="name"/> (<c>onclick</c>), listening from its first use.</summary>
    /// <param name="name">The attribute's name from <paramref name="start"/> on: a flag's attribute ends with the event's.</param>
    private EventBinding Binding(Logical node, Element element, string name, int start = 0)
    {
        node.Events ??= new Dictionary<string, EventBinding>();
        if (node.Events.GetAlternateLookup<ReadOnlySpan<char>>().TryGetValue(name.AsSpan(start), out EventBinding binding))
            return binding;
        string key = start == 0 ? name : name.Substring(start);
        binding = new EventBinding(this, element, node, key.StartsWith("on", StringComparison.Ordinal) ? key.Substring(2) : key);
        node.Events[key] = binding;
        if (EventTypeOf(key) is { } type)
            element.AddEventListener(type, binding.Raise);
        else
            Console.WriteLine($"razor: the event '{key}' is not one the engine raises; ignored");
        return binding;
    }

    private static UiEventType? EventTypeOf(string attribute) => attribute switch
    {
        "onclick" => UiEventType.Click,
        "onmousedown" or "onpointerdown" => UiEventType.PointerDown,
        "onmouseup" or "onpointerup" => UiEventType.PointerUp,
        "onmousemove" or "onpointermove" => UiEventType.PointerMove,
        "onmouseover" or "onpointerover" => UiEventType.PointerOver,
        "onmouseout" or "onpointerout" => UiEventType.PointerOut,
        "onmouseenter" or "onpointerenter" => UiEventType.PointerEnter,
        "onmouseleave" or "onpointerleave" => UiEventType.PointerLeave,
        "onkeydown" => UiEventType.KeyDown,
        "onkeyup" => UiEventType.KeyUp,
        "onfocus" => UiEventType.Focus,
        "onblur" => UiEventType.Blur,
        "onfocusin" => UiEventType.FocusIn,
        "onfocusout" => UiEventType.FocusOut,
        "ongotpointercapture" => UiEventType.GotPointerCapture,
        "onlostpointercapture" => UiEventType.LostPointerCapture,
        "oninput" => UiEventType.Input,
        "onchange" => UiEventType.Change,
        "onwheel" => UiEventType.Wheel,
        _ => null,
    };

    /// <remarks>
    /// The element's <c>:preventDefault</c> and <c>:stopPropagation</c> are read after its handler and the render it caused,
    /// as blazor.web.js reads them after dispatching to .NET, which in WebAssembly renders before it returns: a flag the
    /// handler sets acts on its own event, so a component can choose by key.
    /// </remarks>
    private void Dispatch(UiEventArgs e, Element element, Logical node, EventBinding binding)
    {
        if (binding.Handler != 0)
            Handle(e, element, node, binding);
        if (binding.PreventDefault)
            e.PreventDefault();
        if (binding.StopPropagation)
            e.StopPropagation();
    }

    private void Handle(UiEventArgs e, Element element, Logical node, EventBinding binding)
    {
        (EventArgs args, EventFieldInfo field) = Arguments(e, element, node, binding.Name);
        bool measured = PerformanceDiagnostics.Enabled;
        long start = measured ? Stopwatch.GetTimestamp() : 0, allocated = measured ? GC.GetAllocatedBytesForCurrentThread() : 0;
        int rendered = _componentsRendered, edited = _edits;
        UiEventArgs outer = _dispatching;
        _dispatching = e;
        Task handled;
        try
        {
            using (_dispatcher.Enter())
                handled = DispatchEventAsync(binding.Handler, field, args);
        }
        finally
        {
            _dispatching = outer;
        }
        if (measured)
        {
            long ticks = Stopwatch.GetTimestamp() - start;
            LastEventMilliseconds = Milliseconds(ticks);
            LastEventAllocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
            (_events, _eventTicks, _eventBytes) = (_events + 1, _eventTicks + ticks, _eventBytes + LastEventAllocated);
            LastEventComponentsRendered = _componentsRendered - rendered;
            LastEventEdits = _edits - edited;
        }
        if (handled.IsFaulted)
            HandleException(handled.Exception);
    }

    /// <param name="type">The DOM event's type the handler was bound by (<see cref="EventBinding.Name"/>).</param>
    private static (EventArgs, EventFieldInfo) Arguments(UiEventArgs e, Element element, Logical node, string type)
    {
        bool shift = (e.Modifiers & UiModifiers.Shift) != 0, ctrl = (e.Modifiers & UiModifiers.Control) != 0, alt = (e.Modifiers & UiModifiers.Alt) != 0,
            meta = (e.Modifiers & UiModifiers.Meta) != 0;
        switch (e.Type)
        {
            case UiEventType.Input or UiEventType.Change:
            {
                object value = element.Control is { } control ? control.IsText || control.Kind == ControlKind.Select ? control.Value : control.Checked : null;
                return (new ChangeEventArgs { Value = value }, new EventFieldInfo { ComponentId = node.Component, FieldValue = value });
            }
            case UiEventType.KeyDown or UiEventType.KeyUp:
                return (new KeyboardEventArgs { Type = type, Key = KeyName(e), ShiftKey = shift, CtrlKey = ctrl, AltKey = alt, MetaKey = meta }, null);
            case UiEventType.Focus or UiEventType.Blur or UiEventType.FocusIn or UiEventType.FocusOut:
                return (new FocusEventArgs { Type = type }, null);
            case UiEventType.Wheel:
                // DOM_DELTA_LINE, three lines a notch, as Firefox reports a wheel.
                return (new WheelEventArgs { Type = type, ClientX = e.X, ClientY = e.Y, DeltaX = 3 * e.DeltaX, DeltaY = 3 * e.DeltaY, DeltaMode = 1, ShiftKey = shift, CtrlKey = ctrl, AltKey = alt, MetaKey = meta }, null);
            case UiEventType.Click:
                return (new MouseEventArgs { Type = type, ClientX = e.X, ClientY = e.Y, Button = Math.Max(e.Button, 0), Detail = 1, ShiftKey = shift, CtrlKey = ctrl, AltKey = alt, MetaKey = meta }, null);
            default:
                // PointerEventArgs for both: @onpointer* handlers take it, @onmouse* ones its base, MouseEventArgs.
                return (new PointerEventArgs { Type = type, PointerType = e.Touch ? "touch" : "mouse", PointerId = 1, IsPrimary = true, ClientX = e.X, ClientY = e.Y, Button = Math.Max(e.Button, 0),
                    ShiftKey = shift, CtrlKey = ctrl, AltKey = alt, MetaKey = meta }, null);
        }
    }

    /// <summary>The DOM <c>key</c> value: a named key's name ("Enter", "ArrowLeft"; <see cref="UiKey"/>'s are the DOM's), else the character it types.</summary>
    private static string KeyName(UiEventArgs e) => e.Key switch
    {
        UiKey.Space => " ",
        UiKey.Other => e.Text > 0 ? char.ConvertFromUtf32(e.Text) : "Unidentified",
        _ => e.Key.ToString(),
    };
}
