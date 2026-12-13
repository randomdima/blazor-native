#version 450
#extension GL_GOOGLE_include_directive : require
// An image scaled into its tile, filtered linearly; at its own size each pixel's centre samples a texel's centre. A
// background's tiles repeat by the steps (Hosting-Model-Plan.md HM4): each pixel finds its tile, and one instance draws
// them all; a step longer than the tile leaves the space between (background-repeat: space) empty.
// Texels are premultiplied, and so is the output (the pipeline blends One, OneMinusSrcAlpha).
#include "ui.glsl"

layout(set = 1, binding = 0) uniform sampler2D image;

layout(location = 0) flat in vec4 pDest;
layout(location = 1) flat in ivec4 pClip;
layout(location = 2) flat in uvec4 pPaint;
layout(location = 3) flat in vec4 pTile;
layout(location = 4) flat in vec4 pStep;
layout(location = 0) out vec4 colour;

int texelAt(int i, int size, bool wraps)
{
    return wraps ? ((i % size) + size) % size : clamp(i, 0, size - 1);
}

/// Bilinear filtering at uv, its neighbours across the edges of the axes that wrap taken from the opposite edge.
vec4 wrapped(vec2 uv, bvec2 wraps)
{
    ivec2 size = textureSize(image, 0);
    vec2 t = uv * vec2(size) - 0.5;
    vec2 f = fract(t);
    ivec2 i = ivec2(floor(t));
    int x0 = texelAt(i.x, size.x, wraps.x), x1 = texelAt(i.x + 1, size.x, wraps.x);
    int y0 = texelAt(i.y, size.y, wraps.y), y1 = texelAt(i.y + 1, size.y, wraps.y);
    vec4 top = mix(texelFetch(image, ivec2(x0, y0), 0), texelFetch(image, ivec2(x1, y0), 0), f.x);
    vec4 bottom = mix(texelFetch(image, ivec2(x0, y1), 0), texelFetch(image, ivec2(x1, y1), 0), f.x);
    return mix(top, bottom, f.y);
}

void main()
{
    Picture picture = Picture(pDest, pClip, pPaint, pTile, pStep);
    uint t = picture.paint.y;
    vec2 p = LIST_COORD;
    float clipDistance = Unclipped;
    if (Transformed)
    {
        // Its edges anti-aliased with its clip's, as one rectangle: a replaced element's clip is often its own content box.
        if (clipped(transforms[t].outer, p))
            discard;
        p = toLocal(transforms[t], p);
        vec4 shown = vec4(max(picture.dest.xy, vec2(picture.clip.xy)), min(picture.dest.xy + picture.dest.zw, vec2(picture.clip.zw)));
        clipDistance = rectDistance(p, shown, metricOf(transforms[t]));
    }
    else if (clipped(picture.clip, p))
        discard;
    float opacity = uintBitsToFloat(picture.paint.x) * clipCover(clipDistance, picture.paint.z, LIST_COORD);
    if (opacity == 0.0)
        discard;
    vec2 within = p - picture.tile.xy;
    vec2 step = picture.step.xy;
    if (step.x > 0.0)
    {
        within.x -= floor(within.x / step.x) * step.x;
        if (within.x >= picture.tile.z && step.x > picture.tile.z)
            discard;
    }
    if (step.y > 0.0)
    {
        within.y -= floor(within.y / step.y) * step.y;
        if (within.y >= picture.tile.w && step.y > picture.tile.w)
            discard;
    }
    vec2 uv = within / picture.tile.zw;
    // Where tiles touch, filtering wraps into the next tile as Skia's repeating shader does; the sampler clamps.
    bvec2 wraps = bvec2(step.x > 0.0 && step.x <= picture.tile.z + 1e-3, step.y > 0.0 && step.y <= picture.tile.w + 1e-3);
    vec4 texel = any(wraps) ? wrapped(uv, wraps) : texture(image, uv);
    // A mask's tint (premultiplied RGBA): that colour through the image's alpha (Web-Pages-Plan.md WE10).
    colour = (picture.paint.w != 0u ? unpackUnorm4x8(picture.paint.w).wzyx * texel.a : texel) * opacity;
}
