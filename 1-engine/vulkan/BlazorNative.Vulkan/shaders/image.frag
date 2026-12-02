#version 450
#extension GL_GOOGLE_include_directive : require
// An image scaled into its rectangle, filtered linearly; at its own size each pixel's centre samples a texel's centre.
// Texels are premultiplied, and so is the output (the pipeline blends One, OneMinusSrcAlpha).
#include "ui.glsl"

layout(set = 1, binding = 0) uniform sampler2D image;

layout(location = 0) flat in vec4 pDest;
layout(location = 1) flat in ivec4 pClip;
layout(location = 2) flat in uvec4 pPaint;
layout(location = 0) out vec4 colour;

void main()
{
    Picture picture = Picture(pDest, pClip, pPaint);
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
    vec4 texel = texture(image, (p - picture.dest.xy) / picture.dest.zw);
    colour = texel * opacity;
}
