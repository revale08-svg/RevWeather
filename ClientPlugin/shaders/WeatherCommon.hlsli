// RevaleWeather Shared HLSL Header (CB layouts, shelter evaluation, spherical coords, depth helpers)
// Reserved slots:
//   b8: WeatherSharedCB
//   b9: WeatherDynamicCB
//   b10: CloudPassCB (declared in CloudCommon.hlsli)
//   t66: Depth, t68: RoomMask, t69: RoofHeightmap, t70: MacroLUT, t71: RippleLUT, t73: CoverLUT
//   t74: CloudShapeTex (128^3 3D), t75: CloudDetailTex (32^3 3D), t76: CloudHistoryTex (half-res), t102: CloudShadowCascadeTex (128^2x2 shared)
//   s10: LinearWrap, s11: LinearClamp

#ifndef REVALE_WEATHER_COMMON_HLSLI
#define REVALE_WEATHER_COMMON_HLSLI

#ifndef SHADER_WARP_TEST
#include <Frame.hlsli>
#include <VertexTransformations.hlsli>
#else
cbuffer WarpFrame : register(b0)
{
    float2 WarpRes;
    float2 WarpInvRes;
    float WarpNearPlane;
    float WarpFovTanX;
    float WarpFovTanY;
    float WarpPad0;
};

float2 pack_normals2(float3 n)
{
    float p = sqrt(max(n.z * 8.0 + 8.0, 1e-5));
    return float2(n.xy / p + 0.5);
}

float3 unpack_normals2(float2 enc)
{
    float2 fenc = enc * 4.0 - 2.0;
    float f = dot(fenc, fenc);
    float g = sqrt(max(0.0, 1.0 - f * 0.25));
    return float3(fenc * g, 1.0 - f * 0.5);
}
#endif

cbuffer WeatherSharedCB : register(b8)
{
    float4 ws_rain;       // x=Wetness, y=PuddleLevel, z=RippleIntensity, w=WallStreakIntensity
    float4 ws_solid;      // x=SnowLevel, y=DustLevel, z=AshLevel, w=TimeSeconds
    float4 ws_upAlt;      // xyz=PlanetUp, w=CamAltRel
    float4 ws_e1Roof;     // xyz=PlanetE1, w=RoofSpanInv (1 / 160m)
    float4 ws_e2Rooms;    // xyz=PlanetE2, w=RoomGridCount
    float4 ws_windDbg;    // xyz=WindDir, w=DebugMode
    float4 ws_offsets;    // x=AnchorOffU, y=AnchorOffV, z=RoofCamOffU, w=RoofCamOffV
    float4 ws_lods0;      // x=DetailFadeStart, y=DetailFadeEnd, z=ShelterFadeStart, w=ShelterFadeEnd
    float4 ws_lods1;      // x=FarFadeStart, y=MaxDistance, z=RoofValid, w=WindGust
    float4 ws_roofUpAlt;  // xyz=LatchedRoofUp, w=RoofCamAltRel
    float4 ws_roofE1;     // xyz=LatchedRoofE1, w=PlanetRefRadius
    float4 ws_roofE2;     // xyz=LatchedRoofE2, w=PlanetAtmoRadius
    float4 ws_planetCtr;  // xyz=PlanetCenterCamRel, w=HasPlanet
    float4 ws_camAnchor;  // xyz=CamFromAnchor, w=SmoothedIntensity
    float4 ws_sunFlash;   // xyz=SunDirection, w=LightningFlashIntensity
    float4 ws_fogSummary; // xyz=FogColor, w=FogDensity
};

cbuffer WeatherDynamicCB : register(b9)
{
    float4 StormSpheresPosRad[8];   // xyz=centerCamRel, w=radius
    float4 StormSpheresTintDens[8]; // xyz=fogColor, w=fogDensity * intensity
    float4 LightningLightsPosInt[4]; // xyz=posCamRel, w=intensity
    float4 LightningLightsCol[4];    // xyz=color, w=[0]: cloudShadowValid (0/1), [1..3]: pad
    float4 FogParams0;               // xyz=sunColor, w=fogMultiplier
    float4 FogParams1;               // x=fogDensityScale, y=stormSphereCount, z=lightningLightCount, w=archetype
    float4 PrecipParams0;            // x=precipIntensityScale, y=qualityPreset, z=syncedWorldTimeMod3600, w=cloudCoverageBias
    float4 PrecipParams1;            // x=visorIntensity, y=worldGlassIntensity, z=shelterState, w=hasActivePrecipitation
    float4 CameraVelAndMeta;         // xyz=cameraVelocity, w=hasActiveFog
    float4 WindDispParams;           // x=windDispE1, y=windDispE2, z=extraDownFallMeters, w=planetSeaRadius (0 = none; kept while underwater)
    float4 CockpitFwdValid;          // xyz=cockpit block forward (world), w=hasCockpitFrame (0/1)
    float4 CockpitUpPad;             // xyz=cockpit block up (world), w=underwaterFactor (0 dry .. 1 submerged)
    float4 CockpitEyeCamRel;         // xyz=neutral cockpit seat eye - cameraPos, w=rainbowMoisture (0..1, liquid-only; 0 = no rainbow)
    float4 CoatingZonesPosRad[8];   // xyz = camera-relative center; w = radius
    float4 CoatingZonesStrength[8]; // wet, snow, dust, ash (config-scaled)
    float4 CoatingZonesAux[8];      // puddle, ripple, wall, unused (config-scaled)
    float4 CoatingZoneMeta;         // x = packed count; y = localized mode; z = localLakeWaterR (m, clips within 2.5 km; 0 = none); w = unused
};

