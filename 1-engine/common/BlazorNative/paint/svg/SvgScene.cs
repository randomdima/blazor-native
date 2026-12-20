using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BlazorNative.Css;
using BlazorNative.Dom;
using BlazorNative.Layout;
using BlazorNative.Paint;
using BlazorNative.Style;

namespace BlazorNative.Images
{
    internal enum SvgNodeKind : byte { Group, Shape, Text, Image }

    /// <summary>
    /// The inherited properties a node is painted with: its style's, or for an element drawn through a use, the use's
    /// where the referenced element inherits them from its own parent (SVG 2 §5.6.2: the instance inherits from the use).
    /// </summary>
    /// <remarks>
    /// The engine styles the referenced element where it is, not a copy under the use: an inherited value is told by its
    /// being equal to its parent's, so a value set equal to the parent's also takes the use's.
    /// </remarks>
    internal struct SvgPaint
    {
        public CompactValue Fill, Stroke, StrokeWidth;
        /// <summary>The gradient or pattern a <c>url()</c> fill or stroke names; null for a colour, or a reference to nothing (none).</summary>
        public SvgPaintServer FillServer, StrokeServer;
        public uint Color;
        public float FillOpacity, StrokeOpacity;
        public bool Visible;

        public static SvgPaint Of(ComputedStyle style, Element element) => new SvgPaint
        {
            Fill = style.Fill, Stroke = style.Stroke, StrokeWidth = style.StrokeWidth, Color = style.Color.Rgba,
            FillServer = Server(style.Fill, style, CssProperty.Fill, element), StrokeServer = Server(style.Stroke, style, CssProperty.Stroke, element),
            FillOpacity = style.FillOpacity.Number, StrokeOpacity = style.StrokeOpacity.Number, Visible = style.Visibility.Keyword == CssKeywords.Visible,
        };

        /// <summary>The paint server a url() paint names by its fragment, in the element's document; null for a colour or a reference to something else.</summary>
        private static SvgPaintServer Server(CompactValue paint, ComputedStyle style, CssProperty property, Element element)
        {
            if (paint.Kind != CssValueKind.Url || style[property].Data is not CssUrl url)
                return null;
            int hash = url.Url.IndexOf('#');
            return hash >= 0 && hash < url.Url.Length - 1 && element.Document.GetElementById(url.Url[(hash + 1)..]) is { Namespace: ElementNamespace.Svg } target
                ? SvgPaintServer.Resolve(target) : null;
        }

        /// <summary><paramref name="style"/>'s values, each that equals <paramref name="parent"/>'s taken from <paramref name="inherited"/> instead.</summary>
        public static SvgPaint Instanced(ComputedStyle style, Element element, ComputedStyle parent, in SvgPaint inherited)
        {
            SvgPaint own = Of(style, element);
            if (parent == null)
                return inherited with { };
            if (style.Fill.Equals(parent.Fill))
                (own.Fill, own.FillServer) = (inherited.Fill, inherited.FillServer);
            if (style.Stroke.Equals(parent.Stroke))
                (own.Stroke, own.StrokeServer) = (inherited.Stroke, inherited.StrokeServer);
            if (style.StrokeWidth.Equals(parent.StrokeWidth))
                own.StrokeWidth = inherited.StrokeWidth;
            if (style.Color.Rgba == parent.Color.Rgba)
                own.Color = inherited.Color;
            if (style.FillOpacity.Equals(parent.FillOpacity))
                own.FillOpacity = inherited.FillOpacity;
            if (style.StrokeOpacity.Equals(parent.StrokeOpacity))
                own.StrokeOpacity = inherited.StrokeOpacity;
            if (style.Visibility.Equals(parent.Visibility))
                own.Visible = inherited.Visible;
            return own;
        }

        public float FillAlpha => Alpha(Fill, FillServer) * Math.Clamp(FillOpacity, 0, 1);
        public float StrokeAlpha => Alpha(Stroke, StrokeServer) * Math.Clamp(StrokeOpacity, 0, 1);

        /// <summary>A server paints at full alpha (its stops or content carry their own) where it paints at all; a url() naming nothing paints nothing.</summary>
        private float Alpha(CompactValue paint, SvgPaintServer server)
            => paint.Kind == CssValueKind.Url ? server is { Paints: true } ? 1 : 0 : SvgScenePainter.PaintAlpha(paint, Color);
    }

    /// <summary>One rendered element of a scene: its place in the tree, its own transform and, for a shape, its path in its user units.</summary>
    internal sealed class SvgNode
    {
        public Element Element;
        public SvgNodeKind Kind;
        /// <summary>The index of the parent node, -1 under the root; the index past this node's subtree.</summary>
        public int Parent, End;
        /// <summary>The transform attribute (or a CSS transform) from this element's user space to its parent's.</summary>
        public Affine Local = Affine.Identity;
        public SvgVerb[] Verbs = [];
        public float[] Points = [];
        /// <summary>The object bounding box in the element's own user space (SVG 2 §8.10); a group's is its children's union.</summary>
        public float BoxX, BoxY, BoxWidth, BoxHeight;
        public bool HasBox;
        /// <summary>A rect without rounded corners: covered as a rectangle where its transform keeps axes aligned (SV5).</summary>
        public bool IsRect;
        /// <summary>Read again since the scene was last drawn: its old and new drawn bounds are repainted (SV5).</summary>
        public bool Changed = true;
        /// <summary>The device px it may paint, its stroke and anti-aliasing included, as last drawn (a group's its children's union).</summary>
        public float DrawnLeft, DrawnTop, DrawnRight, DrawnBottom;
        /// <summary>An attribute changed since its geometry was read.</summary>
        public bool Dirty = true;
        /// <summary>The style its geometry and paint were last read from: a restyle that replaced it changes the node.</summary>
        public ComputedStyle Seen;
        /// <summary>Stroke properties read from presentation attributes until the style engine has them (SVG-Plan.md SV6).</summary>
        public SvgLineCap Cap;
        public SvgLineJoin Join;
        public float MiterLimit = 4;
        public bool EvenOdd;
        /// <summary>text-anchor, read from attributes and inherited through the nodes (0 start, 1 middle, 2 end) until CSS has it (SV6).</summary>
        public byte Anchor;
        /// <summary>stroke-dasharray in user units (null for none, or a list that sums to nothing) and stroke-dashoffset, from attributes, inherited (SV6).</summary>
        public float[] Dashes;
        public float DashOffset;
        /// <summary>
        /// For a node drawn through a <c>use</c> (SVG 2 §5.6): the use whose instance it is, which events target; null for
        /// an element of the svg's own tree.
        /// </summary>
        public Element Host;
        /// <summary>The clip its <c>clip-path</c> names (CSS Masking 1 §6), read with its geometry; null for none.</summary>
        public SvgClip Clip;
        /// <summary>The <c>mask</c> element its <c>mask</c> names (CSS Masking 1 §7); null for none.</summary>
        public Element Mask;
        /// <summary>The markers at its vertices (SVG 2 §11.6): start, mid and end, from attributes inherited through the nodes.</summary>
        public Element MarkerStart, MarkerMid, MarkerEnd;
        /// <summary>An <c>image</c>'s decoded picture, straight RGBA; null where none could be read.</summary>
        public DecodedImage Picture;
        /// <summary>A <c>symbol</c> or <c>svg</c> instanced by a use: the use, whose width and height size its viewport.</summary>
        public Element ViewportOf;
        /// <summary>A <c>text</c> element's glyphs, one run per piece of its text in one element's style (<see cref="SvgText"/>).</summary>
        public SvgTextRun[] Runs = [];

        /// <summary>Whether a restyle replaced its style, or a run's element's, since it was read.</summary>
        public bool Restyled()
        {
            if (!ReferenceEquals(Seen, Element.Style))
                return true;
            foreach (SvgTextRun run in Runs)
            {
                if (!ReferenceEquals(run.Seen, run.Source.Style))
                    return true;
            }
            return false;
        }
    }

    /// <summary>
    /// An inline <c>svg</c>'s elements retained as a tree beside the document (SVG-Plan.md SV2): each element's geometry read
    /// from its attributes, its paint from its computed style, and the drawing rasterised at the svg's size in device px
    /// into a live image the svg's box shows. A change reaches only the elements it touches: an attribute marks its
    /// element (<see cref="AttributeChanged"/>), a restyle replaces the element's style (seen when the scene is next drawn),
    /// and an insertion or removal rebuilds the list of nodes (<see cref="StructureChanged"/>); none lays the page out.
    /// </summary>
    /// <remarks>
    /// The outer <c>svg</c> stays a replaced box in CSS layout; inside it nothing has a CSS box. One scene per outer svg
    /// element, kept with the element (<see cref="Of"/>); on the document's thread only.
    /// </remarks>
    public sealed class SvgScene
    {
        private static readonly ConditionalWeakTable<Element, SvgScene> ByRoot = new ConditionalWeakTable<Element, SvgScene>();

