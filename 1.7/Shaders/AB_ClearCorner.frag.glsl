#version 450

// Clears a rim cell under its atlas edge tile, so the tile's corners show the floor below.
// Inside stacked compositing the pipeline patch gives it a blend that writes the material's
// colour as it is: black, with the drop shadow's foot as its coverage, or nothing
// (SectionLayer_ABMountainCap.SetClearShade). Outside it the def's blend keeps what was drawn.

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color; // @color @default = vec4(0.0, 0.0, 0.0, 0.0)
} uMaterial;

void main()
{
    outColor = uMaterial._Color;
}
