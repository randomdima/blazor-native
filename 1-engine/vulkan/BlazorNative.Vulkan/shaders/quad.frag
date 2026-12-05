#version 450
#extension GL_GOOGLE_include_directive : require
// Fills and border rings of rounded rectangles, their coverage computed from signed distances (UI-Engine-Plan.md §4.9):
// a pixel's coverage is its centre's distance inside the edge plus half a pixel, so straight edges on pixel boundaries
// cover whole pixels, and corners are anti-aliased. Box shadows are blurred rounded rectangles, computed analytically.
#include "ui.glsl"

// The kinds besides fills a pipeline draws (UiRenderer's QuadKinds, above Tests' own flags): the others are compiled out,
// so a batch of fills does not hold the registers of borders and shadows (Performance-Plan.md P25).
const bool Gradients = (Tests & 4u) != 0u;
const bool Borders = (Tests & 8u) != 0u;
const bool Shadows = (Tests & 16u) != 0u;

layout(location = 0) flat in vec4 qRect;
layout(location = 1) flat in vec4 qRadiiX;
layout(location = 2) flat in vec4 qRadiiY;
layout(location = 3) flat in vec4 qWidths;
layout(location = 4) flat in uvec4 qColours;
layout(location = 5) flat in ivec4 qClip;
layout(location = 6) flat in uvec4 qMode;
layout(location = 7) flat in vec4 qLine;
layout(location = 8) flat in uint rounded;
Quad quad;
layout(location = 0) out vec4 colour;

/// erf, to within 5e-4 (Abramowitz and Stegun 7.1.27), for both components.
vec2 erf2(vec2 x)
{
    vec2 a = abs(x);
    vec2 d = 1.0 + (0.278393 + (0.230389 + 0.078108 * a * a) * a) * a;
    d *= d;
    return sign(x) * (1.0 - 1.0 / (d * d));
}

/// How much of a row of the box at height y (from its centre) a Gaussian of deviation sigma along x puts at x: the row is
/// the box's width, narrowed in its corners by an ellipse of radii corner; integrated exactly through erf.
float blurredRow(float x, float y, vec2 halfSize, vec2 corner, float sigma)
{
    if (abs(y) > halfSize.y)
        return 0.0;
    float into = max(abs(y) - (halfSize.y - corner.y), 0.0) / max(corner.y, 1e-6);
    float halfWidth = halfSize.x - corner.x + corner.x * sqrt(max(1.0 - into * into, 0.0));
    vec2 ends = erf2((vec2(x) + vec2(halfWidth, -halfWidth)) * (0.70710678 / sigma));
    return 0.5 * (ends.x - ends.y);
}

/// The coverage at p of the rounded box (x0, y0, x1, y1), its corners' radii (top left, top right, bottom right, bottom
/// left) in rx and ry, blurred by a Gaussian of deviation sigma: exact along x, integrated along y over ±3 sigma by the
/// midpoint rule. Each quadrant takes its own corner's radii.
float blurredBox(vec2 p, vec4 box, vec4 rx, vec4 ry, float sigma)
{
    vec2 halfSize = (box.zw - box.xy) * 0.5;
    if (halfSize.x <= 0.0 || halfSize.y <= 0.0)
        return 0.0;
    p -= (box.xy + box.zw) * 0.5;
    int quadrant = p.y < 0.0 ? (p.x < 0.0 ? 0 : 1) : (p.x < 0.0 ? 3 : 2);
    vec2 corner = min(vec2(rx[quadrant], ry[quadrant]), halfSize);
    const int Samples = 8;
    float from = max(p.y - 3.0 * sigma, -halfSize.y), to = min(p.y + 3.0 * sigma, halfSize.y);
    if (to <= from)
        return 0.0;
    float step = (to - from) / float(Samples), sum = 0.0;
    for (int i = 0; i < Samples; i++)
    {
        float y = from + (float(i) + 0.5) * step;                 // a row of the box; the Gaussian weighs its distance from p
        float d = (p.y - y) / sigma;
        sum += blurredRow(p.x, y, halfSize, corner, sigma) * exp(-0.5 * d * d);
    }
    return sum * step / (2.50662827 * sigma);
}

