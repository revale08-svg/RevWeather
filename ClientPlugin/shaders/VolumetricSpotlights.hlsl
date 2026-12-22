// RevaleWeather Phase 5 (Pass A) — Shadowed Half-Res Volumetric Ship Spotlights & Point-Light Fog Halos
// Runs at RevRenderBus RenderStage.BeforeLighting (Order 20) into half-res (W/2 x H/2) RGBA16F RT (t80).
// Locked registers (SharedGpuSlotMap):
//   b8:  WeatherSharedCB, b9: WeatherDynamicCB (WeatherCommon.hlsli)
//   b11: SpotlightVolCB (128 B; shared same-owner slot with CloudEnvCB, unbound in finally)
//   t66: Raw reversed-Z DepthSrc, t68: RoomMaskBuf
//   t81: StructuredBuffer<VolSpotLightGpu> (max 32, stride 128 B)
//   t82: StructuredBuffer<VolPointLightGpu> (max 24, stride 32 B)
//   t83..t98: SpotShadow0..15 (up to 16 live SE cached spotlight depth shadow maps; 1x1 1.0 fallback when unused)
//   s9:  ShadowCmpSampler (ComparisonMinMagMipLinear, Clamp, Comparison.LessEqual)

#include "WeatherCommon.hlsli"

cbuffer SpotlightVolCB : register(b11)
{
    float4 CountsAndSize;      // x=spotCount, y=pointCount, z=halfW, w=halfH
    float4 ScatterParams;      // x=sigmaScatter, y=clearAirSigma, z=anisotropyG, w=maxVolDist
    float4 ScatterTintAndGain; // rgb=mediumTint, w=pointHaloGain
    float4 FrameMeta;          // x=blueNoisePhase, y=marchSteps, z=debugLightsFlag, w=indoorClampRatio
    float4 FullSizeAndKnee;    // x=fullW, y=fullH, z=hdrKneeMax, w=nearApexClamp
    float4 Reserved0;
    float4 Reserved1;
    float4 Reserved2;
};

struct VolSpotLightGpu
{
    float4 PosRange;       // xyz=camRelPos, w=range
    float4 DirAperture;    // xyz=unitDir, w=apertureCos
    float4 ColorFalloff;   // rgb=linearColor, w=falloff
    float4 ShadowMeta;     // x=shadowSlot (-1 or 0..3), y=shadowRange, z=emitterRadius, w=innerApertureCos (0 = legacy)
    float4x4 ShadowMatrix; // Column-major (HLSL default), matching SE SpotlightConstants.ShadowMatrix
};

struct VolPointLightGpu
{
    float4 PosRange;     // xyz=camRelPos, w=range
    float4 ColorFalloff; // rgb=linearColor, w=falloff
};

StructuredBuffer<VolSpotLightGpu>  SpotLights  : register(t81);
StructuredBuffer<VolPointLightGpu> PointLights : register(t82);

Texture2D<float> SpotShadow0  : register(t83);
Texture2D<float> SpotShadow1  : register(t84);
Texture2D<float> SpotShadow2  : register(t85);
Texture2D<float> SpotShadow3  : register(t86);
Texture2D<float> SpotShadow4  : register(t87);
Texture2D<float> SpotShadow5  : register(t88);
Texture2D<float> SpotShadow6  : register(t89);
Texture2D<float> SpotShadow7  : register(t90);
Texture2D<float> SpotShadow8  : register(t91);
Texture2D<float> SpotShadow9  : register(t92);
Texture2D<float> SpotShadow10 : register(t93);
Texture2D<float> SpotShadow11 : register(t94);
Texture2D<float> SpotShadow12 : register(t95);
Texture2D<float> SpotShadow13 : register(t96);
Texture2D<float> SpotShadow14 : register(t97);
Texture2D<float> SpotShadow15 : register(t98);

SamplerComparisonState ShadowCmpSampler : register(s9);

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

// 8x8 Toroidal Ulichney Void-and-Cluster Blue-Noise Matrix (matches CloudOrderedDither: zero diagonal banding)
float SpotOrderedDither(int2 p, float phase)
{
    static const float kBlue8x8[64] = {
        27.0, 33.0, 43.0,  5.0, 18.0, 54.0,  4.0, 45.0,
         9.0, 58.0, 21.0, 49.0, 30.0, 40.0, 23.0, 50.0,
        17.0, 39.0,  2.0, 62.0,  8.0, 46.0, 12.0, 36.0,
        29.0, 53.0, 14.0, 35.0, 26.0, 55.0,  1.0, 61.0,
        24.0,  7.0, 42.0, 57.0, 20.0, 16.0, 32.0, 44.0,
        11.0, 48.0, 31.0,  3.0, 41.0, 51.0,  6.0, 56.0,
        38.0, 19.0, 60.0, 25.0, 10.0, 47.0, 34.0, 22.0,
         0.0, 52.0, 13.0, 37.0, 59.0, 28.0, 15.0, 63.0
    };
    int bx = p.x & 7;
    int by = p.y & 7;
    float b = (kBlue8x8[by * 8 + bx] + 0.5) * (1.0 / 64.0);
    return frac(b + frac(phase));
}

