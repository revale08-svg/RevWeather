// RevaleWeather Layer 3 — Shelter-Aware Atmospheric Fog & Storm-Wall Pass
// Runs in RevRenderBus RenderStage.AfterTransparent (Order 10, after OIT billboards & shoreline water).
// Reads shared resources from WeatherCommon.hlsli (b8, b9, t66 Depth, t68 RoomMask,
// t69 RoofHeightmap, t70 MacroLUT, s10/s11). Outputs premultiplied RGBA into LBuffer.

#define REVALE_USE_WATER_SURFACE_MAP 1
#include "WeatherCommon.hlsli"

cbuffer CloudShadowCascadeCB : register(b10)
{
    float4 CSNear;
    float4 CSFar;
    float4 CSSun;
    float4 CSBasisE1;
    float4 CSBasisE2;
    float4 CSPlanetCtr;
};
Texture2DArray<float> CloudShadowCascadeTex : register(t102);

float SampleCloudShadowDual(float3 posCamRel)
{
    if (CSBasisE1.w < 0.5 || CSBasisE2.w <= 1e-4)
        return 1.0;

    float3 radial = posCamRel - CSPlanetCtr.xyz;
    float radius = sqrt(max(dot(radial, radial), 1.0));
    float sunCos = max(dot(CSSun.xyz, radial / radius), 0.14);
    float3 pHit = posCamRel + CSSun.xyz * max(0.0, (CSSun.w - radius) / sunCos);
    float2 uvMeters = float2(dot(pHit, CSBasisE1.xyz), dot(pHit, CSBasisE2.xyz));
    float2 nearPos = (uvMeters - CSNear.xy) / CSNear.z;
    float2 farPos = (uvMeters - CSFar.xy) / CSFar.z;
    float nearEdge = max(abs(nearPos.x), abs(nearPos.y));
    float farEdge = max(abs(farPos.x), abs(farPos.y));
    float farMix = smoothstep(0.72, 0.92, nearEdge);

    float nearT = 1.0;
    if (farMix < 1.0)
        nearT = CloudShadowCascadeTex.SampleLevel(WeatherClampSampler, float3(nearPos * 0.5 + 0.5, 0.0), 0.0);
    float farT = 1.0;
    if (farMix > 0.0 && farEdge < 1.0)
    {
        farT = CloudShadowCascadeTex.SampleLevel(WeatherClampSampler, float3(farPos * 0.5 + 0.5, 1.0), 0.0);
        farT = lerp(farT, 1.0, smoothstep(0.88, 1.0, farEdge));
    }
    return lerp(nearT, farT, farMix);
}

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

float ComputeAltitudeAtPoint(float3 posCamRel, float3 planetUp, float camAltRel, float refR, float3 planetCtr, bool hasSphere)
{
    if (hasSphere)
    {
        float3 d = posCamRel - planetCtr;
        return sqrt(max(dot(d, d), 1.0)) - refR;
    }
    return camAltRel + dot(posCamRel, planetUp);
}

float AnalyticHeightOpticalDepth(float segLen, float h0, float h1, float scaleHeight)
{
    if (segLen <= 1e-4)
        return 0.0;

    float invH = 1.0 / max(scaleHeight, 50.0);
    float c0 = clamp(h0, -150.0, 25000.0);
    float c1 = clamp(h1, -150.0, 25000.0);
    float a0 = c0 * invH;
    float a1 = c1 * invH;
    float k = a1 - a0;

    float avgFactor;
    if (abs(k) < 1e-3)
    {
        float amid = 0.5 * (a0 + a1);
        avgFactor = exp(-amid) * (1.0 + (k * k) * 0.04166667);
    }
    else
    {
        avgFactor = abs(exp(-a0) - exp(-a1)) / abs(k);
    }
    return max(0.0, segLen * avgFactor);
}