Texture2D<float>         DepthSrc            : register(t66);
StructuredBuffer<float4> RoomMaskBuf         : register(t68);
Texture2D<float>         RoofHeightTex       : register(t69);
Texture2D<float4>        WeatherMacroLut     : register(t70);
Texture2D<float4>        WeatherRippleLut    : register(t71);
Texture2D<float4>        WeatherCoverLut     : register(t73);

SamplerState WeatherWrapSampler  : register(s10);
SamplerState WeatherClampSampler : register(s11);

#ifdef REVALE_USE_WATER_SURFACE_MAP
// Stage-scoped 2-cascade planet-center-relative water surface map published by RevaleTidewright
// ("RevaleTidewright/WaterSurfaceMap", 256x128 R32_Float: left 128x128 near +-256 m, right 128x128 far +-2048 m).
// Gated behind #ifdef REVALE_USE_WATER_SURFACE_MAP so cloud/spotlight/glass shaders keep b11/t77 free.
cbuffer WaterSurfaceMapCB : register(b11)
{
    float4 WM_Near;    // xy = planet-rel (u0, v0), z = 1 / (2 * nearHalfSpan), w = nearHalfSpan (256)
    float4 WM_Far;     // xy = planet-rel (u0, v0), z = 1 / (2 * farHalfSpan),  w = farHalfSpan (2048)
    float4 WM_BasisE1; // xyz = tangent E1 (unit), w = refRadiusM
    float4 WM_BasisE2; // xyz = tangent E2 (unit), w = validFlag (> 0.5 active)
    float4 WM_UpRef;   // xyz = anchor planet Up (unit, hemisphere guard), w = nearTexelSize (4)
    float4 WM_Meta;    // x = pidLo, y = pidMid, z = pidHi, w = farTexelSize (32)
};
Texture2D<float> WaterSurfaceMapTex : register(t77);

// Returns planet-center water surface radius (m) at posCamRel, or 0.0 when dry / out-of-range / disabled.
// Uses integer Load (never bilinear filtering across -1e9 dry sentinels).
float SampleWaterSurfaceMapRadius(float3 posCamRel)
{
    if (WM_BasisE2.w < 0.5 || ws_planetCtr.w < 0.5)
        return 0.0;

    float3 pPlanetRel = posCamRel - ws_planetCtr.xyz;
    if (dot(pPlanetRel, WM_UpRef.xyz) <= 0.0)
        return 0.0;

    // Project onto the WM_BasisE1.w (refRadiusM) sphere so elevated/off-anchor cameras match
    // BakeInto's tangent-plane coordinates with zero radial-scale shift at any altitude.
    float pLenSq = dot(pPlanetRel, pPlanetRel);
    float projScale = WM_BasisE1.w * rsqrt(max(pLenSq, 1.0));
    float2 uv = float2(dot(pPlanetRel, WM_BasisE1.xyz), dot(pPlanetRel, WM_BasisE2.xyz)) * projScale;

    // Near cascade (x in [0..127], 4 m/texel): never fall back to coarser Far when Near already resolved dry.
    float2 dNear = uv - WM_Near.xy;
    if (abs(dNear.x) < WM_Near.w && abs(dNear.y) < WM_Near.w)
    {
        float2 fNear = (dNear * WM_Near.z + 0.5) * 128.0;
        int2 tcN = clamp((int2)floor(fNear), int2(0, 0), int2(127, 127));
        float hN = WaterSurfaceMapTex.Load(int3(tcN.x, tcN.y, 0));
        return (hN > -1e8) ? (WM_BasisE1.w + hN) : 0.0;
    }

    // Far cascade (x in [128..255], 32 m/texel)
    float2 dFar = uv - WM_Far.xy;
    if (abs(dFar.x) < WM_Far.w && abs(dFar.y) < WM_Far.w)
    {
        float2 fFar = (dFar * WM_Far.z + 0.5) * 128.0;
        int2 tcF = clamp((int2)floor(fFar), int2(0, 0), int2(127, 127));
        float hF = WaterSurfaceMapTex.Load(int3(128 + tcF.x, tcF.y, 0));
        return (hF > -1e8) ? (WM_BasisE1.w + hF) : 0.0;
    }

    return 0.0;
}

