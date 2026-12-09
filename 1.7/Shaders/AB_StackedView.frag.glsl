#version 450

// The viewed floor's image, drawn onto the scene image over the lower floors. Each frame slot
// has its own image (_ABStackedViewed0..3, globals the mod sets); the material's _Slot picks
// one, and the mod draws only the material of the slot the frame is recorded in. The game's
// map pass drew the image on a clear of (0,0,0,0), so its RGB is premultiplied by coverage.
// The pipeline blends One, OneMinusSrcAlpha.

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    float _Slot; // @default = 0.0
} u;

layout(set = 2, binding = 1) uniform sampler2D _MainTex; // @default = black - unused; the first slot is the material's own texture
layout(set = 2, binding = 2) uniform sampler2D _ABStackedViewed0; // global
layout(set = 2, binding = 3) uniform sampler2D _ABStackedViewed1; // global
layout(set = 2, binding = 4) uniform sampler2D _ABStackedViewed2; // global
layout(set = 2, binding = 5) uniform sampler2D _ABStackedViewed3; // global

void main()
{
    ivec2 p = ivec2(gl_FragCoord.xy);
    vec4 s;
    if (u._Slot < 0.5)
        s = texelFetch(_ABStackedViewed0, p, 0);
    else if (u._Slot < 1.5)
        s = texelFetch(_ABStackedViewed1, p, 0);
    else if (u._Slot < 2.5)
        s = texelFetch(_ABStackedViewed2, p, 0);
    else
        s = texelFetch(_ABStackedViewed3, p, 0);
    outColor = vec4(s.rgb, clamp(s.a, 0.0, 1.0));
}
