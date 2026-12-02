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

void main()
{
    Quad quad = quads[gl_InstanceIndex].quad;
    uint t = quad.mode.x >> 8;
    gl_Position = t == 0u ? toClip(quad.rect.xy + Corners[gl_VertexIndex] * quad.rect.zw)
                          : transformedCorner(transforms[t], quad.rect, Corners[gl_VertexIndex]);
    qRect = quad.rect; qRadiiX = quad.radiiX; qRadiiY = quad.radiiY; qWidths = quad.widths;
    qColours = quad.colours; qClip = quad.clip; qMode = quad.mode; qLine = quad.line;
    rounded = quads[gl_InstanceIndex].rounded.x;
}
