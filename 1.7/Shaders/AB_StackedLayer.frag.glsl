#version 450

// One lower floor's image, drawn onto the scene image. The image holds its floor alone on a
// clear of (0,0,0,0): RGB premultiplied by coverage, alpha the coverage. The pipeline blends
// One, OneMinusSrcAlpha. Only the part of the image drawn this frame is used.

layout(location = 1) in vec2 vUv;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Rect;   // @default = vec4(0.0, 0.0, 1.0, 1.0) - drawn part: u0, v0, u1, v1 from the bottom left
    float _Tint;  // @default = 1.0 - the depth dim
} u;

layout(set = 2, binding = 1) uniform sampler2D _MainTex; // @default = black

void main()
{
    if (vUv.x < u._Rect.x || vUv.x > u._Rect.z || vUv.y < u._Rect.y || vUv.y > u._Rect.w)
        discard;
    vec4 l = texture(_MainTex, vec2(vUv.x, 1.0 - vUv.y));
    outColor = vec4(l.rgb * u._Tint, clamp(l.a, 0.0, 1.0));
}