// Physically normalized Henyey-Greenstein phase function (integrates to 1 over 4*PI steradians).
// Keeping the true 1/(4*PI) factor matches the Radiative Transfer Equation (Sun 2005, Toth & Umenhoffer 2009,
// Wronski SIGGRAPH 2014, Hillaire SIGGRAPH 2015) and prevents 12.57x non-physical energy blowup.
float SpotHenyeyGreenstein(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(1.0 + g2 - 2.0 * g * cosTheta, 1e-3);
    return (1.0 - g2) / (12.5663706 * denom * sqrt(denom));
}

// Dual-component Mie approximation (Hillaire SIGGRAPH 2015 / Jendersie & d'Eon SIGGRAPH 2023):
// Strong forward Mie lobe + subtle isotropic fill (12%) so side-viewed and oncoming ship searchlights
// glow cinematically while co-axial backscatter down the player's own headlamp stays physically quiet.
float SpotPhaseMie(float cosTheta, float g)
{
    float fwd = SpotHenyeyGreenstein(cosTheta, g);
    static const float kInv4Pi = 0.07957747;
    return clamp(0.88 * fwd + 0.12 * kInv4Pi, 0.0, 1.85);
}

// Resolution-aware rotated 4-tap soft shadow filter (each tap is a hardware 2x2 bilinear PCF). The slot
// (SpotShadow0..15) is dispatched ONCE by a 4-level binary tree; each leaf runs the whole 4-tap filter with a
// texel-matched radius r = 1.15 texels, so every slot (2048 EXTREME, 512 pooled, 256 LOW, 64 WARP) gets the same
// silky ~1.15-texel softening. Fully occluded / fully lit regions stay exactly 0.0 / 1.0 (all taps agree).
#define SAMPLE_SPOT_SOFT(tex) \
    { \
        float texW, texH; \
        tex.GetDimensions(texW, texH); \
        float2 safeDim = max(float2(texW, texH), float2(1.0, 1.0)); \
        float r = 1.15 / max(min(safeDim.x, safeDim.y), 64.0); \
        float2 rr = float2(r, r); \
        float2 lo = float2(0.5, 0.5) / safeDim; \
        float2 hi = float2(1.0, 1.0) - lo; \
        float s = tex.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2( 0.38,  0.92) * rr, lo, hi), cmpZ); \
        s += tex.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2( 0.92, -0.38) * rr, lo, hi), cmpZ); \
        s += tex.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2(-0.38, -0.92) * rr, lo, hi), cmpZ); \
        s += tex.SampleCmpLevelZero(ShadowCmpSampler, clamp(uv + float2(-0.92,  0.38) * rr, lo, hi), cmpZ); \
        res = s * 0.25; \
    }

float SampleSpotShadowSoft(int slot, float2 uv, float cmpZ)
{
    float res = 1.0;
    [branch]
    if (slot < 8)
    {
        [branch]
        if (slot < 4)
        {
            if (slot < 2)
            {
                if (slot == 0) SAMPLE_SPOT_SOFT(SpotShadow0) else SAMPLE_SPOT_SOFT(SpotShadow1)
            }
            else
            {
                if (slot == 2) SAMPLE_SPOT_SOFT(SpotShadow2) else SAMPLE_SPOT_SOFT(SpotShadow3)
            }
        }
        else
        {
            if (slot < 6)
            {
                if (slot == 4) SAMPLE_SPOT_SOFT(SpotShadow4) else SAMPLE_SPOT_SOFT(SpotShadow5)
            }
            else
            {
                if (slot == 6) SAMPLE_SPOT_SOFT(SpotShadow6) else SAMPLE_SPOT_SOFT(SpotShadow7)
            }
        }
    }
    else
    {
        [branch]
        if (slot < 12)
        {
            if (slot < 10)
            {
                if (slot == 8) SAMPLE_SPOT_SOFT(SpotShadow8) else SAMPLE_SPOT_SOFT(SpotShadow9)
            }
            else
            {
                if (slot == 10) SAMPLE_SPOT_SOFT(SpotShadow10) else SAMPLE_SPOT_SOFT(SpotShadow11)
            }
        }
        else
        {
            if (slot < 14)
            {
                if (slot == 12) SAMPLE_SPOT_SOFT(SpotShadow12) else SAMPLE_SPOT_SOFT(SpotShadow13)
            }
            else
            {
                if (slot == 14) SAMPLE_SPOT_SOFT(SpotShadow14) else SAMPLE_SPOT_SOFT(SpotShadow15)
            }
        }
    }
    return res;
}