/// A shadow's coverage at p: its shape blurred (or, without blur, its edge anti-aliased), outside the cut box for an outer
/// shadow and inside it where the shape does not reach for an inset one.
float shadow(Quad quad, vec2 p, bool inset, Metric m)
{
    vec4 shape = quad.line, cut = quad.widths;
    vec4 rx = vec4(unpackHalf2x16(quad.colours.z), unpackHalf2x16(quad.colours.w));
    vec4 ry = vec4(unpackHalf2x16(quad.mode.y), unpackHalf2x16(quad.mode.z));
    float sigma = uintBitsToFloat(quad.colours.y);
    bool blurred = sigma >= 0.05, sharp = !blurred && shape.z > shape.x && shape.w > shape.y;
    // The cut's coverage, then a sharp shape's: a loop, so that roundedBox is inlined once (Performance-Plan.md P24).
    float inside = 0.0, shaped = 0.0;
    for (uint k = 0u; k < 2u; k++)
    {
        bool isCut = k == 0u;
        float covered = coverage(roundedBox(p, isCut ? cut : shape, isCut ? quad.radiiX : rx, isCut ? quad.radiiY : ry, m));
        if (!isCut)
        {
            shaped = covered;
            break;
        }
        if (covered == (inset ? 0.0 : 1.0))
            return 0.0;                                         // the cut leaves nothing: the blur is not worked out
        inside = covered;
        if (!sharp)
            break;
    }
    if (blurred)
        shaped = blurredBox(p, shape, rx, ry, sigma);
    return inset ? (1.0 - shaped) * inside : shaped * (1.0 - inside);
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

/// How much of the pixel at t along a side the dashes of length dash, every period, cover.
float dashes(float t, float dash, float period)
{
    float start = floor((t + 0.5) / period) * period;
    float near = clamp(min(t + 0.5, start + dash) - max(t - 0.5, start), 0.0, 1.0);
    float before = clamp(min(t + 0.5, start - period + dash) - max(t - 0.5, start - period), 0.0, 1.0);
    return max(near, before);
}

/// A border side's pattern at p: along is the distance along the side from its start, across the distance into the border
/// from its outer edge, side its length and width its thickness, as Chromium draws them:
/// - 1 dashed: 3 widths on and about 2 off, from 3 px 2 on and about 1 off;
/// - 2 dotted: dots a width wide, about a width apart: round from 4 px, square on whole pixels at 3 px; thinner, at the
///   odd multiples of the width, and the corners;
/// - 3 double: two lines of a third, solid under 3 px; anything else solid.
/// A side starts and ends on a dash or dot, the gap fitted to its length.
float borderPattern(uint style, float along, float across, float side, float width)
{
    if (style == 2u && width < 3.0)
    {
        float k = floor(along / width), last = floor((side - 0.001) / width);
        return mod(k, 2.0) == 1.0 || k == 0.0 || k == last ? 1.0 : 0.0;
    }
    if (style == 1u || style == 2u)
    {
        bool thin = width < 3.0;
        float dash = style == 2u ? width : thin ? 3.0 * width : 2.0 * width;
        float period = dash + dashGap(side, dash, style == 2u ? width : thin ? 2.0 * width : width);
        if (style == 2u && width < 4.0)
        {
            float k = floor(along / period), start = round(k * period);
            start = along < start ? round((k - 1.0) * period) : start;
            return along - start < width ? 1.0 : 0.0;           // square dots on whole pixels
        }
        if (style == 2u)
        {
            float centre = floor((along + 0.5 * period) / period) * period + 0.5 * width;
            return clamp(0.5 * width - length(vec2(along - centre, across - 0.5 * width)) + 0.5, 0.0, 1.0);
        }
        return dashes(along, dash, period);
    }
    if (style == 3u && width >= 3.0)
    {
        float line = floor((width + 1.0) / 3.0);
        return across < line || across >= width - line ? 1.0 : 0.0;
    }
    return 1.0;
}

/// A border side's colour at p, premultiplied, its pattern applied: w are the widths (top, right, bottom, left).
vec4 sidePaint(Quad quad, uint side, vec2 p, vec4 box, vec4 w)
{
    vec4 paint = unpackColour(quad.colours[side]);
    uint style = (quad.mode.y >> (8u * side)) & 0xFFu;          // a byte per side: top, right, bottom, left
    if (style != 0u)
    {
        // The side's arguments selected first, so that borderPattern is inlined once (Performance-Plan.md P24).
        bool vertical = (side & 1u) != 0u;                      // right and left run along y
        vec2 size = box.zw - box.xy;
        float across = side == 0u ? p.y - box.y : side == 1u ? box.z - p.x : side == 2u ? box.w - p.y : p.x - box.x;
        paint.a *= borderPattern(style, vertical ? p.y - box.y : p.x - box.x, across, vertical ? size.y : size.x, w[side]);
    }
    return vec4(paint.rgb * paint.a, paint.a);
}

/// How a side's distance into the border, relative to its width, grows with p.
vec2 sideSlope(uint side, vec4 w)
{
    return side == 0u ? vec2(0.0, 1.0 / w.x) : side == 1u ? vec2(-1.0 / w.y, 0.0) : side == 2u ? vec2(0.0, -1.0 / w.z) : vec2(1.0 / w.w, 0.0);
}

vec4 premultiplied(vec4 c)
{
    return vec4(c.rgb * c.a, c.a);
}

/// The gradient's colour at p, interpolated premultiplied (CSS Images 3 §3.5.1), so a stop toward transparent fades
/// without darkening; returned straight.
vec4 gradient(Quad quad, vec2 p)
{
    vec2 axis = quad.line.zw - quad.line.xy;
    float t = clamp(dot(p - quad.line.xy, axis) / max(dot(axis, axis), 1e-6), 0.0, 1.0);
    uint first = quad.mode.y, count = quad.mode.z;
    vec4 result = unpackColour(stops[first].y);
    for (uint i = 1u; i < count; i++)
    {
        float from = uintBitsToFloat(stops[first + i - 1u].x), to = uintBitsToFloat(stops[first + i].x);
        if (t <= from)
            break;
        vec4 a = unpackColour(stops[first + i - 1u].y), b = unpackColour(stops[first + i].y);
        if (t >= to)
            result = b;
        else
        {
            vec4 mixed = mix(premultiplied(a), premultiplied(b), (t - from) / max(to - from, 1e-6));
            result = mixed.a > 0.0 ? vec4(mixed.rgb / mixed.a, mixed.a) : vec4(0.0);
        }
    }
    return result;
}

void main()
{
    quad = Quad(qRect, qRadiiX, qRadiiY, qWidths, qColours, qClip, qMode, qLine);
    uint kind = quad.mode.x & 0xFFu, t = quad.mode.x >> 8;
    // A transformed quad is drawn in its own coordinates, its distances there carried to pixels by the transform's metric.
    vec2 p = LIST_COORD;
    Metric m = Untransformed;
    float clipDistance = Unclipped;
    if (Transformed)
    {
        if (clipped(transforms[t].outer, p))
            discard;
        p = toLocal(transforms[t], p);
        m = metricOf(transforms[t]);
        clipDistance = rectDistance(p, vec4(quad.clip), m);
    }
    else if (clipped(quad.clip, p))
        discard;
    float kept = clipCover(clipDistance, rounded, LIST_COORD);
    if (kept == 0.0)
        discard;
    float opacity = uintBitsToFloat(quad.mode.w) * kept;
    if (Shadows && kind >= 3u)
    {
        float shade = shadow(quad, p, kind == 4u, m);
        if (shade == 0.0)
            discard;
        vec4 tint = unpackColour(quad.colours.x);
        colour = vec4(tint.rgb, tint.a * shade * opacity);
        return;
    }
    bool border = Borders && kind == 2u;
    vec4 box = border ? quad.line : vec4(quad.rect.xy, quad.rect.xy + quad.rect.zw);    // a border's rect may be a strip of its ring
    float cover = coverage(roundedBox(p, box, quad.radiiX, quad.radiiY, m));
    vec4 paint;
    if (Gradients && kind == 1u)
        paint = gradient(quad, p);
    else if (!border)
        paint = unpackColour(quad.colours.x);
    else
    {
        vec4 w = quad.widths;   // top, right, bottom, left
        vec4 inner = vec4(box.x + w.w, box.y + w.x, box.z - w.y, box.w - w.z);
        vec4 innerX = max(quad.radiiX - vec4(w.w, w.y, w.y, w.w), 0.0);
        vec4 innerY = max(quad.radiiY - vec4(w.x, w.x, w.z, w.z), 0.0);
        float inside = inner.z > inner.x && inner.w > inner.y ? coverage(roundedBox(p, inner, innerX, innerY, m)) : 0.0;
        if (inside == 1.0)
            discard;                                            // within the ring's hole
        cover *= 1.0 - inside;
        // The side whose edge is nearest, relative to its width: corners split along the line between the outer and inner
        // corner, where two sides are equally near. Sides that differ are blended across it by coverage, as Chromium
        // anti-aliases each side's path: a hard split cuts CSS triangles' slopes into steps.
        const float far = 1e9;
        vec4 into = vec4(w.x > 0.0 ? (p.y - box.y) / w.x : far, w.y > 0.0 ? (box.z - p.x) / w.y : far,
                         w.z > 0.0 ? (box.w - p.y) / w.z : far, w.w > 0.0 ? (p.x - box.x) / w.w : far);
        uint side = 0u;
        for (uint i = 1u; i < 4u; i++)
            side = into[i] < into[side] ? i : side;
        uint next = side == 0u ? 1u : 0u;
        for (uint i = 0u; i < 4u; i++)
            next = i != side && into[i] < into[next] ? i : next;
        bool same = quad.colours[side] == quad.colours[next] && ((quad.mode.y >> (8u * side)) & 0xFFu) == ((quad.mode.y >> (8u * next)) & 0xFFu);
        float share = 1.0;                                      // the nearest side's, the next side taking the rest
        if (into[next] < far && !same)
        {
            float split = (into[next] - into[side]) / max(length(m.gradients * (sideSlope(side, w) - sideSlope(next, w))), 1e-6);
            share = clamp(0.5 + split, 0.0, 1.0);
        }
        // A loop rather than two calls, so that sidePaint is inlined once (Performance-Plan.md P24).
        vec4 premultiplied;
        for (uint k = 0u; k < 2u; k++)
        {
            vec4 painted = sidePaint(quad, k == 0u ? side : next, p, box, w);
            premultiplied = k == 0u ? painted : mix(painted, premultiplied, share);
            if (share >= 1.0)
                break;
        }
        paint = premultiplied.a > 0.0 ? vec4(premultiplied.rgb / premultiplied.a, premultiplied.a) : vec4(0.0);
    }
    colour = vec4(paint.rgb, paint.a * cover * opacity);
}
