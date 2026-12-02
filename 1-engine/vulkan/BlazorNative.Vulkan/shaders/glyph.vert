#version 450
#extension GL_GOOGLE_include_directive : require
// A glyph's mask per instance, one pixel of the atlas to one of the target; the instance goes to the fragments as flat inputs.
#include "ui.glsl"

layout(location = 0) flat out ivec4 gDest;
layout(location = 1) flat out ivec4 gSource;
layout(location = 2) flat out uvec4 gPaint;
layout(location = 3) flat out ivec4 gClip;

void main()
{
    Glyph glyph = glyphs[gl_InstanceIndex];
    int t = glyph.source.w;
    gl_Position = t == 0 || glyph.paint.w != 0u ? toClip(vec2(glyph.dest.xy) + Corners[gl_VertexIndex] * vec2(glyph.dest.zw))
                         : transformedCorner(transforms[t], vec4(glyph.dest), Corners[gl_VertexIndex]);
    gDest = glyph.dest; gSource = glyph.source; gPaint = glyph.paint; gClip = glyph.clip;
}
