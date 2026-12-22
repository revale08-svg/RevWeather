// RevaleWeather Layer 4a — Near-Field World-Locked Instanced GPU Precipitation
// Runs in RevRenderBus RenderStage.AfterTransparent (Order 20, sub-pass 2).
// DrawInstanced(6, particleCount, 0, 0) with NO vertex buffer.
// Vertex shader performs deterministic world-locked wrapping, 3D-to-tangent wind
// projection, relative velocity streak alignment, and exact RoomMask + RoofHeightmap
// shelter culling (collapsing sheltered quads to degenerate (0,0,0,0)).

#define REVALE_USE_WATER_SURFACE_MAP 1
#include "WeatherCommon.hlsli"

struct PrecipNearVsOut
{
    float4 pos       : SV_Position;
    float2 quadUv    : TEXCOORD0; // [-1, 1] across ribbon width (x) and streak length (y)
    float4 colorFade : TEXCOORD1; // rgb = lit particle color, a = fade * shelterEaveFade
    float4 meta      : TEXCOORD2; // x = shapeKind (0=streak, 1=flake, 2=pellet, 3=mote, 4=spore), y = seed, z = streakAspect, w = debugFlag
};

uint PrecipHash(uint x)
{
    x += 0x9E3779B9u;
    x = (x ^ (x >> 16)) * 0x85EBCA6Bu;
    x = (x ^ (x >> 13)) * 0xC2B2AE35u;
    return x ^ (x >> 16);
}

