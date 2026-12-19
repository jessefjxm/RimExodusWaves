#version 450

layout(location = 0) in vec3 inPosition; // @vertex Position required
layout(location = 3) in vec4 inUv0; // @vertex TexCoord0 required

layout(location = 0) out vec2 vUv;

// RimUnity ScreenEfx provides a clip-space fullscreen triangle; no map camera matrix is needed.
// Keep the UV unflipped, matching Raven's Raven/Raven_SacredLight vertex shader.
void main()
{
    gl_Position = vec4(inPosition.xy, 0.0, 1.0);
    vUv = inUv0.xy;
}