// Spatially-resolved local lake/Hydro water surface radius, falling back to camera-local CoatingZoneMeta.z
// only while the camera is actively submerged (CockpitUpPad.w > 0.05) and within 2.5 km.
float SampleEffectiveLocalWaterRadius(float3 posCamRel)
{
    float mapR = SampleWaterSurfaceMapRadius(posCamRel);
    if (mapR > 1.0)
        return mapR;

    float lakeR = CoatingZoneMeta.z;
    if (lakeR > 1.0 && CockpitUpPad.w > 0.05 && dot(posCamRel, posCamRel) <= 2500.0 * 2500.0)
        return lakeR;

    return 0.0;
}
#endif

struct WeatherFullscreenVsOut
{
    float4 pos : SV_Position;
    float2 uv  : TEXCOORD0;
};

WeatherFullscreenVsOut WeatherFullscreenVS(uint vid)
{
    WeatherFullscreenVsOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.uv = uv;
    o.pos = float4(uv * float2(2.0, -2.0) + float2(-1.0, 1.0), 0.0, 1.0);
    return o;
}

float3 UnpackNormalSafe(float2 enc)
{
    float2 fenc = enc * 4.0 - 2.0;
    float f = dot(fenc, fenc);
    float g = sqrt(max(0.0, 1.0 - f * 0.25));
    float3 n = float3(fenc * g, 1.0 - f * 0.5);
    float lenSq = dot(n, n);
    return lenSq > 1e-6 ? n * rsqrt(lenSq) : float3(0.0, 0.0, 1.0);
}

float2 PackNormalSafe(float3 n)
{
    float lenSq = dot(n, n);
    n = lenSq > 1e-6 ? n * rsqrt(lenSq) : float3(0.0, 0.0, 1.0);
    // Guard against n.z == -1.0 where pack_normals2 sqrt(n.z * 8 + 8) hits 0 -> NaN
    n.z = max(n.z, -0.999);
    n = normalize(n);
    return pack_normals2(n);
}

// Reversed-Z linear / camera-relative world position reconstruction matching SE 1.211 Frame.hlsli
float2 WeatherScreenToUv(float2 pixelIntCoord)
{
#ifndef SHADER_WARP_TEST
    return screen_to_uv(pixelIntCoord);
#else
    return (pixelIntCoord + 0.5) * WarpInvRes;
#endif
}

float3 WeatherComputeScreenRayWorld(float2 uv)
{
#ifndef SHADER_WARP_TEST
    float3 screenRay = compute_screen_ray(uv);
    return view_to_world(screenRay);
#else
    return float3((uv.x * 2.0 - 1.0) * WarpFovTanX, (1.0 - uv.y * 2.0) * WarpFovTanY, -1.0);
#endif
}

float WeatherLinearizeDepth(float hwDepth)
{
#ifndef SHADER_WARP_TEST
    return compute_depth(hwDepth);
#else
    return WarpNearPlane / max(hwDepth, 1e-8);
#endif
}

float3 WeatherReconstructPosCamRel(float2 pixelIntCoord, float hwDepth, out float linearDepth, out float3 viewDirToCam)
{
    float2 uv = WeatherScreenToUv(pixelIntCoord);
    float3 rayWorld = WeatherComputeScreenRayWorld(uv);
    linearDepth = WeatherLinearizeDepth(hwDepth);
    viewDirToCam = -normalize(rayWorld);
    return linearDepth * rayWorld;
}

float3 WeatherViewNormalToWorld(float3 nView)
{
#ifndef SHADER_WARP_TEST
    float3 nw = view_to_world(nView);
    float lenSq = dot(nw, nw);
    return lenSq > 1e-6 ? nw * rsqrt(lenSq) : float3(0.0, 1.0, 0.0);
#else
    return nView;
#endif
}

float3 WeatherWorldNormalToView(float3 nWorld)
{
#ifndef SHADER_WARP_TEST
    return world_to_view(nWorld);
#else
    return nWorld;
#endif
}

float3 ComputePlanetUp(float3 posW)
{
    float3 surfaceUp = ws_upAlt.xyz;
    if (ws_planetCtr.w > 0.5)
    {
        float3 radial = posW - ws_planetCtr.xyz;
        float rSq = dot(radial, radial);
        if (rSq > 1.0)
            surfaceUp = radial * rsqrt(rSq);
    }
    return surfaceUp;
}

// Waterline band weight for sea-sphere clipping: 0 at the waterline, 1 from 2 m above it (smooth, no hard switch).
// Callers blend the clip distance GEOMETRICALLY (exp2(lerp(log2 a, log2 b, w))): fog optical depth is exponential in
// distance, so a linear distance lerp would stay saturated and then collapse in the last few percent of the band.
float PlanetSeaClipWeight(float3 planetCtrCamRel, float seaRadius)
{
    return smoothstep(0.0, 2.0, length(planetCtrCamRel) - seaRadius);
}