float PrecipRand01(uint seed)
{
    return (float)(PrecipHash(seed) & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

float3 PrecipSafeNorm(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-6 ? v * rsqrt(lenSq) : fallback;
}

float4 PrecipProjectCamRel(float3 posCamRel)
{
#ifndef SHADER_WARP_TEST
    return mul(float4(posCamRel, 1.0), frame_.Environment.view_projection_matrix);
#else
    return float4(posCamRel.x / max(WarpFovTanX, 1e-4), posCamRel.y / max(WarpFovTanY, 1e-4), WarpNearPlane, -posCamRel.z);
#endif
}

float PrecipPixelWorldSize(float dist)
{
#ifndef SHADER_WARP_TEST
    float tanY = 1.0 / max(abs(frame_.Environment.projection_matrix._22), 0.1);
    float resY = max(frame_.Screen.resolution.y, 64.0);
#else
    float tanY = max(WarpFovTanY, 0.1);
    float resY = max(WarpRes.y, 16.0);
#endif
    return (2.0 * dist * tanY) / resY;
}

PrecipNearVsOut vs_main(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    PrecipNearVsOut o = (PrecipNearVsOut)0;

    int debugMode = (int)ws_windDbg.w;
    bool isDebug = (debugMode == 9);
    int arch = (int)FogParams1.w;
    if (isDebug && (arch == 0 || arch == 1 || arch == 12))
        arch = 2;

    if (arch == 0 || arch == 1 || arch == 12)
        return o;

    float effIntensity = saturate(ws_camAnchor.w * max(PrecipParams0.x, 0.0));
    if (isDebug)
        effIntensity = max(effIntensity, 0.85);
    if (effIntensity <= 1e-4)
        return o;

    float activeRand = PrecipRand01(iid * 7919u + 17u);
    float activeThresh = saturate(effIntensity * 1.15);
    if (activeRand > activeThresh)
        return o;
    float intensityFade = saturate((activeThresh - activeRand) * 6.0);

    float3 up = PrecipSafeNorm(ws_upAlt.xyz, float3(0.0, 1.0, 0.0));
    float3 e1 = PrecipSafeNorm(ws_e1Roof.xyz, float3(1.0, 0.0, 0.0));
    float3 e2 = PrecipSafeNorm(ws_e2Rooms.xyz, float3(0.0, 0.0, 1.0));

    float r0 = PrecipRand01(iid * 3571u + 101u);
    float r1 = PrecipRand01(iid * 3571u + 211u);
    float r2 = PrecipRand01(iid * 3571u + 307u);
    float r3 = PrecipRand01(iid * 3571u + 409u);
    float r4 = PrecipRand01(iid * 3571u + 521u);
    float r5 = PrecipRand01(iid * 3571u + 613u);

    // Archetype kinematics & visual class
    // shapeKind: 0=rain streak, 1=snowflake, 2=hail pellet, 3=dust/ash grit, 4=bioluminescent spore
    float fallSpeed = 14.0;
    float windMul = 6.5;
    float curlAmp = 0.0;
    float curlFreq = 1.0;
    float baseHalfW = 0.012;
    float baseHalfL = 0.34;
    float shapeKind = 0.0;

    if (arch == 2 || arch == 3) // Rain / Thunderstorm
    {
        fallSpeed = lerp(20.0, 24.0, r3);
        windMul = 7.5;
        baseHalfW = (arch == 3 ? 0.009 : 0.008) * lerp(0.85, 1.18, r3);
        baseHalfL = lerp(0.24, 0.44, r3) * lerp(0.55, 1.45, r4);
        shapeKind = 0.0;
    }
    else if (arch == 4) // Hail
    {
        fallSpeed = lerp(18.0, 24.0, r3);
        windMul = 5.5;
        baseHalfW = lerp(0.018, 0.028, r3);
        baseHalfL = lerp(0.06, 0.14, r3);
        shapeKind = 2.0;
    }
    else if (arch == 5) // Snow
    {
        fallSpeed = lerp(1.4, 2.6, r3);
        windMul = 2.8;
        curlAmp = 0.38;
        curlFreq = 1.15;
        baseHalfW = lerp(0.026, 0.048, r3);
        baseHalfL = baseHalfW * 1.25;
        shapeKind = 1.0;
    }
    else if (arch == 6) // Blizzard
    {
        fallSpeed = lerp(3.8, 6.2, r3);
        windMul = 11.5;
        curlAmp = 0.28;
        curlFreq = 2.1;
        baseHalfW = lerp(0.024, 0.042, r3);
        baseHalfL = lerp(0.07, 0.16, r3);
        shapeKind = 1.0;
    }
    else if (arch == 7 || arch == 8 || arch == 11) // Dust / Sandstorm / ElectricStorm
    {
        fallSpeed = lerp(0.9, 2.2, r3);
        windMul = arch == 7 ? 8.5 : 14.5;
        curlAmp = 0.25;
        curlFreq = 1.9;
        baseHalfW = lerp(0.018, 0.032, r3);
        baseHalfL = lerp(0.06, 0.16, r3);
        shapeKind = 3.0;
    }
    else if (arch == 9) // VolcanicAsh
    {
        fallSpeed = lerp(1.1, 2.4, r3);
        windMul = 4.2;
        curlAmp = 0.35;
        curlFreq = 0.95;
        baseHalfW = lerp(0.022, 0.040, r3);
        baseHalfL = baseHalfW * 1.35;
        shapeKind = 3.0;
    }
    else if (arch == 10) // AlienSpores
    {
        fallSpeed = lerp(-0.35, 0.45, r3);
        windMul = 2.2;
        curlAmp = 0.42;
        curlFreq = 0.75;
        baseHalfW = lerp(0.024, 0.044, r3);
        baseHalfL = baseHalfW * 1.2;
        shapeKind = 4.0;
    }

    // Spherical planet tangent projection of 3D wind onto (ws_e1Roof, ws_e2Rooms).
    // Horizontal advection uses CPU-integrated WindDispParams.xy (exact wrap at 2880m for all 0.1x windMul)
    // so time-varying gusts/directions never teleport particles O(tSec); velLocal is streak orientation ONLY.
    float2 windTangent = float2(dot(ws_windDbg.xyz, e1), dot(ws_windDbg.xyz, e2));
    float gustScale = 0.55 + saturate(ws_lods1.w) * 0.90;
    float2 windHoriz = windTangent * (windMul * gustScale);

    float tSec = ws_solid.w;
    float extraFall = (arch == 10) ? 0.0 : max(WindDispParams.z, 0.0);
    float3 velLocal = float3(windHoriz.x, windHoriz.y, -fallSpeed);
    float3 dispLocal = float3(WindDispParams.x * windMul, WindDispParams.y * windMul, -(fallSpeed * tSec + extraFall));
    float3 camLocal = float3(
        dot(ws_camAnchor.xyz, e1),
        dot(ws_camAnchor.xyz, e2),
        dot(ws_camAnchor.xyz, up));

    float3 seedLocal = (float3(r0, r1, r2) - 0.5) * 48.0;
    float3 relLocal = (frac((seedLocal + dispLocal - camLocal) / 48.0 + 0.5) - 0.5) * 48.0;

    if (curlAmp > 1e-4)
    {
        float ph = r0 * 6.2831853 + tSec * curlFreq;
        relLocal.x += sin(ph + r1 * 4.0) * curlAmp;
        relLocal.y += cos(ph * 0.87 + r2 * 4.0) * curlAmp;
        relLocal.z += sin(ph * 0.63 + r3 * 4.0) * (curlAmp * 0.35);
    }

    float3 posCamRel = relLocal.x * e1 + relLocal.y * e2 + relLocal.z * up;

    // Early view/distance bounds check before shelter lookups
    float3 camFwd = WeatherViewNormalToWorld(float3(0.0, 0.0, -1.0));
    float forwardDist = dot(posCamRel, camFwd);
    float distSq = dot(posCamRel, posCamRel);
    if (forwardDist < 0.45 || distSq < (0.55 * 0.55))
        return o;

    float dist = sqrt(distSq);
    if (dist > 38.0)
        return o;

    // Vertex-shader water-surface culling: precipitation never falls underwater (global ocean + local lakes/Hydro).
    if (ws_planetCtr.w > 0.5)
    {
        float waterR = max(WindDispParams.w, SampleEffectiveLocalWaterRadius(posCamRel));
        if (waterR > 1.0)
        {
            float3 pFromCtr = posCamRel - ws_planetCtr.xyz;
            float rMin = waterR + 0.15;
            if (dot(pFromCtr, pFromCtr) < rMin * rMin)
                return o;
        }
    }

    // Vertex-shader shelter culling: collapse quads inside RoomMask or below RoofHeightmap
    if (SampleRoomMask(posCamRel, float3(0.0, 0.0, 0.0), 0.0) > 0.5)
        return o;

    float roofShelter = SampleRoofShelter(posCamRel);
    if (roofShelter > 0.25)
        return o;
    float eaveFade = 1.0 - smoothstep(0.02, 0.25, roofShelter);

    // Smooth near-camera, wide 48m cube-edge, and far fades (zero visible cube/sphere boundary)
    float nearFade = smoothstep(0.6, 2.2, dist);
    float farFade = 1.0 - smoothstep(22.0, 38.0, dist);
    float cubeEdge = max(abs(relLocal.x), max(abs(relLocal.y), abs(relLocal.z)));
    float boxFade = 1.0 - smoothstep(14.0, 24.0, cubeEdge);
    float totalFade = intensityFade * eaveFade * nearFade * farFade * boxFade;
    if (totalFade <= 1e-3)
        return o;

    // Relative streak vector (strip downward camera velocity so jetpack dives NEVER flip raindrops upward)
    float3 particleVelWorld = velLocal.x * e1 + velLocal.y * e2 + velLocal.z * up;
    float camVert = dot(CameraVelAndMeta.xyz, up);
    float3 camVelSafe = CameraVelAndMeta.xyz - up * min(camVert, 0.0);
    float3 relVel = particleVelWorld - camVelSafe * 0.65;
    float relSpeedSq = dot(relVel, relVel);
    float relSpeed = relSpeedSq > 1e-4 ? sqrt(relSpeedSq) : 0.0;
    float3 streakDir3D = relSpeed > 0.05 ? (relVel / relSpeed) : -up;

    float3 toCam = -posCamRel / dist;
    float3 camUpRef = WeatherViewNormalToWorld(float3(0.0, 1.0, 0.0));
    float3 projDir = streakDir3D - toCam * dot(streakDir3D, toCam);
    float projLenSq = dot(projDir, projDir);
    float foreshorten = sqrt(saturate(projLenSq));
    float3 axisAlong = projLenSq > 1e-4 ? (projDir * rsqrt(projLenSq)) : camUpRef;
    float3 axisSide = PrecipSafeNorm(cross(toCam, axisAlong), WeatherViewNormalToWorld(float3(1.0, 0.0, 0.0)));

    // Anti-aliased screen-space minimum pixel thickness (keeps delicate thin rain streaks crisp without chunky lines)
    float pxWorld = PrecipPixelWorldSize(dist);
    float minPxMul = (shapeKind < 0.5) ? 0.55 : 0.75;
    float halfW = max(baseHalfW, pxWorld * minPxMul);
    float speedStretch = (shapeKind < 0.5) ? clamp(baseHalfL + relSpeed * 0.012, baseHalfL, 0.72)
                       : (shapeKind < 1.5 && arch == 6) ? clamp(baseHalfL + relSpeed * 0.008, baseHalfL, 0.28)
                       : (shapeKind > 2.5 && shapeKind < 3.5) ? clamp(baseHalfL + relSpeed * 0.007, baseHalfL, 0.24)
                       : baseHalfL;
    float halfL = lerp(halfW, max(speedStretch, halfW), foreshorten);

    static const float2 kQuadCorners[6] =
    {
        float2(-1.0, -1.0),
        float2(-1.0,  1.0),
        float2( 1.0,  1.0),
        float2(-1.0, -1.0),
        float2( 1.0,  1.0),
        float2( 1.0, -1.0)
    };
    float2 corner = kQuadCorners[vid % 6u];
    float3 vPosCamRel = posCamRel + axisSide * (corner.x * halfW) + axisAlong * (corner.y * halfL);

    if (dot(vPosCamRel, camFwd) <= 0.15)
        return o;

    // Archetype lighting (sun day/night + lightning flash + distinct palette)
    float3 sunDir = PrecipSafeNorm(ws_sunFlash.xyz, up);
    float3 sunCol = max(FogParams0.xyz, float3(0.0, 0.0, 0.0));
    if (dot(sunCol, sunCol) < 1e-6)
        sunCol = float3(1.0, 0.98, 0.95);
    float sunElev = dot(up, sunDir);
    float dayFactor = smoothstep(-0.18, 0.28, sunElev);
    float3 baseIrr = lerp(float3(0.08, 0.11, 0.18), sunCol * (0.45 + 0.55 * dayFactor), dayFactor);

    // Closest lightning light flash boost
    float3 flashAdd = float3(0.75, 0.85, 1.0) * (max(ws_sunFlash.w, 0.0) * 0.45);
    int lightCount = clamp((int)FogParams1.z, 0, 4);
    [loop]
    for (int lIdx = 0; lIdx < lightCount; lIdx++)
    {
        float4 lp = LightningLightsPosInt[lIdx];
        float lInt = max(lp.w, 0.0);
        if (lInt <= 1e-5) continue;
        float3 ld = posCamRel - lp.xyz;
        float atten = 1.0 / (1.0 + dot(ld, ld) / (450.0 * 450.0));
        flashAdd += max(LightningLightsCol[lIdx].xyz, float3(0.0, 0.0, 0.0)) * (lInt * atten * 1.4);
    }

    float3 tint = float3(0.85, 0.92, 1.0);
    float baseAlpha = 0.58;
    if (arch == 2 || arch == 3)
    {
        // Delicate watery translucent raindrops with per-drop brightness & subtle sun/moon/lightning glint
        float3 halfVec = PrecipSafeNorm(sunDir + toCam, up);
        float specDot = saturate(dot(halfVec, PrecipSafeNorm(axisSide * 0.25 + toCam, toCam)));
        float spec = pow(max(specDot, 1e-4), 5.0) * 0.58 * dayFactor;
        float dropBright = lerp(0.45, 1.15, r4);
        float glint = smoothstep(0.86, 0.99, r5) * (0.45 * dayFactor + 0.25 + max(ws_sunFlash.w, 0.0) * 0.85);
        tint = (float3(0.84, 0.92, 1.0) * (baseIrr * 1.12 + flashAdd)
            + sunCol * (spec + glint * 0.35)
            + float3(0.86, 0.93, 1.0) * (glint * 0.22)) * dropBright;
        baseAlpha = (arch == 3) ? 0.26 : 0.22;
    }
    else if (arch == 4)
    {
        tint = float3(0.90, 0.96, 1.0) * (baseIrr * 1.15 + flashAdd);
        baseAlpha = 0.78;
    }
    else if (arch == 5 || arch == 6)
    {
        tint = float3(0.94, 0.97, 1.0) * (baseIrr * 1.15 + flashAdd * 0.85);
        baseAlpha = arch == 6 ? 0.76 : 0.70;
    }
    else if (arch == 7 || arch == 8 || arch == 11)
    {
        float3 sandCol = max(ws_fogSummary.xyz, float3(0.0, 0.0, 0.0));
        if (dot(sandCol, sandCol) < 1e-4) sandCol = float3(0.72, 0.52, 0.34);
        tint = sandCol * (baseIrr + flashAdd * 0.65);
        if (arch == 11 && r3 > 0.86)
            tint += float3(0.55, 0.78, 1.35) * (0.5 + max(ws_sunFlash.w, 0.0));
        baseAlpha = arch == 7 ? 0.46 : 0.62;
    }
    else if (arch == 9)
    {
        bool isEmber = (r3 > 0.84);
        tint = isEmber
            ? float3(1.55, 0.48, 0.12) * (0.65 + 0.35 * sin(tSec * 6.0 + r0 * 12.0))
            : float3(0.18, 0.16, 0.16) * (baseIrr + 0.12);
        baseAlpha = isEmber ? 0.85 : 0.68;
    }
    else if (arch == 10)
    {
        float pulse = 0.65 + 0.35 * sin(tSec * 2.4 + r0 * 18.0);
        tint = float3(0.42, 1.12, 0.56) * pulse + baseIrr * 0.25;
        baseAlpha = 0.72;
    }

    if (isDebug)
    {
        tint = float3(0.25, 0.95, 1.0);
        baseAlpha = 0.90;
    }

    o.pos = PrecipProjectCamRel(vPosCamRel);
    o.quadUv = corner;
    o.colorFade = float4(max(tint, float3(0.0, 0.0, 0.0)), saturate(totalFade * baseAlpha));
    o.meta = float4(shapeKind, r3, halfL / max(halfW, 1e-4), isDebug ? 1.0 : 0.0);
    return o;
}

PrecipNearVsOut __vertex_shader(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    return vs_main(vid, iid);
}

float4 ps_main(PrecipNearVsOut inp) : SV_Target0
{
    int2 xy = (int2)inp.pos.xy;
    float sceneHwDepth = DepthSrc.Load(int3(xy, 0));
    if (inp.pos.z <= sceneHwDepth)
        discard;

    float shapeKind = inp.meta.x;
    float2 q = inp.quadUv;

    float shape = 0.0;
    float beadBoost = 1.0;
    if (shapeKind < 0.5)
    {
        // Fine watery translucent teardrop filament with glistening leading bottom catchlight bead
        // (streakDir3D points downward along relVel, so corner.y=+1 / alongT=1 is the leading bottom tip)
        float ax = abs(q.x);
        float alongT = saturate(q.y * 0.5 + 0.5);
        float filament = exp(-ax * ax * 14.0) * (1.0 - smoothstep(0.65, 1.0, ax));
        float motionTail = pow(max(alongT, 1e-4), 1.75) * (1.0 - smoothstep(0.90, 1.0, alongT));
        float leadBead = exp(-pow((alongT - 0.88) / 0.075, 2.0)) * 0.85;
        shape = filament * (motionTail + leadBead);
        beadBoost = 1.0 + leadBead * 0.35;
    }
    else if (shapeKind < 1.5)
    {
        // Soft crystalline/round snowflake (guard atan2(0,0) which is undefined in HLSL SM 5.0)
        float r2 = dot(q, q);
        float ang = r2 > 1e-6 ? atan2(q.y, q.x) : 0.0;
        float hexMod = 0.88 + 0.12 * cos(ang * 6.0 + inp.meta.y * 6.2831853);
        shape = exp(-r2 * 4.2) * (1.0 - smoothstep(0.55, 1.0, sqrt(r2))) * hexMod;
    }
    else if (shapeKind < 2.5)
    {
        // Crisp icy hail pellet
        float r2 = dot(q, q);
        shape = (1.0 - smoothstep(0.25, 0.95, sqrt(r2)));
    }
    else
    {
        // Soft turbulent dust/ash/spore mote
        float r2 = dot(q, q);
        shape = exp(-r2 * 3.4) * (1.0 - smoothstep(0.45, 1.0, sqrt(r2)));
    }

    float alpha = saturate(shape * inp.colorFade.a);
    if (alpha <= 1e-4)
        discard;

    float3 rgb = clamp(inp.colorFade.rgb * beadBoost, 0.0, 16.0);
    return float4(rgb * alpha, alpha);
}

float4 __pixel_shader(PrecipNearVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