        /// <summary>The presentation attributes the style engine takes as declarations below every rule (SVG 2 §6.6).</summary>
        internal static readonly string[] PresentationAttributes =
        [
            "fill", "stroke", "stroke-width", "fill-opacity", "stroke-opacity", "opacity", "display", "visibility", "color",
            "pointer-events", "font-family", "font-size", "font-weight", "font-style",
        ];

        /// <summary>Attributes of the root that size its box or fit its viewBox into it.</summary>
        private static readonly string[] RootSizing = ["width", "height", "viewbox", "preserveaspectratio"];

        private readonly List<SvgNode> _nodes = new List<SvgNode>();
        private readonly Dictionary<Element, SvgNode> _byElement = new Dictionary<Element, SvgNode>();
        private readonly SvgPath _path = new SvgPath();
        private bool _structureDirty = true, _changed = true;
        /// <summary>The node list was built again since the last drawing: what was removed is to be painted over too.</summary>
        private bool _restructured;
        private int _width, _height;
        private float _scale = 1, _viewWidth = 300, _viewHeight = 150;
        private byte[] _pixels = [];
        private SvgScenePainter _painter;
        private ITextPort _text;

        private SvgScene(Element root)
        {
            Root = root;
            Image = new LiveImage(null, "svg", "", LiveFrameFormat.PremultipliedRgba);
        }

        /// <summary>The outer <c>svg</c> element whose drawing this is.</summary>
        public Element Root { get; }

        /// <summary>The drawing at its last size: premultiplied RGBA, the svg's content box in device px.</summary>
        public LiveImage Image { get; }

        /// <summary>How many times the node list was built from the tree: once, then once per insertion or removal drawn.</summary>
        public int StructureBuilds { get; private set; }

        /// <summary>How many elements had their geometry read again from attributes and style, over the scene's life.</summary>
        public int GeometryReads { get; private set; }

        /// <summary>How many times the drawing was rasterised.</summary>
        public int Renders { get; private set; }

        /// <summary>The scene of <paramref name="root"/>, an outer <c>svg</c> element, made the first time layout meets it.</summary>
        public static SvgScene Of(Element root) => ByRoot.GetValue(root, static e => new SvgScene(e));

        /// <summary>The scene of <paramref name="root"/> if layout made one; null otherwise.</summary>
        public static SvgScene Find(Element root) => root != null && ByRoot.TryGetValue(root, out SvgScene scene) ? scene : null;

        /// <summary>Whether <paramref name="element"/> is drawn by an outer svg's scene: an SVG element whose parent is one too.</summary>
        public static bool IsInside(Element element) => element.Parent is Element { Namespace: ElementNamespace.Svg };

        /// <summary>The outer <c>svg</c> element <paramref name="element"/> is drawn in: the last SVG element up its ancestors.</summary>
        public static Element RootOf(Element element)
        {
            Element root = null;
            for (Element e = element; e is { Namespace: ElementNamespace.Svg }; e = e.Parent as Element)
                root = e;
            return root;
        }

        // ---- invalidation ----

        /// <summary>
        /// Attribute <paramref name="name"/> of an SVG element changed: a presentation attribute restyles it; one that sizes
        /// the outer svg lays it out; any other of an element inside marks that element's geometry. Nothing else is laid out.
        /// </summary>
        internal static void AttributeChanged(Element element, int name)
        {
            string attribute = element.Document.Atoms.Name(name);
            bool presentation = Array.IndexOf(PresentationAttributes, attribute) >= 0;
            if (presentation)
                element.MarkDirty(NodeFlags.StyleDirty);
            if (!IsInside(element))
            {
                if (Array.IndexOf(RootSizing, attribute.ToLowerInvariant()) >= 0)
                {
                    element.MarkDirty(NodeFlags.LayoutDirty | NodeFlags.PaintDirty);
                    Find(element)?.Invalidate();
                }
                return;
            }
            if (presentation || !element.IsConnected)
                return;
            Element root = RootOf(element);
            DependentsChanged(root);
            if (Find(root) is not { } scene)
                return;
            if (scene._byElement.TryGetValue(element, out SvgNode node) && attribute is not ("href" or "xlink:href" or "id"))
                node.Dirty = true;
            else
                scene._structureDirty = true;           // an instanced element, a gradient, a stop, a clip path: drawn again whole
            scene._changed = true;
            element.MarkDirty(NodeFlags.PaintDirty);
        }

        /// <summary>
        /// An element inside an svg was restyled. A node sees its new style itself when drawn; an element drawn only through
        /// a reference (a mask's, pattern's or marker's content, a stop, an instanced element) redraws the scenes it reaches whole.
        /// </summary>
        internal static void Restyled(Element element)
        {
            if (!element.IsConnected)
                return;
            Element root = RootOf(element);
            DependentsChanged(root);
            if (Find(root) is { } scene && !scene._byElement.ContainsKey(element))
                scene._structureDirty = scene._changed = true;
        }

        /// <summary>
        /// A child was inserted into or removed from <paramref name="parent"/>, an SVG element: its scene's node list is built
        /// again when next drawn, and the svg repainted, not laid out. False when <paramref name="parent"/> is not SVG.
        /// </summary>
        internal static bool StructureChanged(ParentNode parent)
        {
            if (parent is not Element { Namespace: ElementNamespace.Svg } element)
                return false;
            DependentsChanged(element.IsConnected ? RootOf(element) : null);
            if (element.IsConnected && Find(RootOf(element)) is { } scene)
            {
                scene._structureDirty = scene._changed = true;
                if (scene._byElement.TryGetValue(element, out SvgNode node))
                    node.Dirty = true;                  // its text, or a child it holds as its own
            }
            return true;
        }

        /// <summary>A text node's characters changed under <paramref name="parent"/>: true when that is an SVG element, whose scene reads it again and repaints.</summary>
        internal static bool TextChanged(ParentNode parent)
        {
            if (parent is not Element { Namespace: ElementNamespace.Svg } element)
                return false;
            DependentsChanged(element.IsConnected ? RootOf(element) : null);
            if (element.IsConnected && Find(RootOf(element)) is { } scene && (scene._instanced.Contains(element) || scene._instanced.Contains(element.Parent as Element)))
                scene._structureDirty = scene._changed = true;
            if (element.IsConnected && Find(RootOf(element)) is { } owner && owner._byElement.TryGetValue(element, out SvgNode node))
            {
                node.Dirty = owner._changed = true;
                element.MarkDirty(NodeFlags.PaintDirty);
            }
            return true;
        }

        /// <summary>Every element's geometry is read again when next drawn: the viewport changed.</summary>
        private void Invalidate()
        {
            foreach (SvgNode node in _nodes)
                node.Dirty = true;
            _changed = true;
        }

        // ---- the root ----

        /// <summary>The device pixel ratio: a CSS px, the user unit without a viewBox, is this many device px; computed lengths are device px.</summary>
        internal float Scale => _scale;

        /// <summary>The device pixel ratio the scene's box was laid out at: user units are CSS px.</summary>
        internal void LaidOutAt(float scale, ITextPort text)
        {
            if (text != _text)
            {
                _text = text;
                Invalidate();
            }
            if (scale != _scale)
            {
                _scale = scale;
                Invalidate();
            }
        }

        /// <summary>
        /// The size the svg's box takes where CSS leaves it auto, in CSS px: its width and height attributes, either from the
        /// other through the viewBox's ratio, as an <c>img</c>'s SVG (<see cref="SvgDocument.NaturalSize"/>).
        /// </summary>
        public (int Width, int Height) NaturalSize
        {
            get
            {
                AtomTable atoms = Root.Document.Atoms;
                return SvgDocument.NaturalSizeOf(
                    SvgParser.RootLength(Attribute(Root, atoms, "width")), SvgParser.RootLength(Attribute(Root, atoms, "height")),
                    SvgParser.ViewBox(Attribute(Root, atoms, "viewBox")));
            }
        }

        private static string Attribute(Element element, AtomTable atoms, string name)
        {
            int atom = atoms.Find(name);
            if (atom == AtomTable.None && name != name.ToLowerInvariant())
                atom = atoms.Find(name.ToLowerInvariant());       // the HTML parser's names are its adjusted ones; the strict parser keeps lower case
            return atom == AtomTable.None ? null : element.GetAttribute(atom);
        }

        /// <summary>
        /// From the root's user units to a content box of <paramref name="width"/> × <paramref name="height"/>, in units of
        /// which a CSS px is <paramref name="unit"/> (device px at the scene's ratio, or CSS px at 1) (SVG 2 §8.2).
        /// </summary>
        internal Affine Viewport(float width, float height, float unit)
        {
            AtomTable atoms = Root.Document.Atoms;
            if (SvgParser.ViewBox(Attribute(Root, atoms, "viewBox")) is not var (x, y, w, h))
                return Affine.Scaling(unit, unit);
            float sx = width / w, sy = height / h, tx = 0, ty = 0;
            SvgAspect aspect = SvgParser.AspectRatio(Attribute(Root, atoms, "preserveAspectRatio"));
            if (!aspect.None)
            {
                sx = sy = aspect.Slice ? Math.Max(sx, sy) : Math.Min(sx, sy);
                tx = (width - w * sx) * aspect.AlignX / 2;
                ty = (height - h * sy) * aspect.AlignY / 2;
            }
            return new Affine(sx, 0, 0, sy, tx - x * sx, ty - y * sy);
        }

