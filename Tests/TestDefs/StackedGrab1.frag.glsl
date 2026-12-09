#version 450
// Test only: the scene grab "StackedGrab1" at half brightness, opaque.
layout(location = 0) out vec4 outColor;
layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color; // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
} u;
layout(set = 2, binding = 1) uniform sampler2D _GrabStackedGrab1;
void main()
{
    vec2 uv = gl_FragCoord.xy / vec2(textureSize(_GrabStackedGrab1, 0));
    outColor = vec4(texture(_GrabStackedGrab1, uv).rgb * 0.5, 1.0);
}
