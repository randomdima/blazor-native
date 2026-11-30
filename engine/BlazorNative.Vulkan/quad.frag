#version 450
#extension GL_GOOGLE_include_directive : require
// Fills and border rings of rounded rectangles, their coverage computed from signed distances (UI-Engine-Plan.md §4.9):
// a pixel's coverage is its centre's distance inside the edge plus half a pixel, so straight edges on pixel boundaries
// cover whole pixels, and corners are anti-aliased. Box shadows are blurred rounded rectangles, computed analytically.
#include "ui.glsl"

layout(location = 0) flat in Quad quad;
layout(location = 0) out vec4 colour;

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

float coverage(float distance)
{
    return clamp(0.5 - distance, 0.0, 1.0);
}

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
float shadow(Quad quad, vec2 p, bool inset, float scale)
{
    vec4 shape = quad.line, cut = quad.widths;
    float inside = coverage(roundedBox(p, cut, quad.radiiX, quad.radiiY) * scale);
    if (inside == (inset ? 0.0 : 1.0))
        return 0.0;                                             // the cut leaves nothing: the blur is not worked out
    vec4 rx = vec4(unpackHalf2x16(quad.colours.z), unpackHalf2x16(quad.colours.w));
    vec4 ry = vec4(unpackHalf2x16(quad.mode.y), unpackHalf2x16(quad.mode.z));
    float sigma = uintBitsToFloat(quad.colours.y);
    float shaped = sigma < 0.05
        ? (shape.z > shape.x && shape.w > shape.y ? coverage(roundedBox(p, shape, rx, ry) * scale) : 0.0)
        : blurredBox(p, shape, rx, ry, sigma);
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
        vec2 size = box.zw - box.xy;
        paint.a *= side == 0u ? borderPattern(style, p.x - box.x, p.y - box.y, size.x, w.x)
                 : side == 1u ? borderPattern(style, p.y - box.y, box.z - p.x, size.y, w.y)
                 : side == 2u ? borderPattern(style, p.x - box.x, box.w - p.y, size.x, w.z)
                 : borderPattern(style, p.y - box.y, p.x - box.x, size.y, w.w);
    }
    return vec4(paint.rgb * paint.a, paint.a);
}

/// How a side's distance into the border, relative to its width, grows with p.
vec2 sideSlope(uint side, vec4 w)
{
    return side == 0u ? vec2(0.0, 1.0 / w.x) : side == 1u ? vec2(-1.0 / w.y, 0.0) : side == 2u ? vec2(0.0, -1.0 / w.z) : vec2(1.0 / w.w, 0.0);
}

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
        result = t >= to ? b : mix(a, b, (t - from) / max(to - from, 1e-6));
    }
    return result;
}

void main()
{
    uint kind = quad.mode.x & 0xFFu, t = quad.mode.x >> 8;
    // A transformed quad is drawn in its own coordinates: distances there scaled by the transform's scale are pixels.
    vec2 p = LIST_COORD;
    float scale = 1.0;
    if (t != 0u)
    {
        if (clipped(transforms[t].outer, p))
            discard;
        p = toLocal(transforms[t], p);
        scale = transforms[t].offset.z;
    }
    if (clipped(quad.clip, p))
        discard;
    if (kind >= 3u)
    {
        float shade = shadow(quad, p, kind == 4u, scale);
        if (shade == 0.0)
            discard;
        vec4 tint = unpackColour(quad.colours.x);
        colour = vec4(tint.rgb, tint.a * shade * uintBitsToFloat(quad.mode.w));
        return;
    }
    vec4 box = kind == 2u ? quad.line : vec4(quad.rect.xy, quad.rect.xy + quad.rect.zw);    // a border's rect may be a strip of its ring
    float cover = coverage(roundedBox(p, box, quad.radiiX, quad.radiiY) * scale);
    vec4 paint;
    if (kind == 0u)
        paint = unpackColour(quad.colours.x);
    else if (kind == 1u)
        paint = gradient(quad, p);
    else
    {
        vec4 w = quad.widths;   // top, right, bottom, left
        vec4 inner = vec4(box.x + w.w, box.y + w.x, box.z - w.y, box.w - w.z);
        vec4 innerX = max(quad.radiiX - vec4(w.w, w.y, w.y, w.w), 0.0);
        vec4 innerY = max(quad.radiiY - vec4(w.x, w.x, w.z, w.z), 0.0);
        float inside = inner.z > inner.x && inner.w > inner.y ? coverage(roundedBox(p, inner, innerX, innerY) * scale) : 0.0;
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
        vec4 premultiplied = sidePaint(quad, side, p, box, w);
        bool same = quad.colours[side] == quad.colours[next] && ((quad.mode.y >> (8u * side)) & 0xFFu) == ((quad.mode.y >> (8u * next)) & 0xFFu);
        if (into[next] < far && !same)
        {
            float split = (into[next] - into[side]) / max(length(sideSlope(side, w) - sideSlope(next, w)), 1e-6) * scale;
            float share = clamp(0.5 + split, 0.0, 1.0);
            if (share < 1.0)
                premultiplied = mix(sidePaint(quad, next, p, box, w), premultiplied, share);
        }
        paint = premultiplied.a > 0.0 ? vec4(premultiplied.rgb / premultiplied.a, premultiplied.a) : vec4(0.0);
    }
    colour = vec4(paint.rgb, paint.a * cover * uintBitsToFloat(quad.mode.w));
}