        /// <summary>The viewport's size in user units, which percentages refer to: the viewBox's, else the box's in CSS px.</summary>
        private (float Width, float Height) UserViewport()
        {
            if (SvgParser.ViewBox(Attribute(Root, Root.Document.Atoms, "viewBox")) is var (_, _, w, h))
                return (w, h);
            return (_viewWidth, _viewHeight);
        }

        /// <summary>
        /// The svg's content box is <paramref name="cssWidth"/> × <paramref name="cssHeight"/> CSS px. Without a viewBox
        /// percentages refer to it, and are read again when it changed by a device px or more: drawing sizes it in whole
        /// device px, script's queries in layout's fractions, and the two must not undo each other.
        /// </summary>
        private void Measure(float cssWidth, float cssHeight)
        {
            float pixel = 1 / _scale;
            if (MathF.Abs(cssWidth - _viewWidth) < pixel && MathF.Abs(cssHeight - _viewHeight) < pixel)
                return;
            bool percentBasis = SvgParser.ViewBox(Attribute(Root, Root.Document.Atoms, "viewBox")) == null;
            (_viewWidth, _viewHeight) = (cssWidth, cssHeight);
            if (percentBasis)
                Invalidate();
        }

        // ---- structure and geometry ----

        internal IReadOnlyList<SvgNode> Nodes => _nodes;

        /// <summary>The node list in tree order, built again after an insertion or removal; each node kept with its geometry.</summary>
        private void EnsureStructure()
        {
            if (!_structureDirty)
                return;
            _structureDirty = false;
            _restructured = true;
            StructureBuilds++;
            var kept = new Dictionary<Element, SvgNode>(_byElement);
            _nodes.Clear();
            _byElement.Clear();
            _instanced.Clear();
            AddChildren(Root, -1, kept, null, 0);
            foreach (SvgNode node in _nodes)
            {
                if (node.Clip != null || ClipPathOf(node.Element, node.Element.Document.Atoms) != null)
                    node.Dirty = true;                  // its clip path's shapes may be what changed
            }
        }

        /// <summary>The elements this scene draws through a use, by the outer svg they belong to: a change there rebuilds it.</summary>
        private readonly HashSet<Element> _instanced = new HashSet<Element>();

        /// <summary>The scenes that draw an element of an outer svg through a use, by that svg (a sprite, often another svg).</summary>
        private static readonly ConditionalWeakTable<Element, List<WeakReference<SvgScene>>> Dependents = new();

        /// <summary>How deep uses may nest, and so how a use that reaches itself ends.</summary>
        private const int MaxUseDepth = 16;

        private void AddChildren(Element parent, int parentIndex, Dictionary<Element, SvgNode> kept, Element host, int depth)
        {
            for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
                AddNode(child, parentIndex, kept, host, depth, null);
        }

        /// <summary>
        /// <paramref name="child"/> as a node, with its subtree: its own, or for a use the element it references, instanced
        /// under it (SVG 2 §5.6.2). <paramref name="host"/> is the use an instance belongs to; <paramref name="viewportOf"/>
        /// the use that instances a symbol or svg directly.
        /// </summary>
        private void AddNode(Element child, int parentIndex, Dictionary<Element, SvgNode> kept, Element host, int depth, Element viewportOf)
        {
            {
                if (child.Namespace != ElementNamespace.Svg)
                    return;
                AtomTable atoms = child.Document.Atoms;
                SvgNodeKind kind;
                string tag = atoms.Name(child.Tag);
                switch (tag)
                {
                    case "g" or "a" or "svg" or "use":
                        kind = SvgNodeKind.Group;
                        break;
                    case "symbol" when viewportOf != null:
                        kind = SvgNodeKind.Group;
                        break;
                    case "path" or "rect" or "circle" or "ellipse" or "line" or "polyline" or "polygon":
                        kind = SvgNodeKind.Shape;
                        break;
                    case "text":
                        kind = SvgNodeKind.Text;
                        break;
                    case "image":
                        kind = SvgNodeKind.Image;
                        break;
                    default:
                        return;                         // not rendered here (defs, title, gradients), or outside the subset
                }
                SvgNode node = null;
                if (host == null && !kept.TryGetValue(child, out node))
                    node = null;
                node ??= new SvgNode { Element = child };
                (node.Kind, node.Parent, node.Host, node.ViewportOf) = (kind, parentIndex, host, viewportOf);
                int index = _nodes.Count;
                _nodes.Add(node);
                if (host == null)
                    _byElement[child] = node;
                else
                {
                    _instanced.Add(child);
                    node.Dirty = true;
                }
                if (tag == "use")
                {
                    if (depth < MaxUseDepth && Referenced(child) is { } target && !Contains(target, child))
                    {
                        Instanced(target);
                        AddNode(target, index, kept, host ?? child, depth + 1, atoms.Name(target.Tag) is "symbol" or "svg" ? child : null);
                    }
                }
                else if (kind == SvgNodeKind.Group)
                    AddChildren(child, index, kept, host, depth);
                else if (kind == SvgNodeKind.Text && host == null)
                    AddTextParts(child, node);
                node.End = _nodes.Count;
            }
        }

        /// <summary>The element a use's href (or xlink:href) names by its id in the document: same-document fragments only.</summary>
        internal static Element Referenced(Element use)
        {
            AtomTable atoms = use.Document.Atoms;
            string href = Attribute(use, atoms, "href") ?? Attribute(use, atoms, "xlink:href");
            return href is { Length: > 1 } && href[0] == '#' && use.IsConnected ? use.Document.GetElementById(href[1..]) is { Namespace: ElementNamespace.Svg } e ? e : null : null;
        }

        private static bool Contains(Element ancestor, Element element)
        {
            for (Node n = element; n != null; n = n.Parent)
            {
                if (n == ancestor)
                    return true;
            }
            return false;
        }

        /// <summary>This scene draws <paramref name="target"/>: a change under its outer svg rebuilds the scene.</summary>
        private void Instanced(Element target)
        {
            if (RootOf(target) is not { } root || root == Root)
                return;
            List<WeakReference<SvgScene>> list = Dependents.GetValue(root, static _ => new List<WeakReference<SvgScene>>());
            foreach (WeakReference<SvgScene> w in list)
            {
                if (w.TryGetTarget(out SvgScene s) && s == this)
                    return;
            }
            list.Add(new WeakReference<SvgScene>(this));
        }

        /// <summary>Something under <paramref name="root"/> changed: every scene that draws an element of it through a use is rebuilt and repainted.</summary>
        private static void DependentsChanged(Element root)
        {
            if (root == null || !Dependents.TryGetValue(root, out List<WeakReference<SvgScene>> list))
                return;
            list.RemoveAll(w => !w.TryGetTarget(out _));
            foreach (WeakReference<SvgScene> w in list)
            {
                if (w.TryGetTarget(out SvgScene scene) && scene.Root.IsConnected)
                {
                    scene._structureDirty = scene._changed = true;
                    scene.Root.MarkDirty(NodeFlags.PaintDirty);
                }
            }
        }

        /// <summary>A text's tspans, each standing for its text node, so their attributes mark it.</summary>
        private void AddTextParts(Element parent, SvgNode text)
        {
            for (Element child = parent.FirstElementChild; child != null; child = child.NextElementSibling)
            {
                if (child.Namespace != ElementNamespace.Svg)
                    continue;
                _byElement[child] = text;
                AddTextParts(child, text);
            }
        }

        /// <summary>Brings every node's geometry up to date: those an attribute or a restyle changed since it was read.</summary>
        private void EnsureGeometry()
        {
            EnsureStructure();
            (float vw, float vh) = UserViewport();
            bool any = false;
            for (int i = _nodes.Count - 1; i >= 0; i--)
            {
                SvgNode node = _nodes[i];
                if (!node.Dirty && !node.Restyled())
                    continue;
                node.Dirty = false;
                node.Seen = node.Element.Style;
                GeometryReads++;
                node.Changed = true;
                any = true;
                Read(node, vw, vh);
            }
            if (any)
            {
                for (int i = _nodes.Count - 1; i >= 0; i--)       // children before their groups: a group's box is their union
                {
                    if (_nodes[i].Kind == SvgNodeKind.Group)
                        GroupBox(i);
                }
            }
        }

