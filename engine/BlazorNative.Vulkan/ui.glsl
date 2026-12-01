// The UI renderer's instances (UiRenderer.cs keeps the same layouts): positions in target pixels, colours as
// 0xRRGGBBAA, clips as pixel rectangles (x0, y0, x1, y1) that a fragment's centre must lie in; all in the list's
// coordinates, which the frame's origin places in the target. A clip with radii adds its corners through the rounded
// clips' table: an instance names the innermost around it, 0 for none.
// Instances: each vertex shader reads its instance and hands it to the fragments as flat inputs, which reach a fragment
// unchanged; a fragment shader that read the storage buffer itself would pay for the load at every pixel (on lavapipe
// three times the rest of a fill's cost: Performance-Plan.md P12).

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
    uvec4 paint;    // colour, opacity (float bits), rounded clip
    ivec4 clip;
};

layout(std430, set = 0, binding = 0) readonly buffer Quads { QuadEntry quads[]; };
layout(std430, set = 0, binding = 1) readonly buffer Stops { uvec2 stops[]; };     // offset (float bits), colour
struct Picture
{
    vec4 dest;      // x, y, width, height
    ivec4 clip;
    vec4 paint;     // opacity, transform, rounded clip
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

// A display-list transform (Interaction-Plan.md §4.8): matrix(a, b, c, d, e, f) to the target and its inverse back, how much
// it scales lengths, and the target clip in force where it was pushed. Entry 0 is the identity, drawn as before transforms.
struct Transform
{
    vec4 matrix;    // a, b, c, d
    vec4 offset;    // e, f, scale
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
    float margin = 1.0 / max(t.offset.z, 1e-3);
    return toClip(toTarget(t, rect.xy - margin + corner * (rect.zw + 2.0 * margin)));
}

/// The distance from p to an ellipse of radii r about the origin (negative inside), to first order.
float ellipse(vec2 p, vec2 r)
{
    vec2 q = p / r;
    float f = length(q);
    vec2 gradient = q / (r * max(f, 1e-6));
    return (f - 1.0) / max(length(gradient), 1e-6);
}

/// The signed distance from p to the rounded rectangle (x0, y0, x1, y1) with per-corner radii.
float roundedBox(vec2 p, vec4 box, vec4 rx, vec4 ry)
{
    if (rx.x > 0.0 && ry.x > 0.0 && p.x < box.x + rx.x && p.y < box.y + ry.x)
        return ellipse(p - vec2(box.x + rx.x, box.y + ry.x), vec2(rx.x, ry.x));
    if (rx.y > 0.0 && ry.y > 0.0 && p.x > box.z - rx.y && p.y < box.y + ry.y)
        return ellipse(p - vec2(box.z - rx.y, box.y + ry.y), vec2(rx.y, ry.y));
    if (rx.z > 0.0 && ry.z > 0.0 && p.x > box.z - rx.z && p.y > box.w - ry.z)
        return ellipse(p - vec2(box.z - rx.z, box.w - ry.z), vec2(rx.z, ry.z));
    if (rx.w > 0.0 && ry.w > 0.0 && p.x < box.x + rx.w && p.y > box.w - ry.w)
        return ellipse(p - vec2(box.x + rx.w, box.w - ry.w), vec2(rx.w, ry.w));
    return max(max(box.x - p.x, p.x - box.z), max(box.y - p.y, p.y - box.w));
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

// Whether the fragment shader tests rounded clips: only the pipelines drawing batches under one do, as the test costs
// fills about a tenth on lavapipe even where it is skipped (Engineering-Notes.md).
layout(constant_id = 0) const bool TestsRoundedClips = false;

/// How much of the pixel at p (in the list's coordinates) the rounded clips from index outwards leave, anti-aliased as a
/// fill's corners are. Their rectangles also clip as instances' clips do, so this matters only at their corners.
float roundedClipCover(uint index, vec2 p)
{
    float cover = 1.0;
    while (index != 0u && cover > 0.0)
    {
        RoundedClip c = roundedClips[index];
        uint t = c.link.x;
        vec2 local = t == 0u ? p : toLocal(transforms[t], p);
        float scale = t == 0u ? 1.0 : transforms[t].offset.z;
        cover *= coverage(roundedBox(local, c.box, c.radiiX, c.radiiY) * scale);
        index = c.link.y;
    }
    return cover;
}
