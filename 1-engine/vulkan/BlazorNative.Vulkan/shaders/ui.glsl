// The UI renderer's instances (UiRenderer.cs keeps the same layouts): positions in target pixels, colours as
// 0xRRGGBBAA, clips as pixel rectangles (x0, y0, x1, y1) that a fragment's centre must lie in (under a transform, which
// they are in the coordinates of, anti-aliased instead: clipCover); all in the list's coordinates, which the frame's
// origin places in the target. A clip with radii adds its corners through the rounded clips' table: an instance names
// the innermost around it, 0 for none.
// Instances: each vertex shader reads its instance and hands it to the fragments as flat inputs, which reach a fragment
// unchanged; a fragment shader that read the storage buffer itself would pay for the load at every pixel (on lavapipe
// three times the rest of a fill's cost: Performance-Plan.md P12). They go member by member, each a flat vec4, ivec4 or
// uvec4 at its own location, and the fragment shader puts the struct together again: a struct as a shader input or
// output crashes some Android 10 drivers (Engineering-Notes.md, Platforms), and costs the same split up, since a struct's
// members take a location each either way. ShaderInterfaceTests holds every shader to it.

struct Quad
{
    vec4 rect;      // x, y, width, height
    vec4 radiiX;    // top left, top right, bottom right, bottom left
    vec4 radiiY;
    vec4 widths;    // a border's top, right, bottom, left
    uvec4 colours;  // a fill's colour in x; a border's sides
    ivec4 clip;
    uvec4 mode;     // kind (0 fill, 1 gradient, 2 border, 3 shadow, 4 inset shadow) with its transform above the low byte; first stop (a border's side styles, a byte each); stop count; opacity (float bits)
    vec4 line;      // a gradient's start and end points; a border's box (x0, y0, x1, y1), as its rect may be a strip of it
};

// A quad in the buffer, and its rounded clip, which goes to the fragments as a varying of its own.
struct QuadEntry
{
    Quad quad;
    uvec4 rounded;  // the rounded clip; y, z, w unused
};

struct Glyph
{
    ivec4 dest;     // x, y, width, height
    ivec4 source;   // x, y in the page; page; transform
    uvec4 paint;    // colour, opacity (float bits), rounded clip; placed: 1 for a mask rasterised under its transform and
                    // placed in the target, which the transform only clips
    ivec4 clip;
};

layout(std430, set = 0, binding = 0) readonly buffer Quads { QuadEntry quads[]; };
layout(std430, set = 0, binding = 1) readonly buffer Stops { uvec2 stops[]; };     // offset (float bits), colour
struct Picture
{
    vec4 dest;      // x, y, width, height: what it covers
    ivec4 clip;
    uvec4 paint;    // opacity (float bits), transform, rounded clip, tint (premultiplied RGBA; 0: the image's own colours)
    vec4 tile;      // one tile, x, y, width, height: the dest for an image, a background's tile for its tiles
    vec4 step;      // from a tile to the next in x and y, 0 along an axis that does not repeat; z, w unused
};


layout(std430, set = 0, binding = 2) readonly buffer Glyphs { Glyph glyphs[]; };
layout(std430, set = 0, binding = 4) readonly buffer Pictures { Picture pictures[]; };

// The target's size, and where the list's origin is in it (a page inside a window's frame).
layout(push_constant) uniform Frame { vec2 size; vec2 origin; } frame;

// A fragment's centre in the list's coordinates (fragment shaders only).
#define LIST_COORD (gl_FragCoord.xy - frame.origin)

const vec2 Corners[6] = vec2[](vec2(0, 0), vec2(1, 0), vec2(1, 1), vec2(0, 0), vec2(1, 1), vec2(0, 1));

vec4 unpackColour(uint rgba)
{
    return vec4(float(rgba >> 24), float((rgba >> 16) & 0xFFu), float((rgba >> 8) & 0xFFu), float(rgba & 0xFFu)) / 255.0;
}

vec4 toClip(vec2 pixel)
{
    return vec4((pixel + frame.origin) / frame.size * 2.0 - 1.0, 0.0, 1.0);
}

