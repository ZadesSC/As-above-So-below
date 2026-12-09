#version 450

// Coverage for a floor's solid cells: the pipeline keeps the colour already drawn and sets
// the alpha to this draw's alpha (ABStackedWaylith's pipeline patch gives the blend).

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color; // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
} uMaterial;

void main()
{
    outColor = vec4(0.0, 0.0, 0.0, 1.0);
}