// Analytic camera-ray intersection with the planetary sea sphere (returns distance in meters, or -1.0 if none/underwater).
// Inside the sphere the analytic root is behind the camera (-1); callers blend the clip with PlanetSeaClipWeight.
float IntersectPlanetSeaSphere(float3 rayDir, float3 planetCtrCamRel, float seaRadius)
{
    if (seaRadius <= 1.0)
        return -1.0;

    float3 oc = -planetCtrCamRel;
    float camRSq = dot(oc, oc);

    float b = dot(oc, rayDir);
    if (b >= 0.0)
        return -1.0;

    float c = camRSq - seaRadius * seaRadius;
    float disc = b * b - c;
    if (disc <= 0.0)
        return -1.0;

    float t = -b - sqrt(disc);
    return t > 0.0 ? t : -1.0;
}

// Sky rays that hit the sea sphere inside the waterline band (0 < seaW < 1): the sky-rule and the sea-hit-rule shading
// are BOTH evaluated and blended by the returned weight (no binary sky -> geometry switch). Returns -1 when a single
// evaluation is exact (non-sky pixel, no sea, ray misses the sea, or band weight already 0 / 1).
float SkySeaBlendWeight(float3 rayDir, bool isSky)
{
    if (!isSky || ws_planetCtr.w < 0.5 || WindDispParams.w <= 1.0 || dot(ws_planetCtr.xyz, ws_planetCtr.xyz) <= 100.0)
        return -1.0;
    if (IntersectPlanetSeaSphere(rayDir, ws_planetCtr.xyz, WindDispParams.w) <= 0.0)
        return -1.0;
    float w = PlanetSeaClipWeight(ws_planetCtr.xyz, WindDispParams.w);
    return (w > 0.0 && w < 1.0) ? w : -1.0;
}

// Layer 1 shelter: exact airtight RoomMask binary search with optional surface normal offset
bool LookupRoomCellInGrid(int g, int cx, int cy, int cz)
{
    static const int HeaderSize = 7;
    static const int CellsOffset = 1 + 16 * HeaderSize;

    int hBase = 1 + g * HeaderSize;
    float4 minV = RoomMaskBuf[hBase + 4];
    float4 maxV = RoomMaskBuf[hBase + 5];
    if (cx < (int)minV.x || cx > (int)maxV.x ||
        cy < (int)minV.y || cy > (int)maxV.y ||
        cz < (int)minV.z || cz > (int)maxV.z)
        return false;

    int start = (int)minV.w;
    int count = (int)maxV.w;
    int lo = 0;
    int hi = count - 1;
    [loop]
    for (int iter = 0; iter < 16; iter++)
    {
        if (lo > hi) break;
        int mid = (lo + hi) >> 1;
        float4 cell = RoomMaskBuf[CellsOffset + start + mid];
        int mx = (int)cell.x;
        int my = (int)cell.y;
        int mz = (int)cell.z;
        if (cx == mx && cy == my && cz == mz)
            return true;

        bool less = (cx < mx) || (cx == mx && (cy < my || (cy == my && cz < mz)));
        if (less) hi = mid - 1;
        else lo = mid + 1;
    }
    return false;
}

float SampleRoomMask(float3 posW, float3 normalW, float normalOffset)
{
    int gridCount = min((int)ws_e2Rooms.w, 16);
    if (gridCount <= 0)
        return 0.0;

    float3 testPos = posW + normalW * normalOffset;
    static const int HeaderSize = 7;

    [loop]
    for (int g = 0; g < gridCount; g++)
    {
        int hBase = 1 + g * HeaderSize;
        float4 h6 = RoomMaskBuf[hBase + 6];
        float3 bd = testPos - h6.xyz;
        if (dot(bd, bd) > h6.w)
            continue;

        float4 h0 = RoomMaskBuf[hBase + 0];
        float3 ax = RoomMaskBuf[hBase + 1].xyz;
        float3 ay = RoomMaskBuf[hBase + 2].xyz;
        float3 az = RoomMaskBuf[hBase + 3].xyz;
        float3 rel = testPos - h0.xyz;
        float invS = h0.w;

        int cx = (int)floor(dot(rel, ax) * invS + 0.5);
        int cy = (int)floor(dot(rel, ay) * invS + 0.5);
        int cz = (int)floor(dot(rel, az) * invS + 0.5);

        if (LookupRoomCellInGrid(g, cx, cy, cz))
            return 1.0;
    }
    return 0.0;
}