bool clipped(ivec4 clip, vec2 p)
{
    return p.x < float(clip.x) || p.y < float(clip.y) || p.x >= float(clip.z) || p.y >= float(clip.w);
}

// A display-list transform (Interaction-Plan.md §4.8): matrix(a, b, c, d, e, f) to the target and its inverse back, the
// target pixels per local unit across an edge of constant x and of constant y, and the target clip in force where it was
// pushed. Entry 0 is the identity, drawn as before transforms.
struct Transform
{
    vec4 matrix;    // a, b, c, d
    vec4 offset;    // e, f; pixels across x and y edges
    vec4 inverse;   // a, b, c, d
    vec4 inverseOffset;
    ivec4 outer;
};

layout(std430, set = 0, binding = 5) readonly buffer Transforms { Transform transforms[]; };

vec2 toTarget(Transform t, vec2 p)
{
    return vec2(t.matrix.x * p.x + t.matrix.z * p.y + t.offset.x, t.matrix.y * p.x + t.matrix.w * p.y + t.offset.y);
}

vec2 toLocal(Transform t, vec2 p)
{
    return vec2(t.inverse.x * p.x + t.inverse.z * p.y + t.inverseOffset.x, t.inverse.y * p.x + t.inverse.w * p.y + t.inverseOffset.y);
}

/// The corner of a rectangle a transformed instance covers, a pixel larger all round for its anti-aliased edges.
vec4 transformedCorner(Transform t, vec4 rect, vec2 corner)
{
    vec2 margin = 1.0 / max(t.offset.zw, 1e-3);
    return toClip(toTarget(t, rect.xy - margin + corner * (rect.zw + 2.0 * margin)));
}

/// How distances in a transform's coordinates become target pixels, per axis, so that an anisotropic scale or a skew
/// anti-aliases each edge by its own scale: a local gradient carried to the target, and the pixels per local unit
/// across an edge of constant x and of constant y.
struct Metric
{
    mat2 gradients;     // columns: the target gradients of local x and y (the inverse's rows)
    vec2 across;
};

const Metric Untransformed = Metric(mat2(1.0), vec2(1.0));

Metric metricOf(Transform t)
{
    return Metric(mat2(t.inverse.x, t.inverse.z, t.inverse.y, t.inverse.w), t.offset.zw);
}

/// The distance in target pixels from p to an ellipse of radii r about the origin (negative inside), to first order.
float ellipse(vec2 p, vec2 r, Metric m)
{
    vec2 q = p / r;
    float f = length(q);
    vec2 gradient = q / (r * max(f, 1e-6));
    return (f - 1.0) / max(length(m.gradients * gradient), 1e-6);
}

/// The gap that fits whole dashes of length dash along a side of length side, starting and ending on a dash, nearest to
/// gap (Chromium's StrokeData::SelectBestDashGap).
float dashGap(float side, float dash, float gap)
{
    float fewer = floor((side + gap) / (dash + gap)), more = fewer + 1.0;
    float fewerGap = fewer > 1.0 ? (side - fewer * dash) / (fewer - 1.0) : side;
    float moreGap = (side - more * dash) / (more - 1.0);
    return moreGap <= 0.0 || abs(fewerGap - gap) < abs(moreGap - gap) ? fewerGap : moreGap;
}

/// A dashed or dotted side's period, dash or dot and gap, along a side of length side and thickness width (quad.frag's
/// borderPattern); 0 for other styles.
float dashPeriod(uint style, float side, float width)
{
    if (style != 1u && style != 2u)
        return 0.0;
    bool thin = width < 3.0;
    float dash = style == 2u ? width : thin ? 3.0 * width : 2.0 * width;
    return dash + dashGap(side, dash, style == 2u ? width : thin ? 2.0 * width : width);
}

/// The signed distance in target pixels from p to the rectangle (x0, y0, x1, y1).
float rectDistance(vec2 p, vec4 box, Metric m)
{
    return max(max(box.x - p.x, p.x - box.z) * m.across.x, max(box.y - p.y, p.y - box.w) * m.across.y);
}