        private void Read(SvgNode node, float vw, float vh)
        {
            Element element = node.Element;
            AtomTable atoms = element.Document.Atoms;
            node.Local = Affine.Identity;
            (vw, vh) = ViewportFor(node, vw, vh);
            string tag = atoms.Name(element.Tag);
            (float X, float Y, float Width, float Height)? port = null;
            Affine viewportLocal = Affine.Identity;
            if (tag is "svg" or "symbol")
            {
                node.Local = NestedViewport(element, atoms, vw, vh, node.ViewportOf, out var viewport);
                port = viewport;
                viewportLocal = node.Local;             // the viewport is undone through this, not through a use's x and y
            }
            else if (Attribute(element, atoms, "transform") is string list && SvgParser.Transform(list) is Affine own)
                node.Local = own;
            if (node.Parent >= 0 && _nodes[node.Parent].Element is { } use && atoms.Name(use.Tag) == "use" && node.Host != null)
            {
                // A use's x and y move its instance: a translation on the referenced element, not the use's own (SVG 2 §5.6.2).
                float x = SvgParser.Length(Attribute(use, atoms, "x"), vw, out _), y = SvgParser.Length(Attribute(use, atoms, "y"), vh, out _);
                node.Local = Affine.Translation(x, y).Then(node.Local);
            }
            ReadStroke(node, atoms);
            node.Clip = SvgClip.Resolve(element, ClipPathOf(element, atoms), e =>
            {
                SvgNode shape = Transient(e, vw, vh);
                return (shape.Verbs, shape.Points);
            });
            node.Mask = ById(Attribute(element, atoms, "mask") ?? DeclarationOf(element, atoms, "mask"), element, "mask");
            SvgNode up = node.Parent >= 0 ? _nodes[node.Parent] : null;
            node.MarkerStart = Marker("marker-start", up?.MarkerStart);
            node.MarkerMid = Marker("marker-mid", up?.MarkerMid);
            node.MarkerEnd = Marker("marker-end", up?.MarkerEnd);
            Element Marker(string name, Element inherited)
            {
                string value = Attribute(element, atoms, name) ?? Attribute(element, atoms, "marker") ?? DeclarationOf(element, atoms, name);
                return value == null ? inherited : value.Trim() == "none" ? null : ById(value, element, "marker");
            }
            if (node.Kind == SvgNodeKind.Image)
            {
                ReadImage(node, atoms, vw, vh);
                return;
            }
            if (node.Clip == null && port is var (px, py, pw, ph) && ClipsToViewport(element, atoms, tag))
                node.Clip = SvgClip.Viewport(px, py, pw, ph, viewportLocal, node.Local);
            if (node.Kind == SvgNodeKind.Text)
            {
                SvgText.Lay(node, _text, _scale, vw, vh);
                return;
            }
            if (node.Kind != SvgNodeKind.Shape)
                return;
            _path.Truncate(0, 0);
            float diagonal = MathF.Sqrt((vw * vw + vh * vh) / 2);
            float X(string name) => SvgParser.Length(Attribute(element, atoms, name), vw, out _);
            float Y(string name) => SvgParser.Length(Attribute(element, atoms, name), vh, out _);
            float Radius(string name, float basis)
            {
                string value = Attribute(element, atoms, name);
                if (value == null || value.Trim() == "auto")
                    return float.NaN;
                float length = SvgParser.Length(value, basis, out bool ok);
                return ok && length >= 0 ? length : float.NaN;
            }
            switch (atoms.Name(element.Tag))
            {
                case "path":
                    _path.AddPathData(Attribute(element, atoms, "d") ?? "");
                    break;
                case "rect":
                    _path.AddRect(X("x"), Y("y"), X("width"), Y("height"), Radius("rx", vw), Radius("ry", vh));
                    break;
                case "circle":
                    float r = SvgParser.Length(Attribute(element, atoms, "r"), diagonal, out _);
                    _path.AddEllipse(X("cx"), Y("cy"), r, r);
                    break;
                case "ellipse":
                    float rx = Radius("rx", vw), ry = Radius("ry", vh);
                    _path.AddEllipse(X("cx"), Y("cy"), float.IsNaN(rx) ? ry : rx, float.IsNaN(ry) ? rx : ry);
                    break;
                case "line":
                    _path.Move(X("x1"), Y("y1"));
                    _path.Line(X("x2"), Y("y2"));
                    break;
                default:
                    _path.AddPoints(Attribute(element, atoms, "points") ?? "", close: atoms.Name(element.Tag) == "polygon");
                    break;
            }
            node.Verbs = _path.Verbs.Count == 0 ? [] : _path.Verbs.ToArray();
            node.Points = _path.Points.Count == 0 ? [] : _path.Points.ToArray();
            node.HasBox = SvgBounds.Of(node.Verbs, node.Points, out node.BoxX, out node.BoxY, out node.BoxWidth, out node.BoxHeight);
            node.IsRect = atoms.Name(element.Tag) == "rect" && node.Verbs.Length == 5;
        }

        /// <summary>
        /// Whether a nested svg or an instanced symbol clips its content to its viewport: unless its overflow is visible
        /// (Chromium's sheet makes both hidden; the engine's has the svg's, and a symbol's is read from its attribute).
        /// </summary>
        private static bool ClipsToViewport(Element element, AtomTable atoms, string tag)
            => tag == "svg" ? element.Style is { } style && style.OverflowX.Keyword != CssKeywords.Visible
                : Attribute(element, atoms, "overflow") is not ("visible" or "auto");

        /// <summary>The element a <c>url(#id)</c> value names, if its tag is <paramref name="tag"/> (compared without case).</summary>
        internal static Element ById(string value, Element context, string tag)
        {
            if (value == null)
                return null;
            int hash = value.IndexOf('#'), close = value.IndexOf(')');
            if (!value.TrimStart().StartsWith("url(", StringComparison.OrdinalIgnoreCase) || hash < 0 || close < hash)
                return null;
            string id = value[(hash + 1)..close].Trim().TrimEnd('"', '\'');
            return context.Document.GetElementById(id) is { Namespace: ElementNamespace.Svg } e
                && string.Equals(e.Document.Atoms.Name(e.Tag), tag, StringComparison.OrdinalIgnoreCase) ? e : null;
        }

        /// <summary>A property's declaration in an element's style attribute, for properties the engine's CSS does not have.</summary>
        private static string DeclarationOf(Element element, AtomTable atoms, string property)
        {
            if (Attribute(element, atoms, "style") is not string style || !style.Contains(property, StringComparison.Ordinal))
                return null;
            string value = null;
            foreach (string declaration in style.Split(';'))
            {
                int colon = declaration.IndexOf(':');
                if (colon > 0 && declaration[..colon].Trim() == property)
                    value = declaration[(colon + 1)..].Trim();
            }
            return value;
        }

        /// <summary>
        /// An <c>image</c> (SVG 2 §5.7): its rectangle in user units, its picture decoded from a <c>data:</c> URL (other URLs
        /// are not fetched by the scene), its box the rectangle, its path the rectangle for hit-testing.
        /// </summary>
        private void ReadImage(SvgNode node, AtomTable atoms, float vw, float vh)
        {
            Element element = node.Element;
            float x = SvgParser.Length(Attribute(element, atoms, "x"), vw, out _), y = SvgParser.Length(Attribute(element, atoms, "y"), vh, out _);
            float w = SvgParser.Length(Attribute(element, atoms, "width"), vw, out _), h = SvgParser.Length(Attribute(element, atoms, "height"), vh, out _);
            string href = Attribute(element, atoms, "href") ?? Attribute(element, atoms, "xlink:href");
            node.Picture = null;
            if (DataUrl.Is(href))
            {
                try
                {
                    node.Picture = ImageStore.Decode(DataUrl.Decode(href, out _));
                }
                catch (Exception e) when (e is System.IO.InvalidDataException or FormatException or ArgumentException)
                {
                    node.Picture = null;                // a broken image draws nothing
                }
            }
            if (node.Picture is { Vector: not null })
                node.Picture = null;                    // an SVG as an image inside an svg is left out
            if (w <= 0 && node.Picture != null)
                w = node.Picture.Width;
            if (h <= 0 && node.Picture != null)
                h = node.Picture.Height;
            _path.Truncate(0, 0);
            _path.AddRect(x, y, w, h, 0, 0);
            node.Verbs = _path.Verbs.ToArray();
            node.Points = _path.Points.ToArray();
            node.HasBox = w > 0 && h > 0;
            (node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight) = node.HasBox ? (x, y, w, h) : (0, 0, 0, 0);
        }

        /// <summary>An element's clip-path: its presentation attribute, or its style attribute's declaration (the property is not in the engine's CSS).</summary>
        private static string ClipPathOf(Element element, AtomTable atoms)
        {
            string value = Attribute(element, atoms, "clip-path");
            if (Attribute(element, atoms, "style") is string style && style.Contains("clip-path", StringComparison.Ordinal))
            {
                foreach (string declaration in style.Split(';'))
                {
                    int colon = declaration.IndexOf(':');
                    if (colon > 0 && declaration[..colon].Trim() == "clip-path")
                        value = declaration[(colon + 1)..].Trim();
                }
            }
            return value;
        }