// Exact voxel-DDA exit distance (in meters) from camera (0,0,0) along rayDir out of any containing airtight room/cockpit.
float ComputeRoomRayExitDistance(float3 rayDir, out bool camInRoom)
{
    camInRoom = false;
    int gridCount = min((int)ws_e2Rooms.w, 16);
    if (gridCount <= 0)
        return 0.0;

    static const int HeaderSize = 7;
    float maxExit = 0.0;

    [loop]
    for (int g = 0; g < gridCount; g++)
    {
        int hBase = 1 + g * HeaderSize;
        float4 h6 = RoomMaskBuf[hBase + 6];
        if (dot(h6.xyz, h6.xyz) > h6.w)
            continue;

        float4 h0 = RoomMaskBuf[hBase + 0];
        float3 ax = RoomMaskBuf[hBase + 1].xyz;
        float3 ay = RoomMaskBuf[hBase + 2].xyz;
        float3 az = RoomMaskBuf[hBase + 3].xyz;
        float invS = h0.w;
        float s = invS > 1e-6 ? (1.0 / invS) : 2.5;
        float3 relCam = -h0.xyz;

        float3 oLocal = float3(dot(relCam, ax), dot(relCam, ay), dot(relCam, az));
        int3 camCell = (int3)floor(oLocal * invS + 0.5);
        if (!LookupRoomCellInGrid(g, camCell.x, camCell.y, camCell.z))
            continue;

        camInRoom = true;

        float3 dLocal = float3(dot(rayDir, ax), dot(rayDir, ay), dot(rayDir, az));
        float3 bMin = (RoomMaskBuf[hBase + 4].xyz - 0.5) * s;
        float3 bMax = (RoomMaskBuf[hBase + 5].xyz + 0.5) * s;
        float tx = abs(dLocal.x) > 1e-6 ? ((dLocal.x > 0.0 ? bMax.x : bMin.x) - oLocal.x) / dLocal.x : 1e6;
        float ty = abs(dLocal.y) > 1e-6 ? ((dLocal.y > 0.0 ? bMax.y : bMin.y) - oLocal.y) / dLocal.y : 1e6;
        float tz = abs(dLocal.z) > 1e-6 ? ((dLocal.z > 0.0 ? bMax.z : bMin.z) - oLocal.z) / dLocal.z : 1e6;
        float obbExit = max(0.0, min(tx, min(ty, tz)));

        float3 p = oLocal * invS + 0.5;
        float3 dStep = dLocal * invS;
        int3 cell = camCell;
        int3 stepDir = int3(dStep.x >= 0.0 ? 1 : -1, dStep.y >= 0.0 ? 1 : -1, dStep.z >= 0.0 ? 1 : -1);
        float3 tMax = float3(
            abs(dStep.x) > 1e-6 ? ((cell.x + (dStep.x >= 0.0 ? 1.0 : 0.0)) - p.x) / dStep.x : 1e6,
            abs(dStep.y) > 1e-6 ? ((cell.y + (dStep.y >= 0.0 ? 1.0 : 0.0)) - p.y) / dStep.y : 1e6,
            abs(dStep.z) > 1e-6 ? ((cell.z + (dStep.z >= 0.0 ? 1.0 : 0.0)) - p.z) / dStep.z : 1e6);
        float3 tDelta = float3(
            abs(dStep.x) > 1e-6 ? abs(1.0 / dStep.x) : 1e6,
            abs(dStep.y) > 1e-6 ? abs(1.0 / dStep.y) : 1e6,
            abs(dStep.z) > 1e-6 ? abs(1.0 / dStep.z) : 1e6);

        float gridExit = obbExit;
        // 0.5 m small-grid guard (Route 7A): 24 DDA steps cover only 12 m of a small grid, so a ray that is still
        // inside room cells when the budget runs out must NOT fall back to the full OBB exit (that would hand fog /
        // spotlight integration several extra metres of "indoor" ray through a moving small-grid cockpit). Clamp to
        // the last confirmed in-room crossing instead; it is always <= obbExit and never over-reports shelter.
        float lastConfirmed = 0.0;
        [loop]
        for (int stepIdx = 0; stepIdx < 24; stepIdx++)
        {
            float tNext;
            if (tMax.x <= tMax.y && tMax.x <= tMax.z)
            {
                tNext = tMax.x;
                tMax.x += tDelta.x;
                cell.x += stepDir.x;
            }
            else if (tMax.y <= tMax.z)
            {
                tNext = tMax.y;
                tMax.y += tDelta.y;
                cell.y += stepDir.y;
            }
            else
            {
                tNext = tMax.z;
                tMax.z += tDelta.z;
                cell.z += stepDir.z;
            }

            if (tNext >= obbExit || !LookupRoomCellInGrid(g, cell.x, cell.y, cell.z))
            {
                lastConfirmed = min(max(tNext, 0.0), obbExit);
                break;
            }
            lastConfirmed = min(max(tNext, 0.0), obbExit);
        }
        gridExit = lastConfirmed;
        maxExit = max(maxExit, gridExit);
    }

    return maxExit;
}