// Samples the nearest valid roof altitude from RoofHeightTex (t69) at world-camera-relative posW.
// Returns <= -1e5 when open sky (no roof slab) or outside the 128m roof grid.
float SampleRoofAltitudeAt(float3 posW)
{
    if (ws_lods1.z < 0.5)
        return -1e6;

    float du = dot(posW, ws_roofE1.xyz);
    float dv = dot(posW, ws_roofE2.xyz);
    float2 roofUv = float2(ws_offsets.z + du, ws_offsets.w + dv) * ws_e1Roof.w;
    if (roofUv.x <= 0.01 || roofUv.x >= 0.99 || roofUv.y <= 0.01 || roofUv.y >= 0.99)
        return -1e6;

    int2 tc = clamp((int2)floor(roofUv * 128.0), int2(0, 0), int2(127, 127));
    return RoofHeightTex.Load(int3(tc.x, tc.y, 0));
}

// Physical 3D ray-roof ceiling-bleed barrier for unshadowed spotlights (shadowSlot < 0) whose apex
// sits underneath a solid roof slab at altitude apexRoofH.
// Intersects the light ray (apex -> posW) with the roof plane y = apexRoofH and tests RoofHeightTex
// at BOTH hitAtRoof (blocks upward cones even after drifting past the roof's horizontal footprint)
// and posW directly (blocks any sample rising above an adjacent overhang). Open hangar doorways
// where the ray clears the roof edge stay 100% illuminated with realistic doorway lintel clipping.
float SampleRoofRayBlock(float3 apex, float apexAlt, float apexRoofH, float3 posW)
{
    float pixelAlt = ws_roofUpAlt.w + dot(posW, ws_roofUpAlt.xyz);
    float block = 0.0;

    // 1. Direct overhead roof slab check at posW
    float hAtP = SampleRoofAltitudeAt(posW);
    if (hAtP > -1e5)
        block = max(block, smoothstep(-0.20, 0.35, pixelAlt - hAtP));

    // 2. Ray-plane crossing check from apex -> posW through the roof plane at apexRoofH
    if (pixelAlt > apexRoofH - 0.20 && pixelAlt > apexAlt + 0.05)
    {
        float fracRoof = saturate((apexRoofH - apexAlt) / max(pixelAlt - apexAlt, 1e-4));
        float3 hitAtRoof = lerp(apex, posW, fracRoof);
        float hAtHit = SampleRoofAltitudeAt(hitAtRoof);
        if (hAtHit > -1e5)
            block = max(block, smoothstep(-0.20, 0.35, pixelAlt - hAtHit));
    }

    return block;
}