/// The signed distance in target pixels from p to the rounded rectangle (x0, y0, x1, y1) with per-corner radii.
/// The first corner (top left, top right, bottom right, bottom left) whose radii's rectangle holds p is the one: a corner
/// may reach past the box's middle when its neighbour's radius is small, so the quadrant of p does not name it.
/// The corner is selected before the one call to ellipse, which every caller would otherwise inline four times.
float roundedBox(vec2 p, vec4 box, vec4 rx, vec4 ry, Metric m)
{
    vec4 cx = vec4(box.x + rx.x, box.z - rx.y, box.z - rx.z, box.x + rx.w);   // the corners' centres
    vec4 cy = vec4(box.y + ry.x, box.y + ry.y, box.w - ry.z, box.w - ry.w);
    bvec4 inX = mix(greaterThan(p.xxxx, cx), lessThan(p.xxxx, cx), bvec4(true, false, false, true));
    bvec4 inY = mix(greaterThan(p.yyyy, cy), lessThan(p.yyyy, cy), bvec4(true, true, false, false));
    bvec4 holds = bvec4(uvec4(greaterThan(rx, vec4(0.0))) & uvec4(greaterThan(ry, vec4(0.0))) & uvec4(inX) & uvec4(inY));
    if (!any(holds))
        return rectDistance(p, box, m);
    int corner = holds.x ? 0 : holds.y ? 1 : holds.z ? 2 : 3;
    return ellipse(p - vec2(cx[corner], cy[corner]), vec2(rx[corner], ry[corner]), m);
}

/// A pixel's coverage from its centre's signed distance to an edge: straight edges on pixel boundaries cover whole pixels.
float coverage(float distance)
{
    return clamp(0.5 - distance, 0.0, 1.0);
}

// A clip with radii (an overflow clip's padding box and inner radii), in the coordinates of the transform in force where
// it was pushed, and the rounded clip around it (0 for none). Entry 0 is none.
struct RoundedClip
{
    vec4 box;       // x0, y0, x1, y1
    vec4 radiiX;    // top left, top right, bottom right, bottom left
    vec4 radiiY;
    uvec4 link;     // transform, parent; z, w unused
};

layout(std430, set = 0, binding = 6) readonly buffer RoundedClips { RoundedClip roundedClips[]; };

// What the fragment shader tests, as flags: rounded clips (1) and transforms (2). Only the pipelines drawing batches that
// need a test make it, as a test costs fills on lavapipe even where it is skipped (Engineering-Notes.md); a batch's
// instances are all transformed or none. quad.frag takes the kinds a batch draws besides fills above them (QuadKinds).
layout(constant_id = 0) const uint Tests = 0u;
const bool TestsRoundedClips = (Tests & 1u) != 0u;
const bool Transformed = (Tests & 2u) != 0u;

// An instance's rectangle clip as a distance in pixels to combine with the rounded clips' (clipCover): none untransformed,
// where it is tested at pixel centres (clipped), as its edges then lie on pixel boundaries.
const float Unclipped = -1e30;

/// How much of the pixel at p (in the list's coordinates) the clips leave: the instance's rectangle clip at clipDistance
/// pixels, and the rounded clips from index outwards, anti-aliased as a fill's corners are. The rectangle shares its
/// edges with the innermost rounded clip in its coordinates, so their distances are combined before their coverage: a
/// product would cover the shared edges' pixels twice.
float clipCover(float clipDistance, uint index, vec2 p)
{
    float cover = 1.0, distance = clipDistance;
    while (TestsRoundedClips && index != 0u && cover > 0.0)
    {
        RoundedClip c = roundedClips[index];
        uint t = c.link.x;
        vec2 local = t == 0u ? p : toLocal(transforms[t], p);
        cover *= coverage(max(roundedBox(local, c.box, c.radiiX, c.radiiY, t == 0u ? Untransformed : metricOf(transforms[t])), distance));
        distance = Unclipped;
        index = c.link.y;
    }
    return cover * coverage(distance);
}
