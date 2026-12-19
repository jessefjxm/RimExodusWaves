#version 450

// bug241: copy of RavenRace's SacredLight screen-effect math with a hexagon boundary fade.
// One pass is added per active hub on the host or any visible loaded map; neighbour passes
// translate their hub + hex edges into host-local view coordinates.
// Only one sampler (_MainTex) is declared: Waylith custom ShaderDefs must not add a second sampler
// (bug236: a second sampler caused VK_ERROR_DEVICE_LOST / WriteInvalidEXT).

layout(location = 0) in vec2 vUv;
layout(location = 0) out vec4 outColor;

layout(set = 2, binding = 0, std140) uniform MaterialUniforms
{
    vec4 _Color; // @color @default = vec4(1.0, 0.9, 0.62, 1.0)
    vec4 _MainTex_TexelSize; // @default = vec4(0.001, 0.001, 1000.0, 1000.0)
    float _Strength; // @default = 0.35
    vec4 _WorldOrigin; // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WorldAxisX; // @default = vec4(1.0, 0.0, 0.0, 0.0)
    vec4 _WorldAxisY; // @default = vec4(0.0, 1.0, 0.0, 0.0)
    vec4 _MapSize; // @default = vec4(300.0, 300.0, 0.0, 0.0)
    vec4 _Hub; // @default = vec4(0.0, 0.0, 256.0, 1.0)
    float _FlowTime; // @default = 0.0
    vec4 _WavesRavenEdge0; // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesRavenEdge1; // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesRavenEdge2; // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesRavenEdge3; // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesRavenEdge4; // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesRavenEdge5; // @default = vec4(0.0, 0.0, 0.0, 0.0)
    vec4 _WavesRavenMask; // @default = vec4(0.0, 24.0, 0.0, 0.0)
} u;

layout(set = 2, binding = 1) uniform sampler2D _MainTex; // @default = black

vec3 saturate_0(vec3 x)
{
    return clamp(x, vec3(0.0), vec3(1.0));
}

float saturate_1(float x)
{
    return clamp(x, 0.0, 1.0);
}

float RavenLatticeHash(ivec2 cell)
{
    uvec2 key = uvec2(cell);
    uint value = (key.x * 0x9e3779b9u) ^ (key.y * 0x85ebca6bu);
    value ^= value >> 16;
    value *= 0x7feb352du;
    value ^= value >> 15;
    value *= 0x846ca68bu;
    value ^= value >> 16;
    return float(value >> 8) * (1.0 / 16777216.0);
}

float Noise_0(vec2 noiseUV)
{
    ivec2 cell = ivec2(floor(noiseUV));
    vec2 local = fract(noiseUV);
    vec2 weight = local * local * local * (local * (local * 6.0 - 15.0) + 10.0);
    return mix(mix(RavenLatticeHash(cell), RavenLatticeHash(cell + ivec2(1, 0)), weight.x),
        mix(RavenLatticeHash(cell + ivec2(0, 1)), RavenLatticeHash(cell + ivec2(1, 1)), weight.x), weight.y);
}

float Cloud_0(vec2 noiseUV)
{
    const mat2 _S2 = mat2(1.6, -1.2, 1.2, 1.6);
    vec2 _S3 = (noiseUV * _S2) + 13.7;
    return Noise_0(noiseUV) * 0.6 + Noise_0(_S3) * 0.28 + Noise_0((_S3 * _S2) + 7.9) * 0.12;
}

float LightWaves_0(vec2 local, float distance, float r, vec2 drift)
{
    float detail = Cloud_0(local * 0.23 - drift * 0.7 + 18.3);
    float crest = 0.5 + 0.5 * sin(distance * 0.62 - u._FlowTime * 0.7 + (Cloud_0(local * 0.12 + drift) - 0.5) * 5.0);
    float undertone = 0.5 + 0.5 * sin(distance * 0.39 - u._FlowTime * 0.43 + (detail - 0.5) * 4.0 + 2.1);
    return (crest * crest * crest * 0.8 + undertone * undertone * undertone * 0.25)
        * mix(0.2, 1.0, smoothstep(0.25, 0.75, detail))
        * (smoothstep(3.0, 12.0, distance) / (1.0 + r * r * 0.8) * (1.0 - smoothstep(0.85, 1.0, r)));
}