        /// <summary>
        /// The viewport <paramref name="node"/>'s percentages refer to, in user units: the nearest nested svg's or symbol's
        /// viewBox, else its width and height, else the outer svg's (<paramref name="vw"/> × <paramref name="vh"/>).
        /// </summary>
        private (float, float) ViewportFor(SvgNode node, float vw, float vh)
        {
            for (int p = node.Parent; p >= 0; p = _nodes[p].Parent)
            {
                Element e = _nodes[p].Element;
                AtomTable atoms = e.Document.Atoms;
                if (atoms.Name(e.Tag) is not ("svg" or "symbol"))
                    continue;
                if (SvgParser.ViewBox(Attribute(e, atoms, "viewBox")) is var (_, _, w, h))
                    return (w, h);
                (float pw, float ph) = ViewportFor(_nodes[p], vw, vh);
                Element sizer = _nodes[p].ViewportOf;
                string ws = (sizer != null ? Attribute(sizer, atoms, "width") : null) ?? Attribute(e, atoms, "width");
                string hs = (sizer != null ? Attribute(sizer, atoms, "height") : null) ?? Attribute(e, atoms, "height");
                return (ws == null ? pw : SvgParser.Length(ws, pw, out _), hs == null ? ph : SvgParser.Length(hs, ph, out _));
            }
            return (vw, vh);
        }

        /// <summary>
        /// A nested <c>svg</c>'s new viewport (SVG 2 §8.2): moved to its x and y, its viewBox fitted into its width and height
        /// (100% of the viewport around it where absent) by its preserveAspectRatio. Its content is not clipped to it, and
        /// percentages inside it still refer to the outer viewport.
        /// </summary>
        /// <remarks>A symbol, or an svg a use instances, takes the use's width and height where the use has them, and sits at 0, 0 (the use's x and y move it).</remarks>
        private static Affine NestedViewport(Element element, AtomTable atoms, float vw, float vh, Element use)
            => NestedViewport(element, atoms, vw, vh, use, out _);

        private static Affine NestedViewport(Element element, AtomTable atoms, float vw, float vh, Element use, out (float X, float Y, float Width, float Height) port)
        {
            bool symbol = atoms.Name(element.Tag) == "symbol";
            float x = symbol ? 0 : SvgParser.Length(Attribute(element, atoms, "x"), vw, out _), y = symbol ? 0 : SvgParser.Length(Attribute(element, atoms, "y"), vh, out _);
            string w = (use != null ? Attribute(use, atoms, "width") : null) ?? Attribute(element, atoms, "width");
            string h = (use != null ? Attribute(use, atoms, "height") : null) ?? Attribute(element, atoms, "height");
            float width = w == null || w.Trim() == "auto" ? vw : SvgParser.Length(w, vw, out _), height = h == null || h.Trim() == "auto" ? vh : SvgParser.Length(h, vh, out _);
            port = (x, y, width, height);
            Affine at = Affine.Translation(x, y);
            if (SvgParser.ViewBox(Attribute(element, atoms, "viewBox")) is not var (bx, by, bw, bh))
                return at;
            float sx = width / bw, sy = height / bh, tx = 0, ty = 0;
            SvgAspect aspect = SvgParser.AspectRatio(Attribute(element, atoms, "preserveAspectRatio"));
            if (!aspect.None)
            {
                sx = sy = aspect.Slice ? Math.Max(sx, sy) : Math.Min(sx, sy);
                tx = (width - bw * sx) * aspect.AlignX / 2;
                ty = (height - bh * sy) * aspect.AlignY / 2;
            }
            return at.Then(new Affine(sx, 0, 0, sy, tx - bx * sx, ty - by * sy));
        }

        /// <summary>Caps, joins, the miter limit and the fill rule, from the element's attribute or its parent's node.</summary>
        private void ReadStroke(SvgNode node, AtomTable atoms)
        {
            SvgNode parent = node.Parent >= 0 ? _nodes[node.Parent] : null;
            (node.Cap, node.Join, node.MiterLimit, node.EvenOdd) = parent is null
                ? (Cap(Attribute(Root, atoms, "stroke-linecap"), SvgLineCap.Butt), Join(Attribute(Root, atoms, "stroke-linejoin"), SvgLineJoin.Miter),
                   Number(Attribute(Root, atoms, "stroke-miterlimit"), 4), Attribute(Root, atoms, "fill-rule") == "evenodd")
                : (parent.Cap, parent.Join, parent.MiterLimit, parent.EvenOdd);
            Element element = node.Element;
            node.Cap = Cap(Attribute(element, atoms, "stroke-linecap"), node.Cap);
            node.Join = Join(Attribute(element, atoms, "stroke-linejoin"), node.Join);
            node.MiterLimit = Number(Attribute(element, atoms, "stroke-miterlimit"), node.MiterLimit);
            if (Attribute(element, atoms, "fill-rule") is string rule)
                node.EvenOdd = rule == "evenodd" || (rule != "nonzero" && node.EvenOdd);
            (node.Dashes, node.DashOffset) = parent is null
                ? (DashesOf(Attribute(Root, atoms, "stroke-dasharray"), null), Offset(Attribute(Root, atoms, "stroke-dashoffset"), 0))
                : (parent.Dashes, parent.DashOffset);
            node.Dashes = DashesOf(Attribute(element, atoms, "stroke-dasharray"), node.Dashes);
            node.DashOffset = Offset(Attribute(element, atoms, "stroke-dashoffset"), node.DashOffset);
            node.Anchor = SvgText.AnchorOf(Attribute(element, atoms, "text-anchor"), parent?.Anchor ?? SvgText.AnchorOf(Attribute(Root, atoms, "text-anchor"), 0));

            // SVG 2 §13.5.7: none, or lengths; an odd count is repeated, a negative value or a sum of zero draws the stroke solid.
            static float[] DashesOf(string value, float[] inherited)
            {
                if (value == null)
                    return inherited;
                if (value.Trim() == "none")
                    return null;
                string[] parts = value.Split([' ', ',', '\t', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries);
                var dashes = new float[parts.Length % 2 == 0 ? parts.Length : parts.Length * 2];
                float sum = 0;
                for (int i = 0; i < dashes.Length; i++)
                {
                    float d = SvgParser.Length(parts[i % parts.Length], 0, out bool ok);
                    if (!ok || d < 0)
                        return inherited;
                    sum += dashes[i] = d;
                }
                return sum > 0 ? dashes : null;
            }

            static float Offset(string value, float inherited)
                => value == null ? inherited : SvgParser.Length(value, 0, out bool ok) is float o && ok ? o : inherited;

            static SvgLineCap Cap(string value, SvgLineCap inherited)
                => value switch { "butt" => SvgLineCap.Butt, "round" => SvgLineCap.Round, "square" => SvgLineCap.Square, _ => inherited };

            static SvgLineJoin Join(string value, SvgLineJoin inherited)
                => value switch { "miter" or "miter-clip" or "arcs" => SvgLineJoin.Miter, "round" => SvgLineJoin.Round, "bevel" => SvgLineJoin.Bevel, _ => inherited };

            static float Number(string value, float inherited)
                => float.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float n) && n >= 1 ? n : inherited;
        }

        /// <summary>A group's box: the union of its rendered children's boxes, each through its own transform (SVG 2 §8.10).</summary>
        private void GroupBox(int index)
        {
            SvgNode group = _nodes[index];
            group.HasBox = false;
            float left = 0, top = 0, right = 0, bottom = 0;
            for (int i = index + 1; i < group.End; i = _nodes[i].End)
            {
                SvgNode child = _nodes[i];
                if (!child.HasBox || IsNotRendered(child.Element.Style))
                    continue;
                (float x0, float y0, float x1, float y1) = SvgBounds.Transformed(child.Local, child.BoxX, child.BoxY, child.BoxWidth, child.BoxHeight);
                if (!group.HasBox)
                    (left, top, right, bottom, group.HasBox) = (x0, y0, x1, y1, true);
                else
                    (left, top, right, bottom) = (MathF.Min(left, x0), MathF.Min(top, y0), MathF.Max(right, x1), MathF.Max(bottom, y1));
            }
            (group.BoxX, group.BoxY, group.BoxWidth, group.BoxHeight) = group.HasBox ? (left, top, right - left, bottom - top) : (0, 0, 0, 0);
        }

        /// <summary>Whether an element with this style is left out of rendering, its subtree with it: <c>display: none</c>, or never styled.</summary>
        internal static bool IsNotRendered(ComputedStyle style) => style == null || style.Display.Keyword == CssKeywords.None;

        // ---- geometry for script and events (SV3) ----

