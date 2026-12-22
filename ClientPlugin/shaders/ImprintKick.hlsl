// RevaleWeather BT-3 - surface kick-up particles (dust / snow powder / wet spray / grit / thruster downwash).
// Drawn with DrawInstanced(6, activeCount, 0, 0) and NO vertex / index buffer, premultiplied alpha blend, after transparents.
//   vs_main (vs_5_0): camera-facing billboard, optional velocity-aligned stretch, camera near / far fades, sun + ambient lighting
//                     per particle. Invisible / behind-camera particles collapse to (0,0,0,0).
//   ps_main (ps_5_0): soft depth fade against DepthSrc, procedural wispy FBM alpha from the macro LUT, per-Kind look.
// Reserved slots: b10 KickPassCB (48 B), t78 KickParticles, t66 depth, t70 macro LUT, s10 wrap, b8 / b9 shared weather CBs.
// Layouts match ImprintTypes.cs (KickPassCbData 48 B, KickParticleGpu 64 B).
// Kinds: 0 FineDust, 1 SnowPlume, 2 WetSpray, 3 GritFleck, 4 DownwashRing.

#include "WeatherCommon.hlsli"

cbuffer KickPassCB : register(b10)
{
    float ActiveCount;
    float IntensityScale;
    float SoftDepthRangeM;
    float NearFadeStartM;

    float NearFadeEndM;
    float MaxDrawDistM;
    float QualityLevel;
    float CloudShadowValid;

    float TimeSeconds;
    float KickPad0;
    float KickPad1;
    float KickPad2;
};

struct KickParticleGpu
{
    float4 PosRadius;     // xyz = position camera-relative (m), w = HalfRadiusM
    float4 VelAge;        // xyz = world velocity (m/s), w = AgeNorm01
    float4 ColorPeak;     // rgb = base colour (linear), a = PeakOpacity
    float4 KindSeedSpin;  // Kind, Seed, SpinAngleRad, StretchFactor
};

StructuredBuffer<KickParticleGpu> KickParticles : register(t78);

struct KickVsOut
{
    float4 pos : SV_Position;
    float2 quadUv : TEXCOORD0;                 // [-1, 1] across the billboard
    float4 litFade : TEXCOORD1;                // rgb = lit particle colour, a = fade * peak * envelope * intensity
    nointerpolation float4 meta : TEXCOORD2;   // x = kind, y = seed, z = spin, w = age
    nointerpolation float4 light : TEXCOORD3;  // x = forward-scatter, y = dayFactor, z = stretch aspect, w = linear depth (m)
    nointerpolation float3 sunRad : TEXCOORD4; // sun radiance * dayFactor (rim / glint)
};

static const float2 kKickCorners[6] =
{
    float2(-1.0, -1.0),
    float2(-1.0,  1.0),
    float2( 1.0,  1.0),
    float2(-1.0, -1.0),
    float2( 1.0,  1.0),
    float2( 1.0, -1.0)
};

float4 KickProjectCamRel(float3 posCamRel)
{
#ifndef SHADER_WARP_TEST
    return mul(float4(posCamRel, 1.0), frame_.Environment.view_projection_matrix);
#else
    return float4(posCamRel.x / max(WarpFovTanX, 1e-4), posCamRel.y / max(WarpFovTanY, 1e-4), WarpNearPlane, -posCamRel.z);
#endif
}

float3 KickSafeNorm(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-6 ? v * rsqrt(lenSq) : fallback;
}