float EvalMacroWisp(float3 posCamRel, float3 e1, float3 e2, float3 up, float2 anchorOff, float2 windUV, float tSec, float gust, float quality)
{
    float2 worldUV = float2(anchorOff.x + dot(posCamRel, e1), anchorOff.y + dot(posCamRel, e2));
    float h = dot(posCamRel, up);
    float drift = (4.0 + gust * 7.0) * tSec;
    float2 uv1 = worldUV * 0.0052 - windUV * (drift * 0.0052) + float2(h * 0.0021, -h * 0.0013);
    float n1 = WeatherMacroLut.SampleLevel(WeatherWrapSampler, uv1, 1.0).r;

    if (quality < 0.5)
        return lerp(0.82, 1.18, n1);

    float2 uv2 = worldUV * 0.0145 - windUV * (drift * 0.0175) + float2(-h * 0.0029, h * 0.0024);
    float n2 = WeatherMacroLut.SampleLevel(WeatherWrapSampler, uv2, 1.0).g;
    float combined = n1 * 0.64 + n2 * 0.36;
    float span = quality > 1.5 ? 0.28 : 0.22;
    return lerp(1.0 - span, 1.0 + span, combined);
}

float HenyeyGreensteinMie(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(1.0 + g2 - 2.0 * g * cosTheta, 1e-3);
    return (1.0 - g2) / (12.5663706 * denom * sqrt(denom));
}