        /// <summary>
        /// <paramref name="element"/>'s object bounding box in its user space (SVG 2's <c>getBBox</c>) and the matrix from that
        /// space to the svg's content box in CSS px (<c>getCTM</c>), the content box being <paramref name="cssWidth"/> ×
        /// <paramref name="cssHeight"/> CSS px. The outer svg's box is its children's union in its user space, its matrix its
        /// viewBox's. False for an element the scene does not draw.
        /// </summary>
        /// <remarks>
        /// An element the scene does not draw (in <c>defs</c>, a <c>symbol</c>, a <c>clipPath</c>) has its geometry read on
        /// the spot, its matrix through its ancestors' transforms, as Chromium answers <c>getBBox</c> for it; it is not
        /// rendered (<paramref name="rendered"/> false), so its client rect is empty.
        /// </remarks>
        internal bool TryGetGeometry(Element element, float cssWidth, float cssHeight, out (float X, float Y, float Width, float Height) box, out Affine ctm)
            => TryGetGeometry(element, cssWidth, cssHeight, out box, out ctm, out _);

        internal bool TryGetGeometry(Element element, float cssWidth, float cssHeight, out (float X, float Y, float Width, float Height) box, out Affine ctm, out bool rendered)
        {
            (box, ctm, rendered) = (default, Affine.Identity, true);
            Measure(cssWidth, cssHeight);
            EnsureGeometry();
            Affine viewport = Viewport(cssWidth, cssHeight, 1);
            if (element == Root)
            {
                (box, ctm) = (ChildrenBox(-1, 0, _nodes.Count), viewport);
                return true;
            }
            if (!_byElement.TryGetValue(element, out SvgNode node))
            {
                if (RootOf(element) != Root || !element.IsConnected)
                    return false;
                (float vw, float vh) = UserViewport();
                SvgNode transient = Transient(element, vw, vh);
                rendered = false;
                box = (transient.BoxX, transient.BoxY, transient.BoxWidth, transient.BoxHeight);
                Affine chain = transient.Local;
                for (Element a = element.Parent as Element; a != null && a != Root; a = a.Parent as Element)
                {
                    // A pattern's content is in the space its patternTransform gives, as Chromium's getCTM reports it.
                    if ((Attribute(a, a.Document.Atoms, "transform") ?? Attribute(a, a.Document.Atoms, "patternTransform")) is string list && SvgParser.Transform(list) is Affine own)
                        chain = own.Then(chain);
                }
                ctm = viewport.Then(chain);
                return true;
            }
            ctm = viewport.Then(ToRoot(node));
            if (!Rendered(node))
                return true;
            box = node.Element == element ? (node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight) : TextPartBox(node, element);
            return true;
        }

        /// <summary>A tspan's box: the union of the cells of the runs it or its descendants paint, in the text's user units.</summary>
        private static (float, float, float, float) TextPartBox(SvgNode text, Element part)
        {
            bool any = false;
            float left = 0, top = 0, right = 0, bottom = 0;
            foreach (SvgTextRun run in text.Runs)
            {
                bool inside = false;
                for (Element e = run.Source; e != null && e != text.Element; e = e.Parent as Element)
                    inside |= e == part;
                if (!inside)
                    continue;
                (left, top, right, bottom) = any ? (MathF.Min(left, run.Left), MathF.Min(top, run.Top), MathF.Max(right, run.Right), MathF.Max(bottom, run.Bottom)) : (run.Left, run.Top, run.Right, run.Bottom);
                any = true;
            }
            return any ? (left, top, right - left, bottom - top) : (0, 0, 0, 0);
        }

        /// <summary>Whether neither <paramref name="node"/> nor an ancestor is left out of rendering: one that is has an empty box, as in Chromium.</summary>
        private bool Rendered(SvgNode node)
        {
            if (IsNotRendered(node.Element.Style))
                return false;
            for (int p = node.Parent; p >= 0; p = _nodes[p].Parent)
            {
                if (IsNotRendered(_nodes[p].Element.Style))
                    return false;
            }
            return true;
        }

        /// <summary>A node read on the spot for an element drawn only through a reference: a mask's, pattern's or marker's content.</summary>
        internal SvgNode Transient(Element element)
        {
            (float vw, float vh) = UserViewport();
            return Transient(element, vw, vh);
        }

        /// <summary>A length attribute of <paramref name="element"/> in user units, a percentage of the outer viewport's width or height.</summary>
        internal float Length(Element element, string name, bool horizontal)
        {
            (float vw, float vh) = UserViewport();
            return SvgParser.Length(Attribute(element, element.Document.Atoms, name), horizontal ? vw : vh, out _);
        }

        /// <summary>A node read for an element the scene does not draw, its box its children's union for a container.</summary>
        private SvgNode Transient(Element element, float vw, float vh, int depth = 0)
        {
            AtomTable atoms = element.Document.Atoms;
            SvgNodeKind kind = atoms.Name(element.Tag) switch
            {
                "path" or "rect" or "circle" or "ellipse" or "line" or "polyline" or "polygon" => SvgNodeKind.Shape,
                "text" => SvgNodeKind.Text,
                "image" => SvgNodeKind.Image,
                _ => SvgNodeKind.Group,
            };
            var node = new SvgNode { Element = element, Kind = kind, Parent = -1 };
            Read(node, vw, vh);
            if (atoms.Name(element.Tag) == "symbol")
                node.Local = Affine.Identity;           // a symbol not instanced has no viewport of its own
            if (kind != SvgNodeKind.Group)
                return node;
            bool any = false;
            float left = 0, top = 0, right = 0, bottom = 0;
            bool use = atoms.Name(element.Tag) == "use";
            Element referenced = use && depth < MaxUseDepth ? Referenced(element) : null;
            for (Element child = use ? referenced : element.FirstElementChild; child != null; child = use ? null : child.NextElementSibling)
            {
                if (child.Namespace != ElementNamespace.Svg || IsNotRendered(child.Style) || use && Contains(child, element)
                    || !use && atoms.Name(child.Tag).ToLowerInvariant() is "symbol" or "clippath" or "mask" or "marker" or "pattern" or "lineargradient" or "radialgradient")
                    continue;                           // drawn only through a reference: no part of a container's box
                SvgNode c = Transient(child, vw, vh, depth + 1);
                if (!c.HasBox)
                    continue;
                Affine local = use
                    ? Affine.Translation(SvgParser.Length(Attribute(element, atoms, "x"), vw, out _), SvgParser.Length(Attribute(element, atoms, "y"), vh, out _)).Then(c.Local)
                    : c.Local;
                (float x0, float y0, float x1, float y1) = SvgBounds.Transformed(local, c.BoxX, c.BoxY, c.BoxWidth, c.BoxHeight);
                (left, top, right, bottom) = any ? (MathF.Min(left, x0), MathF.Min(top, y0), MathF.Max(right, x1), MathF.Max(bottom, y1)) : (x0, y0, x1, y1);
                any = true;
            }
            node.HasBox = any;
            (node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight) = any ? (left, top, right - left, bottom - top) : (0, 0, 0, 0);
            return node;
        }

        /// <summary>From <paramref name="node"/>'s user space to the root's: its own transform and every ancestor's.</summary>
        private Affine ToRoot(SvgNode node)
        {
            Affine m = node.Local;
            for (int p = node.Parent; p >= 0; p = _nodes[p].Parent)
                m = _nodes[p].Local.Then(m);
            return m;
        }

        /// <summary>The union of the rendered children's boxes of node <paramref name="parent"/> (-1, the root), in its user space.</summary>
        private (float, float, float, float) ChildrenBox(int parent, int from, int end)
        {
            bool any = false;
            float left = 0, top = 0, right = 0, bottom = 0;
            for (int i = from; i < end; i = _nodes[i].End)
            {
                SvgNode child = _nodes[i];
                if (child.Parent != parent || !child.HasBox || IsNotRendered(child.Element.Style))
                    continue;
                (float x0, float y0, float x1, float y1) = SvgBounds.Transformed(child.Local, child.BoxX, child.BoxY, child.BoxWidth, child.BoxHeight);
                (left, top, right, bottom) = any ? (MathF.Min(left, x0), MathF.Min(top, y0), MathF.Max(right, x1), MathF.Max(bottom, y1)) : (x0, y0, x1, y1);
                any = true;
            }
            return any ? (left, top, right - left, bottom - top) : (0, 0, 0, 0);
        }

        /// <summary>Rows a hit test's path keeps: all of them (its coverage rows are never made, only its edges tested).</summary>
        private const int HitRows = 1 << 30;

        private SvgPaint[] _paint = [];

        /// <summary>Node <paramref name="index"/>'s paint as last worked out (<see cref="ComputePaints"/>).</summary>
        internal ref readonly SvgPaint PaintOf(int index) => ref _paint[index];

