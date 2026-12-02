#version 450
#extension GL_GOOGLE_include_directive : require
// An image's destination rectangle per instance; the instance goes to the fragments as flat inputs.
#include "ui.glsl"

layout(location = 0) flat out vec4 pDest;
layout(location = 1) flat out ivec4 pClip;
layout(location = 2) flat out uvec4 pPaint;

void main()
{
    Picture picture = pictures[gl_InstanceIndex];
    uint t = picture.paint.y;
    gl_Position = t == 0u ? toClip(picture.dest.xy + Corners[gl_VertexIndex] * picture.dest.zw)
                         : transformedCorner(transforms[t], picture.dest, Corners[gl_VertexIndex]);
    pDest = picture.dest; pClip = picture.clip; pPaint = picture.paint;
}
