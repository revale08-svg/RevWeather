// RevaleWeather Layer 5b: First-Person Closed-Helmet Visor Optics (AfterTransparent)
// Renders photorealistic millimeter-scale stateful Furmidge (1962) + Kaneda (1999) HDR refracting
// raindrops & curved rivulet trails (packed into t67/t72 by VisorDropletSim in helmet-fixed space),
// layered over helmet-fixed millimeter micro-condensation (never rotates with gravity during jetpack
// roll — moving drops visibly curve their trajectory toward gravity and roll completely off-screen!),
// plus crystalline perimeter frost and pinned dust/ash grit.
// Reserved slots: b8, b9, b10 (VisorPassCB, 48 B), t65 (SceneCopyTex), t67 (VisorDropsBuf),
//                 t72 (VisorTilesBuf), t70, t71, t73, s10, s11.

#include "WeatherCommon.hlsli"

cbuffer VisorPassCB : register(b10)
{
    float4 VisorLevels; // x=rain, y=frost, z=grit, w=intensityScale
    float4 VisorMotion; // x=gravX, y=gravY, z=windX, w=windY
    float4 VisorMeta;   // x=timeSeconds, y=aspect, z=lightningFlash, w=archetype + 0.49 * reentryPlasma01 (frac part < 0.5)
};

struct VisorDropGpu
{
    float4 posRadAlpha; // x, y (helmet-fixed centered coords), z=radius, w=kindAndAlpha (>0 active drop, <0 trail bead)
    float4 velSpdSeed;  // x=velX, y=velY, z=speedNorm [0..1], w=seed [0..1]
};

Texture2D<float4>              SceneCopyTex  : register(t65);
StructuredBuffer<VisorDropGpu> VisorDropsBuf : register(t67);
StructuredBuffer<uint>         VisorTilesBuf : register(t72);

static const int VISOR_TILE_COLS   = 16;
static const int VISOR_TILE_ROWS   = 10;
static const int VISOR_TILE_STRIDE = 49; // [0]=count, [1..48]=drop indices (mirrors VisorDropletSim.TileStride)

float3 VisorHash32(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yxz + 33.33);
    return frac((p3.xxy + p3.yzz) * p3.zyx);
}

// ---------------------------------------------------------------------------
// Helmet-Fixed Millimeter Micro-Condensation Beads (NEVER rotate with gravity,
// NEVER fade out cyclically mid-screen while raining — evaporate smoothly when rain ends!)
// ---------------------------------------------------------------------------
float4 VisorPinnedMicroBeads(float2 helmetUv, float scale, float seedOffset, float rainFill, float microGate, out float maskOut)
{
    float2 p = helmetUv * scale;
    float2 cid = floor(p);
    float2 local = frac(p) - 0.5;
    float3 rnd = VisorHash32(cid + seedOffset);

    // Deterministic fill curve driven solely by rainFill (stays pinned while raining, shrinks cleanly over 5s dry-out)
    float fillThreshold = lerp(0.92, 0.18, rainFill);
    // microGate (0 on a dry surfacing day where only runoff drops are packed) keeps micro-mist from popping in/out.
    float appear = smoothstep(fillThreshold, fillThreshold - 0.22, rnd.x) * microGate;
    if (appear <= 1e-4)
    {
        maskOut = 0.0;
        return float4(0.0, 0.0, 1.0, 0.0);
    }

    float r = (0.095 + 0.125 * rnd.z * rnd.z) * lerp(0.45, 1.0, appear);
    float maxJ = max(0.44 - r, 0.02);
    float2 pos = (rnd.xy - 0.5) * (2.0 * maxJ);
    float2 d = local - pos;

    float lenD = length(d);
    float ang = atan2(d.y, d.x);
    float effR = max(r * (1.0 + 0.07 * sin(ang * 2.0 + rnd.z * 12.56)), 1e-4);
    float rho = lenD / effR;
    float2 domeDir = lenD > 1e-5 ? (d / effR) : float2(0.0, 0.0);

    float aa = clamp(fwidth(rho) * 1.15, 0.04, 0.34);
    maskOut = (1.0 - smoothstep(1.0 - aa, 1.0, rho)) * appear;
    return float4(domeDir.x, domeDir.y, saturate(rho), r);
}

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

