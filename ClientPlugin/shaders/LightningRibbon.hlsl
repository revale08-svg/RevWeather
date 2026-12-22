// RevaleWeather Layer 4c — Persistent Forked HDR Plasma Lightning Ribbons
// Runs in RevRenderBus RenderStage.AfterAtmosphere (Order 30).
// DrawInstanced(6, segmentCount, 0, 0) reading StructuredBuffer<LightningSegmentGpu> (VS t78).
// Expands each fixed segment into a camera-facing ribbon holding a wide atmospheric
// indigo-violet scatter halo, vivid electric blue-violet ionized sheath, and razor-thin
// incandescent plasma core with shader-side micro-jagged dielectric crackle.
// Color.a carries BranchTierNorm (0.0 = main trunk, 0.33 = primary, 0.66 = secondary, 1.0 = hairline twig).

#define REVALE_USE_WATER_SURFACE_MAP 1
#include "WeatherCommon.hlsli"

struct LightningSegmentGpu
{
    float3 StartLocal;
    float Width;
    float3 EndLocal;
    float Brightness;
    float4 Color; // rgb = linear tint, a = BranchTierNorm [0..1]
};

StructuredBuffer<LightningSegmentGpu> LightningSegments : register(t78);

struct LightningVsOut
{
    float4 pos               : SV_Position;
    float2 ribbonUv          : TEXCOORD0; // x in [-1, 1] across width, y in [0, 1] along segment
    float4 colorInt          : TEXCOORD1; // rgb = linear corona tint, a = segment brightness
    nointerpolation uint segId : TEXCOORD2;
    float2 tierAndDu         : TEXCOORD3; // x = branchTierNorm [0..1], y = pixel width in ribbon-u units
    float3 worldPosCamRel    : TEXCOORD4; // camera-relative world position for water clip & Snell gate
};

float4 BoltProjectCamRel(float3 posCamRel)
{
#ifndef SHADER_WARP_TEST
    return mul(float4(posCamRel, 1.0), frame_.Environment.view_projection_matrix);
#else
    return float4(posCamRel.x / max(WarpFovTanX, 1e-4), posCamRel.y / max(WarpFovTanY, 1e-4), WarpNearPlane, -posCamRel.z);
#endif
}

float BoltPixelWorldSize(float dist)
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

LightningVsOut vs_main(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    LightningVsOut o = (LightningVsOut)0;

    LightningSegmentGpu seg = LightningSegments[iid];
    if (seg.Brightness <= 1e-4 || seg.Width <= 1e-4)
        return o;

    float3 camFwd = WeatherViewNormalToWorld(float3(0.0, 0.0, -1.0));
    float3 p0 = seg.StartLocal;
    float3 p1 = seg.EndLocal;
    float d0 = dot(p0, camFwd);
    float d1 = dot(p1, camFwd);

    // Clip segment cleanly against near plane so camera-straddling bolts never invert clipW
    const float kMinNear = 0.25;
    if (d0 < kMinNear && d1 < kMinNear)
        return o;
    if (d0 < kMinNear)
    {
        float f = saturate((kMinNear - d0) / max(d1 - d0, 1e-4));
        p0 = lerp(p0, p1, f);
    }
    else if (d1 < kMinNear)
    {
        float f = saturate((kMinNear - d1) / max(d0 - d1, 1e-4));
        p1 = lerp(p1, p0, f);
    }

    float3 segVec = p1 - p0;
    float segLenSq = dot(segVec, segVec);
    if (segLenSq <= 1e-6)
        return o;
    float segLen = sqrt(segLenSq);
    float3 segDir = segVec / segLen;

    uint cornerIdx = vid % 6u;
    // Triangle 0: (s=-1,t=0), (s=-1,t=1), (s=+1,t=1)
    // Triangle 1: (s=-1,t=0), (s=+1,t=1), (s=+1,t=0)
    float side = (cornerIdx == 0u || cornerIdx == 1u || cornerIdx == 3u) ? -1.0 : 1.0;
    float along = (cornerIdx == 1u || cornerIdx == 2u || cornerIdx == 4u) ? 1.0 : 0.0;

    float3 centerPos = lerp(p0, p1, along);
    float dist = max(length(centerPos), kMinNear);
    float3 toCam = -centerPos / dist;

    float3 perp = cross(toCam, segDir);
    float perpLenSq = dot(perp, perp);
    float3 sideDir = perpLenSq > 1e-6 ? (perp * rsqrt(perpLenSq)) : WeatherViewNormalToWorld(float3(1.0, 0.0, 0.0));

    float rawTier = seg.Color.a;
    bool isMeteor = (rawTier < -0.001);
    float tierNorm = isMeteor ? saturate(-rawTier - 0.02) : saturate(rawTier);
    float pxWorld = BoltPixelWorldSize(dist);
    float halfWidth = max(seg.Width * 0.5, pxWorld * (isMeteor ? lerp(4.5, 1.8, tierNorm) : lerp(6.0, 2.5, tierNorm)));

    // Gentle miter overlap capped by segment length keeps joints seamless at sharp kinks without over-extending twigs
    float miterMag = min(halfWidth * 0.14, segLen * 0.12);
    float endMiter = (along - 0.5) * miterMag;
    float3 vPosCamRel = centerPos + sideDir * (side * halfWidth) + segDir * endMiter;
    if (dot(vPosCamRel, camFwd) <= 0.15)
        return o;

    float3 tint = max(seg.Color.rgb, float3(0.0, 0.0, 0.0));
    if (dot(tint, tint) <= 1e-5)
    {
        if (isMeteor)
            tint = float3(1.0, 0.62, 0.22);
        else if (FogParams1.z > 0.5 && dot(LightningLightsCol[0].xyz, LightningLightsCol[0].xyz) > 1e-5)
            tint = max(LightningLightsCol[0].xyz, float3(0.0, 0.0, 0.0));
        else
            tint = float3(0.78, 0.88, 1.0);
    }

    o.pos = BoltProjectCamRel(vPosCamRel);
    o.worldPosCamRel = vPosCamRel;
    o.ribbonUv = float2(side, along);
    o.colorInt = float4(tint, seg.Brightness);
    o.segId = iid;
    // Preserve negative sign in tierAndDu.x to flag incandescent meteor bolide plasma in ps_main (zero ABI change).
    o.tierAndDu = float2(isMeteor ? -(0.02 + tierNorm) : tierNorm, pxWorld / max(halfWidth, 1e-4));
    return o;
}