KickVsOut vs_main(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    KickVsOut o = (KickVsOut)0;

    if (iid >= (uint)(ActiveCount + 0.5))
        return o;

    KickParticleGpu p = KickParticles[iid];
    float3 posCamRel = p.PosRadius.xyz;
    float radius = p.PosRadius.w;
    float age = saturate(p.VelAge.w);
    float peak = p.ColorPeak.a;
    float kind = p.KindSeedSpin.x;
    if (radius <= 1e-4 || peak <= 1e-3 || p.VelAge.w >= 1.0)
        return o;

    float3 camFwd = WeatherViewNormalToWorld(float3(0.0, 0.0, -1.0));
    float forwardDist = dot(posCamRel, camFwd);
    float distSq = dot(posCamRel, posCamRel);
    if (forwardDist < 0.15 || distSq < 1e-4)
        return o;

    float dist = sqrt(distSq);
    if (dist > MaxDrawDistM)
        return o;

    float nearFade = smoothstep(NearFadeStartM, max(NearFadeEndM, NearFadeStartM + 1e-3), dist);
    float farFade = 1.0 - smoothstep(MaxDrawDistM * 0.72, MaxDrawDistM, dist);

    // Life envelope: soft fade-in, long fade-out; grit specks stay solid until the very end
    bool isGrit = (kind > 2.5 && kind < 3.5);
    float env = isGrit ? (1.0 - smoothstep(0.80, 1.0, age))
                       : (smoothstep(0.0, 0.10, age) * (1.0 - smoothstep(0.30, 1.0, age)));
    float fade = peak * max(IntensityScale, 0.0) * env * nearFade * farFade;
    if (fade <= 1e-3)
        return o;

    // Plumes puff outward as they age; specks keep their size
    float puff = isGrit ? 1.0 : (1.0 + 0.35 * age);
    float halfW = radius * puff;
    float halfL = halfW;

    float3 toCam = -posCamRel / dist;
    float3 camRight = WeatherViewNormalToWorld(float3(1.0, 0.0, 0.0));
    float3 camUp = WeatherViewNormalToWorld(float3(0.0, 1.0, 0.0));
    float3 axisSide = camRight;
    float3 axisAlong = camUp;
    float aspect = 1.0;

    float stretchFactor = p.KindSeedSpin.w;
    if (stretchFactor > 0.01)
    {
        float3 vel = p.VelAge.xyz;
        float speedSq = dot(vel, vel);
        float speed = speedSq > 1e-4 ? sqrt(speedSq) : 0.0;
        float3 projDir = vel - toCam * dot(vel, toCam);
        float projLenSq = dot(projDir, projDir);
        float foreshorten = speed > 0.05 ? saturate(sqrt(projLenSq) / speed) : 0.0;
        if (projLenSq > 1e-6 && foreshorten > 0.02)
        {
            axisAlong = projDir * rsqrt(projLenSq);
            axisSide = KickSafeNorm(cross(toCam, axisAlong), camRight);
            aspect = lerp(1.0, 1.0 + stretchFactor * saturate(speed * 0.12), foreshorten);
            halfL = halfW * aspect;
        }
    }

    float2 corner = kKickCorners[vid % 6u];
    float3 vPosCamRel = posCamRel + axisSide * (corner.x * halfW) + axisAlong * (corner.y * halfL);

    // Day / night lighting from the shared weather constants (no self-glow: dark at night)
    float3 up = ComputePlanetUp(posCamRel);
    float3 sunDir = KickSafeNorm(ws_sunFlash.xyz, up);
    float sunElev = dot(up, sunDir);
    float dayFactor = smoothstep(-0.18, 0.28, sunElev);

    float3 sunCol = max(FogParams0.xyz, float3(0.0, 0.0, 0.0));
    if (dot(sunCol, sunCol) < 1e-6)
        sunCol = float3(1.0, 0.96, 0.88);
    float3 sunWarm = lerp(float3(1.0, 0.74, 0.50), float3(1.0, 1.0, 1.0), saturate(sunElev * 1.8));
    float3 sunRad = sunCol * sunWarm * dayFactor;

    float3 fogCol = max(ws_fogSummary.rgb, float3(0.0, 0.0, 0.0));
    if (dot(fogCol, fogCol) < 1e-6)
        fogCol = float3(0.36, 0.44, 0.58);
    float3 ambient = fogCol * lerp(0.10, 0.50, dayFactor) + float3(0.008, 0.010, 0.014);
    ambient += float3(0.75, 0.85, 1.0) * (max(ws_sunFlash.w, 0.0) * 0.25);

    float3 lit = p.ColorPeak.rgb * (ambient + sunRad * 0.62);
    lit = min(lit, float3(1.2, 1.2, 1.2));

    float cosT = dot(sunDir, posCamRel / dist);   // +1 = looking toward the sun through the particle
    float fwd = pow(saturate(cosT), 6.0) * dayFactor;

    o.pos = KickProjectCamRel(vPosCamRel);
    o.quadUv = corner;
    o.litFade = float4(lit, fade);
    o.meta = float4(kind, p.KindSeedSpin.y, p.KindSeedSpin.z, age);
    o.light = float4(fwd, dayFactor, aspect, max(o.pos.w, 0.0));
    o.sunRad = sunRad;
    return o;
}

float2 KickRot(float2 v, float a)
{
    float s, c;
    sincos(a, s, c);
    return float2(v.x * c - v.y * s, v.x * s + v.y * c);
}