float4 ps_main(WeatherFullscreenVsOut input) : SV_Target0
{
    float2 uv = input.uv;
    float4 baseScene = SceneCopyTex.Load(int3((int2)input.pos.xy, 0));

    float intensity = saturate(VisorLevels.w);
    float rainAmt  = saturate(VisorLevels.x * intensity);
    float frostAmt = saturate(VisorLevels.y * intensity);
    float gritAmt  = saturate(VisorLevels.z * intensity);

    // BT-11 Part 2: reentry plasma rides in the fractional part of VisorMeta.w (archetype stays (int)(w + 0.5)).
    float plasmaAmt = saturate((VisorMeta.w - floor(VisorMeta.w + 0.5)) / 0.49);
    plasmaAmt *= smoothstep(0.02, 0.12, plasmaAmt);

    // Exact bit-clean pass-through when all visor channels are zero
    if (rainAmt + frostAmt + gritAmt + plasmaAmt <= 1e-4)
        return baseScene;

    float aspect = max(VisorMeta.y, 0.25);
    float flash = saturate(VisorMeta.z);

    // Helmet-fixed physical visor coordinates: x in [-aspect/2, +aspect/2], y in [-0.5, +0.5]
    float2 centered = (uv - 0.5) * float2(aspect, 1.0);
    float radial = length(centered);

    // Subtle easing right over the tiny dead-center reticle (never a circular cutout!)
    float centerFineEase = lerp(0.50, 1.0, smoothstep(0.02, 0.14, radial));

    float3 outRgb = baseScene.rgb;

    // --- 1. Rain / Hail: Stateful Furmidge+Kaneda Drops & Curved Rivulets + Helmet-Fixed Micro-Mist ---
    if (rainAmt > 1e-4)
    {
        float2 gRaw = VisorMotion.xy;
        float gLen = length(gRaw);
        float2 gDown = gLen > 1e-4 ? (gRaw / gLen) : float2(0.0, 1.0);

        // A. Evaluate stateful CPU-simulated visor drops & curved rivulet beads via 16x10 spatial tiles
        float simSdf = 1.0;
        float2 simGrad = float2(0.0, 0.0);
        float simMaxR = 0.004;
        float simAlpha = 0.0;
        float simWipe = 0.0;
        float simSize = 0.0;

        uint tileBufLen = 0, tileStride = 0;
        VisorTilesBuf.GetDimensions(tileBufLen, tileStride);
        uint dropBufLen = 0, dropBufStride = 0;
        VisorDropsBuf.GetDimensions(dropBufLen, dropBufStride);
        if (tileBufLen >= (uint)(VISOR_TILE_COLS * VISOR_TILE_ROWS * VISOR_TILE_STRIDE) && dropBufLen > 0u)
        {
            int tx = clamp((int)floor(uv.x * (float)VISOR_TILE_COLS), 0, VISOR_TILE_COLS - 1);
            int ty = clamp((int)floor(uv.y * (float)VISOR_TILE_ROWS), 0, VISOR_TILE_ROWS - 1);
            uint tileBase = (uint)((ty * VISOR_TILE_COLS + tx) * VISOR_TILE_STRIDE);
            uint dropCount = min(VisorTilesBuf[tileBase], 48u);

            // Smooth-min fusion width (~0.0028 visor height units = ~0.4 mm capillary neck!)
            const float sminK = 0.0028;

            [loop]
            for (uint di = 0u; di < dropCount; di++)
            {
                uint idx = VisorTilesBuf[tileBase + 1u + di];
                if (idx >= dropBufLen)
                    continue;
                VisorDropGpu d = VisorDropsBuf[idx];

                float r = max(d.posRadAlpha.z, 1e-4);
                float rawKind = d.posRadAlpha.w;
                float alpha = saturate(abs(rawKind));
                if (alpha <= 1e-4)
                    continue;

                bool isTrail = (rawKind < 0.0);
                float2 delta = centered - d.posRadAlpha.xy;

                // Quick bounding reject before trig
                float maxExtent = r * (isTrail ? 2.6 : 2.8);
                float distSq = dot(delta, delta);
                if (distSq > maxExtent * maxExtent)
                    continue;

                // Wipe pinned helmet micro-mist cleanly along the drop & curved trail wake
                float rawDist = sqrt(distSq);
                simWipe = max(simWipe, smoothstep(r * 2.5, r * 0.85, rawDist) * alpha);

                // Velocity-aligned teardrop / curved rivulet elongation along the drop's LIVE motion vector
                float2 vVec = d.velSpdSeed.xy;
                float vLen = length(vVec);
                float2 fwd = (vLen > 1e-4) ? (vVec / vLen) : gDown;
                float2 side = float2(fwd.y, -fwd.x);

                float along = dot(delta, fwd);
                float across = dot(delta, side);
                float spdNorm = saturate(d.velSpdSeed.z);
                float seed = d.velSpdSeed.w;

                float2 localD;
                float effR = r;
                if (!isTrail)
                {
                    // Active Furmidge drop: elongated teardrop along live curved velocity + organic contact line
                    float elong = lerp(0.98, 0.68, spdNorm);
                    float taper = lerp(0.84, 1.12, smoothstep(-r * 1.15, r * 0.85, along));
                    localD = float2(across / taper, along * elong);
                    float ang = atan2(localD.y, localD.x);
                    float org = 1.0
                        + 0.075 * sin(ang * 2.0 + seed * 12.566)
                        + 0.045 * sin(ang * 3.0 - seed * 18.849);
                    effR = max(r * org, 1e-4);
                }
                else
                {
                    // Curved rivulet / trail bead: stretched slightly along saved travel tangent so adjacent beads fuse smoothly!
                    localD = float2(across, along * 0.65);
                    float ang = atan2(localD.y, localD.x);
                    effR = max(r * (1.0 + 0.06 * sin(ang * 2.0 + seed * 12.566)), 1e-4);
                }

                float localLen = length(localD);
                // A fading drop shrinks out of the smooth-min union (never carves a hole in a bright neighbour).
                float sd = localLen - effR + (1.0 - alpha) * (effR * 0.45 + sminK);

                // Screen-space dome slope pointing radially outward from this drop's center
                float2 gLocal = localLen > 1e-5 ? (localD / effR) : float2(0.0, 0.0);
                float2 gScreen = side * gLocal.x + fwd * gLocal.y;

                // Analytic polynomial smooth-min fusion (coalescing drops + curved rivulet beads merge seamlessly!)
                float h = saturate(0.5 + 0.5 * (sd - simSdf) / sminK);
                simSdf = lerp(sd, simSdf, h) - sminK * h * (1.0 - h);
                simGrad = lerp(gScreen, simGrad, h);
                simMaxR = lerp(effR, simMaxR, h);
                simAlpha = lerp(alpha, simAlpha, h);
                float curSize = saturate((effR - 0.0025) / 0.0110) * (isTrail ? 0.72 : 1.05);
                simSize = lerp(curSize, simSize, h);
            }
        }

        float simMask = 0.0;
        float simRho = 1.0;
        if (simSdf < 0.008)
        {
            float inside = saturate(-simSdf / max(simMaxR * 0.92, 0.0018));
            simRho = saturate(1.0 - inside);
            float aaSim = clamp(fwidth(simSdf) * 1.25, 0.00035, 0.0022);
            simMask = (1.0 - smoothstep(-aaSim, aaSim * 0.35, simSdf)) * simAlpha;
        }

        // B. Helmet-fixed fine millimeter micro-condensation (stays GLUED to helmet glass on jetpack roll!)
        // Gate on raw VisorLevels.x (not scaled by VisorIntensity) so the 0.05 Clear-day surfacing floor stays strictly 0 even at VisorIntensity == 2.0.
        float mMic1 = 0.0, mMic2 = 0.0;
        float microGate = smoothstep(0.055, 0.15, VisorLevels.x);
        float4 mic1 = VisorPinnedMicroBeads(centered + float2(0.11, 0.27), 68.0, 83.1, rainAmt, microGate, mMic1);
        float2 rotUv = float2(centered.x * 0.7986 - centered.y * 0.6018, centered.x * 0.6018 + centered.y * 0.7986);
        float4 mic2 = VisorPinnedMicroBeads(rotUv + float2(0.37, 0.19), 108.0, 127.9, rainAmt, microGate, mMic2);
        float2 mic2DirScreen = float2(mic2.x * 0.7986 + mic2.y * 0.6018, -mic2.x * 0.6018 + mic2.y * 0.7986);

        float wipeAtten = 1.0 - saturate(simWipe * 0.92);
        mMic1 *= wipeAtten * centerFineEase;
        mMic2 *= wipeAtten * centerFineEase;

        // Priority-composite simulated Furmidge drops/rivulets over fine pinned micro-condensation
        float bestM = 0.0;
        float bestRho = 1.0;
        float2 bestDirScreen = float2(0.0, 0.0);
        float bestSize = 0.0;

        if (mMic2 > 0.005)
        {
            bestM = mMic2;
            bestRho = mic2.z;
            bestDirScreen = mic2DirScreen;
            bestSize = 0.24;
        }
        if (mMic1 > bestM * 0.85 && mMic1 > 0.005)
        {
            bestM = max(bestM, mMic1);
            bestRho = mic1.z;
            bestDirScreen = mic1.xy;
            bestSize = 0.42;
        }
        // C1-continuous composite of simulated drops over the micro-beads (no hard branch snap).
        float simW = smoothstep(0.0, 0.18, simMask) * saturate(simMask / max(simMask + bestM * 0.35, 1e-4));
        bestM = max(bestM, simMask);
        bestRho = lerp(bestRho, simRho, simW);
        bestDirScreen = lerp(bestDirScreen, simGrad, simW);
        bestSize = lerp(bestSize, max(simSize, 0.58), simW);

        // Simulated drops keep full convex-lens refraction right down to their own alpha -> 0 fade.
        float optRain = max(saturate(rainAmt * 1.15), smoothstep(0.002, 0.12, simMask));
        float dropCoverage = saturate(bestM * smoothstep(0.005, 0.08, optRain));
        if (dropCoverage > 1e-3)
        {
            float domeZ = sqrt(saturate(1.0 - bestRho * bestRho * 0.90));
            float2 domeSlopeScreen = bestDirScreen * (1.0 / max(domeZ, 0.28));
            float slLen = length(domeSlopeScreen);
            if (slLen > 2.2)
                domeSlopeScreen *= (2.2 / slLen);

            // Physical convex-lens refraction proportional to millimeter droplet diameter
            float refractStrength = (0.0045 + 0.0115 * bestSize) * optRain;
            float2 refractOff = domeSlopeScreen * float2(refractStrength / aspect, refractStrength);

            float disp = (bestSize > 0.78) ? 0.022 : 0.0;
            float2 uvR = clamp(uv - refractOff * (1.0 + disp), 0.002, 0.998);
            float2 uvG = clamp(uv - refractOff,                0.002, 0.998);
            float2 uvB = clamp(uv - refractOff * (1.0 - disp), 0.002, 0.998);

            float3 refracted;
            refracted.r = SceneCopyTex.SampleLevel(WeatherClampSampler, uvR, 0.0).r;
            refracted.g = SceneCopyTex.SampleLevel(WeatherClampSampler, uvG, 0.0).g;
            refracted.b = SceneCopyTex.SampleLevel(WeatherClampSampler, uvB, 0.0).b;

            // Live sky-up light direction aligned with gravity so upper shadow & lower caustic rotate naturally with helmet roll!
            float2 gRight = float2(gDown.y, -gDown.x);
            float2 lightDirScreen = normalize(-gDown * 0.96 + gRight * 0.28);
            float dirDotLight = dot(bestDirScreen, lightDirScreen);

            // 1. Razor-sharp dark TIR contact meniscus rim
            float tirRim = smoothstep(0.72, 0.94, bestRho) * (1.0 - smoothstep(0.97, 1.02, bestRho));
            float shadowSide = saturate(0.55 - dirDotLight * 0.45);
            float tirAtten = lerp(1.0, 0.17, tirRim * (0.72 + 0.28 * shadowSide));

            // 2. Internal convex-lens upper darkening + focused bright lower caustic crescent
            float upperDark = saturate(dirDotLight * 0.85) * smoothstep(0.14, 0.78, bestRho);
            float causticArc = saturate(-dirDotLight - 0.08) * smoothstep(0.34, 0.78, bestRho) * (1.0 - smoothstep(0.84, 0.97, bestRho));

            // 3. Pinpoint dome specular catchlight + grazing Fresnel rim
            float sizeGlint = lerp(0.38, 1.0, saturate(bestSize));
            float3 domeN3 = normalize(float3(domeSlopeScreen.x * 0.65, domeSlopeScreen.y * 0.65, 1.0));
            float3 halfSky = normalize(float3(lightDirScreen.x * 0.55, lightDirScreen.y * 0.55, 1.0));
            float specPinpoint = pow(max(dot(domeN3, halfSky), 0.0), 170.0) * (1.25 + 2.2 * flash) * sizeGlint;
            float fresnelRim = pow(saturate(bestRho), 4.4) * (0.12 + 0.28 * saturate(dirDotLight * 0.5 + 0.5)) * sizeGlint;

            float3 beadRgb = refracted * tirAtten * (1.0 - upperDark * 0.24);
            beadRgb += (refracted * 0.65 + float3(0.16, 0.21, 0.28) * sizeGlint) * (causticArc * 0.78);
            beadRgb += float3(0.97, 0.99, 1.0) * specPinpoint + float3(0.80, 0.90, 1.0) * (fresnelRim * (0.32 + 1.2 * flash));

            outRgb = lerp(outRgb, beadRgb, dropCoverage);
        }
    }

    // --- 2. Snow / Blizzard: outer-perimeter crystalline frost + 4-tap frosted refraction blur ---
    if (frostAmt > 1e-4)
    {
        float4 cov = WeatherCoverLut.SampleLevel(WeatherWrapSampler, centered * 1.35 + 0.5, 0.0);
        float4 mac = WeatherMacroLut.SampleLevel(WeatherWrapSampler, centered * 0.55 + 0.5, 0.0);
        float iceNoise = saturate(cov.r * 0.65 + mac.r * 0.45);

        float frostEdge = smoothstep(0.32, 0.78, radial + (iceNoise - 0.50) * 0.22);
        float frostMask = saturate(frostEdge * frostAmt * (0.65 + 0.55 * iceNoise));

        if (frostMask > 1e-4)
        {
            float2 blurR = float2(0.0085 / aspect, 0.0085) * frostMask;
            float2 crystalWarp = (cov.gb * 2.0 - 1.0) * blurR * 0.75;
            float3 blurRgb = 0.25 * (
                SceneCopyTex.SampleLevel(WeatherClampSampler, clamp(uv + crystalWarp + float2( blurR.x,  blurR.y), 0.002, 0.998), 0.0).rgb +
                SceneCopyTex.SampleLevel(WeatherClampSampler, clamp(uv + crystalWarp + float2(-blurR.x,  blurR.y), 0.002, 0.998), 0.0).rgb +
                SceneCopyTex.SampleLevel(WeatherClampSampler, clamp(uv + crystalWarp + float2( blurR.x, -blurR.y), 0.002, 0.998), 0.0).rgb +
                SceneCopyTex.SampleLevel(WeatherClampSampler, clamp(uv + crystalWarp + float2(-blurR.x, -blurR.y), 0.002, 0.998), 0.0).rgb);

            float sparkle = pow(max(cov.a, 0.0), 8.0) * frostMask * (0.35 + 0.85 * flash);
            float3 iceTint = float3(0.72, 0.86, 1.05);
            float3 frosted = lerp(blurRgb, iceTint * (0.42 + 0.35 * dot(blurRgb, float3(0.299, 0.587, 0.114))), saturate(frostMask * 0.58))
                + float3(0.85, 0.94, 1.0) * sparkle;

            outRgb = lerp(outRgb, frosted, frostMask);
        }
    }

    // --- 3. Dust / Sandstorm / Volcanic Ash / Alien Spores: pinned outer-rim grit film (ZERO sideways slide!) ---
    if (gritAmt > 1e-4)
    {
        float2 gritUv = centered * 0.95 + 0.5;
        float4 mac = WeatherMacroLut.SampleLevel(WeatherWrapSampler, gritUv, 0.0);
        float4 cov = WeatherCoverLut.SampleLevel(WeatherWrapSampler, centered * 2.1 + 0.5, 0.0);
        float gritNoise = saturate(mac.g * 0.55 + cov.r * 0.55);

        float gritEdge = smoothstep(0.28, 0.78, radial + (gritNoise - 0.50) * 0.18);
        float gritMask = saturate(gritEdge * gritAmt * (0.45 + 0.55 * gritNoise) * 0.62);

        if (gritMask > 1e-4)
        {
            int arch = (int)(VisorMeta.w + 0.5);
            float3 gritCol = float3(0.72, 0.45, 0.22);
            if (arch == 9)
                gritCol = float3(0.18, 0.17, 0.16);
            else if (arch == 10)
                gritCol = float3(0.24, 0.58, 0.40);

            outRgb = lerp(outRgb, gritCol * (0.55 + 0.25 * gritNoise), gritMask);
        }
    }

    // --- 4. Reentry plasma (1P cockpit): flame tongues licking in from the canopy perimeter, warm ambient glass bounce + soft
    // canopy bloom, and RF comms interference scanlines. The dead-center reticle stays clean: nothing below radial 0.05,
    // flames start at radial 0.24, static at 0.34. plasmaAmt == 0 never reaches this block (bit-exact pass-through above).
    if (plasmaAmt > 1e-4)
    {
        float tSec = VisorMeta.x;
        float angP = radial > 1e-5 ? atan2(centered.y, centered.x) : 0.0;
        float edgeT = smoothstep(0.24, 0.98, radial);

        // 1) Blazing orange-gold animated flame tongues from the perimeter / top & side canopy edges.
        float tongue = 0.5 + 0.5 * sin(angP * 11.0 - tSec * 7.0 + 2.0 * sin(angP * 4.0 + tSec * 3.0));
        float lick = 0.5 + 0.5 * sin(radial * 38.0 - tSec * 26.0 + angP * 3.0);
        float flame = edgeT * edgeT * (0.35 + 0.65 * tongue) * (0.70 + 0.30 * lick);
        float3 flameCol = lerp(float3(1.0, 0.34, 0.05), float3(1.0, 0.78, 0.30), saturate(flame * 1.2))
                        * (2.0 + 4.0 * plasmaAmt);
        outRgb += flameCol * flame * plasmaAmt * 0.95;

        // 2) Warm orange-amber ambient glass bounce / glare + soft radial canopy bloom (0 .. 0.18 peak at plasma == 1).
        float bounceMask = smoothstep(0.05, 0.35, radial);
        float3 warm = float3(1.0, 0.52, 0.16);
        outRgb += warm * (0.06 + 0.12 * plasmaAmt) * plasmaAmt * bounceMask;
        outRgb += warm * (0.35 * plasmaAmt) * edgeT * (0.6 + 0.4 * lick) * 0.5;

        // 3) RF comms interference edge scanlines / flicker once the blackout-class plasma level is reached.
        if (plasmaAmt > 0.30)
        {
            float stat = saturate((plasmaAmt - 0.30) / 0.70);
            float lineId = floor(uv.y * 270.0);
            float tick = floor(tSec * 24.0);
            float h = VisorHash32(float2(lineId + 17.0, tick)).x;
            float staticMask = smoothstep(0.34, 0.60, radial);
            float flicker = (h - 0.5) * 0.30 * stat * staticMask;
            float band = step(0.93, h) * stat * staticMask;
            outRgb = outRgb * (1.0 + flicker) + float3(1.0, 0.55, 0.22) * band * 0.22;
        }
    }

    outRgb = clamp(outRgb, 0.0, 64.0);
    return float4(outRgb, baseScene.a);
}

float4 __pixel_shader(WeatherFullscreenVsOut input) : SV_Target0
{
    return ps_main(input);
}