        /// <summary>Every node's paint, in tree order: an instance's from its parent node's where it inherits.</summary>
        internal void ComputePaints()
        {
            if (_paint.Length < _nodes.Count)
                _paint = new SvgPaint[_nodes.Count * 2];
            ComputedStyle rootStyle = Root.Style;
            for (int i = 0; i < _nodes.Count; i++)
            {
                SvgNode node = _nodes[i];
                if (node.Element.Style is not { } style)
                {
                    _paint[i] = default;
                    continue;
                }
                if (node.Host == null)
                    _paint[i] = SvgPaint.Of(style, node.Element);
                else
                {
                    SvgPaint parent = node.Parent >= 0 ? _paint[node.Parent] : rootStyle != null ? SvgPaint.Of(rootStyle, Root) : default;
                    _paint[i] = SvgPaint.Instanced(style, node.Element, (node.Element.Parent as Element)?.Style, parent);
                }
            }
        }

        private bool[] _rendered = [];
        private Affine[] _toDevice = [];
        private readonly PathRasterizer _hit = new PathRasterizer();

        /// <summary>
        /// The topmost element drawn at (<paramref name="x"/>, <paramref name="y"/>), in device px from the top left of a
        /// content box of <paramref name="width"/> × <paramref name="height"/> device px, as <c>pointer-events</c> lets it be
        /// hit (SVG 2 §15.6): by its fill or stroke as painted and visible unless the property says otherwise; null where
        /// no element is, so the svg itself is hit.
        /// </summary>
        internal Element HitTest(float x, float y, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return null;
            Measure(width / _scale, height / _scale);
            EnsureGeometry();
            int count = _nodes.Count;
            if (_rendered.Length < count)
                (_rendered, _toDevice) = (new bool[count * 2], new Affine[count * 2]);
            Affine viewport = Viewport(width, height, _scale);
            for (int i = 0; i < count; i++)
            {
                SvgNode node = _nodes[i];
                bool parentRendered = node.Parent < 0 || _rendered[node.Parent];
                _rendered[i] = parentRendered && !IsNotRendered(node.Element.Style);
                _toDevice[i] = (node.Parent < 0 ? viewport : _toDevice[node.Parent]).Then(node.Local);
            }
            for (int i = count - 1; i >= 0; i--)
            {
                SvgNode node = _nodes[i];
                if (node.Kind == SvgNodeKind.Shape && _rendered[i] && node.Verbs.Length > 0 && Hits(node, _toDevice[i], x, y) && Unclipped(i, x, y))
                    return node.Host ?? node.Element;
                if (node.Kind == SvgNodeKind.Text && _rendered[i] && node.HasBox && HitsText(node, _toDevice[i], x, y) is { } hit && Unclipped(i, x, y))
                    return node.Host ?? hit;
            }
            return null;
        }

        /// <summary>Whether the point is inside the clip of node <paramref name="index"/> and of every ancestor that has one: a clipped-out part is not hit.</summary>
        private bool Unclipped(int index, float x, float y)
        {
            for (int i = index; i >= 0; i = _nodes[i].Parent)
            {
                SvgNode node = _nodes[i];
                if (node.Clip is not { } clip)
                    continue;
                Affine toDevice = clip.ToDevice(_toDevice[i], node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight);
                bool inside = false;
                foreach ((SvgVerb[] verbs, float[] points, Affine local, bool evenOdd) in clip.Shapes)
                {
                    _hit.Begin(1, HitRows);
                    _hit.Fill(verbs, points, toDevice.Then(local));
                    if (inside = _hit.Contains(x, y, evenOdd))
                        break;
                }
                if (!inside)
                    return false;
            }
            return true;
        }

        /// <summary>A text is hit within its glyphs' cells (SVG 2 §11.13), as its painted and visible run's element: approximated by its box.</summary>
        private static Element HitsText(SvgNode node, Affine device, float x, float y)
        {
            if (node.Element.Style is not { } style || style.PointerEvents.Keyword == CssKeywords.None || style.Visibility.Keyword != CssKeywords.Visible)
                return null;
            (float left, float top, float right, float bottom) = SvgBounds.Transformed(device, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight);
            return x >= left && x <= right && y >= top && y <= bottom ? node.Element : null;
        }

        private bool Hits(SvgNode node, Affine device, float x, float y)
        {
            ComputedStyle style = node.Element.Style;
            int events = style.PointerEvents.Keyword;
            if (events == CssKeywords.None)
                return false;
            bool visible = style.Visibility.Keyword == CssKeywords.Visible;
            bool fillPainted = !style.Fill.IsKeyword(CssKeywords.None), strokePainted = !style.Stroke.IsKeyword(CssKeywords.None);
            (bool fill, bool stroke) = events switch
            {
                CssKeywords.Visiblefill => (visible, false),
                CssKeywords.Visiblestroke => (false, visible),
                CssKeywords.Visible => (visible, visible),
                CssKeywords.Painted => (fillPainted, strokePainted),
                CssKeywords.Fill => (true, false),
                CssKeywords.Stroke => (false, true),
                CssKeywords.All or CssKeywords.BoundingBox => (true, true),
                _ => (visible && fillPainted, visible && strokePainted),          // auto, visiblePainted
            };
            if (!fill && !stroke)
                return false;
            float width = SvgScenePainter.StrokeWidth(style, MathF.Sqrt((_viewWidth * _viewWidth + _viewHeight * _viewHeight) / 2), _scale);
            float reach = width * PathRasterizer.ScaleOf(device) * MathF.Max(1, node.MiterLimit) + 1;
            (float left, float top, float right, float bottom) = SvgBounds.Transformed(device, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight);
            if (x < left - reach || x > right + reach || y < top - reach || y > bottom + reach)
                return false;
            if (events == CssKeywords.BoundingBox)
                return x >= left && x <= right && y >= top && y <= bottom;
            if (fill)
            {
                _hit.Begin(1, HitRows);
                _hit.Fill(node.Verbs, node.Points, device);
                if (_hit.Contains(x, y, node.EvenOdd))
                    return true;
            }
            if (stroke && width > 0)
            {
                _hit.Begin(1, HitRows);
                _hit.Stroke(node.Verbs, node.Points, device, new StrokeStyle(width, node.Cap, node.Join, node.MiterLimit));
                return _hit.Contains(x, y);
            }
            return false;
        }

        // ---- drawing ----

        /// <summary>
        /// The drawing at <paramref name="width"/> × <paramref name="height"/> device px, the svg's content box: rasterised
        /// again when its size or anything in it changed since the last, its frame set on <see cref="Image"/>.
        /// </summary>
        public void Render(int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;
            bool whole = _structureDirty || _restructured || width != _width || height != _height;
            if (width != _width || height != _height)
            {
                (_width, _height) = (width, height);
                _changed = true;
            }
            Measure(width / _scale, height / _scale);
            if (!_changed && !StylesChanged())
                return;
            _changed = false;
            EnsureGeometry();
            int bytes = width * height * 4;
            if (_pixels.Length < bytes)
            {
                _pixels = new byte[bytes];
                whole = true;
            }
            Affine viewport = Viewport(width, height, _scale);
            ComputePaints();
            PixelRect damage = Damage(viewport, width, height, whole || _restructured);
            _restructured = false;
            if (damage.Width <= 0 || damage.Height <= 0)
                return;
            (_painter ??= new SvgScenePainter()).Paint(this, _pixels, width, height, viewport, damage);
            Renders++;
            LastDamage = damage;
            Image.SetFrame(_pixels, width, height, width * 4, damage);
        }

        /// <summary>The device px the last drawing painted again: the whole drawing, or the bounds a change touched (SV5).</summary>
        public PixelRect LastDamage { get; private set; }

        /// <summary>How many shapes the scene's drawings covered: a change repaints only those its damage meets (SV5).</summary>
        public int ShapesPainted => _painter?.ShapesPainted ?? 0;

        /// <summary>The viewport's normalised diagonal in user units (SVG 2 §8.9), which a percentage stroke width refers to.</summary>
        internal float Diagonal
        {
            get
            {
                (float w, float h) = UserViewport();
                return MathF.Sqrt((w * w + h * h) / 2);
            }
        }