// Exact analytical ray-finite-cone intersection clipped to [tMin, tMax].
// Camera is at origin (0,0,0), rd is unit ray direction, apex is camera-relative spotlight position.
// Because { p : |p - apex| <= range, dot(p - apex, dir) >= cosAlpha * |p - apex| } is strictly convex
// for cosAlpha > 0, the intersection with any ray is always a single interval [tEnter, tExit] or empty.
bool IntersectSpotCone(
    float3 rd,
    float3 apex,
    float3 dir,
    float cosAlpha,
    float range,
    float tMin,
    float tMax,
    out float tEnter,
    out float tExit)
{
    tEnter = 0.0;
    tExit = 0.0;

    if (range <= 0.1 || cosAlpha <= 0.01 || cosAlpha >= 0.9999 || tMax <= tMin + 1e-4)
        return false;

    // 1. Fast bounding-sphere clip around apex with radius = range (~5 ALU)
    float3 co = -apex;
    float bSphere = dot(co, rd);
    float coSq = dot(co, co);
    float cSphere = coSq - range * range;
    float discSphere = bSphere * bSphere - cSphere;
    if (discSphere <= 0.0)
        return false;

    float sdSphere = sqrt(discSphere);
    float s0 = max(tMin, -bSphere - sdSphere);
    float s1 = min(tMax, -bSphere + sdSphere);
    if (s1 <= s0 + 1e-4)
        return false;

    // 2. Clip to forward nappe half-space dot(co + t * rd, dir) >= 0
    float h0 = dot(co, dir);
    float dDot = dot(rd, dir);
    if (abs(dDot) < 1e-6)
    {
        if (h0 < 0.0)
            return false;
    }
    else
    {
        float tPlane = -h0 / dDot;
        if (dDot > 0.0)
            s0 = max(s0, tPlane);
        else
            s1 = min(s1, tPlane);

        if (s1 <= s0 + 1e-4)
            return false;
    }

    // 3. Exact quadratic cone inequality F(t) = a*t^2 + 2*b*t + k >= 0 on forward interval [s0, s1]
    float c2 = cosAlpha * cosAlpha;
    float a = dDot * dDot - c2;
    float b = dDot * h0 - c2 * bSphere;
    float k = h0 * h0 - c2 * coSq;

    if (abs(a) < 1e-6)
    {
        if (abs(b) < 1e-6)
        {
            if (k < 0.0)
                return false;
        }
        else
        {
            float tRoot = -0.5 * k / b;
            if (b > 0.0)
                s0 = max(s0, tRoot);
            else
                s1 = min(s1, tRoot);
        }
    }
    else
    {
        float disc = b * b - a * k;
        if (a < 0.0)
        {
            // Downward parabola: inside cone strictly between roots [r0, r1]
            if (disc <= 0.0)
                return false;
            float sd = sqrt(disc);
            float r0 = (-b + sd) / a; // smaller root since a < 0
            float r1 = (-b - sd) / a; // larger root since a < 0
            s0 = max(s0, r0);
            s1 = min(s1, r1);
        }
        else
        {
            // Upward parabola: inside cone outside (r0, r1); convexity guarantees at most one side overlaps [s0, s1]
            if (disc > 0.0)
            {
                float sd = sqrt(disc);
                float r0 = (-b - sd) / a;
                float r1 = (-b + sd) / a;
                float l0 = s0;
                float l1 = min(s1, r0);
                float u0 = max(s0, r1);
                float u1 = s1;
                if ((l1 - l0) >= (u1 - u0))
                {
                    s0 = l0;
                    s1 = l1;
                }
                else
                {
                    s0 = u0;
                    s1 = u1;
                }
            }
        }
    }

    if (s1 <= s0 + 1e-4)
        return false;

    tEnter = s0;
    tExit = s1;
    return true;
}