// seaForce < 0: derive the sea-clip weight from the waterline band; 0 / 1: forced sky-rule / full sea-hit rule (used by ps_main to blend sky rays).
float4 FogEval(WeatherFullscreenVsOut inp, float seaForce)
{
    int debugMode = (int)ws_windDbg.w;
    bool isDebugFog = (debugMode == 8);
    if (ws_planetCtr.w < 0.5 && !isDebugFog)
        return float4(0.0, 0.0, 0.0, 0.0);

    float baseDensity = max(ws_fogSummary.w, 0.0) * max(FogParams1.x, 0.0);
    float fogMult = saturate(FogParams0.w);
    int sphereCount = clamp((int)FogParams1.y, 0, 8);

    float refR = max(ws_roofE1.w, 1000.0);
    float atmoR = max(ws_roofE2.w, refR + 4000.0);
    float atmoThickness = max(atmoR - refR, 2000.0);
    bool hasSphere = (ws_planetCtr.w > 0.5) && (dot(ws_planetCtr.xyz, ws_planetCtr.xyz) > 100.0);

    float3 planetUp = ws_upAlt.xyz;
    float upLenSq = dot(planetUp, planetUp);
    planetUp = upLenSq > 1e-6 ? planetUp * rsqrt(upLenSq) : float3(0.0, 1.0, 0.0);
    float camAltRel = ws_upAlt.w;

    float3 sunDir = ws_sunFlash.xyz;
    float sunLenSq = dot(sunDir, sunDir);
    sunDir = sunLenSq > 1e-6 ? sunDir * rsqrt(sunLenSq) : planetUp;
    float sunElev = dot(planetUp, sunDir);

    // Pillar 3: Daytime clear-sky Rayleigh aerial perspective & marine boundary-layer horizon veil.
    // Strictly zero at night (keeps starry skies crisp), zero on airless moons/orbit/space, zero indoors or <350 m foreground,
    // zero underwater (uwFade), and yields smoothly whenever real weather fog/storms are active.
    float clearAtmoRamp = (hasSphere && (ws_roofE2.w - ws_roofE1.w) > 1000.0 && FogParams1.x > 1e-4)
        ? (1.0 - smoothstep(atmoThickness * 0.55, atmoThickness * 0.92, max(camAltRel, 0.0)))
        : 0.0;
    float clearDayGate = smoothstep(-0.04, 0.22, sunElev);
    float clearAerialWeight = clearAtmoRamp * clearDayGate * saturate(min(FogParams1.x, 1.25));

    bool hasWeatherFog = (baseDensity * fogMult > 1e-6) || (sphereCount > 0);
    if (!isDebugFog && !hasWeatherFog && clearAerialWeight <= 1e-4)
        return float4(0.0, 0.0, 0.0, 0.0);

    int2 xy = (int2)inp.pos.xy;
    float2 uv = WeatherScreenToUv((float2)xy);
    float3 rayWorld = WeatherComputeScreenRayWorld(uv);
    float rayScaleSq = dot(rayWorld, rayWorld);
    float rayScale = rayScaleSq > 1e-6 ? sqrt(rayScaleSq) : 1.0;
    float3 rayDir = rayScaleSq > 1e-6 ? (rayWorld / rayScale) : float3(0.0, 0.0, -1.0);

    float hwDepth = DepthSrc.Load(int3(xy, 0));
    // Unified 1e-8 reversed-Z sky threshold (matches VolumetricClouds): with Near=0.05 m, a distant planet
    // at 52.71 km has hwDepth = 9.49e-7 > 1e-8 and is never misclassified as sky.
    bool isSky = (hwDepth <= 1e-8);

    float horizonMax = clamp(max(ws_lods1.y, 24000.0), 4000.0, 36000.0);
    float rayEntry = 0.0;
    float rayMax = horizonMax;

    if (hasSphere)
    {
        float3 oc = -ws_planetCtr.xyz;
        float b = dot(oc, rayDir);
        float c = dot(oc, oc) - atmoR * atmoR;
        float disc = b * b - c;
        if (disc <= 0.0)
            return float4(0.0, 0.0, 0.0, 0.0);

        float sd = sqrt(disc);
        float tNear = -b - sd;
        float tFar = -b + sd;
        if (tFar <= 0.0)
            return float4(0.0, 0.0, 0.0, 0.0);

        rayEntry = max(0.0, tNear);
        rayMax = min(horizonMax, tFar);
    }

    float safeHwDepth = clamp(hwDepth, 1e-8, 1.0);
    float linearDepth = isSky ? rayMax : min(max(WeatherLinearizeDepth(safeHwDepth), 0.0), rayMax);
    float hitDist = isSky ? rayMax : min(linearDepth * rayScale, rayMax);

    // Clamp against planetary sea sphere when camera is above sea level so Waters.Sea's
    // pushed fake depth (~905 m) matches HopelessHydro's true shoreline depth with zero seam.
    if (hasSphere && WindDispParams.w > 1.0)
    {
        float tSea = IntersectPlanetSeaSphere(rayDir, ws_planetCtr.xyz, WindDispParams.w);
        float seaW = (seaForce >= 0.0) ? seaForce : PlanetSeaClipWeight(ws_planetCtr.xyz, WindDispParams.w);
        if (tSea > 0.0 && tSea < hitDist)
        {
            hitDist = exp2(lerp(log2(max(hitDist, 1e-3)), log2(max(tSea, 1e-3)), seaW));
            if (tSea < rayMax && seaW >= 1.0)
                isSky = false;
        }
    }

    // Clamp against multi-elevation manifest/inland/Hydro lakes via RevaleTidewright's WaterSurfaceMap
    // so Waters.Sea's pushed depth (<= 999 m) cannot integrate differential fog over submerged trees vs seabed.
    if (hasSphere && !isSky)
    {
        float3 hitPosLake = hitDist * rayDir;
        float localWaterR = SampleWaterSurfaceMapRadius(hitPosLake);
        if (localWaterR > max(WindDispParams.w, 1.0))
        {
            float3 hitFromCtr = hitPosLake - ws_planetCtr.xyz;
            float rLimit = localWaterR + 0.25;
            if (dot(hitFromCtr, hitFromCtr) < rLimit * rLimit)
            {
                float tLake = IntersectPlanetSeaSphere(rayDir, ws_planetCtr.xyz, localWaterR);
                if (tLake > 0.0 && tLake < hitDist)
                {
                    float entryWaterR = SampleWaterSurfaceMapRadius(tLake * rayDir);
                    if (entryWaterR > 1.0 && abs(entryWaterR - localWaterR) <= 2.0)
                    {
                        float lakeW = smoothstep(0.0, 0.40, length(ws_planetCtr.xyz) - localWaterR);
                        hitDist = exp2(lerp(log2(max(hitDist, 1e-3)), log2(max(tLake, 1e-3)), lakeW));
                    }
                }
            }
        }
    }

    // Layer 1 shelter exclusion: interior surface pixels stay crystal clear when camera is inside
    // RoomMask, while outdoor cameras keep foreground storm fog in front of distant windows.
    bool camInRoom;
    float roomExitDist = ComputeRoomRayExitDistance(rayDir, camInRoom);
    float3 hitPosCamRel = hitDist * rayDir;
    if (!isSky && camInRoom)
    {
        float hitInRoom = max(
            SampleRoomMask(hitPosCamRel, float3(0.0, 0.0, 0.0), 0.0),
            SampleRoomMask(hitPosCamRel, -rayDir, 0.15));
        if (hitInRoom > 0.5)
        {
            if (isDebugFog)
                return float4(float3(0.05, 0.35, 0.85) * 0.55, 0.55);
            return float4(0.0, 0.0, 0.0, 0.0);
        }
    }

    float rayStart = max(rayEntry, camInRoom ? roomExitDist : 0.0);
    float rayEnd = hitDist;

    if (rayEnd <= rayStart + 1e-3)
    {
        if (isDebugFog)
            return float4(float3(0.05, 0.35, 0.85) * 0.55, 0.55);
        return float4(0.0, 0.0, 0.0, 0.0);
    }

    float scaleHeight = clamp(atmoThickness * 0.22, 450.0, 1400.0);

    // Layer 2 shelter: gentle near-field attenuation under RoofHeightmap canopies/hangar roofs
    float roofCam = SampleRoofShelter(float3(0.0, 0.0, 0.0));
    float roofHit = isSky ? 0.0 : SampleRoofShelter(hitPosCamRel);
    float nearFieldFrac = 1.0 - smoothstep(10.0, 38.0, rayEnd);
    float roofAtten = 1.0 - max(roofCam, roofHit) * 0.72 * nearFieldFrac;

    // 2-segment analytic exponential height-fog integration along the unified atmospheric path.
    // Using the same density-coupled path cap & smooth distance-gated zenith thinning for BOTH sky and
    // distant geometry eliminates the 3.5 km vs 24 km opacity cliff at distant planet limbs and horizons
    // while keeping light mist / starry night horizons naturally translucent.
    float effGlobalDens = isDebugFog ? max(baseDensity * fogMult, 0.008) : (baseDensity * fogMult);
    float globalPathCap = lerp(8000.0, 24000.0, smoothstep(0.0002, 0.0012, effGlobalDens));
    float aerialPathCap = max(globalPathCap, 22000.0);
    float globalRayEnd = min(rayEnd, rayStart + (hasWeatherFog || isDebugFog ? globalPathCap : aerialPathCap));
    float hStart = ComputeAltitudeAtPoint(rayStart * rayDir, planetUp, camAltRel, refR, ws_planetCtr.xyz, hasSphere);
    float heightIntegral = 0.0;
    if (globalRayEnd > rayStart + 1e-3)
    {
        float rayMid = 0.5 * (rayStart + globalRayEnd);
        float hMid = ComputeAltitudeAtPoint(rayMid * rayDir, planetUp, camAltRel, refR, ws_planetCtr.xyz, hasSphere);
        float hEnd = ComputeAltitudeAtPoint(globalRayEnd * rayDir, planetUp, camAltRel, refR, ws_planetCtr.xyz, hasSphere);

        heightIntegral =
            AnalyticHeightOpticalDepth(rayMid - rayStart, hStart, hMid, scaleHeight) +
            AnalyticHeightOpticalDepth(globalRayEnd - rayMid, hMid, hEnd, scaleHeight);
    }
    float farZenithBlend = smoothstep(2500.0, 6000.0, rayEnd - rayStart);
    // Density-adaptive upward sky thinning: keeps horizon rays (dot <= 0.04) and heavy fog/blizzards/sandstorms
    // (>= 0.006) fully opaque with zero distant-planet limb seam, while letting light rain/thunderstorm mist (<= 0.0022)
    // reveal volumetric clouds, broken sky gaps & sun glow overhead instead of painting a flat grey ceiling curtain.
    float heavyFogW = smoothstep(0.0022, 0.0060, effGlobalDens);
    float zenithFloor = lerp(0.12, 0.55, heavyFogW);
    float elevCurve = smoothstep(0.04, lerp(0.34, 0.85, heavyFogW), dot(rayDir, planetUp));
    float skyZenithAtten = lerp(1.0, lerp(1.0, zenithFloor, elevCurve), farZenithBlend);

    // Cap wisp sample point distance to 600 m and smoothly fade out macro wisp beyond 180..750 m
    // so distant sky rays NEVER tile WeatherMacroLUT into concentric rings.
    float wisp = 1.0;
    if (hasWeatherFog || isDebugFog)
    {
        float2 windUV = float2(dot(ws_windDbg.xyz, ws_e1Roof.xyz), dot(ws_windDbg.xyz, ws_e2Rooms.xyz));
        float quality = PrecipParams0.y;
        float wispDistCap = min(rayEnd, 600.0);
        float wispStart = min(rayStart, wispDistCap);
        if (quality < 0.5)
        {
            float wispMid = 0.5 * (wispStart + wispDistCap);
            wisp = EvalMacroWisp(wispMid * rayDir, ws_e1Roof.xyz, ws_e2Rooms.xyz, planetUp, ws_offsets.xy, windUV, ws_solid.w, ws_lods1.w, quality);
        }
        else
        {
            float tA = lerp(wispStart, wispDistCap, 0.30);
            float tB = lerp(wispStart, wispDistCap, 0.72);
            float wA = EvalMacroWisp(tA * rayDir, ws_e1Roof.xyz, ws_e2Rooms.xyz, planetUp, ws_offsets.xy, windUV, ws_solid.w, ws_lods1.w, quality);
            float wB = EvalMacroWisp(tB * rayDir, ws_e1Roof.xyz, ws_e2Rooms.xyz, planetUp, ws_offsets.xy, windUV, ws_solid.w, ws_lods1.w, quality);
            wisp = wA * 0.62 + wB * 0.38;
        }
        float wispDistFade = 1.0 - smoothstep(180.0, 750.0, rayEnd);
        wisp = lerp(1.0, wisp, wispDistFade);
    }

    // Cloud-preserving rain/precip global optical depth: Rain(2), Thunderstorm(3), Hail(4), Snow(5)
    // compress long-path global tau smoothly via C-infinity hyperbolic soft-cap identically for BOTH sky
    // and distant geometry (zero horizon/limb seam) so distant cumulus clouds & lighting stay clearly visible,
    // while Fog(1), Blizzard(6), Dust(7), Sandstorm(8), VolcanicAsh(9), debug mode, and heavy densities (>= 0.006)
    // stay bit-exact opaque. Approaching StormSpheres (stormTau) add cleanly after effBaseTau.
    int fogArch = (int)round(FogParams1.w);
    bool isPrecipArch = (fogArch == 2 || fogArch == 3 || fogArch == 4 || fogArch == 5);
    float precipHeavyW = smoothstep(0.0028, 0.0060, effGlobalDens);
    float precipSoftW = (!isDebugFog && isPrecipArch) ? (1.0 - precipHeavyW) : 0.0;
    float precipTauCap = lerp(0.58, 0.85, smoothstep(0.0008, 0.0026, effGlobalDens));
    float rawGlobalTau = effGlobalDens * heightIntegral * wisp * roofAtten;
    float softGlobalTau = (rawGlobalTau * precipTauCap) / max(rawGlobalTau + precipTauCap, 1e-5);
    float effBaseTau = lerp(rawGlobalTau, softGlobalTau, precipSoftW) * skyZenithAtten;

    // Localized approaching storm-wall silhouettes (up to 8 StormSpheres in b9)
    float stormTau = 0.0;
    float3 stormTintAccum = float3(0.0, 0.0, 0.0);
    float stormTStart = 1e9;
    float stormTEnd = 0.0;
    [loop]
    for (int sIdx = 0; sIdx < sphereCount; sIdx++)
    {
        float4 pr = StormSpheresPosRad[sIdx];
        float4 td = StormSpheresTintDens[sIdx];
        float spRad = pr.w;
        float spDens = td.w;
        if (spRad <= 1.0 || spDens <= 1e-6)
            continue;

        float3 sOc = -pr.xyz;
        float sb = dot(sOc, rayDir);
        float sc = dot(sOc, sOc) - spRad * spRad;
        float sDisc = sb * sb - sc;
        if (sDisc <= 0.0)
            continue;

        float ssd = sqrt(sDisc);
        float t0 = max(rayStart, -sb - ssd);
        float t1 = min(rayEnd, -sb + ssd);
        if (t1 <= t0)
            continue;

        float u0 = t0 + sb;
        float u1 = t1 + sb;
        float invRad = 1.0 / spRad;
        float v0 = u0 * invRad;
        float v1 = u1 * invRad;
        float dNorm = sDisc * (invRad * invRad);
        float chordIntegral = max(0.0, (u1 - u0) * (dNorm - (v1 * v1 + v1 * v0 + v0 * v0) * 0.33333333));

        float3 sMidPos = (0.5 * (t0 + t1)) * rayDir;
        float sMidAlt = ComputeAltitudeAtPoint(sMidPos, planetUp, camAltRel, refR, ws_planetCtr.xyz, hasSphere);
        float sHeightAtten = exp(-clamp(sMidAlt, -100.0, 25000.0) / (scaleHeight * 1.35));

        float rimSoft = pow(saturate(dNorm), 1.85);
        float chordEdgeFade = smoothstep(0.0, 0.30, (t1 - t0) * invRad);
        float camProximityFade = smoothstep(0.0, 0.15 * spRad, t1);

        float excessDens = max(0.0, spDens - effGlobalDens * 0.85) * 0.28;
        float segTau = excessDens * chordIntegral * rimSoft * chordEdgeFade * camProximityFade * sHeightAtten * wisp;
        stormTau += segTau;
        stormTintAccum += max(td.xyz, float3(0.0, 0.0, 0.0)) * segTau;
        if (segTau > 1e-5)
        {
            stormTStart = min(stormTStart, t0);
            stormTEnd = max(stormTEnd, t1);
        }
    }

    float totalTau = effBaseTau + stormTau;
    float alpha = saturate(1.0 - exp(-totalTau));

    // Pillar 3: Clear-sky daytime Rayleigh mountain aerial perspective & seamless marine horizon veil.
    // Exact 0 on foreground < 350 m, exact 0 at night, exact 0 in orbit/vacuum, and yields cleanly under real weather fog.
    float clearAlpha = 0.0;
    float clearMarineShare = 0.0;
    if (!isDebugFog && clearAerialWeight > 1e-4)
    {
        float segSpan = max(rayEnd - rayStart, 0.0);
        float distGate = smoothstep(350.0, 1600.0, segSpan);
        float clearYield = exp(-(rawGlobalTau + stormTau) * 1.4);
        float effClearW = clearAerialWeight * clearYield * roofAtten;
        float rayElev = dot(rayDir, planetUp);
        // Layered Rayleigh aerial perspective on distant mountains & sea (> 350 m; skipped on upper sky & beyond-atmosphere
        // distant planets so elevated planet limbs have zero seam against adjacent sky).
        bool beyondAtmo = isSky || (hasSphere && hitDist >= rayMax - 1.0);
        float geomRayleighGate = beyondAtmo ? exp(-max(rayElev, 0.0) * 14.0) : 1.0;
        float rayleighTau = min(0.000038 * heightIntegral, 0.62) * distGate * geomRayleighGate * effClearW;
        // Marine boundary-layer horizon veil concentrated right along the grazing ocean-to-sky limb (dissolves knife-edge horizon seam).
        float lowAltWeight = exp(-clamp(max(camAltRel, 0.0), 0.0, 4000.0) / 750.0);
        float horizBand = exp(-abs(rayElev) * 18.0) * smoothstep(2200.0, 9000.0, segSpan) * lowAltWeight;
        float marineTau = horizBand * 0.44 * effClearW;
        float clearTau = rayleighTau + marineTau;
        clearAlpha = saturate(1.0 - exp(-clearTau));
        clearMarineShare = marineTau / max(clearTau, 1e-5);
    }

    if (isDebugFog)
    {
        float3 dbg = lerp(float3(0.05, 0.45, 0.38), float3(1.0, 0.68, 0.08), saturate(alpha * 1.3));
        dbg = lerp(dbg, float3(1.0, 0.96, 0.88), saturate((alpha - 0.65) * 2.8));
        float dbgAlpha = clamp(alpha * 0.80, 0.08, 0.80);
        return float4(dbg * dbgAlpha, dbgAlpha);
    }

    if (alpha <= 1e-5 && clearAlpha <= 1e-5)
        return float4(0.0, 0.0, 0.0, 0.0);

    float3 globalTint = max(ws_fogSummary.xyz, float3(0.0, 0.0, 0.0));
    float3 effectiveTint = (globalTint * effBaseTau + stormTintAccum) / max(totalTau, 1e-5);
    if (dot(effectiveTint, effectiveTint) < 0.01)
    {
        effectiveTint = float3(0.58, 0.66, 0.76);
    }
    else
    {
        float tintLuma = dot(effectiveTint, float3(0.2126, 0.7152, 0.0722));
        float darkLift = 1.0 - smoothstep(0.08, 0.28, tintLuma);
        effectiveTint = lerp(effectiveTint, max(effectiveTint, float3(0.32, 0.36, 0.42)), darkLift * 0.65);
    }

    // Solar Mie forward scattering + day/night darkening
    float3 sunCol = FogParams0.xyz;
    if (dot(sunCol, sunCol) < 1e-6)
        sunCol = float3(1.0, 0.98, 0.95);
    sunCol = max(sunCol, float3(0.0, 0.0, 0.0));

    float dayFactor = smoothstep(-0.18, 0.28, sunElev);
    float twilightNorm = (sunElev - 0.02) / 0.14;
    float twilight = exp(-twilightNorm * twilightNorm);
    float3 nightFloor = float3(0.032, 0.042, 0.072);
    float3 dayIrradiance = sunCol * (0.20 + 0.72 * dayFactor);
    float3 baseLight = lerp(nightFloor, dayIrradiance, dayFactor)
        + sunCol * float3(1.0, 0.62, 0.35) * (twilight * 0.22);

    float cloudGodrayMod = 1.0;
    if (alpha > 1e-5 && CSBasisE1.w > 0.5 && dayFactor > 0.05)
    {
        // Probe cloud shadows strictly over the optically contributing fog column (~92% of in-scatter,
        // including localized StormSpheres) so ridges behind opaque fog or storm walls never pick up a step.
        float startDensEff = effGlobalDens * exp(-clamp(hStart, -150.0, 25000.0) / max(scaleHeight, 50.0)) * roofAtten;
        float visibleFogSpan = (startDensEff > 1e-5) ? clamp(2.5 / startDensEff, 400.0, 24000.0) : 24000.0;
        float shaftEnd = min(rayEnd, min(rayStart + visibleFogSpan, 24000.0));
        if (stormTau > 1.5 && stormTEnd > stormTStart)
        {
            float stormVisibleEnd = lerp(stormTStart, stormTEnd, saturate(2.5 / max(stormTau, 1e-4)));
            float stormCapW = smoothstep(1.5, 2.5, stormTau);
            shaftEnd = lerp(shaftEnd, min(shaftEnd, stormVisibleEnd), stormCapW);
        }
        if (shaftEnd > rayStart + 1.0)
        {
            float3 pA = lerp(rayStart, shaftEnd, 0.35) * rayDir;
            float3 pB = lerp(rayStart, shaftEnd, 0.72) * rayDir;
            float cloudSunTrans = saturate(0.5 * (SampleCloudShadowDual(pA) + SampleCloudShadowDual(pB)));
            cloudGodrayMod = lerp(0.45, 1.0, cloudSunTrans);
        }
    }

    float cosTheta = dot(rayDir, sunDir);
    float miePhase = clamp(HenyeyGreensteinMie(cosTheta, 0.62), 0.0, 1.8) * dayFactor * 0.65 * cloudGodrayMod;

    // Additive storm-flash scatter illumination from up to 4 active lightning lights in b9,
    // attenuated by fog transmittance (global + localized storm wall) from camera to tClosest so
    // bolts hidden behind opaque fog cannot highlight far-side terrain ridges.
    float3 lightningScatter = (alpha > 1e-5) ? (float3(0.75, 0.85, 1.0) * (max(ws_sunFlash.w, 0.0) * 0.14)) : float3(0.0, 0.0, 0.0);
    int lightCount = (alpha > 1e-5) ? clamp((int)FogParams1.z, 0, 4) : 0;
    [loop]
    for (int lIdx = 0; lIdx < lightCount; lIdx++)
    {
        float4 lPosInt = LightningLightsPosInt[lIdx];
        float lInt = max(lPosInt.w, 0.0);
        if (lInt <= 1e-5)
            continue;

        float tClosest = clamp(dot(lPosInt.xyz, rayDir), rayStart, rayEnd);
        float3 diff = tClosest * rayDir - lPosInt.xyz;
        float distSq = dot(diff, diff);
        float atten = 1.0 / (1.0 + distSq / (650.0 * 650.0));
        float hBolt = ComputeAltitudeAtPoint(tClosest * rayDir, planetUp, camAltRel, refR, ws_planetCtr.xyz, hasSphere);
        float tauToBolt = effGlobalDens * AnalyticHeightOpticalDepth(max(0.0, tClosest - rayStart), hStart, hBolt, scaleHeight) * wisp * roofAtten;
        if (stormTau > 1e-5 && stormTEnd > stormTStart)
        {
            float stormFrac = saturate((tClosest - stormTStart) / max(stormTEnd - stormTStart, 1.0));
            tauToBolt += stormTau * stormFrac;
        }
        float boltFogTrans = exp(-tauToBolt * 0.85);
        float3 lCol = max(LightningLightsCol[lIdx].xyz, float3(0.0, 0.0, 0.0));
        lightningScatter += lCol * (lInt * atten * boltFogTrans * 1.45);
    }

    float3 fogRgb = (alpha > 1e-5)
        ? clamp(effectiveTint * (baseLight + sunCol * miePhase)
            + lightningScatter * lerp(float3(0.45, 0.45, 0.45), max(effectiveTint, float3(0.35, 0.35, 0.35)), 0.55), 0.0, 32.0)
        : float3(0.0, 0.0, 0.0);

    float4 premult = float4(fogRgb * alpha, alpha);
    if (clearAlpha > 1e-5)
    {
        float3 rayleighCol = lerp(float3(0.44, 0.68, 0.98), float3(0.90, 0.68, 0.54), twilight * 0.65);
        float3 marineCol = lerp(float3(0.66, 0.82, 0.96), float3(0.98, 0.74, 0.52), twilight * 0.78);
        float3 clearTint = lerp(rayleighCol, marineCol, clearMarineShare);
        float3 clearRgb = clamp(clearTint * (baseLight * 1.15 + sunCol * (miePhase * 0.45)), 0.0, 16.0);
        // Porter-Duff composite: weather fog sits in front of background clear-sky aerial perspective.
        float remTrans = 1.0 - premult.a;
        premult.rgb += clearRgb * (clearAlpha * remTrans);
        premult.a = saturate(premult.a + clearAlpha * remTrans);
    }

    // Final premultiplied fade by immersion: dense long rays reach exactly 0 right before the 0.995 CPU skip.
    float uwFade = 1.0 - saturate(CockpitUpPad.w);
    return premult * uwFade;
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
        blended += FogEval(inp, force) * wgt;
    }
    return blended;
}

float4 __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