        /// <summary>
        /// Every node's drawn bounds brought up to date, and what is to be painted again (SV5): the whole drawing after a
        /// resize or an insertion or removal, else the union of the old and new bounds of every node read again since the
        /// last drawing and of everything under a group that was; past half the drawing, the whole of it.
        /// </summary>
        private PixelRect Damage(Affine viewport, int width, int height, bool whole)
        {
            int count = _nodes.Count;
            if (_toDevice.Length < count)
                (_rendered, _toDevice) = (new bool[count * 2], new Affine[count * 2]);
            float left = float.PositiveInfinity, top = float.PositiveInfinity, right = float.NegativeInfinity, bottom = float.NegativeInfinity;
            void Add(float l, float t, float r, float b)
            {
                if (!(r > l) || !(b > t))
                    return;
                (left, top, right, bottom) = (MathF.Min(left, l), MathF.Min(top, t), MathF.Max(right, r), MathF.Max(bottom, b));
            }
            float diagonal = Diagonal;
            int changedUntil = -1;
            for (int i = 0; i < count; i++)
            {
                SvgNode node = _nodes[i];
                _toDevice[i] = (node.Parent < 0 ? viewport : _toDevice[node.Parent]).Then(node.Local);
                bool changed = whole || node.Changed || i < changedUntil;
                if (node.Changed && node.Kind == SvgNodeKind.Group)
                    changedUntil = Math.Max(changedUntil, node.End);
                node.Changed = false;
                if (changed)
                    Add(node.DrawnLeft, node.DrawnTop, node.DrawnRight, node.DrawnBottom);
                if (node.Kind != SvgNodeKind.Group)
                {
                    ShapeBounds(node, _toDevice[i], diagonal, _scale, _paint[i]);
                    if (changed)
                        Add(node.DrawnLeft, node.DrawnTop, node.DrawnRight, node.DrawnBottom);
                }
            }
            for (int i = count - 1; i >= 0; i--)        // a group's bounds: its children's, which come after it
            {
                SvgNode group = _nodes[i];
                if (group.Kind != SvgNodeKind.Group)
                    continue;
                (group.DrawnLeft, group.DrawnTop, group.DrawnRight, group.DrawnBottom) = (float.PositiveInfinity, float.PositiveInfinity, float.NegativeInfinity, float.NegativeInfinity);
                for (int c = i + 1; c < group.End; c = _nodes[c].End)
                {
                    SvgNode child = _nodes[c];
                    (group.DrawnLeft, group.DrawnTop) = (MathF.Min(group.DrawnLeft, child.DrawnLeft), MathF.Min(group.DrawnTop, child.DrawnTop));
                    (group.DrawnRight, group.DrawnBottom) = (MathF.Max(group.DrawnRight, child.DrawnRight), MathF.Max(group.DrawnBottom, child.DrawnBottom));
                }
            }
            if (whole)
                return new PixelRect(0, 0, width, height);
            int x0 = Math.Max(0, (int)MathF.Floor(left)), y0 = Math.Max(0, (int)MathF.Floor(top));
            int x1 = Math.Min(width, (int)MathF.Ceiling(right)), y1 = Math.Min(height, (int)MathF.Ceiling(bottom));
            if (x1 <= x0 || y1 <= y0)
                return default;
            if ((long)(x1 - x0) * (y1 - y0) * 2 > (long)width * height)
                return new PixelRect(0, 0, width, height);
            return new PixelRect(x0, y0, x1 - x0, y1 - y0);
        }

        /// <summary>A shape's drawn bounds through <paramref name="device"/>: its box's corners, grown by what its stroke can reach and a pixel of anti-aliasing.</summary>
        private static void ShapeBounds(SvgNode node, Affine device, float diagonal, float scale, in SvgPaint paint)
        {
            if (!node.HasBox || node.Element.Style == null)
            {
                (node.DrawnLeft, node.DrawnTop, node.DrawnRight, node.DrawnBottom) = (0, 0, 0, 0);
                return;
            }
            float width = paint.Stroke.IsKeyword(CssKeywords.None) ? 0 : SvgScenePainter.StrokeWidth(paint.StrokeWidth, diagonal, scale);
            float reach = width / 2 * PathRasterizer.ScaleOf(device) * (node.Join == SvgLineJoin.Miter ? MathF.Max(1.5f, node.MiterLimit) : 1.5f) + 1;
            (float l, float t, float r, float b) = SvgBounds.Transformed(device, node.BoxX, node.BoxY, node.BoxWidth, node.BoxHeight);
            (node.DrawnLeft, node.DrawnTop, node.DrawnRight, node.DrawnBottom) = (l - reach, t - reach, r + reach, b + reach);
        }

        /// <summary>Whether a restyle replaced any element's style since the scene was drawn.</summary>
        private bool StylesChanged()
        {
            EnsureStructure();
            foreach (SvgNode node in _nodes)
            {
                if (node.Restyled())
                    return true;
            }
            return false;
        }
    }

    /// <summary>Bounds of paths and boxes in user units: exact for lines, at the extrema for curves (SVG 2 §8.10's object bounding box).</summary>
    internal static class SvgBounds
    {
        public static bool Of(ReadOnlySpan<SvgVerb> verbs, ReadOnlySpan<float> p, out float x, out float y, out float width, out float height)
        {
            float left = float.PositiveInfinity, top = float.PositiveInfinity, right = float.NegativeInfinity, bottom = float.NegativeInfinity;
            void Add(float px, float py)
            {
                left = MathF.Min(left, px);
                top = MathF.Min(top, py);
                right = MathF.Max(right, px);
                bottom = MathF.Max(bottom, py);
            }
            int at = 0;
            float cx = 0, cy = 0;
            Span<float> roots = stackalloc float[4];
            foreach (SvgVerb verb in verbs)
            {
                switch (verb)
                {
                    case SvgVerb.Move or SvgVerb.Line:
                        (cx, cy) = (p[at], p[at + 1]);
                        Add(cx, cy);
                        at += 2;
                        break;
                    case SvgVerb.Quadratic:
                        Add(p[at + 2], p[at + 3]);
                        foreach (float t in QuadraticExtrema(cx, p[at], p[at + 2]))
                            Add(Quadratic(cx, p[at], p[at + 2], t), Quadratic(cy, p[at + 1], p[at + 3], t));
                        foreach (float t in QuadraticExtrema(cy, p[at + 1], p[at + 3]))
                            Add(Quadratic(cx, p[at], p[at + 2], t), Quadratic(cy, p[at + 1], p[at + 3], t));
                        (cx, cy) = (p[at + 2], p[at + 3]);
                        at += 4;
                        break;
                    case SvgVerb.Cubic:
                        Add(p[at + 4], p[at + 5]);
                        int n = CubicExtrema(cx, p[at], p[at + 2], p[at + 4], roots);
                        n += CubicExtrema(cy, p[at + 1], p[at + 3], p[at + 5], roots[n..]);
                        for (int i = 0; i < n; i++)
                            Add(Cubic(cx, p[at], p[at + 2], p[at + 4], roots[i]), Cubic(cy, p[at + 1], p[at + 3], p[at + 5], roots[i]));
                        (cx, cy) = (p[at + 4], p[at + 5]);
                        at += 6;
                        break;
                }
            }
            bool any = left <= right;
            (x, y, width, height) = any ? (left, top, right - left, bottom - top) : (0, 0, 0, 0);
            return any;
        }

        /// <summary>The bounds of a box's corners through <paramref name="m"/>: left, top, right, bottom.</summary>
        public static (float, float, float, float) Transformed(Affine m, float x, float y, float width, float height)
        {
            (float x0, float y0) = m.Apply(x, y);
            (float x1, float y1) = m.Apply(x + width, y);
            (float x2, float y2) = m.Apply(x + width, y + height);
            (float x3, float y3) = m.Apply(x, y + height);
            return (MathF.Min(MathF.Min(x0, x1), MathF.Min(x2, x3)), MathF.Min(MathF.Min(y0, y1), MathF.Min(y2, y3)),
                    MathF.Max(MathF.Max(x0, x1), MathF.Max(x2, x3)), MathF.Max(MathF.Max(y0, y1), MathF.Max(y2, y3)));
        }

        private static float Quadratic(float a, float b, float c, float t) => (1 - t) * (1 - t) * a + 2 * (1 - t) * t * b + t * t * c;

        private static float Cubic(float a, float b, float c, float d, float t)
        {
            float u = 1 - t;
            return u * u * u * a + 3 * u * u * t * b + 3 * u * t * t * c + t * t * t * d;
        }

        private static IEnumerable<float> QuadraticExtrema(float a, float b, float c)
        {
            float denominator = a - 2 * b + c;
            if (denominator != 0)
            {
                float t = (a - b) / denominator;
                if (t > 0 && t < 1)
                    yield return t;
            }
        }

        /// <summary>The parameters in (0, 1) where a cubic's derivative is zero, into <paramref name="roots"/>; their count.</summary>
        private static int CubicExtrema(float a, float b, float c, float d, Span<float> roots)
        {
            // B'(t)/3 = (−a + 3b − 3c + d)t² + 2(a − 2b + c)t + (b − a)
            double qa = -a + 3 * b - 3 * c + d, qb = 2 * (a - 2 * b + c), qc = b - a;
            int n = 0;
            if (Math.Abs(qa) < 1e-12)
            {
                if (Math.Abs(qb) > 1e-12 && -qc / qb is double t && t > 0 && t < 1)
                    roots[n++] = (float)t;
                return n;
            }
            double discriminant = qb * qb - 4 * qa * qc;
            if (discriminant < 0)
                return 0;
            double root = Math.Sqrt(discriminant);
            foreach (double t in new[] { (-qb + root) / (2 * qa), (-qb - root) / (2 * qa) })
            {
                if (t > 0 && t < 1)
                    roots[n++] = (float)t;
            }
            return n;
        }
    }
}
