#version 450

// Draws a lower floor's finished image one floor up. The image's alpha is not coverage
// (glow, the lighting overlay and some terrain shaders leave it below 1, even 0), so it is
// ignored: the RGB is tinted by _Color and written opaque, with no discard.

layout(location = 0) in vec4 vColor;
layout(location = 1) in vec2 vUv;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color;      // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _MainTex_ST; // @default = vec4(0.0, 0.0, 1.0, 1.0)
} uMaterial;

layout(set = 2, binding = 1) uniform sampler2D _MainTex;

void main()
{
    vec3 rgb = texture(_MainTex, vUv * uMaterial._MainTex_ST.zw + uMaterial._MainTex_ST.xy).rgb;
    outColor = vec4(rgb * uMaterial._Color.rgb * vColor.rgb, 1.0);
}
