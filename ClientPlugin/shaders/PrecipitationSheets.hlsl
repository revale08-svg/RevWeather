// RevaleWeather Layer 4b — Continuous Volumetric Parallax Precipitation Curtains
// Runs in RevRenderBus RenderStage.AfterTransparent (Order 20, sub-pass 1).
// Single fullscreen pass evaluating 2 world-anchored constant-distance vertical parallax curtains
// with a smooth continuous volumetric distance ramp (zero horizon kink or water projection),
// PlanetSeaRadius clamping, RoomMask ray-exit exclusion (t68), and RoofHeightmap attenuation (t69).

#define REVALE_USE_WATER_SURFACE_MAP 1
#include "WeatherCommon.hlsli"

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

float3 SheetsSafeNorm(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-6 ? v * rsqrt(lenSq) : fallback;
}

// seaForce < 0: derive the sea-clip weight from the waterline band; 0 / 1: forced sky-rule / full sea-hit rule (used by ps_main to blend sky rays).
float4 SheetsEval(WeatherFullscreenVsOut inp, float seaForce)
{
    int debugMode = (int)ws_windDbg.w;
    bool isDebug = (debugMode == 9);
    int arch = (int)FogParams1.w;
    if (isDebug && (arch == 0 || arch == 1 || arch == 12))
        arch = 2;

    if (arch == 0 || arch == 1 || arch == 12)
        return float4(0.0, 0.0, 0.0, 0.0);

    float effIntensity = saturate(ws_camAnchor.w * max(PrecipParams0.x, 0.0));
    if (isDebug)
        effIntensity = max(effIntensity, 0.85);
    if (effIntensity <= 1e-4)
        return float4(0.0, 0.0, 0.0, 0.0);

    int2 xy = (int2)inp.pos.xy;
    float2 uv = WeatherScreenToUv((float2)xy);
    float3 rayWorld = WeatherComputeScreenRayWorld(uv);
    float rayScaleSq = dot(rayWorld, rayWorld);
    float rayScale = rayScaleSq > 1e-6 ? sqrt(rayScaleSq) : 1.0;
    float3 rayDir = rayScaleSq > 1e-6 ? (rayWorld / rayScale) : float3(0.0, 0.0, -1.0);

    float hwDepth = DepthSrc.Load(int3(xy, 0));
    bool isSky = (hwDepth <= 1e-8);
    float safeHwDepth = clamp(hwDepth, 1e-8, 1.0);
    float linearDepth = isSky ? 1e6 : max(WeatherLinearizeDepth(safeHwDepth), 0.0);
    float sceneDist = isSky ? 1e6 : (linearDepth * rayScale);

    // Respect PlanetSeaRadius (WindDispParams.w) when above sea level so Waters.Sea fake
    // ~905m depth never pops distant rain curtains onto nearby shoreline water.
    bool hasSphere = (ws_planetCtr.w > 0.5) && (dot(ws_planetCtr.xyz, ws_planetCtr.xyz) > 100.0);
    float effectiveDist = sceneDist;
    bool effectiveIsSky = isSky;
    if (hasSphere && WindDispParams.w > 1.0)
    {
        float tSea = IntersectPlanetSeaSphere(rayDir, ws_planetCtr.xyz, WindDispParams.w);
        float seaW = (seaForce >= 0.0) ? seaForce : PlanetSeaClipWeight(ws_planetCtr.xyz, WindDispParams.w);
        if (tSea > 0.0 && (effectiveIsSky || tSea < effectiveDist))
        {
            effectiveDist = exp2(lerp(log2(max(min(effectiveDist, 1e6), 1e-3)), log2(max(tSea, 1e-3)), seaW));
            if (seaW >= 1.0)
                effectiveIsSky = false;
        }
    }

    // Clamp against multi-elevation manifest/inland/Hydro lakes via WaterSurfaceMap so Waters.Sea pushed
    // depth cannot project submerged tree silhouettes through rain curtains.
    if (hasSphere && !effectiveIsSky)
    {
        float3 hitPosLake = effectiveDist * rayDir;
        float localWaterR = SampleWaterSurfaceMapRadius(hitPosLake);
        if (localWaterR > max(WindDispParams.w, 1.0))
        {
            float3 hitFromCtr = hitPosLake - ws_planetCtr.xyz;
            float rLimit = localWaterR + 0.25;
            if (dot(hitFromCtr, hitFromCtr) < rLimit * rLimit)
            {
                float tLake = IntersectPlanetSeaSphere(rayDir, ws_planetCtr.xyz, localWaterR);
                if (tLake > 0.0 && tLake < effectiveDist)
                {
                    float entryWaterR = SampleWaterSurfaceMapRadius(tLake * rayDir);
                    if (entryWaterR > 1.0 && abs(entryWaterR - localWaterR) <= 2.0)
                    {
                        float lakeW = smoothstep(0.0, 0.40, length(ws_planetCtr.xyz) - localWaterR);
                        effectiveDist = exp2(lerp(log2(max(min(effectiveDist, 1e6), 1e-3)), log2(max(tLake, 1e-3)), lakeW));
                    }
                }
            }
        }
    }

    // RoomMask shelter exclusion: interior pixels stay clear, doorway/window views exclude curtains inside room
    bool camInRoom;
    float roomExitDist = ComputeRoomRayExitDistance(rayDir, camInRoom);
    if (!effectiveIsSky && camInRoom)
    {
        float3 hitPos = effectiveDist * rayDir;
        float hitInRoom = max(
            SampleRoomMask(hitPos, float3(0.0, 0.0, 0.0), 0.0),
            SampleRoomMask(hitPos, -rayDir, 0.15));
        if (hitInRoom > 0.5 || effectiveDist <= roomExitDist)
        {
            if (isDebug)
                return float4(float3(0.05, 0.25, 0.75) * 0.35, 0.35);
            return float4(0.0, 0.0, 0.0, 0.0);
        }
    }

    // Smooth continuous volumetric distance ramp (zero rigid ring cutoff on terrain or water)
    float volDistFade = effectiveIsSky
        ? 1.0
        : saturate(1.0 - exp(-max(0.0, effectiveDist - 14.0) / 85.0));
    if (camInRoom && !effectiveIsSky)
        volDistFade *= smoothstep(roomExitDist, roomExitDist + 8.0, effectiveDist);
    if (volDistFade <= 1e-4)
        return float4(0.0, 0.0, 0.0, 0.0);

    float3 up = SheetsSafeNorm(ws_upAlt.xyz, float3(0.0, 1.0, 0.0));
    float3 e1 = SheetsSafeNorm(ws_e1Roof.xyz, float3(1.0, 0.0, 0.0));
    float3 e2 = SheetsSafeNorm(ws_e2Rooms.xyz, float3(0.0, 0.0, 1.0));

    float horizX = dot(rayDir, e1);
    float horizY = dot(rayDir, e2);
    float horizLenSq = horizX * horizX + horizY * horizY;
    float horizLen = sqrt(max(horizLenSq, 1e-6));
    // Broadened zenith/nadir fade keeps subtle rain veil smoothly visible when looking down (zero circular tunnel/hole)
    float zenithFade = lerp(0.28, 1.0, smoothstep(0.05, 0.85, horizLen));

    // Dual-axis cylindrical biplanar weights (smooth C-infinity partition: dirHoriz^2 sums to 1.0,
    // zero atan2 branch cut, zero O(tSec) azimuthal Moire distortion)
    float2 dirHoriz = horizLen > 1e-4 ? float2(horizX / horizLen, horizY / horizLen) : float2(1.0, 0.0);
    float2 axisWeight = dirHoriz * dirHoriz;

    // Project 3D wind onto (ws_e1Roof, ws_e2Rooms) tangent plane for instantaneous height slant ONLY
    float2 windUV = float2(dot(ws_windDbg.xyz, e1), dot(ws_windDbg.xyz, e2));
    float gustScale = 0.55 + saturate(ws_lods1.w) * 0.90;

    // Archetype curtain behavior (sheetWindMul uses integer multipliers so 2880m WindDisp wrap is exact)
    float fallSpeed = 12.0;
    float slantScale = 0.025;
    float sheetWindMul = 4.0;
    float sheetStrength = 0.10;
    float3 tint = float3(0.78, 0.85, 0.94);
    float softBlend = 0.25; // 0 = sharp streaks, 1 = soft billowy sheets

    if (arch == 2 || arch == 3)
    {
        fallSpeed = 14.0;
        slantScale = 0.022;
        sheetWindMul = 4.0;
        sheetStrength = arch == 3 ? 0.085 : 0.06;
        tint = float3(0.76, 0.84, 0.94);
        softBlend = 0.85;
    }
    else if (arch == 4)
    {
        fallSpeed = 19.0;
        slantScale = 0.016;
        sheetWindMul = 3.0;
        sheetStrength = 0.07;
        tint = float3(0.86, 0.91, 0.96);
        softBlend = 0.85;
    }
    else if (arch == 5 || arch == 6)
    {
        fallSpeed = arch == 6 ? 5.2 : 2.2;
        slantScale = arch == 6 ? 0.045 : 0.018;
        sheetWindMul = arch == 6 ? 6.0 : 2.0;
        sheetStrength = arch == 6 ? 0.24 : 0.14;
        tint = float3(0.90, 0.94, 0.98);
        softBlend = 0.65;
    }
    else if (arch == 7 || arch == 8 || arch == 11)
    {
        fallSpeed = 2.0;
        slantScale = 0.055;
        sheetWindMul = arch == 7 ? 5.0 : 8.0;
        sheetStrength = arch == 7 ? 0.20 : 0.28;
        tint = max(ws_fogSummary.xyz, float3(0.0, 0.0, 0.0));
        if (dot(tint, tint) < 1e-4) tint = float3(0.70, 0.50, 0.34);
        softBlend = 0.82;
    }
    else if (arch == 9)
    {
        fallSpeed = 2.4;
        slantScale = 0.024;
        sheetWindMul = 3.0;
        sheetStrength = 0.18;
        tint = float3(0.28, 0.25, 0.24);
        softBlend = 0.72;
    }
    else if (arch == 10)
    {
        fallSpeed = 0.8;
        slantScale = 0.015;
        sheetWindMul = 1.0;
        sheetStrength = 0.12;
        tint = float3(0.45, 0.95, 0.55);
        softBlend = 0.75;
    }

    float2 slantVec = windUV * (gustScale * slantScale);
    float2 camAnchorHoriz = float2(dot(ws_camAnchor.xyz, e1), dot(ws_camAnchor.xyz, e2));
    float2 windDispHoriz = WindDispParams.xy * sheetWindMul;

    // Lighting (day/night sun + lightning scatter)
    float3 sunDir = SheetsSafeNorm(ws_sunFlash.xyz, up);
    float3 sunCol = max(FogParams0.xyz, float3(0.0, 0.0, 0.0));
    if (dot(sunCol, sunCol) < 1e-6)
        sunCol = float3(1.0, 0.98, 0.95);
    float sunElev = dot(up, sunDir);
    float dayFactor = smoothstep(-0.18, 0.28, sunElev);
    float3 lightCol = lerp(float3(0.06, 0.08, 0.14), sunCol * (0.35 + 0.65 * dayFactor), dayFactor);
    lightCol += float3(0.75, 0.86, 1.0) * (max(ws_sunFlash.w, 0.0) * 0.40);

    float3 litTint = tint * lightCol;
    if (arch == 10)
        litTint += float3(0.18, 0.45, 0.22);
    if (isDebug)
        litTint = float3(0.15, 0.82, 0.96);

    float roofCam = SampleRoofShelter(float3(0.0, 0.0, 0.0));
    float tSec = ws_solid.w;

    // 2 world-anchored constant-distance vertical parallax curtains completely decoupled from
    // effectiveDist so curtains stay 100% vertical across both sky and flat ocean water
    // (zero horizon kink, zero perspective projection streaks onto water).
    static const float kDists[2]   = { 42.0, 118.0 };
    static const float kWeights[2] = { 0.58, 0.42 };
    static const float kUvScale[2] = { 0.042, 0.026 };
    static const float kTilesV[2]  = { 0.068, 0.032 };
    static const float kMips[2]    = { 1.25, 1.85 };

    float3 accumRgb = float3(0.0, 0.0, 0.0);
    float accumAlpha = 0.0;

    [unroll]
    for (int s = 0; s < 2; s++)
    {
        float sampleDist = camInRoom ? max(kDists[s], roomExitDist + 2.0) : kDists[s];
        float3 hitCamRel = rayDir * sampleDist;

        float roofHit = sampleDist < 85.0 ? SampleRoofShelter(hitCamRel) : 0.0;
        float roofCamAtten = 1.0 - roofCam * (s == 0 ? 0.72 : 0.40);
        float roofAtten = roofCamAtten * (1.0 - roofHit * 0.88);
        if (roofAtten <= 1e-3)
            continue;

        float hRel = dot(hitCamRel, up);
        float hWorld = ws_upAlt.w + hRel;
        float2 hitTan = float2(dot(hitCamRel, e1), dot(hitCamRel, e2)) + camAnchorHoriz - windDispHoriz;

        // World-tangent biplanar projection advected by CPU-integrated WindDispParams.xy;
        // use camera-relative hRel for slant so high mountain altitudes have zero gust lever arm.
        float u1 = hitTan.y * kUvScale[s] - hRel * slantVec.y + float(s) * 0.37;
        float u2 = hitTan.x * kUvScale[s] - hRel * slantVec.x + float(s) * 0.61;
        float v = (hWorld + fallSpeed * tSec) * kTilesV[s] + float(s) * 0.23;

        float4 lutA1 = WeatherMacroLut.SampleLevel(WeatherWrapSampler, float2(u1, v), kMips[s]);
        float4 lutA2 = WeatherMacroLut.SampleLevel(WeatherWrapSampler, float2(u2, v), kMips[s]);
        float4 lutA = lutA1 * axisWeight.x + lutA2 * axisWeight.y;

        float4 lutB1 = WeatherMacroLut.SampleLevel(WeatherWrapSampler, float2(u1 * 0.5 + 0.19, v * 0.35 - tSec * 0.04), kMips[s] + 0.5);
        float4 lutB2 = WeatherMacroLut.SampleLevel(WeatherWrapSampler, float2(u2 * 0.5 + 0.31, v * 0.35 - tSec * 0.04), kMips[s] + 0.5);
        float4 lutB = lutB1 * axisWeight.x + lutB2 * axisWeight.y;

        float streakSample = saturate(lutA.a * 0.75 + lutB.r * 0.35);
        float softSample = saturate(lutA.g * 0.62 + lutB.b * 0.38);
        float curtain = lerp(streakSample, softSample, softBlend);
        float pattern = smoothstep(0.22, 0.82, curtain) * lerp(0.55, 1.15, lutB.g);

        float shellAlpha = saturate(pattern * kWeights[s] * sheetStrength * effIntensity * zenithFade * volDistFade * roofAtten);
        float3 shellCol = litTint * (0.90 + 0.15 * float(s == 0));

        accumRgb += (1.0 - accumAlpha) * (shellCol * shellAlpha);
        accumAlpha += (1.0 - accumAlpha) * shellAlpha;
    }

    accumAlpha = saturate(accumAlpha);
    if (accumAlpha <= 1e-4)
        return float4(0.0, 0.0, 0.0, 0.0);

    return float4(clamp(accumRgb, 0.0, 16.0), accumAlpha);
}

float4 ps_main(WeatherFullscreenVsOut inp) : SV_Target0
{
    int2 xy = (int2)inp.pos.xy;
    float3 rayWorld = WeatherComputeScreenRayWorld(WeatherScreenToUv((float2)xy));
    float rayScaleSq = dot(rayWorld, rayWorld);
    float3 rayDir = rayScaleSq > 1e-6 ? (rayWorld * rsqrt(rayScaleSq)) : float3(0.0, 0.0, -1.0);
    float seaBlend = SkySeaBlendWeight(rayDir, DepthSrc.Load(int3(xy, 0)) <= 1e-8);
    // One inlined body, evaluated once (exact) or twice (sky rule + sea-hit rule) and blended by seaBlend.
    float4 blended = float4(0.0, 0.0, 0.0, 0.0);
    int evalCount = (seaBlend < 0.0) ? 1 : 2;
    [loop]
    for (int i = 0; i < evalCount; i++)
    {
        float force = (seaBlend < 0.0) ? -1.0 : (float)i;
        float wgt = (seaBlend < 0.0) ? 1.0 : ((i == 0) ? (1.0 - seaBlend) : seaBlend);
        blended += SheetsEval(inp, force) * wgt;
    }
    return blended;
}

float4 __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
