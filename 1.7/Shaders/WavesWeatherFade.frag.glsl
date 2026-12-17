#version 450

#ifdef INSTANCED
#include "InstanceTransforms.glsl"
#include "InstanceColors.glsl"
#endif

layout(location = 0) in vec4 vColor;
layout(location = 1) in vec2 vUv;
layout(location = 2) in vec4 vInstColor;
layout(location = 3) in vec2 vWorldXZ;

layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0) uniform MaterialUniforms
{
    vec4 _Color;           // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _MainTex_ST;      // @default = vec4(0.0, 0.0, 1.0, 1.0)
    vec4 _Color2;          // @color @default = vec4(1.0, 1.0, 1.0, 1.0)
    vec4 _WavesEdge0;      // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesEdge1;      // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesEdge2;      // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesEdge3;      // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesEdge4;      // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesEdge5;      // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesMaskParams; // @default = vec4(0.0, 0.0, 24.0, 0.0)
} uMaterial;

layout(set = 2, binding = 1) uniform sampler2D _MainTex; // @default = white

void main()
{
    vec2 uv = vUv * uMaterial._MainTex_ST.zw + uMaterial._MainTex_ST.xy;
#ifdef INSTANCED
    vec4 tint = vInstColor;
#else
    vec4 tint = uMaterial._Color;
#endif
    vec4 col = texture(_MainTex, uv) * tint * uMaterial._Color2;
    if (uMaterial._WavesMaskParams.x > 0.5)
    {
        // Analytic fade band: each edge is (outward unit normal x, z, c, 0) in host-display XZ;
        // inside distance f = c - dot(n, worldXZ). Use the minimum over active fade edges.
        float f = 1e9;
        if (uMaterial._WavesMaskParams.x > 0.5)
            f = min(f, uMaterial._WavesEdge0.z - dot(uMaterial._WavesEdge0.xy, vWorldXZ));
        if (uMaterial._WavesMaskParams.x > 1.5)
            f = min(f, uMaterial._WavesEdge1.z - dot(uMaterial._WavesEdge1.xy, vWorldXZ));
        if (uMaterial._WavesMaskParams.x > 2.5)
            f = min(f, uMaterial._WavesEdge2.z - dot(uMaterial._WavesEdge2.xy, vWorldXZ));
        if (uMaterial._WavesMaskParams.x > 3.5)
            f = min(f, uMaterial._WavesEdge3.z - dot(uMaterial._WavesEdge3.xy, vWorldXZ));
        if (uMaterial._WavesMaskParams.x > 4.5)
            f = min(f, uMaterial._WavesEdge4.z - dot(uMaterial._WavesEdge4.xy, vWorldXZ));
        if (uMaterial._WavesMaskParams.x > 5.5)
            f = min(f, uMaterial._WavesEdge5.z - dot(uMaterial._WavesEdge5.xy, vWorldXZ));
        float w = clamp(f / max(uMaterial._WavesMaskParams.y, 0.001), 0.0, 1.0);
        w = w * w * (3.0 - 2.0 * w);
        col.a *= w;
    }
    outColor = col;
}
