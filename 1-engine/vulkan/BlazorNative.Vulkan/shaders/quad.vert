#version 450
#extension GL_GOOGLE_include_directive : require
// A quad per instance, from the vertex index alone; the instance goes to the fragments as flat inputs (Instances in ui.glsl).
#include "ui.glsl"

layout(location = 0) flat out vec4 qRect;
layout(location = 1) flat out vec4 qRadiiX;
layout(location = 2) flat out vec4 qRadiiY;
layout(location = 3) flat out vec4 qWidths;
layout(location = 4) flat out uvec4 qColours;
layout(location = 5) flat out ivec4 qClip;
layout(location = 6) flat out uvec4 qMode;
layout(location = 7) flat out vec4 qLine;
layout(location = 8) flat out uint rounded;
// What depends only on the instance, worked out once here rather than at every pixel (Performance-Plan.md P26), by the
// same operations quad.frag did, so its pixels are the same.
layout(location = 9) flat out vec4 qPaint;          // the first colour unpacked: a fill's, a shadow's
layout(location = 10) flat out vec4 qPeriods;       // a border's dash or dot period per side: top, right, bottom, left;
                                                    // a shadow's blur: sigma, 1 / (sigma √2), sigma √(2π)
layout(location = 11) flat out vec4 qInner;         // a border's inner edge (x0, y0, x1, y1)
layout(location = 12) flat out vec4 qInnerRadiiX;   // its radii; a shadow's shape's
layout(location = 13) flat out vec4 qInnerRadiiY;

void main()
{
    Quad quad = quads[gl_InstanceIndex].quad;
    uint t = quad.mode.x >> 8;
    gl_Position = t == 0u ? toClip(quad.rect.xy + Corners[gl_VertexIndex] * quad.rect.zw)
                          : transformedCorner(transforms[t], quad.rect, Corners[gl_VertexIndex]);
    qRect = quad.rect; qRadiiX = quad.radiiX; qRadiiY = quad.radiiY; qWidths = quad.widths;
    qColours = quad.colours; qClip = quad.clip; qMode = quad.mode; qLine = quad.line;
    rounded = quads[gl_InstanceIndex].rounded.x;
    qPaint = unpackColour(quad.colours.x);
    uint kind = quad.mode.x & 0xFFu;
    vec4 w = quad.widths, box = quad.line;              // a border's widths (top, right, bottom, left) and box
    if (kind >= 3u)
    {
        float sigma = uintBitsToFloat(quad.colours.y);
        qPeriods = sigma >= 0.05 ? vec4(sigma, 0.70710678 / sigma, 2.50662827 * sigma, 0.0) : vec4(sigma, 0.0, 0.0, 0.0);
        qInner = vec4(0.0);
        qInnerRadiiX = vec4(unpackHalf2x16(quad.colours.z), unpackHalf2x16(quad.colours.w));
        qInnerRadiiY = vec4(unpackHalf2x16(quad.mode.y), unpackHalf2x16(quad.mode.z));
    }
    else
    {
        vec2 size = box.zw - box.xy;
        uvec4 styles = (uvec4(quad.mode.y) >> uvec4(0u, 8u, 16u, 24u)) & 0xFFu;
        qPeriods = kind == 2u ? vec4(dashPeriod(styles.x, size.x, w.x), dashPeriod(styles.y, size.y, w.y),
                                     dashPeriod(styles.z, size.x, w.z), dashPeriod(styles.w, size.y, w.w)) : vec4(0.0);
        qInner = vec4(box.x + w.w, box.y + w.x, box.z - w.y, box.w - w.z);
        qInnerRadiiX = max(quad.radiiX - vec4(w.w, w.y, w.y, w.w), 0.0);
        qInnerRadiiY = max(quad.radiiY - vec4(w.x, w.x, w.z, w.z), 0.0);
    }
}
