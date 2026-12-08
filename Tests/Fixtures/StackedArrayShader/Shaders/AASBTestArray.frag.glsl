#version 450
// Cyan when the material's _AASBTestValues[0] is over 0.5, red otherwise.
layout(location = 0) in vec4 vColor;
layout(location = 1) in vec2 vUv;
layout(location = 0) out vec4 outColor;
layout(std430, set = 2, binding = 3) readonly buffer _AASBTestValues
{
    float values[];
};
void main()
{
    outColor = values[0] > 0.5 ? vec4(0, 1, 1, 1) : vec4(1, 0, 0, 1);
}
