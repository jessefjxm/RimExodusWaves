#version 450

#ifdef INSTANCED
#include "InstanceTransforms.glsl"
#include "InstanceColors.glsl"
#endif

layout(location = 0) in vec3 inPosition; // @vertex Position required
layout(location = 2) in vec4 inColor; // @vertex Color optional @default = vec4(1.0, 1.0, 1.0, 1.0)
layout(location = 3) in vec4 inUv0; // @vertex TexCoord0 optional @default = vec4(0.0, 0.0, 0.0, 0.0)

layout(push_constant) uniform Push { mat4 modelMatrix; } push;

layout(location = 0) out vec4 vColor;
layout(location = 1) out vec2 vUv;
layout(location = 2) out vec4 vInstColor;
layout(location = 3) out vec2 vWorldXZ;

layout(set = 0, binding = 0) uniform VertexUniforms
{
    mat4 ViewProj;
} uVertex;

void main()
{
#ifdef INSTANCED
    vec4 world = instanceTransforms[gl_InstanceIndex] * vec4(inPosition, 1.0);
    vInstColor = instanceColors[gl_InstanceIndex];
#else
    vec4 world = push.modelMatrix * vec4(inPosition, 1.0);
    vInstColor = vec4(1.0);
#endif
    gl_Position = uVertex.ViewProj * world;

    vColor = inColor;
    vUv = inUv0.xy;
    // Host/display-space XZ used to sample the world-space weather fade mask.
    vWorldXZ = world.xz;
}
