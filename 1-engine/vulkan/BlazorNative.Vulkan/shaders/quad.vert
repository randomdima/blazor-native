#version 450
#extension GL_GOOGLE_include_directive : require
// A quad per instance, from the vertex index alone; the instance goes to the fragments as flat inputs (Instances in ui.glsl).
#include "ui.glsl"

layout(location = 0) flat out Quad instance;
layout(location = 8) flat out uint rounded;

void main()
{
    Quad quad = quads[gl_InstanceIndex].quad;
    uint t = quad.mode.x >> 8;
    gl_Position = t == 0u ? toClip(quad.rect.xy + Corners[gl_VertexIndex] * quad.rect.zw)
                          : transformedCorner(transforms[t], quad.rect, Corners[gl_VertexIndex]);
    instance = quad;
    rounded = quads[gl_InstanceIndex].rounded.x;
}