LightningVsOut __vertex_shader(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    return vs_main(vid, iid);
}

float4 ps_main(LightningVsOut inp) : SV_Target0
{
    int2 xy = (int2)inp.pos.xy;
    float sceneHwDepth = DepthSrc.Load(int3(xy, 0));
    if (inp.pos.z <= sceneHwDepth)
        discard;

    float rawU = inp.ribbonUv.x;
    float quadEdge = 1.0 - smoothstep(0.72, 1.0, abs(rawU));
    if (quadEdge <= 1e-4)
        discard;

    float along = saturate(inp.ribbonUv.y);
    bool isMeteor = (inp.tierAndDu.x < -0.001);
    float tierNorm = isMeteor ? saturate(-inp.tierAndDu.x - 0.02) : saturate(inp.tierAndDu.x);
    float duPx = max(inp.tierAndDu.y, 1e-4);

    // ── Water-surface clip + underwater Snell's-window gate (lightning bolts only; meteors untouched) ──────────────
    // snellGate starts at 1.0 and may be reduced to 0 by the Snell gate below; applied after color computation.
    float snellGate = 1.0;
    if (!isMeteor)
    {
        // 1. Physical water-surface clip: discard fragments below the water sphere.
        //    WindDispParams.w = global sea radius (clips planet-wide).
        //    WaterSurfaceMap (t77/b11) = spatially-resolved multi-elevation manifest/Hydro lakes (+-2048 m).
        //    CoatingZoneMeta.z = camera-local inland lake fallback (clips strictly within 2.5 km of camera).
        float seaR = WindDispParams.w;
        float mapR = SampleWaterSurfaceMapRadius(inp.worldPosCamRel);
        float lakeR = CoatingZoneMeta.z;
        float camDistSq = dot(inp.worldPosCamRel, inp.worldPosCamRel);
        // Keeps its own dry-camera 2.5 km CoatingZoneMeta.z fallback (instead of SampleEffectiveLocalWaterRadius)
        // so bolts 2048..2500 m out on lake-only planets still clip cleanly even when the camera is dry.
        float waterR = max(seaR, mapR);
        if (mapR <= 1.0 && lakeR > waterR && camDistSq <= 2500.0 * 2500.0)
            waterR = lakeR;
        if (waterR > 1.0 && ws_planetCtr.w > 0.5)
        {
            float3 fromCtr = inp.worldPosCamRel - ws_planetCtr.xyz;
            float dSq = dot(fromCtr, fromCtr);
            float rSurf = waterR - 0.15; // 15 cm inward tolerance prevents z-fighting at the surface
            if (dSq < rSurf * rSurf)
                discard;
        }

        // 2. Underwater Snell's-window gate: suppress bolts in the TIR zone while keeping bolts visible
        //    through Snell's window (elevCos > ~0.66) for physically correct underwater lightning.
        //    CockpitUpPad.w = underwaterFactor (0 = dry air or dry cockpit, 1 = fully submerged).
        float underwaterF = saturate(CockpitUpPad.w);
        if (underwaterF > 0.05)
        {
            float3 upDir = ws_upAlt.xyz;
            float upLenSq = dot(upDir, upDir);
            if (upLenSq > 0.25)
            {
                float3 rd = normalize(inp.worldPosCamRel);
                float3 upN = upDir * rsqrt(upLenSq);
                float elevCos = dot(rd, upN);
                // Snell critical angle ~48.61 deg → cos ≈ 0.6612. Edge: [0.595, 0.665].
                float snellEdge = smoothstep(0.595, 0.665, elevCos);
                snellGate = lerp(1.0, snellEdge, underwaterF);
                if (snellGate <= 0.001)
                    discard;
            }
        }
    }
    // ─────────────────────────────────────────────────────────────────────────────────────────────────────────────────

    // Deterministic 2-octave micro-displacement (sharp dielectric crackle for lightning; gentle aerodynamic shimmer for meteor trails).
    // Multiplied by sin(along * PI) so displacement is exact 0 at endpoints (100% seamless joints).
    float endTaper = sin(along * 3.14159265);
    float seed1 = frac(sin((float)inp.segId * 12.9898 + 78.233) * 43758.5453) * 6.2831853;
    float seed2 = frac(sin((float)inp.segId * 39.3467 + 11.135) * 24634.6345) * 6.2831853;
    float oct1 = sin(along * 12.5663706 + seed1);
    float oct2 = sin(along * 31.4159265 + seed2) * 0.5;
    float jagged = oct1 * 0.65 + oct2 * 0.35;
    float sharpJagged = (jagged >= 0.0 ? 1.0 : -1.0) * pow(abs(jagged) + 1e-5, 0.78);
    float microKink = isMeteor
        ? (oct1 * endTaper * lerp(0.025, 0.065, tierNorm))
        : (sharpJagged * endTaper * lerp(0.11, 0.16, tierNorm));

    float u = rawU + microKink;
    float absU = abs(u);
    float brightness = max(inp.colorInt.a, 0.0);
    float3 tint = inp.colorInt.rgb;

    float3 hdrRgb = float3(0.0, 0.0, 0.0);
    float outAlpha = 0.0;

    if (isMeteor)
    {
        // Incandescent atmospheric bolide plasma head & molten ablation wake (pure warm white-gold -> fiery orange -> ember crimson).
        float baseCoreTight = lerp(24.0, 58.0, tierNorm);
        float baseSigma = rsqrt(2.0 * baseCoreTight);
        float effSigma = max(baseSigma, duPx * 0.60);
        float effCoreTight = 0.5 / (effSigma * effSigma);
        float aaGain = sqrt(baseSigma / effSigma);
        float core = exp(-u * u * effCoreTight) * lerp(9.5, 2.2, tierNorm) * aaGain;

        float endCap = smoothstep(0.0, 0.06, along) * smoothstep(1.0, 0.94, along);
        float sheath = exp(-absU * lerp(4.2, 6.8, tierNorm)) * quadEdge * lerp(0.84, 1.0, endCap) * lerp(3.2, 1.0, tierNorm);
        float halo = exp(-absU * 1.9) * quadEdge * endCap * lerp(0.85, 0.22, tierNorm);

        float3 coreColor = lerp(float3(1.00, 0.96, 0.84), tint, tierNorm * 0.45);
        float3 sheathColor = tint;
        float3 haloColor = tint * float3(1.00, 0.50, 0.16);

        hdrRgb = clamp((coreColor * core + sheathColor * sheath + haloColor * halo) * brightness, 0.0, 64.0);
        outAlpha = saturate((core * 0.25 + sheath * 0.55 + halo) * brightness);
    }
    else
    {
        // 1. Razor-thin incandescent plasma core (anti-aliased against pixel footprint so 1-2 km bolts stay crisp)
        float baseCoreTight = lerp(180.0, 260.0, tierNorm);
        float baseSigma = rsqrt(2.0 * baseCoreTight);
        float effSigma = max(baseSigma, duPx * 0.58);
        float effCoreTight = 0.5 / (effSigma * effSigma);
        float aaGain = sqrt(baseSigma / effSigma);
        float core = exp(-u * u * effCoreTight) * lerp(14.0, 4.5, tierNorm) * aaGain;

        // 2. Vivid electric blue-violet ionized sheath
        float endCap = smoothstep(0.0, 0.08, along) * smoothstep(1.0, 0.92, along);
        float sheathTight = lerp(8.5, 11.5, tierNorm);
        float sheath = exp(-absU * sheathTight) * quadEdge * lerp(0.72, 1.0, endCap) * lerp(2.6, 1.1, tierNorm);

        // 3. Soft wide atmospheric scatter halo (end-capped cleanly to avoid boxy bright overlap at kinks)
        float halo = exp(-absU * 2.4) * quadEdge * endCap * lerp(0.55, 0.18, tierNorm);

        float3 coreColor   = float3(1.00, 0.99, 0.98);
        float3 sheathColor = lerp(float3(0.56, 0.84, 1.00), tint, 0.45);
        float3 haloColor   = lerp(float3(0.28, 0.52, 0.96), tint * 0.68, 0.40);

        hdrRgb = clamp((coreColor * core + sheathColor * sheath + haloColor * halo) * brightness, 0.0, 64.0);
        outAlpha = saturate((core * 0.25 + sheath * 0.50 + halo) * brightness);

        // Apply Snell's-window gate (1.0 above water; reduced inside TIR zone when submerged)
        hdrRgb *= snellGate;
        outAlpha *= snellGate;
    }

    return float4(hdrRgb, outAlpha);
}

float4 __pixel_shader(LightningVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