float4 ps_main(WeatherFullscreenVsOut inp) : SV_Target0
{
    int spotCount = clamp((int)(CountsAndSize.x + 0.5), 0, 32);
    int pointCount = clamp((int)(CountsAndSize.y + 0.5), 0, 24);
    float sigmaScatter = max(ScatterParams.x, 0.0);
    if (sigmaScatter <= 1e-6 || (spotCount == 0 && pointCount == 0))
        return float4(0.0, 0.0, 0.0, 1.0);

    int2 hxy = (int2)inp.pos.xy;
    int2 halfSize = max((int2)(CountsAndSize.zw + 0.5), int2(1, 1));
    int2 fullSize = max((int2)(FullSizeAndKnee.xy + 0.5), int2(1, 1));
    int2 fullXy = min(hxy * 2, fullSize - 1);

    float2 uv = ((float2)hxy + 0.5) / (float2)halfSize;
    float3 rayWorld = WeatherComputeScreenRayWorld(uv);
    float rayScaleSq = dot(rayWorld, rayWorld);
    float rayScale = rayScaleSq > 1e-6 ? sqrt(rayScaleSq) : 1.0;
    float3 rd = rayScaleSq > 1e-6 ? (rayWorld / rayScale) : float3(0.0, 0.0, -1.0);

    float maxVolDist = max(ScatterParams.w, 1.0);
    float hwDepth = DepthSrc.Load(int3(fullXy, 0));
    bool isSky = (hwDepth <= 1e-6);
    float sceneDist = isSky
        ? maxVolDist
        : min(max(WeatherLinearizeDepth(clamp(hwDepth, 1e-6, 1.0)) * rayScale, 0.0), maxVolDist);

    const float tMin = 0.25;
    float tMax = min(sceneDist, maxVolDist);
    if (tMax <= tMin + 1e-4)
        return float4(0.0, 0.0, 0.0, 1.0);

    float clearAirSigma = clamp(ScatterParams.y, 0.0, sigmaScatter);
    float anisoG = clamp(ScatterParams.z, -0.92, 0.92);
    float3 mediumTint = max(ScatterTintAndGain.rgb, float3(0.0, 0.0, 0.0));
    float pointHaloGain = max(ScatterTintAndGain.w, 0.0);
    float nearApexClamp = max(FullSizeAndKnee.w, 0.1);
    int marchSteps = clamp((int)(FrameMeta.y + 0.5), 8, 24);
    float baseJitter = SpotOrderedDither(hxy, FrameMeta.x);
    bool checkRooms = (ws_e2Rooms.w > 0.5) && (sigmaScatter > clearAirSigma + 1e-5);
    bool camInRoom = false;
    float roomExitDist = checkRooms ? ComputeRoomRayExitDistance(rd, camInRoom) : 0.0;

    float3 accumRgb = float3(0.0, 0.0, 0.0);

    // 1. Shadowed Volumetric Ship Spotlights
    //    - Analytical ray-cone clip (Toth & Umenhoffer, Eurographics 2009)
    //    - Equiangular importance sampling along [tEnter, tExit] (Kulla & Fajardo, EGSR 2012)
    //    - Exact SE 1.211 LightingModel.hlsli GetAttenuation envelope & falloff
    //    - True 1/(4*PI) Mie phase + co-axial near-eye headlamp glare suppression
    [loop]
    for (int i = 0; i < spotCount; i++)
    {
        VolSpotLightGpu spot = SpotLights[i];
        float3 apex = spot.PosRange.xyz;
        float range = spot.PosRange.w;
        float3 spotDir = spot.DirAperture.xyz;
        float cosAlpha = spot.DirAperture.w;

        if (!(range > 0.1 && cosAlpha > 0.01 && cosAlpha < 0.9999))
            continue;

        // Phase 6 Virtual-Apex Truncated Frustum Beam + Frostbite Penumbra:
        // Offsets virtual cone apex behind the lens by r_emit / tan(halfAngle) so wide floodlights
        // emerge smoothly across their full lens diameter, clipped strictly to the front-of-lens plane.
        float emitterRadius = isfinite(spot.ShadowMeta.z) ? clamp(spot.ShadowMeta.z, 0.0, 1.5) : 0.0;
        float innerCos = isfinite(spot.ShadowMeta.w) ? spot.ShadowMeta.w : 0.0;
        float3 virtApex = apex;
        float virtRange = range;
        float apexShift = 0.0;
        if (emitterRadius > 0.005)
        {
            float tanHalf = sqrt(max(1.0 - cosAlpha * cosAlpha, 1e-4)) / max(cosAlpha, 0.05);
            apexShift = min(emitterRadius / max(tanHalf, 0.08), 8.0);
            virtApex = apex - spotDir * apexShift;
            virtRange = range + apexShift;
        }

        float tEnter, tExit;
        if (!IntersectSpotCone(rd, virtApex, spotDir, cosAlpha, virtRange, tMin, tMax, tEnter, tExit))
            continue;

        if (apexShift > 0.0)
        {
            // Clip [tEnter, tExit] against the front-of-lens plane: dot(rd * t - apex, spotDir) >= 0.0
            float denom = dot(rd, spotDir);
            float numer = dot(apex, spotDir);
            if (abs(denom) > 1e-5)
            {
                float tPlane = numer / denom;
                if (denom > 0.0)
                    tEnter = max(tEnter, tPlane);
                else
                    tExit = min(tExit, tPlane);
            }
            else if (numer > 0.0)
            {
                continue;
            }
            if (tExit <= tEnter + 1e-4)
                continue;
        }

        // Only evaluate per-step RoomMask when the spotlight itself originates inside an airtight room/hangar
        // (sample 0.45 m in front of the lens so exterior bumper/roof headlights never trigger on adjacent
        // sloped cockpit bounding boxes!). Outdoor lights with an outdoor camera NEVER carve floating
        // 3D voxel-grid dark boxes around sloped cockpits or angled windows in mid-air!
        bool spotInRoom = checkRooms && (SampleRoomMask(apex + spotDir * 0.45, float3(0.0, 0.0, 0.0), 0.0) > 0.5);

        float3 spotColor = max(spot.ColorFalloff.rgb, float3(0.0, 0.0, 0.0));
        float spotFalloff = clamp(spot.ColorFalloff.w, 0.25, 64.0);
        int shadowSlot = (spot.ShadowMeta.x >= -0.5) ? (int)(spot.ShadowMeta.x + 0.5) : -1;
        // Ceiling-bleed ray-plane barrier ONLY for unshadowed spotlights whose apex sits underneath a solid roof slab
        float apexAlt = ws_roofUpAlt.w + dot(apex, ws_roofUpAlt.xyz);
        float apexRoofH = (shadowSlot < 0) ? SampleRoofAltitudeAt(apex) : -1e6;
        bool spotUnderRoof = (shadowSlot < 0) && (apexRoofH > -1e5) && (apexRoofH > apexAlt + 0.35);

        // Co-axial near-eye headlamp guard (Sun 2005 / Pegoraro 2009):
        // When a spotlight apex sits within ~2.2 m of the camera eye (e.g. suit headlamp at ~0.25 m with
        // SE REFLECTOR_INTENSITY=25) and points down the view ray, push near-lens onset past visor distance
        // and suppress veiling-glare backscatter so the player's own flashlight never turns into an opaque white disk.
        float apexCamDist = length(apex);
        float nearEyeProx = 1.0 - smoothstep(0.45, 2.2, apexCamDist);
        float coaxialAlign = smoothstep(0.25, 0.85, dot(rd, spotDir));
        float coaxialFactor = nearEyeProx * coaxialAlign;
        float effEnter = max(tEnter, lerp(tMin, 1.85, coaxialFactor));
        if (tExit <= effEnter + 1e-4)
            continue;
        float coaxialGain = lerp(1.0, 0.16, coaxialFactor);

#ifndef RWS_NO_SHIP_COAXIAL_DAMP
        // A1 ship-headlight coaxial veiling-glare ramp (hull-mounted lights, NOT the suit lamp):
        // 1P pilots sighting straight down their own headlights mounted 2.0..7.5 m ahead of the eye
        // (DNN Shuttle-2: twin SmallBlockFrontLight at 2.6..5 m, ReflectorRadius=120, Intensity=3) lose
        // 45..60 % of the forward-scatter glare that otherwise paints twin stippled oval lobes over the
        // whole night view. Strictly gated on coaxialAlign, so side, exterior and 3P views where the beam
        // runs across the screen (> ~31 deg off the view ray) stay 100 % vivid, and nothing past 7.5 m is
        // touched. Attenuates radiance only: the ray-march geometry (effEnter/tExit) is left untouched.
        float shipCoaxProx = smoothstep(1.6, 2.2, apexCamDist) * (1.0 - smoothstep(4.5, 7.5, apexCamDist));
        coaxialGain *= lerp(1.0, 0.45, shipCoaxProx * coaxialAlign);
#endif

        // Equiangular importance sampling (Kulla & Fajardo, EGSR 2012):
        // Clusters march samples near the closest approach to the spotlight apex where 1/d^2 peaks,
        // with exact Jacobian dt_eq = dTheta * (D^2 + (t - delta)^2) / D (zero bias, zero near-bulb banding).
        float delta = dot(apex, rd);
        float3 perpToApex = delta * rd - apex;
        float perpDist = sqrt(max(dot(perpToApex, perpToApex), 0.0));
        float dEq = max(perpDist, max(nearApexClamp, 1.25));
        float dEqSq = dEq * dEq;
        float invDEq = 1.0 / dEq;
        float thetaA = atan((effEnter - delta) * invDEq);
        float thetaB = atan((tExit - delta) * invDEq);
        float thetaSpan = thetaB - thetaA;
        if (thetaSpan <= 1e-5)
            continue;
        // Adaptive per-beam step budget in dense hangars (spotCount > 8):
        // Keep top 4 shadowed hero beams at full marchSteps while unshadowed background beams (i >= 4)
        // take 75% steps (floor 6) with exact dTheta Jacobian energy conservation.
        int spotSteps = (spotCount > 8 && i >= 4) ? max(6, (marchSteps * 3) >> 2) : marchSteps;
        float dTheta = thetaSpan / (float)spotSteps;

        float jitter = frac(baseJitter + (float)i * 0.61803399);
        float invRangeSq = 1.0 / max(range * range, 1.0);
        float cosEdgeHi = min(cosAlpha + 0.06, 0.999);
        float nearSafeDist = max(nearApexClamp, emitterRadius * 0.75);
        bool useFrostbitePenumbra = (innerCos > cosAlpha + 1e-4);
        float invPenSpan = useFrostbitePenumbra ? (1.0 / max(innerCos - cosAlpha, 1e-4)) : 0.0;
        float3 spotAccum = float3(0.0, 0.0, 0.0);

        [loop]
        for (int s = 0; s < spotSteps; s++)
        {
            float theta = thetaA + ((float)s + jitter) * dTheta;
            float t = delta + dEq * tan(theta);
            if (t < effEnter || t > tExit)
                continue;

            float uOff = t - delta;
            float dtEq = dTheta * (dEqSq + uOff * uOff) * invDEq;

            float3 p = rd * t;
            float3 toSample = p - apex;
            float dSq = dot(toSample, toSample);
            float d = sqrt(max(dSq, 1e-6));
            float3 wIn = toSample / max(d, 1e-4);

            // Angular test against virtual-apex cone so frustum cross-section at the lens has full emitterRadius
            float3 wCone = wIn;
            if (apexShift > 0.0)
            {
                float3 toVirt = p - virtApex;
                wCone = toVirt * rsqrt(max(dot(toVirt, toVirt), 1e-6));
            }
            float cosAng = dot(wCone, spotDir);

            // Matching Frostbite penumbra when innerCos > cosAlpha + 1e-4; else legacy smoothstep sentinel
            float edgeMask;
            if (useFrostbitePenumbra)
            {
                float pen = saturate((cosAng - cosAlpha) * invPenSpan);
                edgeMask = pen * pen;
            }
            else
            {
                edgeMask = smoothstep(cosAlpha, cosEdgeHi, cosAng);
            }
            if (edgeMask <= 1e-4)
                continue;

            // Exact SE 1.211 LightingModel.hlsli GetAttenuation profile:
            // attenuationHard = (1 - (d/R)^4)^3, attenuationDiffuse = 1 / (1 + fallOff * (d/R)^2),
            // combined with physical near-bulb core clamp (widened with emitterRadius) and smooth near-visor ramp.
            float dSafe = max(d, nearSafeDist);
            float rFrac = saturate(d / max(range, 0.1));
            float r2 = rFrac * rFrac;
            float r4 = r2 * r2;
            float rangeFade = saturate(1.0 - r4);
            rangeFade = rangeFade * rangeFade * rangeFade;
            float atten = (rangeFade * edgeMask) / (1.0 + spotFalloff * (dSafe * dSafe) * invRangeSq);
            if (coaxialFactor > 1e-3)
                atten *= lerp(1.0, smoothstep(1.85, 6.5, t), coaxialFactor);
            if (atten <= 1e-5)
                continue;

            // Live SE spotlight depth shadow map check (slots 0..15, matching Keen LightSpot.hlsl:71-78).
            // Never skip shadows beyond ShadowRange or smCoord.z >= 1.0: SE clears shadow maps to 1.0, so
            // clamping cmpZ to 0.999999 keeps occluders (depth < 1.0) blocking all the way to Range while
            // open sky (depth == 1.0) stays lit past ShadowRange. Keep virtual-apex rim coordinates within
            // [-0.12, 1.12] sampling the clamped border texel (lo..hi) so wide-emitter penumbras stay smooth
            // in open air while solid roofs/walls at the frustum border still block rim light.
            float shadow = 1.0;
            if (shadowSlot >= 0 && shadowSlot < 16)
            {
                float4 smPos = mul(float4(p, 1.0), spot.ShadowMatrix);
                if (smPos.w > 1e-4)
                {
                    float3 smCoord = smPos.xyz / smPos.w;
                    if (smCoord.x >= -0.12 && smCoord.x <= 1.12 &&
                        smCoord.y >= -0.12 && smCoord.y <= 1.12 &&
                        smCoord.z > 0.0)
                    {
                        float cmpZ = min(smCoord.z * 0.9999, 0.999999);
                        shadow = SampleSpotShadowSoft(shadowSlot, smCoord.xy, cmpZ);
                    }
                }
            }
            else if (spotUnderRoof)
            {
                shadow = 1.0 - SampleRoofRayBlock(apex, apexAlt, apexRoofH, p);
            }
            if (shadow <= 1e-4)
                continue;

            // True 1/(4*PI)-normalized Mie scattering phase (cosTheta > 0 looking toward spotlight apex)
            float cosTheta = dot(wIn, -rd);
            float phase = SpotPhaseMie(cosTheta, anisoG);

            // Pressurized interior shelter clamp (RF-5):
            // - Spotlight mounted inside an airtight hangar (spotInRoom): clamp indoors, surge outside open doors
            // - Camera inside a room/cockpit looking out (camInRoom): clamp only inside the camera's own room (t < roomExitDist)
            // - Outdoor camera + outdoor spotlight: never punch floating 3D RoomMask boxes around sloped cockpits!
            float roomOcc = 0.0;
            if (spotInRoom)
                roomOcc = SampleRoomMask(p, float3(0.0, 0.0, 0.0), 0.0);
            else if (camInRoom && t < roomExitDist)
                roomOcc = 1.0;
            float localSigma = lerp(sigmaScatter, clearAirSigma, roomOcc);

            // Physical Beer-Lambert extinction along both light-to-sample and sample-to-camera paths,
            // with mild multiple-scattering forward-energy preservation (Hillaire SIGGRAPH 2015 / Wrenninge)
            float trans = exp(-localSigma * 0.65 * (t + d));
            float contrib = atten * phase * shadow * localSigma * dtEq * trans * coaxialGain;
            spotAccum += spotColor * contrib;
        }

        accumRgb += spotAccum * mediumTint;
    }

    // 2. Analytical Closed-Form Point-Light Fog Halo Loop (Sun 2005 / Pegoraro & Parker 2009):
    //    Exact closed-form line integral of SE 1.211 GetAttenuation diffuse term 1/(1 + F*(d/R)^2)
    //    along the ray-sphere chord [p0, p1], with true 1/(4*PI) isotropic scattering normalization.
    if (pointCount > 0 && pointHaloGain > 1e-5)
    {
        static const float kInv4Pi = 0.07957747;
        static const float kMinBulbCoreSq = 0.1225; // 0.35 m physical fixture core radius
        [loop]
        for (int pIdx = 0; pIdx < pointCount; pIdx++)
        {
            VolPointLightGpu pt = PointLights[pIdx];
            float3 lPos = pt.PosRange.xyz;
            float pRange = pt.PosRange.w;
            if (pRange <= 0.1)
                continue;

            float tClosest = dot(lPos, rd);
            float3 perpVec = tClosest * rd - lPos;
            float dPerpSq = dot(perpVec, perpVec);
            float rSq = pRange * pRange;
            if (dPerpSq >= rSq)
                continue;

            float halfChord = sqrt(max(rSq - dPerpSq, 0.0));
            float p0 = max(tMin, tClosest - halfChord);
            float p1 = min(tMax, tClosest + halfChord);
            if (p1 <= p0 + 1e-4)
                continue;

            // Exact closed-form integral: int_{p0}^{p1} dt / (1 + F * (d_perp^2 + (t - tc)^2) / R^2)
            float pFalloff = clamp(pt.ColorFalloff.w, 0.25, 64.0);
            float scaleLenSq = rSq / pFalloff;
            float aSq = max(scaleLenSq, kMinBulbCoreSq);
            float h = sqrt(dPerpSq + aSq);
            float integralMeters = (scaleLenSq / h) * (atan((p1 - tClosest) / h) - atan((p0 - tClosest) / h));
            if (integralMeters <= 1e-6)
                continue;

            // Smooth SE windowing (1 - (dPerp/R)^4)^3 + gentle near-camera fade so walking into a bulb never flashes
            float edgeRatio = saturate(dPerpSq / max(rSq, 1e-4));
            float edgeR2 = edgeRatio * edgeRatio;
            float edgeFade = saturate(1.0 - edgeR2);
            edgeFade = edgeFade * edgeFade * edgeFade;
            float camBulbFade = smoothstep(0.45, 1.8, length(lPos));

            // Evaluate RoomMask strictly at the light bulb's own position lPos (never per-pixel tSample * rd!)
            // so indoor hangar bulbs stay calm while outdoor bulbs NEVER carve a floating 3D rectangular
            // RoomMask cutout around sloped cockpits or angled blocks in mid-air!
            bool ptInRoom = checkRooms && (SampleRoomMask(lPos, float3(0.0, 0.0, 0.0), 0.0) > 0.5);
            float roomOcc = (ptInRoom || (camInRoom && p1 <= roomExitDist)) ? 1.0 : 0.0;
            float localSigma = lerp(sigmaScatter, clearAirSigma, roomOcc);

            float midDist = 0.5 * (p0 + p1);
            float trans = exp(-localSigma * 1.15 * midDist);
            float halo = integralMeters * kInv4Pi * edgeFade * camBulbFade * localSigma * pointHaloGain * trans;
            float3 ptCol = max(pt.ColorFalloff.rgb, float3(0.0, 0.0, 0.0));
            accumRgb += ptCol * mediumTint * halo;
        }
    }

    if (!all(isfinite(accumRgb)))
        accumRgb = float3(0.0, 0.0, 0.0);
    accumRgb = clamp(max(accumRgb, float3(0.0, 0.0, 0.0)), 0.0, 64.0);

    return float4(accumRgb, 1.0);
}

float4 __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