vec3 Aura_0(vec2 world)
{
    vec2 local = world - u._Hub.xy;
    float distance = length(local);
    float r = distance / max(u._Hub.z, 0.01);
    if (r >= 1.0)
    {
        return vec3(0.0, 0.0, 0.0);
    }
    float inner = exp2((-distance * distance / 144.0));
    float waves = LightWaves_0(local, distance, r, vec2(sin(u._FlowTime * 0.035), cos(u._FlowTime * 0.028)) * 0.6);
    return saturate_0((mix(u._Color.xyz, vec3(1.0, 0.97, 0.86), vec3(inner * 0.7))
        * ((inner * 0.48 + 1.0 / (1.0 + r * r * 1.25) * 0.16) * (1.0 - smoothstep(0.85, 1.0, r)))
        + mix(u._Color.xyz, vec3(1.0, 0.96, 0.8), vec3(saturate_1(waves) * 0.35)) * waves * 0.85)
        * (0.985 + 0.015 * sin(u._FlowTime * 0.4)) * u._Strength * u._Hub.w);
}

vec4 tex2D_0(vec2 uv)
{
    return texture(_MainTex, vec2(uv.x, 1.0 - uv.y));
}

float BoundaryFade(vec2 world)
{
    if (u._WavesRavenMask.x < 0.5)
    {
        return 1.0;
    }
    // Each active edge is (outward unit normal x, z, c): inside distance f = c - dot(n, world).
    float f = 1e9;
    if (u._WavesRavenMask.x > 0.5)
        f = min(f, u._WavesRavenEdge0.z - dot(u._WavesRavenEdge0.xy, world));
    if (u._WavesRavenMask.x > 1.5)
        f = min(f, u._WavesRavenEdge1.z - dot(u._WavesRavenEdge1.xy, world));
    if (u._WavesRavenMask.x > 2.5)
        f = min(f, u._WavesRavenEdge2.z - dot(u._WavesRavenEdge2.xy, world));
    if (u._WavesRavenMask.x > 3.5)
        f = min(f, u._WavesRavenEdge3.z - dot(u._WavesRavenEdge3.xy, world));
    if (u._WavesRavenMask.x > 4.5)
        f = min(f, u._WavesRavenEdge4.z - dot(u._WavesRavenEdge4.xy, world));
    if (u._WavesRavenMask.x > 5.5)
        f = min(f, u._WavesRavenEdge5.z - dot(u._WavesRavenEdge5.xy, world));
    float t = clamp(f / max(u._WavesRavenMask.y, 0.001), 0.0, 1.0);
    return t * t * (3.0 - 2.0 * t);
}

void main()
{
    vec2 sourceUV = vUv;
    if (u._MainTex_TexelSize.y < 0.0)
    {
        sourceUV.y = 1.0 - sourceUV.y;
    }
    vec4 scene = tex2D_0(sourceUV);

    // Same host-display ground mapping as Raven: world = origin + axisX * uv.x + axisY * uv.y.
    vec2 world = u._WorldOrigin.xy + u._WorldAxisX.xy * vUv.x + u._WorldAxisY.xy * vUv.y;

    // Host pass keeps Raven's original square step as an outer guard (mask.w == 0); hex fade zeroes
    // the aura at the true seam. Neighbor passes set mask.w == 1 (square guard disabled, huge
    // _MapSize): world is in host-local coordinates which can be negative, so the six hex edge
    // planes alone confine the aura to the source map's translated footprint.
    float squareMask = 1.0;
    if (u._WavesRavenMask.w < 0.5)
    {
        squareMask = step(0.0, world.x) * step(0.0, world.y)
            * step(world.x, u._MapSize.x) * step(world.y, u._MapSize.y);
    }
    float fade = BoundaryFade(world);

    vec3 aura = Aura_0(world);
    vec3 rgb = scene.rgb + aura * squareMask * fade * (1.0 - saturate_0(scene.rgb));
    // DevProbes-only magenta marker: _WavesRavenMask.z is only set by the
    // rex-raven-sacred-light-magenta gate; it proves this custom pass and its
    // material-property delivery actually execute.
    if (u._WavesRavenMask.z > 0.5)
    {
        rgb = mix(rgb, vec3(1.0, 0.0, 1.0), 0.35);
    }
    outColor = vec4(rgb, scene.w);
}