// Layer 2 shelter: rolling gravity-aligned 128x128 overhead RoofHeightmap
float SampleRoofShelter(float3 posW)
{
    if (ws_lods1.z < 0.5)
        return 0.0;

    float du = dot(posW, ws_roofE1.xyz);
    float dv = dot(posW, ws_roofE2.xyz);
    float2 roofUv = float2(ws_offsets.z + du, ws_offsets.w + dv) * ws_e1Roof.w;
    if (roofUv.x <= 0.01 || roofUv.x >= 0.99 || roofUv.y <= 0.01 || roofUv.y >= 0.99)
        return 0.0;

    float2 texel = roofUv * 128.0 - 0.5;
    int2 c0 = clamp((int2)floor(texel), int2(0, 0), int2(127, 127));
    int2 c1 = min(c0 + int2(1, 1), int2(127, 127));
    float2 f = frac(texel);

    float h00 = RoofHeightTex.Load(int3(c0.x, c0.y, 0));
    float h10 = RoofHeightTex.Load(int3(c1.x, c0.y, 0));
    float h01 = RoofHeightTex.Load(int3(c0.x, c1.y, 0));
    float h11 = RoofHeightTex.Load(int3(c1.x, c1.y, 0));

    float pixelAlt = ws_roofUpAlt.w + dot(posW, ws_roofUpAlt.xyz);
    float s00 = h00 > -1e5 ? smoothstep(0.45, 1.45, h00 - pixelAlt) : 0.0;
    float s10 = h10 > -1e5 ? smoothstep(0.45, 1.45, h10 - pixelAlt) : 0.0;
    float s01 = h01 > -1e5 ? smoothstep(0.45, 1.45, h01 - pixelAlt) : 0.0;
    float s11 = h11 > -1e5 ? smoothstep(0.45, 1.45, h11 - pixelAlt) : 0.0;

    return lerp(lerp(s00, s10, f.x), lerp(s01, s11, f.x), f.y);
}

float ComputeShelterFactor(float3 posW, float3 normalW)
{
    float roomShelter = SampleRoomMask(posW, normalW, 0.25);
    float roofShelter = roomShelter < 0.99 ? SampleRoofShelter(posW) : 0.0;
    return max(roomShelter, roofShelter);
}

// -------------------------------------------------------------------------------------
// Stochastic anti-tiling helpers (Kuhn-triangle / Quilez Technique 3 + Deliot-Heitz)
// -------------------------------------------------------------------------------------

// 32-bit PCG-style integer hash -> float3 in [0,1). Zero FP32 precision striping at large coords.
float3 WeatherHash32(int2 cell)
{
    uint s = (uint)cell.x * 1664525u + (uint)cell.y * 1013904223u + 1u;
    s = s * 747796405u + 2891336453u;
    uint h0 = ((s >> ((s >> 28) + 4u)) ^ s) * 277803737u;
    h0 ^= h0 >> 22;
    uint h1 = h0 * 2654435761u + 1u;
    h1 = ((h1 >> ((h1 >> 28) + 4u)) ^ h1) * 277803737u;
    h1 ^= h1 >> 22;
    uint h2 = h1 * 2654435761u + 1u;
    h2 = ((h2 >> ((h2 >> 28) + 4u)) ^ h2) * 277803737u;
    h2 ^= h2 >> 22;
    float inv = 1.0 / 16777216.0;
    return float3((h0 & 0x00FFFFFFu) * inv, (h1 & 0x00FFFFFFu) * inv, (h2 & 0x00FFFFFFu) * inv);
}

