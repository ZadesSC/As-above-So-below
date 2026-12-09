#version 450

// The drop shadow at a floor's edges: black, with the vertex alpha as its strength. It is
// alpha blended, so it counts as coverage and dims the floors layered behind it.

layout(location = 0) in vec4 vColor;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color; // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
} uMaterial;

void main()
{
    outColor = vColor * uMaterial._Color;
}