float4 ps_main(KickVsOut inp) : SV_Target0
{
    int2 xy = (int2)inp.pos.xy;

    // Soft particle: fade where the billboard approaches / sinks into scene geometry (sky = no occluder)
    float softFade = 1.0;
    float hwDepth = DepthSrc.Load(int3(xy, 0));
    if (hwDepth > 1e-7)
    {
        float sceneDepth = WeatherLinearizeDepth(hwDepth);
        float particleDepth = inp.light.w;
        softFade = smoothstep(0.0, 1.0, saturate((sceneDepth - particleDepth) / max(SoftDepthRangeM, 1e-3)));
        if (softFade <= 0.0)
            discard;
    }

    float kind = inp.meta.x;
    float seed = inp.meta.y;
    float spin = inp.meta.z;
    float age = inp.meta.w;
    float fwd = inp.light.x;
    float dayFactor = inp.light.y;
    float aspect = inp.light.z;

    float2 p = inp.quadUv;
    float r = length(p);
    if (r >= 0.995)
        discard;

    // Pattern is spun with the particle (not with the stretched axis); wispy FBM from the macro LUT, slow drift with age
    float2 rotUv = KickRot(p, spin) * 0.5 + 0.5;
    float2 seedOff = float2(frac(seed * 7.131), frac(seed * 3.713));
    float2 drift = float2(age * 0.18, -age * 0.11);
    float4 nA = WeatherMacroLut.SampleLevel(WeatherWrapSampler, rotUv * 0.85 + seedOff + drift, 0.0);
    float4 nB = WeatherMacroLut.SampleLevel(WeatherWrapSampler, rotUv * 2.30 + seedOff.yx + float2(0.37, 0.61) - drift, 0.0);
    float f = nA.r * 0.6 + nB.g * 0.4;

    // Universal feather: exactly zero before r = 1 (never a square edge)
    float edge = 1.0 - smoothstep(0.62, 0.98, r);

    float3 lit = inp.litFade.rgb;
    float vis = inp.litFade.a;
    float3 sunRad = inp.sunRad;
    float rimBand = smoothstep(0.25, 0.70, r) * (1.0 - smoothstep(0.70, 0.98, r));

    float shapeAlpha = 0.0;
    float cap = 0.24;

    if (kind > 2.5 && kind < 3.5)
    {
        // GritFleck: tiny crisp speck, slightly irregular outline
        float rw = r * (0.90 + 0.30 * (nA.b - 0.5));
        shapeAlpha = (1.0 - smoothstep(0.52, 0.82, rw)) * edge;
        cap = 0.65;
        lit *= 0.80 + 0.40 * nB.r;
        lit += sunRad * (0.10 * smoothstep(0.55, 0.9, nB.b));
    }
    else if (kind > 0.5 && kind < 1.5)
    {
        // SnowPlume: fine crystalline powder, silver-blue forward scatter
        float rw = r * (0.78 + 0.50 * (1.0 - f));
        float body = 1.0 - smoothstep(0.15, 0.92, rw);
        float sparkle = pow(saturate(nB.b), 14.0);
        shapeAlpha = body * (0.25 + 0.75 * f) * edge * (1.0 + 0.5 * sparkle);
        cap = 0.26;
        lit = lerp(lit, lit * float3(0.80, 0.88, 1.0) + float3(0.02, 0.025, 0.035) * dayFactor, 0.6);
        lit += float3(0.55, 0.70, 1.0) * sunRad * (fwd * (0.20 + 0.40 * rimBand));
        lit += sunRad * (sparkle * 0.55);
    }
    else if (kind > 1.5 && kind < 2.5)
    {
        // WetSpray: translucent directional mist with a subtle specular catchlight
        float rw = r * (0.80 + 0.45 * (1.0 - f));
        float body = 1.0 - smoothstep(0.10, 0.90, rw);
        shapeAlpha = body * (0.20 + 0.80 * f) * edge;
        cap = 0.24;
        float glintD = length(p - float2(-0.28, 0.34));
        float glint = pow(saturate(1.0 - glintD * 1.8), 3.0);
        lit = lit * float3(0.90, 0.96, 1.0);
        lit += sunRad * (glint * (0.25 + 0.55 * fwd) * smoothstep(0.55, 0.9, nB.g));
    }
    else
    {
        // FineDust (0) / DownwashRing (4): airy translucent silt wisp, subtle backlit sun rim
        float rw = r * (0.78 + 0.50 * (1.0 - f));
        float body = 1.0 - smoothstep(0.15, 0.92, rw);
        shapeAlpha = body * (0.20 + 0.80 * f) * edge;
        if (kind > 3.5)
            shapeAlpha *= 0.55 + 0.45 * smoothstep(0.10, 0.50, r); // hollow-centred puff of a downwash ring
        cap = 0.24;
        lit += sunRad * (fwd * rimBand * 0.45);
    }

    // Stretched (velocity-aligned) particles read as thinner streaks, not denser ones
    float finalAlpha = min(shapeAlpha * vis * softFade / max(sqrt(aspect), 1.0), cap);
    if (finalAlpha <= 0.002)
        discard;

    return float4(lit * finalAlpha, finalAlpha);
}