// Unwarped stochastic Kuhn-triangle anti-tiling sampler with Deliot-Heitz variance preservation.
// Rotates local cell offsets (stays O(1) everywhere on a 60+ km planet), NEVER the UV domain.
float4 WeatherSampleNoTile(Texture2D<float4> tex, SamplerState smp, float2 uv, float freq, float mip)
{
    float2 p = uv * freq;
    float2 pi = floor(p);
    float2 pf = p - pi;
    int2 ci = (int2)pi;

    // Kuhn simplex vertices
    float2 i0 = pi;
    float2 i1 = pi + (pf.x > pf.y ? float2(1.0, 0.0) : float2(0.0, 1.0));
    float2 i2 = pi + 1.0;
    int2 ci0 = ci;
    int2 ci1 = ci + (pf.x > pf.y ? int2(1, 0) : int2(0, 1));
    int2 ci2 = ci + int2(1, 1);

    // Kuhn-triangle barycentric weights raised to 4th power: C^0-continuous across all
    // edges with C^3-vanishing opposite-vertex weight (sum(w^4) >= 1/27, dot(bary,bary) >= 1/3)
    float3 bary = pf.x > pf.y
        ? float3(1.0 - pf.x, pf.x - pf.y, pf.y)
        : float3(1.0 - pf.y, pf.y - pf.x, pf.x);
    bary = bary * bary;
    bary = bary * bary;
    bary /= (bary.x + bary.y + bary.z);

    // Per-vertex random rotation + offset
    float3 h0v = WeatherHash32(ci0);
    float3 h1v = WeatherHash32(ci1);
    float3 h2v = WeatherHash32(ci2);

    float a0 = h0v.z * 6.2831853;
    float a1 = h1v.z * 6.2831853;
    float a2 = h2v.z * 6.2831853;
    float ca0, sa0, ca1, sa1, ca2, sa2;
    sincos(a0, sa0, ca0);
    sincos(a1, sa1, ca1);
    sincos(a2, sa2, ca2);

    float2 dk0 = p - i0;
    float2 dk1 = p - i1;
    float2 dk2 = p - i2;
    float2 r0 = float2(ca0 * dk0.x - sa0 * dk0.y, sa0 * dk0.x + ca0 * dk0.y) + h0v.xy;
    float2 r1 = float2(ca1 * dk1.x - sa1 * dk1.y, sa1 * dk1.x + ca1 * dk1.y) + h1v.xy;
    float2 r2 = float2(ca2 * dk2.x - sa2 * dk2.y, sa2 * dk2.x + ca2 * dk2.y) + h2v.xy;

    float4 s0 = tex.SampleLevel(smp, r0, mip);
    float4 s1 = tex.SampleLevel(smp, r1, mip);
    float4 s2 = tex.SampleLevel(smp, r2, mip);

    float4 acc = s0 * bary.x + s1 * bary.y + s2 * bary.z;
    // Deliot-Heitz variance preservation, faded softly to 1.0 on coarse mips (mip 4.5..7.0)
    // so distant pre-filtered mips never imprint centroid mean-offset bias.
    float invNorm = lerp(rsqrt(max(dot(bary, bary), 0.3333333)), 1.0, smoothstep(4.5, 7.0, mip));
    return saturate(0.5 + (acc - 0.5) * invNorm);
}

// Direction-preserving stochastic Kuhn-triangle sampler for scrolling vertical rain streaks.
// Partitions on the time-static UV so weights never pulse over time. Horizontal mirror
// only (zero rotation — streaks stay strictly downhill). Samples .a channel.
float WeatherSampleNoTileStreak(Texture2D<float4> tex, SamplerState smp, float2 uvStatic, float vScroll, float mip)
{
    float2 p = uvStatic;
    float2 pi = floor(p);
    float2 pf = p - pi;
    int2 ci = (int2)pi;

    float2 i0 = pi;
    float2 i1 = pi + (pf.x > pf.y ? float2(1.0, 0.0) : float2(0.0, 1.0));
    float2 i2 = pi + 1.0;
    int2 ci0 = ci;
    int2 ci1 = ci + (pf.x > pf.y ? int2(1, 0) : int2(0, 1));
    int2 ci2 = ci + int2(1, 1);

    // C^0-continuous Kuhn-triangle bary^4 weights (opposite vertex vanishes to 4th order)
    float3 bary = pf.x > pf.y
        ? float3(1.0 - pf.x, pf.x - pf.y, pf.y)
        : float3(1.0 - pf.y, pf.y - pf.x, pf.x);
    bary = bary * bary;
    bary = bary * bary;
    bary /= (bary.x + bary.y + bary.z);

    float3 h0v = WeatherHash32(ci0);
    float3 h1v = WeatherHash32(ci1);
    float3 h2v = WeatherHash32(ci2);

    float f0 = (h0v.z >= 0.5) ? 1.0 : -1.0;
    float f1 = (h1v.z >= 0.5) ? 1.0 : -1.0;
    float f2 = (h2v.z >= 0.5) ? 1.0 : -1.0;

    float2 dk0 = p - i0;
    float2 dk1 = p - i1;
    float2 dk2 = p - i2;

    float2 uv0 = float2(dk0.x * f0 + h0v.x, dk0.y + vScroll + h0v.y);
    float2 uv1 = float2(dk1.x * f1 + h1v.x, dk1.y + vScroll + h1v.y);
    float2 uv2 = float2(dk2.x * f2 + h2v.x, dk2.y + vScroll + h2v.y);

    float v0 = tex.SampleLevel(smp, uv0, mip).a;
    float v1 = tex.SampleLevel(smp, uv1, mip).a;
    float v2 = tex.SampleLevel(smp, uv2, mip).a;

    float acc = v0 * bary.x + v1 * bary.y + v2 * bary.z;
    float invNorm = lerp(rsqrt(max(dot(bary, bary), 0.3333333)), 1.0, smoothstep(4.5, 7.0, mip));
    return saturate(0.5 + (acc - 0.5) * invNorm);
}

