#version 450

// Clears a rim cell under its atlas edge tile, so the tile's corners show the floor below.
// Inside stacked compositing the pipeline patch gives it a blend that writes this colour and
// alpha as they are (ABStackedWaylith); outside it the def's blend keeps what was drawn.

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color; // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
} uMaterial;

void main()
{
    outColor = vec4(0.0, 0.0, 0.0, 0.0);
}
