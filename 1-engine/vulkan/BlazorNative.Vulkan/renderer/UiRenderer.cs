using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using BlazorNative.Vulkan.Glue;
using BlazorNative.Paint;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace BlazorNative.Vulkan
{
    /// <summary>quad.frag's instance (ui.glsl's QuadEntry: its Quad, then its rounded clip): nine vec4s.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct QuadInstance
    {
        public float X, Y, Width, Height;
        public CornerFloats RadiiX, RadiiY;
        public float Top, Right, Bottom, Left;
        public uint Colour0, Colour1, Colour2, Colour3;
        public int ClipX0, ClipY0, ClipX1, ClipY1;
        public uint Kind, FirstStop, StopCount;
        public float Opacity;
        public float StartX, StartY, EndX, EndY;
        public int RoundedClip, Unused0, Unused1, Unused2;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct CornerFloats
    {
        public float TopLeft, TopRight, BottomRight, BottomLeft;
    }

    /// <summary>glyph.frag's instance (ui.glsl's Glyph): four ivec4s.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct GlyphInstance
    {
        public int X, Y, Width, Height;
        public int SourceX, SourceY, Page, Transform;
        public uint Colour;
        public float Opacity;
        public int RoundedClip;
        public uint Placed;
        public int ClipX0, ClipY0, ClipX1, ClipY1;
    }

    /// <summary>image.frag's instance (ui.glsl's Picture): a vec4, two ivec4s, then two vec4s: a tile and the steps between tiles.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct ImageInstance
    {
        public float X, Y, Width, Height;
        public int ClipX0, ClipY0, ClipX1, ClipY1;
        public float Opacity;
        public int Transform, RoundedClip;
        public uint Tint;
        public float TileX, TileY, TileWidth, TileHeight;
        public float StepX, StepY, Unused1, Unused2;
    }

    /// <summary>
    /// ui.glsl's RoundedClip: a clip's rectangle and radii in the coordinates of the transform in force where it was
    /// pushed, and the rounded clip around it; four vec4s. Entry 0 is none.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct RoundedClipInstance
    {
        public float X0, Y0, X1, Y1;
        public CornerFloats RadiiX, RadiiY;
        public int Transform, Parent, Unused0, Unused1;
    }

    /// <summary>
    /// ui.glsl's Transform (Interaction-Plan.md §4.8): a display-list transform's matrix and its inverse, the target pixels
    /// per local unit across an edge of constant x and of constant y, and the target clip in force where it was pushed;
    /// five vec4s. Entry 0 is the identity.
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct TransformInstance
    {
        public float A, B, C, D;
        public float E, F, AcrossX, AcrossY;
        public float InverseA, InverseB, InverseC, InverseD;
        public float InverseE, InverseF, Unused1, Unused2;
        public int OuterX0, OuterY0, OuterX1, OuterY1;

        public static TransformInstance Of(Affine matrix, PixelRect outer)
        {
            Affine inverse = matrix.Inverse();
            return new TransformInstance
            {
                A = matrix.A, B = matrix.B, C = matrix.C, D = matrix.D, E = matrix.E, F = matrix.F,
                // The reciprocal lengths of the target gradients of local x and y.
                AcrossX = 1 / MathF.Sqrt(inverse.A * inverse.A + inverse.C * inverse.C),
                AcrossY = 1 / MathF.Sqrt(inverse.B * inverse.B + inverse.D * inverse.D),
                InverseA = inverse.A, InverseB = inverse.B, InverseC = inverse.C, InverseD = inverse.D, InverseE = inverse.E, InverseF = inverse.F,
                OuterX0 = Math.Max(outer.X, -(1 << 24)), OuterY0 = Math.Max(outer.Y, -(1 << 24)),
                OuterX1 = (int)Math.Min((long)outer.X + outer.Width, 1 << 24), OuterY1 = (int)Math.Min((long)outer.Y + outer.Height, 1 << 24),
            };
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct StopInstance
    {
        public float Offset;
        public uint Colour;
    }

    /// <summary>What a frame draws of the display list (<see cref="UiRenderer.Drawn"/>): all of it but to measure what each kind costs.</summary>
    [Flags]
    public enum UiDrawKinds
    {
        None = 0,
        Fills = 1,
        Gradients = 2,
        Borders = 4,
        Shadows = 8,
        Glyphs = 16,
        Images = 32,
        All = Fills | Gradients | Borders | Shadows | Glyphs | Images,
    }

    /// <summary>
    /// A frame's time on the GPU (Performance-Plan.md P12), in milliseconds: from its first command to the render pass
    /// cleared (with any upload of masks and images before it), and from there to the last draw done.
    /// </summary>
    public readonly record struct GpuFrameTime(double Clear, double Draws)
    {
        public double Total => Clear + Draws;
    }

    /// <summary>
    /// The renderer (UI-Engine-Plan.md §4.9): consumes a display list into per-kind instance arrays (quads: fills,
    /// gradients and border rings; glyphs from the atlas), cut into batches where the kind changes, and records a frame as
    /// a handful of instanced draws. Instance data goes into host-visible buffers it allocates once per frame in flight
    /// and grows by replacement; the atlas pages into one R8 array image, uploaded where they changed.
    /// </summary>
    /// <remarks>
    /// U1's simplification: a layer multiplies its content's alpha by its opacity, which equals compositing the layer
    /// while its content does not overlap.
    /// </remarks>
    public sealed unsafe class UiRenderer : IDisposable
    {
        private const int Slots = 3;                   // frames in flight (the screen's two) plus the one being recorded
        private const int InitialLayers = 4;
        private const VkFormat AtlasFormat = VkFormat.R8Unorm;

        private enum Kind : byte { Quad, Glyph, Image }

        /// <summary>What a pipeline's fragment shader tests (Tests in ui.glsl).</summary>
        [Flags]
        private enum Tests : byte { None = 0, RoundedClips = 1, Transforms = 2 }

        /// <summary>
        /// The kinds of quad a batch draws besides fills (quad.frag's flags above <see cref="Tests"/>'): its pipeline
        /// compiles only their code (Performance-Plan.md P25). Outer and inset shadows share their code and their flag.
        /// </summary>
        [Flags]
        private enum QuadKinds : byte { Fills = 0, Gradients = 1, Borders = 2, Shadows = 4, All = 7 }

        private const int TestsCount = 4, QuadKindsCount = 8;

        /// <summary>
        /// Consecutive instances of one kind (and for images, one texture: an image id), all needing the same tests: under a
        /// rounded clip or none, transformed or none. Each batch is drawn by the pipeline making its tests, and for quads
        /// compiling the kinds its instances have: a quad of another kind widens the batch's kinds rather than starting a
        /// batch, so the draws are those one pipeline for every kind would make.
        /// </summary>
        private readonly record struct Batch(Kind Kind, int First, int Count, Tests Tests, int Texture = -1, QuadKinds Kinds = QuadKinds.Fills);

        /// <summary>A clip's rectangle, intersected with those around it, and the innermost rounded clip (0 for none).</summary>
        private readonly record struct ClipInForce(int X0, int Y0, int X1, int Y1, int Rounded);

        private readonly Gpu _gpu;
        private readonly IGlyphCache _glyphs;
        private Images.ImageStore _images;
        private readonly VkDescriptorSetLayout _setLayout, _imageSetLayout;
        private readonly VkPipelineLayout _layout;
        // By kind, then by the quad kinds and the tests their fragment shaders make; all but the plain ones made when first drawn.
        private readonly VkPipeline[] _pipelines = new VkPipeline[3 * QuadKindsCount * TestsCount];
        private readonly VkPipelineColorBlendAttachmentState _blend, _premultipliedBlend;
        private readonly VkRenderPass _renderPass;     // Vulkan 1.1's in place of dynamic rendering; null on 1.3
        private readonly VkDescriptorPool _pool;
        private readonly VkSampler _sampler, _linear;
        private readonly Dictionary<int, (GpuImage Image, VkDescriptorSet Set)> _textures = new Dictionary<int, (GpuImage, VkDescriptorSet)>();
        private readonly List<VkDescriptorPool> _texturePools = new List<VkDescriptorPool>();
        private int _texturePoolFree;
        private const int TexturesPerPool = 64;
        private readonly Slot[] _slots = new Slot[Slots];

        /// <summary>Whole builds in a row in which some instance list held more than four times what it used (<see cref="GiveBack"/>).</summary>
        private int _oversizedBuilds;

        private readonly List<QuadInstance> _quads = new List<QuadInstance>();
        private readonly List<GlyphInstance> _glyphInstances = new List<GlyphInstance>();
        private readonly List<ImageInstance> _imageInstances = new List<ImageInstance>();
        private readonly List<StopInstance> _stops = new List<StopInstance>();
        private readonly List<Batch> _batches = new List<Batch>();
        // The clips in force, innermost last: the rectangle in the current coordinates, and the innermost rounded clip.
        private readonly List<ClipInForce> _clips = new List<ClipInForce>();
        private readonly List<float> _opacities = new List<float>();
        private readonly List<RoundedClipInstance> _roundedClips = new List<RoundedClipInstance>();

        // Transforms (Interaction-Plan.md §4.8): the instances' table, and the entries in force (innermost last), each with
        // the clip stack's depth where it was pushed: clips inside a transform are in its coordinates.
        private readonly List<TransformInstance> _transformInstances = new List<TransformInstance>();
        private readonly List<int> _transformStack = new List<int>();

        // Per entry of _transformInstances: glyph runs drawn with it innermost are placed through its matrix (PlacedText), so
        // they are built anew when it changes.
        private readonly List<bool> _transformPlacesText = new List<bool>();
        private readonly List<(DisplayTransform Transform, int Index)> _transformsInForce = new List<(DisplayTransform, int)>();

        // Per entry of the page list's transforms (_motionCount of them; any other count starts again): the build that last
        // changed its matrix, and whether it moves (changed in consecutive builds), so that its text is sampled through the
        // matrix (PlacedText) until Settle; _movedAt is when a moving entry last changed, and _samplesMovingText whether the
        // instances sample text under one.
        private struct Motion
        {
            public int ChangedAt;
            public bool Moving;
        }

        private Motion[] _motion = [];
        private int _motionCount = -1, _movingCount, _build;
        private long _movedAt;
        private bool _samplesMovingText;

        // Placed glyphs' em squares this build in square pixels, at most an atlas page (PlacedText); _placesText off for a
        // build that follows the atlas starting again.
        private float _placedArea;
        private bool _placesText = true;

        private GpuImage _atlas;
        private int _atlasLayers;
        private bool _atlasReady;
        private int _uploadedGeneration = -1;
        private int _uploadedPages;
        private int _frame;

        // The page's list, and a window's frame drawn under it with the page's origin in it; the page's batches start at _pageBatch.
        private DisplayList _list, _windowFrame;
        private int _pageX, _pageY, _pageBatch, _listBatch;
        private bool _pageChanged, _frameChanged;
        private int _builtGeneration = -1;
        private InstanceCounts _frameEnd;

        // The page's list as its instances were built: which list, painted when, and its transforms rewritten how often since.
        private DisplayList _builtList;
        private int _builtPainted, _builtTransformsRewritten;
        private UiDrawKinds _drawn = UiDrawKinds.All;
        private bool _strips = true;

        // GPU timestamps per slot: the frame's start, the render pass cleared, the draws done.
        private const int TimestampsPerFrame = 3;
        private Timestamps _timestamps;
        private readonly ulong[] _ticks = new ulong[TimestampsPerFrame];

        private sealed class Slot
        {
            public VkDescriptorSet Set;
            public GpuBuffer Quads, Stops, Glyphs, Pictures, Transforms, RoundedClips, Staging;
        }

        /// <param name="images">The document's images, which image commands refer to by id; none when null.</param>
        public UiRenderer(UiDevice device, IGlyphCache glyphs, Images.ImageStore images = null)
        {
            _gpu = device.Gpu;
            Device = device;
            _glyphs = glyphs;
            _images = images;
            Format = UiDevice.Format;

            VkDescriptorSetLayoutBinding* bindings = stackalloc VkDescriptorSetLayoutBinding[7];
            VkShaderStageFlags both = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment;
            for (int i = 0; i < 3; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding { binding = (uint)i, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = both };
            bindings[3] = new VkDescriptorSetLayoutBinding { binding = 3, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            bindings[4] = new VkDescriptorSetLayoutBinding { binding = 4, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = both };
            bindings[5] = new VkDescriptorSetLayoutBinding { binding = 5, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = both };
            bindings[6] = new VkDescriptorSetLayoutBinding { binding = 6, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            var setInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 7, pBindings = bindings };
            VkDescriptorSetLayout setLayout;
            Gpu.Check(_gpu.Api.vkCreateDescriptorSetLayout(&setInfo, null, &setLayout), "vkCreateDescriptorSetLayout");
            _setLayout = setLayout;
            var imageBinding = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 1, stageFlags = VkShaderStageFlags.Fragment };
            var imageSetInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &imageBinding };
            VkDescriptorSetLayout imageSetLayout;
            Gpu.Check(_gpu.Api.vkCreateDescriptorSetLayout(&imageSetInfo, null, &imageSetLayout), "vkCreateDescriptorSetLayout");
            _imageSetLayout = imageSetLayout;

            var range = new VkPushConstantRange { stageFlags = both, size = 16 };
            VkDescriptorSetLayout* setLayouts = stackalloc VkDescriptorSetLayout[2] { setLayout, imageSetLayout };
            var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 2, pSetLayouts = setLayouts, pushConstantRangeCount = 1, pPushConstantRanges = &range };
            VkPipelineLayout layout;
            Gpu.Check(_gpu.Api.vkCreatePipelineLayout(&layoutInfo, null, &layout), "vkCreatePipelineLayout");
            _layout = layout;

            var vertexInput = new VkPipelineVertexInputStateCreateInfo();
            // Source over in the colours' own (sRGB) space, as the references are blended.
            var blend = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = true,
                srcColorBlendFactor = VkBlendFactor.SrcAlpha,
                dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                colorBlendOp = VkBlendOp.Add,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                alphaBlendOp = VkBlendOp.Add,
                colorWriteMask = VkColorComponentFlags.All,
            };
            if (!_gpu.Vulkan13)
                _renderPass = CreateRenderPass(Format);
            _blend = blend;
            // Images are premultiplied, as they are filtered: a transparent texel's colour must not bleed into its neighbours.
            _premultipliedBlend = blend with { srcColorBlendFactor = VkBlendFactor.One };
            foreach (Kind kind in new[] { Kind.Quad, Kind.Glyph, Kind.Image })
                Pipeline(kind, Tests.None, QuadKinds.Fills);

            var samplerInfo = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Nearest,
                minFilter = VkFilter.Nearest,
                mipmapMode = VkSamplerMipmapMode.Nearest,
                addressModeU = VkSamplerAddressMode.ClampToEdge,
                addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge,
            };
            VkSampler sampler;
            Gpu.Check(_gpu.Api.vkCreateSampler(&samplerInfo, null, &sampler), "vkCreateSampler");
            _sampler = sampler;
            samplerInfo.magFilter = samplerInfo.minFilter = VkFilter.Linear;
            Gpu.Check(_gpu.Api.vkCreateSampler(&samplerInfo, null, &sampler), "vkCreateSampler");
            _linear = sampler;

            VkDescriptorPoolSize* sizes = stackalloc VkDescriptorPoolSize[2];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 6 * Slots };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = Slots };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = Slots, poolSizeCount = 2, pPoolSizes = sizes };
            VkDescriptorPool pool;
            Gpu.Check(_gpu.Api.vkCreateDescriptorPool(&poolInfo, null, &pool), "vkCreateDescriptorPool");
            _pool = pool;
            CreateAtlas(InitialLayers);
            for (int i = 0; i < Slots; i++)
            {
                var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = pool, descriptorSetCount = 1, pSetLayouts = &setLayout };
                VkDescriptorSet set;
                Gpu.Check(_gpu.Api.vkAllocateDescriptorSets(&allocate, &set), "vkAllocateDescriptorSets");
                _slots[i] = new Slot { Set = set };
                Ensure(_slots[i], 256, 64, 1024, 16, 4, 4);
            }
        }

        public VkFormat Format { get; }

        /// <summary>
        /// One colour attachment, cleared and stored, already a colour attachment when the pass begins and left one: what
        /// <see cref="Record"/>'s dynamic rendering does, as Vulkan 1.1 says it.
        /// </summary>
        private VkRenderPass CreateRenderPass(VkFormat format)
        {
            var attachment = new VkAttachmentDescription
            {
                format = format,
                samples = VkSampleCountFlags.Count1,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                stencilLoadOp = VkAttachmentLoadOp.DontCare,
                stencilStoreOp = VkAttachmentStoreOp.DontCare,
                initialLayout = VkImageLayout.ColorAttachmentOptimal,
                finalLayout = VkImageLayout.ColorAttachmentOptimal,
            };
            var reference = new VkAttachmentReference { attachment = 0, layout = VkImageLayout.ColorAttachmentOptimal };
            var subpass = new VkSubpassDescription { pipelineBindPoint = VkPipelineBindPoint.Graphics, colorAttachmentCount = 1, pColorAttachments = &reference };
            var info = new VkRenderPassCreateInfo { attachmentCount = 1, pAttachments = &attachment, subpassCount = 1, pSubpasses = &subpass };
            VkRenderPass pass;
            Gpu.Check(_gpu.Api.vkCreateRenderPass(&info, null, &pass), "vkCreateRenderPass");
            return pass;
        }

        /// <summary>Instances and batches of the list last given; what <see cref="Record"/> draws.</summary>
        public int QuadCount => _quads.Count;
        public int GlyphCount => _glyphInstances.Count;
        public int ImageCount => _imageInstances.Count;
        public int BatchCount => _batches.Count;

        /// <summary>
        /// The transform entries the last build rewrote in place, the instances kept (the page's list changed only in its
        /// matrices, Performance-Plan.md P18); -1 when it built the instances anew.
        /// </summary>
        public int TransformsRewritten { get; private set; } = -1;

        /// <summary>
        /// Glyphs the last build of instances left out: its frame needed more masks than the glyph cache holds grown
        /// (<see cref="IGlyphCache.Grows"/>, Tech-Debt S79).
        /// </summary>
        public int GlyphsLeftOut { get; private set; }

        /// <summary>Changes with every list given: a screen shows a new frame only when it did.</summary>
        public int Version { get; private set; }

        /// <summary>The kinds of command frames draw, the rest left out; set to measure what each costs. All by default.</summary>
        public UiDrawKinds Drawn
        {
            get => _drawn;
            set
            {
                if (value == _drawn)
                    return;
                _drawn = value;
                _frameChanged = true;                               // rebuilds both lists
            }
        }

        /// <summary>Borders and outer shadows drawn as strips around their holes (<see cref="AddAround"/>); off draws each as one quad, to test that both draw the same.</summary>
        internal bool DrawsRingsAsStrips
        {
            get => _strips;
            set
            {
                _strips = value;
                _frameChanged = true;
            }
        }

        /// <summary>
        /// Times every frame recorded from now on with GPU timestamps, read without waiting as each frame's slot comes round
        /// again (<see cref="LastGpuTime"/>); false, and nothing timed, where the queue has no timestamps.
        /// </summary>
        public bool MeasureGpu()
        {
            _timestamps ??= Timestamps.TryCreate(_gpu, Slots, TimestampsPerFrame);
            return _timestamps != null;
        }

        /// <summary>The GPU's time for the last frame whose timestamps were read: a frame some frames back (<see cref="MeasureGpu"/>).</summary>
        public GpuFrameTime LastGpuTime { get; private set; }

        /// <summary>How many frames' GPU times were read: changes when <see cref="LastGpuTime"/> does.</summary>
        public int GpuTimesRead { get; private set; }

        /// <summary>
        /// Reads the GPU times of the frame that last used the next frame's slot, if they are there and not read yet. Called
        /// before the next <see cref="Record"/>, outside its timing: on os.net's Venus guest the read is a round trip to the host.
        /// </summary>
        internal void ReadGpuTime()
        {
            if (_timestamps == null || !_timestamps.TryRead(_frame % Slots, _ticks))
                return;
            LastGpuTime = new GpuFrameTime(_timestamps.Milliseconds(_ticks[0], _ticks[1]), _timestamps.Milliseconds(_ticks[1], _ticks[2]));
            GpuTimesRead++;
        }

        // ---- consuming the display list ----

        /// <summary>
        /// The page's display list, drawn by every frame recorded until the next is given: its instances and batches are
        /// rebuilt (rasterising glyphs the atlas lacks) at the next <see cref="BuildInstances"/> or frame.
        /// </summary>
        public void SetDisplayList(DisplayList list)
        {
            _list = list;
            _pageChanged = true;
        }

        /// <summary>
        /// A window's frame (a title bar and borders the app draws itself), drawn under the page with the page's origin at
        /// <paramref name="pageX"/>, <paramref name="pageY"/> in it; null for none. Pixels nothing draws are transparent then.
        /// Rebuilt with the page, once, at the next <see cref="BuildInstances"/> or frame.
        /// </summary>
        public void SetWindowFrame(DisplayList frame, int pageX, int pageY)
        {
            (_windowFrame, _pageX, _pageY) = (frame, pageX, pageY);
            _frameChanged = true;
        }

        /// <summary>
        /// Rebuilds the instances of the lists given since the last build, each once: the page's alone when only it changed,
        /// the window frame's kept. A frame builds them itself; calling this first keeps their cost out of its recording.
        /// </summary>
        public void BuildInstances()
        {
            if (!_pageChanged && !_frameChanged)
                return;
            _build++;
            long now = 0;
            if (!_frameChanged && _builtGeneration == _glyphs.Generation && _list != null && _list == _builtList && _list.Painted == _builtPainted
                && _list.TransformsRewritten != _builtTransformsRewritten && RewriteTransforms(_list, ref now))
            {
                (_builtTransformsRewritten, _pageChanged) = (_list.TransformsRewritten, false);
                Version++;
                return;
            }
            if (_list != null)
                TrackMotion(_list, ref now);
            TransformsRewritten = -1;
            bool whole = _frameChanged || _builtGeneration != _glyphs.Generation;
            int generation, leftOut = _glyphs.LeftOut;
            (_placesText, _samplesMovingText) = (true, false);
            try
            {
                do
                {
                    generation = _glyphs.Generation;
                    _placedArea = 0;
                    if (whole)
                    {
                        GiveBack();
                        _quads.Clear();
                        _glyphInstances.Clear();
                        _imageInstances.Clear();
                        _stops.Clear();
                        _batches.Clear();
                        _transformInstances.Clear();
                        _transformPlacesText.Clear();
                        _roundedClips.Clear();
                        _roundedClips.Add(default);
                        _transformInstances.Add(TransformInstance.Of(Affine.Identity, new PixelRect(0, 0, 1 << 24, 1 << 24)));
                        _transformPlacesText.Add(false);
                        if (_windowFrame != null)
                            Build(_windowFrame);
                        _pageBatch = _batches.Count;
                        _frameEnd = new InstanceCounts(_quads.Count, _glyphInstances.Count, _imageInstances.Count, _stops.Count, _transformInstances.Count, _roundedClips.Count);
                    }
                    else
                    {
                        Truncate(_quads, _frameEnd.Quads);
                        Truncate(_glyphInstances, _frameEnd.Glyphs);
                        Truncate(_imageInstances, _frameEnd.Images);
                        Truncate(_stops, _frameEnd.Stops);
                        Truncate(_transformInstances, _frameEnd.Transforms);
                        Truncate(_transformPlacesText, _frameEnd.Transforms);
                        Truncate(_roundedClips, _frameEnd.RoundedClips);
                        Truncate(_batches, _pageBatch);
                    }
                    if (_list != null)
                        Build(_list);
                    // The atlas started again while glyphs were placed: place them all anew, transformed text sampled so that
                    // what one frame draws fits, and the atlas grown rather than started again, so the next build is the last.
                    whole = true;
                    _placesText = false;
                    _glyphs.Grows = true;
                }
                while (generation != _glyphs.Generation);
            }
            finally
            {
                _glyphs.Grows = false;
            }
            GlyphsLeftOut = _glyphs.LeftOut - leftOut;
            (_builtGeneration, _pageChanged, _frameChanged) = (generation, false, false);
            (_builtList, _builtPainted, _builtTransformsRewritten) = (_list, _list?.Painted ?? 0, _list?.TransformsRewritten ?? 0);
            FindImages();
            Version++;

            static void Truncate<T>(List<T> list, int count) => list.RemoveRange(count, list.Count - count);
        }

        /// <summary>
        /// Lets the instance lists shrink after the page does (Tech-Debt S62), as the display list's do: once some list has held
        /// more than four times what the last whole build used for 8 whole builds in a row, each such list falls to twice that.
        /// </summary>
        private void GiveBack()
        {
            const int Floor = 64, Builds = 8;
            bool oversized = Oversized(_quads) || Oversized(_glyphInstances) || Oversized(_imageInstances) || Oversized(_stops)
                || Oversized(_batches) || Oversized(_transformInstances) || Oversized(_transformPlacesText) || Oversized(_roundedClips);
            _oversizedBuilds = oversized ? _oversizedBuilds + 1 : 0;
            if (_oversizedBuilds < Builds)
                return;
            _oversizedBuilds = 0;
            Shrink(_quads); Shrink(_glyphInstances); Shrink(_imageInstances); Shrink(_stops);
            Shrink(_batches); Shrink(_transformInstances); Shrink(_transformPlacesText); Shrink(_roundedClips);

            static bool Oversized<T>(List<T> list) => list.Capacity > Floor && list.Capacity > 4 * list.Count;

            static void Shrink<T>(List<T> list)
            {
                if (Oversized(list))
                    list.Capacity = Math.Max(2 * list.Count, Floor);
            }
        }

        /// <summary>
        /// Rewrites the page's transform entries whose matrix <paramref name="list"/> changed, its other instances kept; false,
        /// and the instances to be built anew, when the entries do not match the list's or a changed one places text.
        /// </summary>
        private bool RewriteTransforms(DisplayList list, ref long now)
        {
            int offset = _frameEnd.Transforms;
            if (_transformInstances.Count - offset != list.Transforms.Count || _motionCount != list.Transforms.Count)
                return false;
            Span<TransformInstance> entries = CollectionsMarshal.AsSpan(_transformInstances).Slice(offset);
            int rewritten = 0;
            for (int i = 0; i < entries.Length; i++)
            {
                DisplayTransform transform = list.Transforms[i];
                Affine m = transform.Matrix;
                ref TransformInstance entry = ref entries[i];
                if (entry.A == m.A && entry.B == m.B && entry.C == m.C && entry.D == m.D && entry.E == m.E && entry.F == m.F)
                    continue;
                Track(ref _motion[i], ref now);
                if (_transformPlacesText[offset + i])
                    return false;
                entry = TransformInstance.Of(m, transform.Outer);
                rewritten++;
            }
            TransformsRewritten = rewritten;
            return true;
        }

        /// <summary>
        /// Records which of the page's transforms move: those whose matrix changed in this build and the one before. A build
        /// that rewrites transforms in place records those it rewrites (<see cref="RewriteTransforms"/>).
        /// </summary>
        /// <param name="now">The build's timestamp, read once when first needed: 0 until then.</param>
        private void TrackMotion(DisplayList list, ref long now)
        {
            List<DisplayTransform> transforms = list.Transforms;
            if (transforms.Count != _motionCount)
            {
                if (_motion.Length < transforms.Count)
                    _motion = new Motion[Math.Max(transforms.Count, _motion.Length * 2)];
                Array.Clear(_motion, 0, transforms.Count);
                (_motionCount, _movingCount) = (transforms.Count, 0);
                return;
            }
            // The matrices as last built are the instances' entries, while the build before had as many.
            int offset = _frameEnd.Transforms;
            if (_transformInstances.Count - offset != transforms.Count)
                return;
            for (int i = 0; i < transforms.Count; i++)
            {
                Affine m = transforms[i].Matrix;
                TransformInstance entry = _transformInstances[offset + i];
                if (entry.A != m.A || entry.B != m.B || entry.C != m.C || entry.D != m.D || entry.E != m.E || entry.F != m.F)
                    Track(ref _motion[i], ref now);
            }
        }

        private void Track(ref Motion motion, ref long now)
        {
            if (!motion.Moving && motion.ChangedAt == _build - 1)
            {
                motion.Moving = true;
                _movingCount++;
            }
            if (motion.Moving)
                _movedAt = now = now != 0 ? now : Stopwatch.GetTimestamp();
            motion.ChangedAt = _build;
        }

        /// <summary>Entry <paramref name="transform"/> of <paramref name="list"/> moves (<see cref="TrackMotion"/>).</summary>
        private bool Moves(DisplayList list, int transform) => list == _list && _movingCount > 0 && transform < _motionCount && _motion[transform].Moving;

        /// <summary>How long text sampled while its transform moved waits for the motion to stop before <see cref="Settle"/> places it.</summary>
        public const int SettleDelayMilliseconds = 100;

        /// <summary>
        /// Milliseconds until <see cref="Settle"/> has text to place through its matrix again, 0 when it has now; -1 when no
        /// text drawn is sampled because its transform moves. A host waiting for input waits no longer than this.
        /// </summary>
        public int SettleMilliseconds
            => !_samplesMovingText ? -1 : (int)Math.Max(0, SettleDelayMilliseconds - Stopwatch.GetElapsedTime(_movedAt).TotalMilliseconds);

        /// <summary>
        /// Once the transforms that moved text have stood still for <see cref="SettleDelayMilliseconds"/>, builds the page's
        /// instances anew with that text placed through its matrix, as a browser rasterises text again under a transform
        /// that stopped animating; true when it did, and a frame should show it.
        /// </summary>
        public bool Settle()
        {
            if (SettleMilliseconds != 0)
                return false;
            for (int i = 0; i < _motionCount; i++)
                _motion[i].Moving = false;
            _movingCount = 0;
            _pageChanged = true;
            BuildInstances();
            return true;
        }

        /// <summary>Moves the transforms <paramref name="other"/> moves, for a list of the same transforms: a test's fresh renderer drawing what one kept across changes draws.</summary>
        internal void MoveAs(UiRenderer other)
        {
            _motion = (Motion[])other._motion.Clone();
            (_motionCount, _movingCount, _movedAt) = (other._motionCount, other._movingCount, other._movedAt);
        }

        /// <summary>Where the window frame's instances end and the page's begin, in each instance list.</summary>
        private readonly record struct InstanceCounts(int Quads, int Glyphs, int Images, int Stops, int Transforms, int RoundedClips);

        /// <summary>Appends <paramref name="list"/>'s instances and batches, in its own coordinates.</summary>
        private void Build(DisplayList list)
        {
            _listBatch = _batches.Count;
            _clips.Clear();
            _opacities.Clear();
            _transformStack.Clear();
            _transformsInForce.Clear();
            _clips.Add(new ClipInForce(0, 0, list.Width, list.Height, 0));
            _opacities.Add(1);
            foreach (DisplayCommand command in list.Commands)
            {
                ClipInForce clip = _clips[^1];
                float opacity = _opacities[^1];
                PixelRect r = command.Rect;
                int transform = _transformStack.Count > 0 ? _transformStack[^1] : 0;
                switch (command.Kind)
                {
                    case DisplayCommandKind.Rect:
                    case DisplayCommandKind.Gradient:
                    case DisplayCommandKind.Border:
                    {
                        if (r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1 || !Draws(command.Kind))
                            break;
                        var quad = new QuadInstance
                        {
                            X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                            RadiiX = new CornerFloats { TopLeft = command.Radii.TopLeft.X, TopRight = command.Radii.TopRight.X, BottomRight = command.Radii.BottomRight.X, BottomLeft = command.Radii.BottomLeft.X },
                            RadiiY = new CornerFloats { TopLeft = command.Radii.TopLeft.Y, TopRight = command.Radii.TopRight.Y, BottomRight = command.Radii.BottomRight.Y, BottomLeft = command.Radii.BottomLeft.Y },
                            ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1, RoundedClip = clip.Rounded,
                            Opacity = opacity,
                            Colour0 = command.Color,
                        };
                        int quadTransform = transform;
                        if (command.Kind == DisplayCommandKind.Gradient)
                        {
                            GradientFill g = list.Gradients[command.Index];
                            quad.Kind = 1;
                            quad.FirstStop = (uint)_stops.Count;
                            quad.StopCount = (uint)g.StopCount;
                            (quad.StartX, quad.StartY, quad.EndX, quad.EndY) = (g.StartX, g.StartY, g.EndX, g.EndY);
                            for (int i = 0; i < g.StopCount; i++)
                            {
                                GradientStop stop = list.Stops[g.FirstStop + i];
                                _stops.Add(new StopInstance { Offset = stop.Offset, Colour = stop.Color });
                            }
                        }
                        else if (command.Kind == DisplayCommandKind.Border)
                        {
                            BorderSides b = list.Borders[command.Index];
                            quad.Kind = 2;
                            quad.FirstStop = Pattern(b.TopStyle) | Pattern(b.RightStyle) << 8 | Pattern(b.BottomStyle) << 16 | Pattern(b.LeftStyle) << 24;
                            (quad.Top, quad.Right, quad.Bottom, quad.Left) = (b.Top, b.Right, b.Bottom, b.Left);
                            (quad.Colour0, quad.Colour1, quad.Colour2, quad.Colour3) = (b.TopColor, b.RightColor, b.BottomColor, b.LeftColor);
                            (quad.StartX, quad.StartY, quad.EndX, quad.EndY) = (r.X, r.Y, r.Right, r.Bottom);
                        }
                        quad.Kind |= (uint)quadTransform << 8;          // ui.glsl: the kind in the low byte, the transform above it
                        if (command.Kind == DisplayCommandKind.Border && quadTransform == 0)
                            AddAround(quad, BorderHole(quad));
                        else
                            AddQuad(quad);
                        break;
                    }
                    case DisplayCommandKind.Shadow:
                    {
                        if (r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1 || !Draws(command.Kind))
                            break;
                        ShadowFill s = list.Shadows[command.Index];
                        CornerRadii cut = s.CutRadii, shape = s.ShapeRadii;
                        // ui.glsl's Quad for a shadow: the cut box in widths, its radii as a fill's; the shape in line, its
                        // corners' horizontal radii as halves in the last two colours and its vertical ones in the mode's
                        // stop fields; the blur's deviation in the second colour.
                        var shadow = new QuadInstance
                        {
                            X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                            RadiiX = new CornerFloats { TopLeft = cut.TopLeft.X, TopRight = cut.TopRight.X, BottomRight = cut.BottomRight.X, BottomLeft = cut.BottomLeft.X },
                            RadiiY = new CornerFloats { TopLeft = cut.TopLeft.Y, TopRight = cut.TopRight.Y, BottomRight = cut.BottomRight.Y, BottomLeft = cut.BottomLeft.Y },
                            Top = s.Cut.X, Right = s.Cut.Y, Bottom = s.Cut.Right, Left = s.Cut.Bottom,
                            Colour0 = s.Color, Colour1 = BitConverter.SingleToUInt32Bits(s.Sigma),
                            Colour2 = Halves(shape.TopLeft.X, shape.TopRight.X), Colour3 = Halves(shape.BottomRight.X, shape.BottomLeft.X),
                            ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1, RoundedClip = clip.Rounded,
                            Kind = (s.Inset ? 4u : 3u) | (uint)transform << 8,
                            FirstStop = Halves(shape.TopLeft.Y, shape.TopRight.Y), StopCount = Halves(shape.BottomRight.Y, shape.BottomLeft.Y),
                            Opacity = opacity,
                            StartX = s.X, StartY = s.Y, EndX = s.X + s.Width, EndY = s.Y + s.Height,
                        };
                        if (!s.Inset && transform == 0)
                            AddAround(shadow, ShadowHole(shadow));
                        else
                            AddQuad(shadow);
                        break;
                    }
                    case DisplayCommandKind.Glyphs:
                    {
                        if (r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1 || !Draws(command.Kind))
                            break;
                        GlyphRun run = list.Runs[command.Index];
                        if (transform != 0 && PlacedText(transform, _transformsInForce[^1], list, run, r, clip, opacity))
                        {
                            _transformPlacesText[transform] = true;
                            break;
                        }
                        foreach (PlacedGlyph glyph in list.GlyphsOf(run))
                        {
                            if (!_glyphs.TryGet(run.Font, glyph.Glyph, run.Size, glyph.Subpixel, out GlyphSprite sprite))
                                continue;
                            _glyphInstances.Add(new GlyphInstance
                            {
                                X = glyph.X + sprite.Left, Y = glyph.Y - sprite.Top, Width = sprite.Width, Height = sprite.Height,
                                SourceX = sprite.X, SourceY = sprite.Y, Page = sprite.Page,
                                Colour = run.Color, Opacity = opacity, Transform = transform, RoundedClip = clip.Rounded,
                                ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1,
                            });
                            Extend(Kind.Glyph, _glyphInstances.Count - 1, clip.Rounded, transform);
                        }
                        break;
                    }
                    case DisplayCommandKind.Image:
                    {
                        if (_images == null || command.Index < 0 || command.Index >= _images.Count || !Draws(command.Kind)
                            || r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1 || r.Width <= 0 || r.Height <= 0)
                            break;
                        // A vector image is drawn from its raster at the rect's size, made on first use (Hosting-Model-Plan.md HM5).
                        int texture = _images.SizedFor(command.Index, r.Width, r.Height);
                        if (texture < 0 || _images[texture] is { Live: not null, Width: 0 })   // a live image before its first frame
                            break;
                        _imageInstances.Add(new ImageInstance
                        {
                            X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                            ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1,
                            Opacity = opacity, Transform = transform, RoundedClip = clip.Rounded,
                            TileX = r.X, TileY = r.Y, TileWidth = r.Width, TileHeight = r.Height,
                        });
                        Extend(Kind.Image, _imageInstances.Count - 1, clip.Rounded, transform, texture);
                        break;
                    }
                    case DisplayCommandKind.Tiles:
                    {
                        // A background's tiles: one instance however many tiles, image.frag finding each pixel's (Hosting-Model-Plan.md HM4).
                        ImageTiling t = list.Tilings[command.Index];
                        if (_images == null || t.Image < 0 || t.Image >= _images.Count || !Draws(DisplayCommandKind.Image)
                            || r.Right <= clip.X0 || r.X >= clip.X1 || r.Bottom <= clip.Y0 || r.Y >= clip.Y1 || r.Width <= 0 || r.Height <= 0)
                            break;
                        int texture = _images.SizedFor(t.Image, (int)MathF.Round(t.Width), (int)MathF.Round(t.Height));
                        if (texture < 0)
                            break;
                        _imageInstances.Add(new ImageInstance
                        {
                            X = r.X, Y = r.Y, Width = r.Width, Height = r.Height,
                            ClipX0 = clip.X0, ClipY0 = clip.Y0, ClipX1 = clip.X1, ClipY1 = clip.Y1,
                            Opacity = opacity, Transform = transform, RoundedClip = clip.Rounded,
                            TileX = t.X, TileY = t.Y, TileWidth = t.Width, TileHeight = t.Height, StepX = t.StepX, StepY = t.StepY, Tint = Premultiplied(t.Tint),
                        });
                        Extend(Kind.Image, _imageInstances.Count - 1, clip.Rounded, transform, texture);
                        break;
                    }
                    case DisplayCommandKind.PushClip:
                        _clips.Add(new ClipInForce(Math.Max(clip.X0, r.X), Math.Max(clip.Y0, r.Y), Math.Min(clip.X1, r.Right), Math.Min(clip.Y1, r.Bottom),
                            command.Radii.IsZero ? clip.Rounded : AddRoundedClip(r, command.Radii, transform, clip.Rounded)));
                        break;
                    case DisplayCommandKind.PopClip:
                        _clips.RemoveAt(_clips.Count - 1);
                        break;
                    case DisplayCommandKind.PushLayer:
                        _opacities.Add(opacity * command.Opacity);
                        break;
                    case DisplayCommandKind.PopLayer:
                        _opacities.RemoveAt(_opacities.Count - 1);
                        break;
                    case DisplayCommandKind.PushTransform:
                    {
                        // What follows is in the transform's coordinates: its clips start afresh, the target's go with the entry;
                        // rounded clips keep their own coordinates.
                        DisplayTransform t = list.Transforms[command.Index];
                        _transformInstances.Add(TransformInstance.Of(t.Matrix, t.Outer));
                        _transformPlacesText.Add(false);
                        _transformStack.Add(_transformInstances.Count - 1);
                        _transformsInForce.Add((t, command.Index));
                        _clips.Add(new ClipInForce(-(1 << 24), -(1 << 24), 1 << 24, 1 << 24, clip.Rounded));
                        break;
                    }
                    case DisplayCommandKind.PopTransform:
                        _transformStack.RemoveAt(_transformStack.Count - 1);
                        _transformsInForce.RemoveAt(_transformsInForce.Count - 1);
                        _clips.RemoveAt(_clips.Count - 1);
                        break;
                }
            }
        }

        /// <summary>
        /// Text under a transform, drawn as a browser draws it at rest: each glyph rasterised under the matrix's linear part
        /// (under a uniform scale, upright at the scaled size) and placed untransformed where the matrix takes its pen, rounded
        /// as Skia rounds it: to quarters of a pixel along the baseline's axis, or along both when the baseline is oblique.
        /// False, and the run sampled through the matrix instead, while the transform moves by transform-only changes (until
        /// <see cref="Settle"/>), past the build's budget, or under a matrix that collapses the text.
        /// </summary>
        /// <param name="transform">The instances' entry of the transform innermost around the run.</param>
        /// <param name="bounds">The run's rectangle in the transform's coordinates.</param>
        private bool PlacedText(int transform, (DisplayTransform Transform, int Index) inForce, DisplayList list, GlyphRun run, PixelRect bounds, ClipInForce clip, float opacity)
        {
            Affine m = inForce.Transform.Matrix;
            float scale = MathF.Sqrt(MathF.Abs(m.A * m.D - m.B * m.C));
            if (Moves(list, inForce.Index))
            {
                _samplesMovingText = true;
                return false;
            }
            if (!_placesText || !(scale > 1e-3f))
                return false;
            bool upright = ScalesUniformly(m);
            if (!(m.A == 1 && m.D == 1 && upright))
            {
                // Each matrix rasterises its own masks: the atlas takes about a page of new ones a build, not more than it holds.
                float area = run.Size * scale * run.Size * scale * run.GlyphCount;
                if (_placedArea + area > (float)_glyphs.PageSize * _glyphs.PageSize)
                    return false;
                _placedArea += area;
            }

            // The clip the transform was pushed under; the run's own, when it may cut the glyphs, mapped to the target when the
            // matrix keeps axes, else tested in the transform's coordinates (the glyphs then name the transform).
            PixelRect outer = inForce.Transform.Outer;
            int x0 = outer.X, y0 = outer.Y;
            int x1 = (int)Math.Min((long)outer.X + outer.Width, 1 << 24), y1 = (int)Math.Min((long)outer.Y + outer.Height, 1 << 24);
            int clipTransform = 0;
            int margin = (int)MathF.Ceiling(run.Size);
            if (bounds.X - margin < clip.X0 || bounds.Y - margin < clip.Y0 || bounds.Right + margin > clip.X1 || bounds.Bottom + margin > clip.Y1)
            {
                if (m.B == 0 && m.C == 0)
                {
                    double ax = (double)m.A * clip.X0 + m.E, bx = (double)m.A * clip.X1 + m.E, ay = (double)m.D * clip.Y0 + m.F, by = (double)m.D * clip.Y1 + m.F;
                    x0 = Math.Max(x0, (int)Math.Max(Math.Floor(Math.Min(ax, bx)), -(1 << 24)));
                    y0 = Math.Max(y0, (int)Math.Max(Math.Floor(Math.Min(ay, by)), -(1 << 24)));
                    x1 = Math.Min(x1, (int)Math.Min(Math.Ceiling(Math.Max(ax, bx)), 1 << 24));
                    y1 = Math.Min(y1, (int)Math.Min(Math.Ceiling(Math.Max(ay, by)), 1 << 24));
                }
                else
                    (clipTransform, x0, y0, x1, y1) = (transform, clip.X0, clip.Y0, clip.X1, clip.Y1);
            }

            const int Steps = PlacedGlyph.SubpixelSteps;
            bool wholeX = !upright && MathF.Abs(m.A) <= 1e-6f, wholeY = upright || MathF.Abs(m.B) <= 1e-6f;
            foreach (PlacedGlyph glyph in list.GlyphsOf(run))
            {
                (float x, float y) = m.Apply(glyph.PenX, glyph.PenY);
                int qx = wholeX ? (int)MathF.Floor(x + 0.5f) * Steps : (int)MathF.Floor(x * Steps + 0.5f);
                int qy = wholeY ? (int)MathF.Floor(y + 0.5f) * Steps : (int)MathF.Floor(y * Steps + 0.5f);
                GlyphSprite sprite;
                if (upright ? !_glyphs.TryGet(run.Font, glyph.Glyph, run.Size * m.A, qx & (Steps - 1), out sprite)
                    : !_glyphs.TryGet(run.Font, glyph.Glyph, run.Size, m, qx & (Steps - 1), qy & (Steps - 1), out sprite))
                    continue;
                _glyphInstances.Add(new GlyphInstance
                {
                    X = (qx >> PlacedGlyph.SubpixelShift) + sprite.Left, Y = (qy >> PlacedGlyph.SubpixelShift) - sprite.Top, Width = sprite.Width, Height = sprite.Height,
                    SourceX = sprite.X, SourceY = sprite.Y, Page = sprite.Page, Transform = clipTransform, Placed = clipTransform != 0 ? 1u : 0u,
                    Colour = run.Color, Opacity = opacity, RoundedClip = clip.Rounded,
                    ClipX0 = x0, ClipY0 = y0, ClipX1 = x1, ClipY1 = y1,
                });
                Extend(Kind.Glyph, _glyphInstances.Count - 1, clip.Rounded, clipTransform);
            }
            return true;
        }

        /// <summary>Only scales uniformly and translates: text under it is rasterised upright at the scaled size (<see cref="PlacedText"/>).</summary>
        private static bool ScalesUniformly(Affine m) => !(MathF.Abs(m.B) > 1e-6f || MathF.Abs(m.C) > 1e-6f || MathF.Abs(m.A - m.D) > 1e-6f || m.A <= 0);

        /// <summary>Adds a rounded clip in <paramref name="transform"/>'s coordinates inside <paramref name="parent"/>; its index.</summary>
        private int AddRoundedClip(PixelRect rect, CornerRadii radii, int transform, int parent)
        {
            _roundedClips.Add(new RoundedClipInstance
            {
                X0 = rect.X, Y0 = rect.Y, X1 = rect.Right, Y1 = rect.Bottom,
                RadiiX = new CornerFloats { TopLeft = radii.TopLeft.X, TopRight = radii.TopRight.X, BottomRight = radii.BottomRight.X, BottomLeft = radii.BottomLeft.X },
                RadiiY = new CornerFloats { TopLeft = radii.TopLeft.Y, TopRight = radii.TopRight.Y, BottomRight = radii.BottomRight.Y, BottomLeft = radii.BottomLeft.Y },
                Transform = transform, Parent = parent,
            });
            return _roundedClips.Count - 1;
        }

        private void AddQuad(in QuadInstance quad)
        {
            _quads.Add(quad);
            Extend(Kind.Quad, _quads.Count - 1, quad.RoundedClip, (int)(quad.Kind >> 8), quadKinds: (quad.Kind & 0xFF) switch
            {
                0 => QuadKinds.Fills,
                1 => QuadKinds.Gradients,
                2 => QuadKinds.Borders,
                _ => QuadKinds.Shadows,
            });
        }

        /// <summary>A border's hole (x0, y0, x1, y1), where quad.frag covers nothing: its padding box less the inner corners' radii.</summary>
        private static (float X0, float Y0, float X1, float Y1) BorderHole(in QuadInstance q)
        {
            CornerFloats rx = q.RadiiX, ry = q.RadiiY;
            return (q.StartX + q.Left + Math.Max(Math.Max(rx.TopLeft - q.Left, 0), Math.Max(rx.BottomLeft - q.Left, 0)),
                q.StartY + q.Top + Math.Max(Math.Max(ry.TopLeft - q.Top, 0), Math.Max(ry.TopRight - q.Top, 0)),
                q.EndX - q.Right - Math.Max(Math.Max(rx.TopRight - q.Right, 0), Math.Max(rx.BottomRight - q.Right, 0)),
                q.EndY - q.Bottom - Math.Max(Math.Max(ry.BottomRight - q.Bottom, 0), Math.Max(ry.BottomLeft - q.Bottom, 0)));
        }

        /// <summary>An outer shadow's hole, where its cut leaves nothing: the cut box (in the widths' fields) less its corners' radii.</summary>
        private static (float X0, float Y0, float X1, float Y1) ShadowHole(in QuadInstance q)
        {
            CornerFloats rx = q.RadiiX, ry = q.RadiiY;
            return (q.Top + Math.Max(rx.TopLeft, rx.BottomLeft), q.Right + Math.Max(ry.TopLeft, ry.TopRight),
                q.Bottom - Math.Max(rx.TopRight, rx.BottomRight), q.Left - Math.Max(ry.BottomRight, ry.BottomLeft));
        }

        /// <summary>
        /// Adds an untransformed quad that draws nothing over <paramref name="hole"/> as the strips of its rectangle around
        /// the hole's whole pixels, so the hole's pixels are not shaded at all (Performance-Plan.md P12); whole when the hole
        /// is small.
        /// </summary>
        /// <remarks>
        /// The strips' edges are whole pixels, so they rasterise exactly the pixels the whole quad did outside the hole. A
        /// pixel whose centre is in the hole is half a pixel or more inside its edges, so the shader covers it with nothing.
        /// </remarks>
        private void AddAround(in QuadInstance quad, (float X0, float Y0, float X1, float Y1) hole)
        {
            const int SmallestHole = 16;
            int qx0 = (int)quad.X, qy0 = (int)quad.Y, qx1 = qx0 + (int)quad.Width, qy1 = qy0 + (int)quad.Height;
            int hx0 = (int)Math.Max(MathF.Ceiling(hole.X0), qx0), hy0 = (int)Math.Max(MathF.Ceiling(hole.Y0), qy0);
            int hx1 = (int)Math.Min(MathF.Floor(hole.X1), qx1), hy1 = (int)Math.Min(MathF.Floor(hole.Y1), qy1);
            if (hx1 - hx0 < SmallestHole || hy1 - hy0 < SmallestHole || !_strips)
            {
                AddQuad(quad);
                return;
            }
            Strip(quad, qx0, qy0, qx1, hy0);
            Strip(quad, qx0, hy0, hx0, hy1);
            Strip(quad, hx1, hy0, qx1, hy1);
            Strip(quad, qx0, hy1, qx1, qy1);
        }

        private void Strip(QuadInstance quad, int x0, int y0, int x1, int y1)
        {
            if (x1 <= x0 || y1 <= y0)
                return;
            (quad.X, quad.Y, quad.Width, quad.Height) = (x0, y0, x1 - x0, y1 - y0);
            AddQuad(quad);
        }

        private bool Draws(DisplayCommandKind kind) => _drawn == UiDrawKinds.All || (_drawn & kind switch
        {
            DisplayCommandKind.Rect => UiDrawKinds.Fills,
            DisplayCommandKind.Gradient => UiDrawKinds.Gradients,
            DisplayCommandKind.Border => UiDrawKinds.Borders,
            DisplayCommandKind.Shadow => UiDrawKinds.Shadows,
            DisplayCommandKind.Glyphs => UiDrawKinds.Glyphs,
            _ => UiDrawKinds.Images,
        }) != 0;

        /// <summary>
        /// Adds instance <paramref name="index"/> of <paramref name="kind"/> to the last batch, or starts one where the kind,
        /// the texture or the tests it needs change; a quad's kind joins the batch's kinds.
        /// </summary>
        private void Extend(Kind kind, int index, int roundedClip, int transform, int texture = -1, QuadKinds quadKinds = QuadKinds.Fills)
        {
            Tests tests = (roundedClip != 0 ? Tests.RoundedClips : Tests.None) | (transform != 0 ? Tests.Transforms : Tests.None);
            if (_batches.Count > _listBatch && _batches[^1].Kind == kind && _batches[^1].Texture == texture && _batches[^1].Tests == tests)
                _batches[^1] = _batches[^1] with { Count = _batches[^1].Count + 1, Kinds = _batches[^1].Kinds | quadKinds };
            else
                _batches.Add(new Batch(kind, index, 1, tests, texture, quadKinds));
        }

        /// <summary>
        /// Notes the images the batches draw that are not on the GPU yet, for the next frame recorded to upload
        /// (<see cref="UploadImages"/>), and the live images, uploaded by each frame recorded whose source has a newer frame
        /// (<see cref="UploadLive"/>); live ones no longer drawn and no longer registered are retired.
        /// </summary>
        private void FindImages()
        {
            if (_images != null && (_images.TakeReleased(_releasedImages) | TakeDropped()))
                RetireReleased();
            _missingImages.Clear();
            _liveDrawn.Clear();
            foreach (Batch batch in _batches)
            {
                if (batch.Kind != Kind.Image)
                    continue;
                if (_images[batch.Texture].Live != null)
                {
                    if (!_liveDrawn.Contains(batch.Texture))
                        _liveDrawn.Add(batch.Texture);
                }
                else if (_images[batch.Texture].Rgba.Length > 0 && !_textures.ContainsKey(batch.Texture) && !_missingImages.Contains(batch.Texture))
                    _missingImages.Add(batch.Texture);
            }
            if (_live.Count > _liveDrawn.Count)
                RetireLive();
        }

        private const ulong MaxSharedStaging = 256 * 1024;

        // Images the batches draw that no frame has uploaded yet (ids), and staging too large to keep, with the frame that copies from it.
        private readonly List<int> _missingImages = new List<int>();
        private readonly List<(GpuBuffer Buffer, int Frame)> _retiredStaging = new List<(GpuBuffer, int)>();

        /// <summary>Images uploaded since the renderer was made: what tests count.</summary>
        internal int ImageUploads { get; private set; }

        /// <summary>Large uploads' staging not yet freed (for tests).</summary>
        internal int RetiredStagingCount => _retiredStaging.Count;

        /// <summary>
        /// Records, before the frame's render pass, the upload of the images it is the first to draw: once per image, which
        /// stays until the store releases it (<see cref="FreeReleased"/>). Their pixels are read only now, so an image released
        /// or dropped since the instances were built is left out, as one without pixels is.
        /// </summary>
        /// <remarks>
        /// Small uploads share the slot's staging with the live images'. A larger one's is its own, freed once the GPU finished
        /// the frame: a page's first images would otherwise stay in the slot of a page that draws no more.
        /// </remarks>
        private void UploadImages(VkCommandBuffer commands, int slotIndex)
        {
            ulong bytes = 0;
            foreach (int id in _missingImages)
                bytes += (ulong)_images[id].Rgba.Length;
            if (bytes == 0)
            {
                _missingImages.Clear();
                return;
            }
            GpuBuffer staging;
            ulong offset = 0;
            if (bytes <= MaxSharedStaging)
                staging = _liveStaging[slotIndex].Take(_gpu, bytes, out offset);
            else
            {
                staging = _gpu.CreateBuffer(bytes, hostVisible: true, VkBufferUsageFlags.TransferSrc);
                _retiredStaging.Add((staging, _frame));
            }
            foreach (int id in _missingImages)
            {
                Images.DecodedImage decoded = _images[id];
                if (decoded.Rgba.Length == 0)
                    continue;
                var image = new GpuImage(_gpu, new VkExtent2D(decoded.Width, decoded.Height), VkFormat.R8G8B8A8Unorm,
                    VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color);
                _textures[id] = (image, TextureSet(image));
                Premultiply(decoded.Rgba, new Span<byte>(staging.Mapped + offset, decoded.Rgba.Length));
                Barriers.Image(_gpu, commands, image.Image, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
                var region = new VkBufferImageCopy
                {
                    bufferOffset = offset,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    imageExtent = new VkExtent3D(decoded.Width, decoded.Height, 1),
                };
                _gpu.Api.vkCmdCopyBufferToImage(commands, staging.Buffer, image.Image, VkImageLayout.TransferDstOptimal, 1, &region);
                Barriers.Image(_gpu, commands, image.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                    VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
                offset += (ulong)decoded.Rgba.Length;
                ImageUploads++;
            }
            _missingImages.Clear();
        }

        /// <summary>A straight RGBA colour (0xRRGGBBAA) premultiplied, rounded as <see cref="Premultiply"/> rounds texels.</summary>
        private static uint Premultiplied(uint rgba)
        {
            uint alpha = rgba & 0xFF;
            uint Channel(int shift) => ((rgba >> shift & 0xFF) * alpha + 127) / 255 << shift;
            return Channel(24) | Channel(16) | Channel(8) | alpha;
        }

        /// <summary>Straight RGBA to premultiplied, rounded as Skia rounds it.</summary>
        private static void Premultiply(ReadOnlySpan<byte> straight, Span<byte> premultiplied)
        {
            for (int i = 0; i < straight.Length; i += 4)
            {
                int alpha = straight[i + 3];
                for (int c = 0; c < 3; c++)
                    premultiplied[i + c] = (byte)((straight[i + c] * alpha + 127) / 255);
                premultiplied[i + 3] = (byte)alpha;
            }
        }

        // ---- live images (Mirror-Plan.md N7) ----

        /// <summary>
        /// A live image's texture: the version it shows, and either its own image (B8G8R8A8 read opaque, or a canvas's
        /// premultiplied R8G8B8A8, uploaded through the slot's staging) or a GPU frame the source gave, sampled in place through a view of the renderer's
        /// (Mirror-Plan.md N8). <see cref="Set"/> draws whichever it shows.
        /// </summary>
        private sealed class LiveTexture(Images.LiveImage source)
        {
            public readonly Images.LiveImage Source = source;
            public GpuImage Image;
            public VkDescriptorSet Set;
            public int Version;
            public bool Ready;                                  // in SHADER_READ_ONLY, its content kept

            public bool OnGpu;                                  // shows Frame through View; Image is null
            public Images.LiveGpuFrame Frame;
            public VkImageView View;
            public int LastRead;                                // the last frame recorded that samples Frame
        }

        /// <summary>A GPU frame no longer shown, kept with its view and set until the GPU finished frame <see cref="LastRead"/>.</summary>
        private readonly record struct HeldFrame(Images.LiveImage Source, Images.LiveGpuFrame Frame, VkImageView View, VkDescriptorSet Set, int LastRead);

        /// <summary>
        /// What <see cref="Images.LiveImage.Read"/> copies into: the texture made anew at a new size (the old one retired),
        /// and room for the changed rectangle in the slot's staging.
        /// </summary>
        private sealed class LiveTarget(UiRenderer renderer) : Images.ILiveImageTarget
        {
            public LiveTexture Texture;
            public LiveStaging Staging;
            public int Id;
            public GpuBuffer Buffer;
            public ulong Offset;
            public PixelRect Changed;
            public bool Copied;

            public Span<byte> Rows(int width, int height, ref PixelRect changed)
            {
                LiveTexture texture = Texture;
                if (texture.Image == null || texture.Image.Extent.width != width || texture.Image.Extent.height != height)
                {
                    if (texture.OnGpu)
                        renderer.Hold(texture);
                    else
                        renderer.Retire(texture.Image, texture.Set);
                    // A canvas's frames are premultiplied RGBA with alpha (Web-Pages-Plan.md WE23); the others' alpha is ignored.
                    bool translucent = texture.Source.Format == Images.LiveFrameFormat.PremultipliedRgba;
                    texture.Image = new GpuImage(renderer._gpu, new VkExtent2D(width, height), translucent ? VkFormat.R8G8B8A8Unorm : VkFormat.B8G8R8A8Unorm,
                        VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color, opaque: !translucent);
                    texture.Set = renderer.TextureSet(texture.Image);
                    texture.Ready = false;
                    renderer._textures[Id] = (texture.Image, texture.Set);
                    changed = new PixelRect(0, 0, width, height);
                }
                ulong bytes = (ulong)changed.Width * (ulong)changed.Height * 4;
                Buffer = Staging.Take(renderer._gpu, bytes, out Offset);
                (Changed, Copied) = (changed, true);
                return new Span<byte>(Buffer.Mapped + Offset, (int)bytes);
            }
        }

        /// <summary>
        /// A frame slot's staging for every live image it uploads, and small static ones, one after another in shared
        /// buffers (Memory-Plan.md ME14): a buffer an image and slot held 64 KiB for each of a page's icons. They go once
        /// they are more than four times what the slot's last frames took, as the instance lists do.
        /// </summary>
        private sealed class LiveStaging
        {
            private const int KeepFrames = 8;
            private const ulong Least = 64 * 1024;

            private readonly List<GpuBuffer> _buffers = new List<GpuBuffer>();
            private int _current, _frames;
            private ulong _offset, _taken, _most;

            /// <summary>The slot is idle: its next frame fills the buffers from the start.</summary>
            public void Begin()
            {
                (_most, _taken) = (Math.Max(_most, _taken), 0);
                if (++_frames >= KeepFrames)
                {
                    if (Bytes > 4 * Math.Max(_most, Least))
                        Free();
                    (_frames, _most) = (0, 0);
                }
                (_current, _offset) = (0, 0);
            }

            public GpuBuffer Take(Gpu gpu, ulong bytes, out ulong offset)
            {
                while (_current < _buffers.Count && _buffers[_current].Size - _offset < bytes)
                    (_current, _offset) = (_current + 1, 0);
                if (_current == _buffers.Count)
                    _buffers.Add(gpu.CreateBuffer(Math.Max(bytes, Least), hostVisible: true, VkBufferUsageFlags.TransferSrc));
                offset = _offset;
                _offset += bytes;
                _taken += bytes;
                return _buffers[_current];
            }

            public void Free()
            {
                foreach (GpuBuffer buffer in _buffers)
                    buffer.Dispose();
                _buffers.Clear();
                (_current, _offset) = (0, 0);
            }

            /// <summary>Bytes of its buffers (for tests).</summary>
            public ulong Bytes
            {
                get
                {
                    ulong bytes = 0;
                    foreach (GpuBuffer buffer in _buffers)
                        bytes += buffer.Size;
                    return bytes;
                }
            }
        }

        // The live images the batches draw (ids), their textures by id, textures waiting for the frames that may
        // still read them, GPU frames waiting for the GPU to finish their last reads, and descriptor sets of retired
        // textures, written anew for the next texture.
        private readonly List<int> _liveDrawn = new List<int>();
        private readonly Dictionary<int, LiveTexture> _live = new Dictionary<int, LiveTexture>();
        private readonly List<(GpuImage Image, VkDescriptorSet Set, int Frame)> _retired = new List<(GpuImage, VkDescriptorSet, int)>();
        private readonly LiveStaging[] _liveStaging = [new LiveStaging(), new LiveStaging(), new LiveStaging()];
        private readonly List<HeldFrame> _held = new List<HeldFrame>();
        private readonly Stack<VkDescriptorSet> _spareSets = new Stack<VkDescriptorSet>();
        private LiveTarget _liveTarget;

        // The last frame recorded is _frame; every frame up to _finished is known finished on the GPU.
        private int _finished;

        /// <summary>Live image uploads recorded and their bytes, since the renderer was made: what tests count.</summary>
        internal int LiveUploads { get; private set; }
        internal long LiveBytesUploaded { get; private set; }

        /// <summary>The live images' staging, every slot's (for tests).</summary>
        internal long LiveStagingBytes => (long)(_liveStaging[0].Bytes + _liveStaging[1].Bytes + _liveStaging[2].Bytes);

        /// <summary>GPU frames taken and released since the renderer was made: what tests count.</summary>
        internal int GpuFramesTaken { get; private set; }
        internal int GpuFramesReleased { get; private set; }

        /// <summary>Whether it holds GPU frames or textures it no longer shows, or staging, waiting for the frames that read them to finish.</summary>
        internal bool WaitsForGpu => _held.Count > 0 || _retired.Count > 0 || _retiredStaging.Count > 0;

        /// <summary>The device the renderer draws with: GPU frames it samples (<see cref="Images.LiveGpuFrame"/>) are its handles'.</summary>
        public UiDevice Device { get; }

        /// <summary>
        /// Whether a live image the batches draw has a frame newer than its texture's: the next frame recorded uploads it,
        /// or samples it once its fence signalled, so it is worth presenting though the display list did not change.
        /// </summary>
        public bool LiveImagesChanged
        {
            get
            {
                foreach (int id in _liveDrawn)
                {
                    Images.LiveImage source = _images[id].Live;
                    _live.TryGetValue(id, out LiveTexture texture);
                    int pending = source.PendingGpuFrame(out Images.LiveGpuFrame frame);
                    if (pending != 0)
                    {
                        if (pending != texture?.Version && Acquired(frame))
                            return true;
                    }
                    else if (!source.OnGpu && source.Version != 0 && texture?.Version != source.Version)
                        return true;
                }
                return false;
            }
        }

        /// <summary>
        /// Whether the renderer waits on the GPU for images: a live image's GPU frame whose fence has not signalled, or one it
        /// took that waits for the frames that read it to finish before it is released, or a large upload's staging. A host's
        /// loop then looks again within a display interval (<see cref="LiveImagesChanged"/>,
        /// <see cref="UiScreen.CollectFinished"/>), though nothing else changed.
        /// </summary>
        public bool LiveImagesWaiting
        {
            get
            {
                if (_held.Count > 0 || _retiredStaging.Count > 0)
                    return true;
                foreach (int id in _liveDrawn)
                {
                    if (_images[id].Live.PendingGpuFrame(out _) != 0)
                        return true;
                }
                return false;
            }
        }

        /// <summary>A GPU frame may be read: its fence signalled, or it has none. One of another device is taken only to be released.</summary>
        private bool Acquired(in Images.LiveGpuFrame frame)
        {
            if (frame.AcquireFence == 0 || frame.Device != _gpu.Device.Handle)
                return true;
            VkResult status = _gpu.Api.vkGetFenceStatus(new VkFence(frame.AcquireFence));
            if (status == VkResult.NotReady)
                return false;
            Gpu.Check(status, "vkGetFenceStatus");
            return true;
        }

        /// <summary>
        /// The GPU finished every frame recorded up to <paramref name="frame"/> (<see cref="Record"/>'s number): GPU frames
        /// whose last read was among them are released. Presenters call it when a frame's fence says so.
        /// </summary>
        internal void Finished(int frame)
        {
            frame = Math.Min(frame, _frame);
            if (frame <= _finished)
                return;
            _finished = frame;
            ReleaseRetired();
            ReleaseHeld();
        }

        /// <summary>
        /// Records, before the frame's render pass, the upload of each drawn live image's frame newer than its texture: the
        /// rectangle changed since, or the whole frame into a texture made at a new size. A GPU frame is taken instead once
        /// its fence signalled, and sampled in place from this frame on.
        /// </summary>
        private void UploadLive(VkCommandBuffer commands, int slotIndex)
        {
            if (_liveDrawn.Count == 0)
                return;
            LiveTarget target = _liveTarget ??= new LiveTarget(this);
            target.Staging = _liveStaging[slotIndex];
            foreach (int id in _liveDrawn)
            {
                if (!_live.TryGetValue(id, out LiveTexture texture))
                    _live[id] = texture = new LiveTexture(_images[id].Live);
                if (!TakeGpuFrame(commands, id, texture) && !texture.Source.OnGpu)
                    UploadRows(commands, id, texture, target);
                if (texture.OnGpu)
                    texture.LastRead = _frame;
            }
            ReleaseHeld();                                      // those replaced now whose last read is known finished
        }

        /// <summary>Takes the source's newest GPU frame once its fence signalled, and samples it from this frame on; false when there is none to take.</summary>
        private bool TakeGpuFrame(VkCommandBuffer commands, int id, LiveTexture texture)
        {
            int version = texture.Source.PendingGpuFrame(out Images.LiveGpuFrame frame);
            if (version == 0 || version == texture.Version || !Acquired(frame) || !texture.Source.TakeGpuFrame(version))
                return false;
            GpuFramesTaken++;
            if (frame.Device != _gpu.Device.Handle)
            {
                GpuFramesReleased++;
                texture.Source.Release(frame);                  // a frame for another device (one lost since): never read
                return true;
            }
            if (texture.OnGpu)
                Hold(texture);
            else if (texture.Image != null)
            {
                Retire(texture.Image, texture.Set);
                texture.Image = null;
            }
            bool general = frame.Layout == Images.LiveGpuLayout.General;
            VkImageLayout layout = general ? VkImageLayout.General : VkImageLayout.ShaderReadOnlyOptimal;
            var image = new VkImage(frame.Image);
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image,
                viewType = VkImageViewType.Image2D,
                format = (VkFormat)frame.Format,
                components = new VkComponentMapping { a = VkComponentSwizzle.One },
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            VkImageView view;
            Gpu.Check(_gpu.Api.vkCreateImageView(&viewInfo, null, &view), "vkCreateImageView");
            // The fence ordered the producer's writes before this submission; the barrier makes them visible to sampling,
            // and moves a layout the shader cannot sample in.
            VkImageLayout from = (VkImageLayout)frame.Layout;
            Barriers.Image(_gpu, commands, image, from, general || from == VkImageLayout.ShaderReadOnlyOptimal ? from : VkImageLayout.ShaderReadOnlyOptimal,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
            (texture.OnGpu, texture.Frame, texture.View, texture.Version, texture.Ready) = (true, frame, view, version, true);
            texture.Set = TextureSet(view, layout);
            _textures[id] = (null, texture.Set);
            return true;
        }

        /// <summary>Uploads the rows changed since the texture's version, into its own image (made anew at a new size, or after GPU frames).</summary>
        private void UploadRows(VkCommandBuffer commands, int id, LiveTexture texture, LiveTarget target)
        {
            (target.Texture, target.Id, target.Copied) = (texture, id, false);
            int version = texture.Source.Read(texture.Version, target);
            target.Texture = null;
            if (!target.Copied)
                return;
            texture.Version = version;
            PixelRect r = target.Changed;
            if (r.Width <= 0 || r.Height <= 0)
                return;
            VkImageLayout from = texture.Ready ? VkImageLayout.ShaderReadOnlyOptimal : VkImageLayout.Undefined;
            Barriers.Image(_gpu, commands, texture.Image.Image, from, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
            var region = new VkBufferImageCopy
            {
                bufferOffset = target.Offset,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageOffset = new VkOffset3D(r.X, r.Y, 0),
                imageExtent = new VkExtent3D(r.Width, r.Height, 1),
            };
            _gpu.Api.vkCmdCopyBufferToImage(commands, target.Buffer.Buffer, texture.Image.Image, VkImageLayout.TransferDstOptimal, 1, &region);
            Barriers.Image(_gpu, commands, texture.Image.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
            texture.Ready = true;
            LiveUploads++;
            LiveBytesUploaded += (long)r.Width * r.Height * 4;
        }

        /// <summary>Stops showing the texture's GPU frame: it is held until the GPU finished the last frame that read it.</summary>
        private void Hold(LiveTexture texture)
        {
            _held.Add(new HeldFrame(texture.Source, texture.Frame, texture.View, texture.Set, texture.LastRead));
            (texture.OnGpu, texture.Frame, texture.View, texture.Set, texture.LastRead) = (false, default, VkImageView.Null, VkDescriptorSet.Null, 0);
        }

        /// <summary>Releases each held GPU frame whose last read the GPU finished, in the order they finish rather than the order given.</summary>
        private void ReleaseHeld()
        {
            int kept = 0;
            for (int i = 0; i < _held.Count; i++)
            {
                HeldFrame held = _held[i];
                if (held.LastRead > Math.Max(_finished, _frame - Slots))
                {
                    _held[kept++] = held;
                    continue;
                }
                _gpu.Api.vkDestroyImageView(held.View, null);
                _spareSets.Push(held.Set);
                GpuFramesReleased++;
                held.Source.Release(held.Frame);
            }
            _held.RemoveRange(kept, _held.Count - kept);
        }

        /// <summary>Retires the textures of live images no longer drawn and no longer registered.</summary>
        private void RetireLive()
        {
            List<int> gone = null;
            foreach ((int id, LiveTexture texture) in _live)
            {
                if (!texture.Source.Registered && !_liveDrawn.Contains(id))
                    (gone ??= new List<int>()).Add(id);
            }
            foreach (int id in gone ?? [])
            {
                LiveTexture texture = _live[id];
                if (texture.OnGpu)
                    Hold(texture);
                Retire(texture.Image, texture.Set);
                _live.Remove(id);
                _textures.Remove(id);
            }
        }

        private readonly List<int> _releasedImages = new List<int>();

        /// <summary>The images on the GPU, those retired and not yet freed included (for tests).</summary>
        internal int TextureCount => _textures.Count + _retired.Count;

        /// <summary>
        /// Frees the textures of images the store released since the last instances were built, at once where the GPU finished
        /// the frames that drew them: a host calls it each pass, for a page that draws no further frame.
        /// </summary>
        public void FreeReleased()
        {
            if (_images == null || !(_images.TakeReleased(_releasedImages) | TakeDropped()))
                return;
            RetireReleased();
            ReleaseRetired();
        }

        private int _pixelsDropped;

        /// <summary>The images on the GPU whose pixels a store dropped since the last look, added to <c>_releasedImages</c>; whether any were.</summary>
        private bool TakeDropped()
        {
            int dropped = Images.ImageStore.PixelsDropped;
            if (dropped == _pixelsDropped)
                return false;
            _pixelsDropped = dropped;
            int before = _releasedImages.Count;
            foreach (int id in _textures.Keys)
            {
                if (_images[id] is { Live: null, Rgba.Length: 0 })
                    _releasedImages.Add(id);
            }
            return _releasedImages.Count > before;
        }

        /// <summary>The textures of images the store released (<see cref="Images.ImageStore.TakeReleased"/>); a live one is <see cref="RetireLive"/>'s.</summary>
        private void RetireReleased()
        {
            foreach (int id in _releasedImages)
            {
                if (!_live.ContainsKey(id) && _textures.Remove(id, out (GpuImage Image, VkDescriptorSet Set) texture))
                    Retire(texture.Image, texture.Set);
            }
            _releasedImages.Clear();
        }

        /// <summary>Keeps <paramref name="image"/>, and its set until no frame in flight can read them.</summary>
        private void Retire(GpuImage image, VkDescriptorSet set)
        {
            if (image != null || set != VkDescriptorSet.Null)
                _retired.Add((image, set, _frame));
        }

        /// <summary>Frees what was retired and no unfinished frame can read: the frames up to its last known finished, or a full round of slots ago.</summary>
        private void ReleaseRetired()
        {
            for (int i = _retired.Count - 1; i >= 0; i--)
            {
                (GpuImage image, VkDescriptorSet set, int frame) = _retired[i];
                if (frame > Math.Max(_finished, _frame - Slots))
                    continue;
                image?.Dispose();
                if (set != VkDescriptorSet.Null)
                    _spareSets.Push(set);
                _retired.RemoveAt(i);
            }
            for (int i = _retiredStaging.Count - 1; i >= 0; i--)
            {
                if (_retiredStaging[i].Frame > Math.Max(_finished, _frame - Slots))
                    continue;
                _retiredStaging[i].Buffer.Dispose();
                _retiredStaging.RemoveAt(i);
            }
        }

        /// <summary>Every live texture and what was retired, freed at once, and every GPU frame taken released: the device is idle.</summary>
        private void FreeLive()
        {
            foreach (LiveStaging staging in _liveStaging)
                staging.Free();
            foreach (LiveTexture texture in _live.Values)
            {
                if (texture.OnGpu)
                    Hold(texture);
            }
            _finished = _frame;
            ReleaseHeld();
            foreach ((GpuImage image, VkDescriptorSet _, int _) in _retired)
                image?.Dispose();
            foreach ((GpuBuffer staging, int _) in _retiredStaging)
                staging.Dispose();
            _retiredStaging.Clear();
            _missingImages.Clear();
            _live.Clear();
            _liveDrawn.Clear();
            _retired.Clear();
            _spareSets.Clear();
        }

        /// <summary>A descriptor set for one image through the linear sampler: a retired texture's, else from pools of <see cref="TexturesPerPool"/> made as needed.</summary>
        private VkDescriptorSet TextureSet(GpuImage image) => TextureSet(image.View, VkImageLayout.ShaderReadOnlyOptimal);

        private VkDescriptorSet TextureSet(VkImageView view, VkImageLayout layout)
        {
            if (_spareSets.TryPop(out VkDescriptorSet spare))
                return WriteTextureSet(spare, view, layout);
            if (_texturePoolFree == 0)
            {
                var size = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = TexturesPerPool };
                var info = new VkDescriptorPoolCreateInfo { maxSets = TexturesPerPool, poolSizeCount = 1, pPoolSizes = &size };
                VkDescriptorPool pool;
                Gpu.Check(_gpu.Api.vkCreateDescriptorPool(&info, null, &pool), "vkCreateDescriptorPool");
                _texturePools.Add(pool);
                _texturePoolFree = TexturesPerPool;
            }
            VkDescriptorSetLayout layoutOfSet = _imageSetLayout;
            var allocate = new VkDescriptorSetAllocateInfo { descriptorPool = _texturePools[^1], descriptorSetCount = 1, pSetLayouts = &layoutOfSet };
            VkDescriptorSet set;
            Gpu.Check(_gpu.Api.vkAllocateDescriptorSets(&allocate, &set), "vkAllocateDescriptorSets");
            _texturePoolFree--;
            return WriteTextureSet(set, view, layout);
        }

        private VkDescriptorSet WriteTextureSet(VkDescriptorSet set, VkImageView view, VkImageLayout layout)
        {
            var imageInfo = new VkDescriptorImageInfo { sampler = _linear, imageView = view, imageLayout = layout };
            var write = new VkWriteDescriptorSet { dstSet = set, dstBinding = 0, descriptorCount = 1, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &imageInfo };
            _gpu.Api.vkUpdateDescriptorSets(1, &write, 0, null);
            return set;
        }

        // ---- recording a frame ----

        private VkPipeline Pipeline(Kind kind, Tests tests, QuadKinds kinds)
        {
            ref VkPipeline pipeline = ref _pipelines[((int)kind * QuadKindsCount + (int)kinds) * TestsCount + (int)tests];
            if (pipeline != VkPipeline.Null)
                return pipeline;
            var vertexInput = new VkPipelineVertexInputStateCreateInfo();
            (uint[] vertex, uint[] fragment) = ShadersOf(kind);
            pipeline = GraphicsPipelines.Create(_gpu, _layout, vertex, fragment, &vertexInput, kind == Kind.Image ? _premultipliedBlend : _blend, Format,
                renderPass: _renderPass, fragmentConstant: Constant(tests, kinds));
            return pipeline;
        }

        private static (uint[] Vertex, uint[] Fragment) ShadersOf(Kind kind) => kind switch
        {
            Kind.Quad => (Shaders.QuadVert, Shaders.QuadFrag),
            Kind.Glyph => (Shaders.GlyphVert, Shaders.GlyphFrag),
            _ => (Shaders.ImageVert, Shaders.ImageFrag),
        };

        /// <summary>
        /// Every pipeline <see cref="Pipeline"/> can create: a name, its fragment shader, and the value of the shader's
        /// specialization constant 0. What ShaderSizeTests holds to budgets (Performance-Plan.md P23).
        /// </summary>
        internal static (string Name, uint[] Fragment, uint Constant)[] PipelineVariants()
        {
            var variants = new List<(string, uint[], uint)>();
            foreach (Kind kind in new[] { Kind.Quad, Kind.Glyph, Kind.Image })
                for (QuadKinds kinds = QuadKinds.Fills; kinds <= (kind == Kind.Quad ? QuadKinds.All : QuadKinds.Fills); kinds++)
                    for (Tests tests = Tests.None; tests <= (Tests.RoundedClips | Tests.Transforms); tests++)
                        variants.Add((kind == Kind.Quad ? $"{kind}, kinds {kinds}, tests {tests}" : $"{kind}, tests {tests}", ShadersOf(kind).Fragment, Constant(tests, kinds)));
            return variants.ToArray();
        }

        /// <summary>The fragment shader's specialization constant 0: Tests in ui.glsl, the quad kinds above its flags.</summary>
        private static uint Constant(Tests tests, QuadKinds kinds) => (uint)tests | (uint)kinds << 2;

        /// <summary>The quad batches' kinds in drawing order (for tests).</summary>
        internal List<string> QuadBatchKinds()
        {
            var kinds = new List<string>();
            foreach (Batch batch in _batches)
            {
                if (batch.Kind == Kind.Quad)
                    kinds.Add(batch.Kinds.ToString());
            }
            return kinds;
        }

        /// <summary>Vulkan 1.1's render pass the frames draw in, which a target's framebuffers are made for; null with dynamic rendering.</summary>
        internal VkRenderPass RenderPass => _renderPass;

        /// <summary>
        /// Records the frame into <paramref name="image"/> (from UNDEFINED, left as a colour attachment): uploads of
        /// masks and images, then the batches. <paramref name="framebuffer"/> is the target's on <paramref name="view"/> for <see cref="RenderPass"/>, if any.
        /// Returns the frame's number, which its presenter gives <see cref="Finished"/> once the GPU finished it.
        /// </summary>
        /// <remarks>Its slot's frame before it, <see cref="Slots"/> frames back, has finished: presenters keep fewer in flight.</remarks>
        internal int Record(VkCommandBuffer commands, VkImage image, VkImageView view, VkFramebuffer framebuffer, VkExtent2D extent)
        {
            BuildInstances();
            int slotIndex = _frame++ % Slots;
            Slot slot = _slots[slotIndex];
            if (_timestamps != null)
            {
                _timestamps.Begin(commands, slotIndex);
                _timestamps.Write(commands, slotIndex, 0, VkPipelineStageFlags.TopOfPipe);
            }
            Ensure(slot, _quads.Count, _stops.Count, _glyphInstances.Count, _imageInstances.Count, _transformInstances.Count, _roundedClips.Count);
            CollectionsMarshal.AsSpan(_quads).CopyTo(slot.Quads.As<QuadInstance>());
            CollectionsMarshal.AsSpan(_transformInstances).CopyTo(slot.Transforms.As<TransformInstance>());
            CollectionsMarshal.AsSpan(_roundedClips).CopyTo(slot.RoundedClips.As<RoundedClipInstance>());
            CollectionsMarshal.AsSpan(_imageInstances).CopyTo(slot.Pictures.As<ImageInstance>());
            CollectionsMarshal.AsSpan(_stops).CopyTo(slot.Stops.As<StopInstance>());
            CollectionsMarshal.AsSpan(_glyphInstances).CopyTo(slot.Glyphs.As<GlyphInstance>());
            UploadAtlas(commands, slot);
            ReleaseRetired();
            ReleaseHeld();
            _liveStaging[slotIndex].Begin();
            UploadImages(commands, slotIndex);
            UploadLive(commands, slotIndex);

            Barriers.Image(_gpu, commands, image, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None, VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
            VkClearValue clear = _windowFrame != null ? new VkClearValue(0f, 0f, 0f, 0f) : new VkClearValue(1f, 1f, 1f, 1f);
            if (_renderPass == VkRenderPass.Null)
            {
                var colour = new VkRenderingAttachmentInfo
                {
                    imageView = view,
                    imageLayout = VkImageLayout.ColorAttachmentOptimal,
                    loadOp = VkAttachmentLoadOp.Clear,
                    storeOp = VkAttachmentStoreOp.Store,
                    clearValue = clear,
                };
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D(0, 0, extent.width, extent.height),
                    layerCount = 1,
                    colorAttachmentCount = 1,
                    pColorAttachments = &colour,
                };
                _gpu.Api.vkCmdBeginRendering(commands, &rendering);
            }
            else
            {
                var begin = new VkRenderPassBeginInfo
                {
                    renderPass = _renderPass,
                    framebuffer = framebuffer,
                    renderArea = new VkRect2D(0, 0, extent.width, extent.height),
                    clearValueCount = 1,
                    pClearValues = &clear,
                };
                _gpu.Api.vkCmdBeginRenderPass(commands, &begin, VkSubpassContents.Inline);
            }
            _timestamps?.Write(commands, slotIndex, 1, VkPipelineStageFlags.BottomOfPipe);
            GraphicsPipelines.SetViewport(_gpu, commands, extent);
            VkDescriptorSet set = slot.Set;
            _gpu.Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Graphics, _layout, 0, 1, &set, 0, null);
            float* frame = stackalloc float[4] { extent.width, extent.height, 0, 0 };
            _gpu.Api.vkCmdPushConstants(commands, _layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 16, frame);
            VkPipeline bound = VkPipeline.Null;
            int texture = -1;
            for (int i = 0; i < _batches.Count; i++)
            {
                Batch batch = _batches[i];
                if (i == _pageBatch && _windowFrame != null)
                {
                    (frame[2], frame[3]) = (_pageX, _pageY);
                    _gpu.Api.vkCmdPushConstants(commands, _layout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 16, frame);
                }
                if (batch.Kind == Kind.Image && !_textures.ContainsKey(batch.Texture))
                    continue;                                   // without its pixels, or a live image whose first GPU frame's fence has not signalled
                VkPipeline pipeline = Pipeline(batch.Kind, batch.Tests, batch.Kinds);
                if (pipeline != bound)
                {
                    _gpu.Api.vkCmdBindPipeline(commands, VkPipelineBindPoint.Graphics, pipeline);
                    bound = pipeline;
                }
                if (batch.Kind == Kind.Image && batch.Texture != texture)
                {
                    VkDescriptorSet imageSet = _textures[batch.Texture].Set;
                    _gpu.Api.vkCmdBindDescriptorSets(commands, VkPipelineBindPoint.Graphics, _layout, 1, 1, &imageSet, 0, null);
                    texture = batch.Texture;
                }
                _gpu.Api.vkCmdDraw(commands, 6, (uint)batch.Count, 0, (uint)batch.First);
            }
            if (_renderPass == VkRenderPass.Null)
                _gpu.Api.vkCmdEndRendering(commands);
            else
                _gpu.Api.vkCmdEndRenderPass(commands);
            _timestamps?.Write(commands, slotIndex, 2, VkPipelineStageFlags.BottomOfPipe);
            return _frame;
        }

        /// <summary>Gives the slot buffers for at least these many instances, replacing outgrown ones (the slot is idle), and points its set at them.</summary>
        private void Ensure(Slot slot, int quads, int stops, int glyphs, int images, int transforms, int roundedClips)
        {
            bool changed = false;
            slot.Transforms = Grown(slot.Transforms, transforms, sizeof(TransformInstance), ref changed);
            slot.Quads = Grown(slot.Quads, quads, sizeof(QuadInstance), ref changed);
            slot.Stops = Grown(slot.Stops, stops, sizeof(StopInstance), ref changed);
            slot.Glyphs = Grown(slot.Glyphs, glyphs, sizeof(GlyphInstance), ref changed);
            slot.Pictures = Grown(slot.Pictures, images, sizeof(ImageInstance), ref changed);
            slot.RoundedClips = Grown(slot.RoundedClips, roundedClips, sizeof(RoundedClipInstance), ref changed);
            if (changed)
                WriteSet(slot);
        }

        private GpuBuffer Grown(GpuBuffer buffer, int count, int stride, ref bool changed)
        {
            ulong needed = (ulong)Math.Max(count, 1) * (ulong)stride;
            if (buffer != null && buffer.Size >= needed)
                return buffer;
            buffer?.Dispose();
            changed = true;
            ulong size = Math.Max(needed + needed / 2, (ulong)stride * 64);
            return _gpu.CreateBuffer(size, hostVisible: true, VkBufferUsageFlags.StorageBuffer);
        }

        private void WriteSet(Slot slot)
        {
            VkDescriptorBufferInfo* buffers = stackalloc VkDescriptorBufferInfo[6];
            buffers[0] = new VkDescriptorBufferInfo { buffer = slot.Quads.Buffer, range = VK_WHOLE_SIZE };
            buffers[1] = new VkDescriptorBufferInfo { buffer = slot.Stops.Buffer, range = VK_WHOLE_SIZE };
            buffers[2] = new VkDescriptorBufferInfo { buffer = slot.Glyphs.Buffer, range = VK_WHOLE_SIZE };
            buffers[3] = new VkDescriptorBufferInfo { buffer = slot.Pictures.Buffer, range = VK_WHOLE_SIZE };
            buffers[4] = new VkDescriptorBufferInfo { buffer = slot.Transforms.Buffer, range = VK_WHOLE_SIZE };
            buffers[5] = new VkDescriptorBufferInfo { buffer = slot.RoundedClips.Buffer, range = VK_WHOLE_SIZE };
            var image = new VkDescriptorImageInfo { sampler = _sampler, imageView = _atlas.View, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
            VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[7];
            for (int i = 0; i < 3; i++)
                writes[i] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = (uint)i, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[i] };
            writes[3] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = 3, descriptorCount = 1, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &image };
            writes[4] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = 4, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[3] };
            writes[5] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = 5, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[4] };
            writes[6] = new VkWriteDescriptorSet { dstSet = slot.Set, dstBinding = 6, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffers[5] };
            _gpu.Api.vkUpdateDescriptorSets(7, writes, 0, null);
        }

        // ---- the atlas ----

        private void CreateAtlas(int layers)
        {
            _atlas?.Dispose();
            _atlas = new GpuImage(_gpu, new VkExtent2D(_glyphs.PageSize, _glyphs.PageSize), AtlasFormat,
                VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, VkImageAspectFlags.Color, layers);
            _atlasLayers = layers;
            _atlasReady = false;
            _uploadedPages = 0;
        }

        /// <summary>
        /// Copies what changed in the atlas pages into the image through the slot's staging buffer: whole pages that are
        /// new (or after the atlas started again), else each page's dirty rectangle. The first use moves every layer to
        /// SHADER_READ_ONLY.
        /// </summary>
        private void UploadAtlas(VkCommandBuffer commands, Slot slot)
        {
            int pages = _glyphs.PageCount;
            if (pages > _atlasLayers)
            {
                Gpu.Check(_gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
                CreateAtlas(Math.Max(pages, _atlasLayers * 2));
                foreach (Slot s in _slots)
                {
                    if (s.Quads != null)
                        WriteSet(s);
                }
            }
            if (_uploadedGeneration != _glyphs.Generation)
            {
                _uploadedGeneration = _glyphs.Generation;
                _uploadedPages = 0;
            }

            int size = _glyphs.PageSize;
            Span<(int Page, PixelRect Rect)> regions = stackalloc (int, PixelRect)[pages];
            int count = 0;
            ulong bytes = 0;
            for (int page = 0; page < pages; page++)
            {
                PixelRect dirty = _glyphs.TakeDirty(page);
                if (page >= _uploadedPages)
                    dirty = new PixelRect(0, 0, size, size);
                if (dirty.Width <= 0 || dirty.Height <= 0)
                    continue;
                regions[count++] = (page, dirty);
                bytes += (ulong)(dirty.Width * dirty.Height);
            }
            _uploadedPages = pages;

            VkImageLayout from = _atlasReady ? VkImageLayout.ShaderReadOnlyOptimal : VkImageLayout.Undefined;
            if (count == 0)
            {
                if (!_atlasReady)
                {
                    Barriers.Image(_gpu, commands, _atlas.Image, from, VkImageLayout.ShaderReadOnlyOptimal, VkPipelineStageFlags2.None, VkAccessFlags2.None,
                        VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageAspectFlags.Color, _atlasLayers);
                    _atlasReady = true;
                }
                return;
            }
            if (slot.Staging == null || slot.Staging.Size < bytes)
            {
                slot.Staging?.Dispose();
                slot.Staging = _gpu.CreateBuffer(Math.Max(bytes, 64 * 1024), hostVisible: true, VkBufferUsageFlags.TransferSrc);
            }
            Span<byte> staging = new Span<byte>(slot.Staging.Mapped, (int)slot.Staging.Size);
            VkBufferImageCopy* copies = stackalloc VkBufferImageCopy[count];
            int offset = 0;
            for (int i = 0; i < count; i++)
            {
                (int page, PixelRect r) = regions[i];
                ReadOnlySpan<byte> pixels = _glyphs.Page(page);
                for (int row = 0; row < r.Height; row++)
                    pixels.Slice((r.Y + row) * size + r.X, r.Width).CopyTo(staging.Slice(offset + row * r.Width));
                copies[i] = new VkBufferImageCopy
                {
                    bufferOffset = (ulong)offset,
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, (uint)page, 1),
                    imageOffset = new VkOffset3D(r.X, r.Y, 0),
                    imageExtent = new VkExtent3D(r.Width, r.Height, 1),
                };
                offset += r.Width * r.Height;
            }
            Barriers.Image(_gpu, commands, _atlas.Image, from, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkImageAspectFlags.Color, _atlasLayers);
            _gpu.Api.vkCmdCopyBufferToImage(commands, slot.Staging.Buffer, _atlas.Image, VkImageLayout.TransferDstOptimal, (uint)count, copies);
            Barriers.Image(_gpu, commands, _atlas.Image, VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead, VkImageAspectFlags.Color, _atlasLayers);
            _atlasReady = true;
        }

        /// <summary>
        /// Another document's images (Interaction-Plan.md §4.5): the textures of the old ones are destroyed once the GPU is
        /// idle; the pipelines, the glyph atlas and the instance buffers stay.
        /// </summary>
        public void SetImages(Images.ImageStore images)
        {
            if (images == _images)
                return;
            Gpu.Check(_gpu.Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle");
            foreach ((GpuImage image, VkDescriptorSet _) in _textures.Values)
                image?.Dispose();
            _textures.Clear();
            FreeLive();
            foreach (VkDescriptorPool pool in _texturePools)
                _gpu.Api.vkDestroyDescriptorPool(pool, null);
            _texturePools.Clear();
            _texturePoolFree = 0;
            _images = images;
            _frameChanged = true;                                   // the batches name the old images' textures
        }

        public void Dispose()
        {
            _gpu.Api.vkDeviceWaitIdle();
            _timestamps?.Dispose();
            foreach (Slot slot in _slots)
            {
                slot?.Quads?.Dispose();
                slot?.Stops?.Dispose();
                slot?.Glyphs?.Dispose();
                slot?.Pictures?.Dispose();
                slot?.Transforms?.Dispose();
                slot?.RoundedClips?.Dispose();
                slot?.Staging?.Dispose();
            }
            _atlas?.Dispose();
            foreach ((GpuImage image, VkDescriptorSet _) in _textures.Values)
                image?.Dispose();
            FreeLive();
            // Only on the render pass's path: os.net's front end has no such functions (a null entry point), even for null handles.
            if (_renderPass != VkRenderPass.Null)
                _gpu.Api.vkDestroyRenderPass(_renderPass, null);
            foreach (VkDescriptorPool pool in _texturePools)
                _gpu.Api.vkDestroyDescriptorPool(pool, null);
            _gpu.Api.vkDestroyDescriptorPool(_pool, null);
            _gpu.Api.vkDestroySampler(_sampler, null);
            _gpu.Api.vkDestroySampler(_linear, null);
            foreach (VkPipeline pipeline in _pipelines)
            {
                if (pipeline != VkPipeline.Null)
                    _gpu.Api.vkDestroyPipeline(pipeline, null);
            }
            _gpu.Api.vkDestroyPipelineLayout(_layout, null);
            _gpu.Api.vkDestroyDescriptorSetLayout(_setLayout, null);
            _gpu.Api.vkDestroyDescriptorSetLayout(_imageSetLayout, null);
        }

        /// <summary>quad.frag's code for a border style: 1 dashed, 2 dotted, 3 double; 0 (solid) for the rest, which draw solid.</summary>
        private static uint Pattern(int style) => style switch
        {
            Css.CssKeywords.Dashed => 1u,
            Css.CssKeywords.Dotted => 2u,
            Css.CssKeywords.Double => 3u,
            _ => 0u,
        };

        /// <summary>Two floats as GLSL's packHalf2x16 packs them: the first in the low half.</summary>
        private static uint Halves(float low, float high)
            => BitConverter.HalfToUInt16Bits((Half)low) | (uint)BitConverter.HalfToUInt16Bits((Half)high) << 16;
    }
}