// Multi-channel direction-preserving stochastic Kuhn-triangle sampler for realistic slow wall rain rivulets
// and intermittent gravity-surging droplet beads. Partitions strictly on time-static meandered UV so Kuhn
// weights never pulse over time; horizontal mirror only (zero rotation — flow stays strictly downhill).
// Returns float4(rivuletMain, rivuletRightDu, beadPulse, dampFilm) — pure SampleLevel, zero ddx/ddy.
float4 WeatherSampleNoTileRivulet(
    Texture2D<float4> tex,
    SamplerState smp,
    float2 uvStatic,
    float vScrollMain,
    float vScrollBead,
    float mip)
{
    // Gentle long-wavelength organic horizontal meander along wall height (time-static so channels bend naturally)
    float meander = sin(uvStatic.y * 4.2 + uvStatic.x * 1.7) * 0.018
                  + sin(uvStatic.y * 9.3 - uvStatic.x * 3.1) * 0.008;
    float2 p = float2(uvStatic.x + meander, uvStatic.y);
    float2 pi = floor(p);
    float2 pf = p - pi;
    int2 ci = (int2)pi;

    float2 i0 = pi;
    float2 i1 = pi + (pf.x > pf.y ? float2(1.0, 0.0) : float2(0.0, 1.0));
    float2 i2 = pi + 1.0;
    int2 ci0 = ci;
    int2 ci1 = ci + (pf.x > pf.y ? int2(1, 0) : int2(0, 1));
    int2 ci2 = ci + int2(1, 1);

    float3 bary = pf.x > pf.y
        ? float3(1.0 - pf.x, pf.x - pf.y, pf.y)
        : float3(1.0 - pf.y, pf.y - pf.x, pf.x);
    bary = bary * bary;
    bary = bary * bary;
    bary /= (bary.x + bary.y + bary.z);

    float3 h0v = WeatherHash32(ci0);
    float3 h1v = WeatherHash32(ci1);
    float3 h2v = WeatherHash32(ci2);

    float f0 = (h0v.z >= 0.5) ? 1.0 : -1.0;
    float f1 = (h1v.z >= 0.5) ? 1.0 : -1.0;
    float f2 = (h2v.z >= 0.5) ? 1.0 : -1.0;

    float2 dk0 = p - i0;
    float2 dk1 = p - i1;
    float2 dk2 = p - i2;

    float2 uv0 = float2(dk0.x * f0 + h0v.x, dk0.y + vScrollMain + h0v.y);
    float2 uv1 = float2(dk1.x * f1 + h1v.x, dk1.y + vScrollMain + h1v.y);
    float2 uv2 = float2(dk2.x * f2 + h2v.x, dk2.y + vScrollMain + h2v.y);

    float4 t0 = tex.SampleLevel(smp, uv0, mip);
    float4 t1 = tex.SampleLevel(smp, uv1, mip);
    float4 t2 = tex.SampleLevel(smp, uv2, mip);

    // Sign-consistent horizontal +du tap (multiplied by f0/f1/f2 mirror sign) for true cylindrical rivulet normals
    float du = 0.016;
    float r0 = tex.SampleLevel(smp, float2(uv0.x + du * f0, uv0.y), mip).a;
    float r1 = tex.SampleLevel(smp, float2(uv1.x + du * f1, uv1.y), mip).a;
    float r2 = tex.SampleLevel(smp, float2(uv2.x + du * f2, uv2.y), mip).a;

    // Intermittent gently-faster sliding droplet beads riding down active rivulet tracks
    float vDiff = vScrollBead - vScrollMain;
    float b0 = tex.SampleLevel(smp, float2(uv0.x * 1.20 + 0.17, uv0.y * 1.15 + vDiff + h0v.z), mip).g;
    float b1 = tex.SampleLevel(smp, float2(uv1.x * 1.20 + 0.17, uv1.y * 1.15 + vDiff + h1v.z), mip).g;
    float b2 = tex.SampleLevel(smp, float2(uv2.x * 1.20 + 0.17, uv2.y * 1.15 + vDiff + h2v.z), mip).g;

    float invNorm = lerp(rsqrt(max(dot(bary, bary), 0.3333333)), 1.0, smoothstep(4.5, 7.0, mip));
    float mainRiv = saturate(0.5 + ((t0.a * bary.x + t1.a * bary.y + t2.a * bary.z) - 0.5) * invNorm);
    float rightRiv = saturate(0.5 + ((r0 * bary.x + r1 * bary.y + r2 * bary.z) - 0.5) * invNorm);
    float beadVal = saturate(0.5 + ((b0 * bary.x + b1 * bary.y + b2 * bary.z) - 0.5) * invNorm);
    float dampVal = saturate(0.5 + ((t0.g * bary.x + t1.g * bary.y + t2.g * bary.z) - 0.5) * invNorm);
    return float4(mainRiv, rightRiv, beadVal, dampVal);
}

#endif
