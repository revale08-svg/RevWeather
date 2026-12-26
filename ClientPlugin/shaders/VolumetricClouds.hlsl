// RevaleWeather Layer 2a — Half-Res 2x2 Fixed-Pixel Checkerboard Volumetric Cloud Raymarch
// Renders full-screen triangle to half-res (W/2 x H/2) R16G16B16A16_Float RTV.
// Output: rgb = premultiplied scattered HDR cloud radiance, a = opacity (1 - transmittance).
// Uses exact fixed half-res screen coordinates (zero pixel shift / zero side-to-side twitch),
// 2x2 temporal checkerboard updating 100% of pixels every 4 frames, direct zero-step reprojection
// on non-march pixels with instant disocclusion fallback, adaptive marching (Low=36, Balanced=56,
// High=72), 4-step sun Beer-Powder multi-scattering, dual-lobe Henyey-Greenstein phase, and moody
// dark-indigo night clouds with subtle moonlit silver rim (lightning flashes composite statelessly).

#include "CloudCommon.hlsli"

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

struct CloudMarchOut
{
    float4 cloud : SV_Target0;
    float2 aux   : SV_Target1;
};

CloudMarchOut MakeEmptyCloudOut(float curSceneDist)
{
    CloudMarchOut o;
    o.cloud = float4(0.0, 0.0, 0.0, 0.0);
    o.aux = float2(0.0, clamp(curSceneDist, 0.0, 65000.0));
    return o;
}

// Soft G-Buffer terrain contact feathering: density fades to 0 over the last 120 m before opaque geometry,
// so valley mist and orographic cap clouds never show a hard clip seam against rock faces.
float CloudTerrainFeather(bool isSky, float sceneDist, float t)
{
#ifdef CLOUD_DISABLE_TERRAIN_FEATHER
    return 1.0;
#else
    return isSky ? 1.0 : smoothstep(0.0, 120.0, sceneDist - t);
#endif
}

// Does the history aux texel at 'tap' agree with the current pixel's depth class and depth?
bool CloudHistTapAgrees(int2 tap, float curSceneDist, bool isSky)
{
    float2 aux = CloudAuxHistoryTex.Load(int3(tap, 0));
    bool tapSky = (aux.y >= 60000.0);
    if (tapSky != isSky)
        return false;
    return isSky || abs(curSceneDist - aux.y) <= max(min(curSceneDist, aux.y) * 0.12, 8.0);
}

// Bilinear history fetch only when all 4 contributing texels agree in depth; otherwise point-load the
// reprojected texel if it agrees; otherwise reject (ok = false).
float4 CloudSampleHistoryValidated(float2 uv, int2 halfSize, float curSceneDist, bool isSky, out bool ok, out int2 centerHxy)
{
    float2 p = uv * (float2)halfSize;
    centerHxy = clamp((int2)p, int2(0, 0), halfSize - 1);
    float4 result = float4(0.0, 0.0, 0.0, 0.0);
    bool valid = false;

    // On stationary cameras (prevUv within 0.02 half-res texels of the texel center), point-load directly
    // before touching the 2x2 bilinear aux footprint to eliminate DX11 1/256 bilinear bleed and save 4 aux loads.
    float2 centerOff = abs(p - ((float2)centerHxy + 0.5));
    [branch]
    if (centerOff.x < 0.02 && centerOff.y < 0.02 && CloudHistTapAgrees(centerHxy, curSceneDist, isSky))
    {
        result = CloudHistoryTex.Load(int3(centerHxy, 0));
        valid = true;
    }
    else
    {
        float2 pb = p - 0.5;
        int2 i0 = (int2)floor(pb);
        int2 maxT = halfSize - 1;
        bool a0 = CloudHistTapAgrees(clamp(i0, int2(0, 0), maxT), curSceneDist, isSky);
        bool a1 = CloudHistTapAgrees(clamp(i0 + int2(1, 0), int2(0, 0), maxT), curSceneDist, isSky);
        bool a2 = CloudHistTapAgrees(clamp(i0 + int2(0, 1), int2(0, 0), maxT), curSceneDist, isSky);
        bool a3 = CloudHistTapAgrees(clamp(i0 + int2(1, 1), int2(0, 0), maxT), curSceneDist, isSky);
        bool all4 = a0 && a1 && a2 && a3;
        valid = all4;
        [branch]
        if (all4)
        {
            result = CloudHistoryTex.SampleLevel(WeatherClampSampler, uv, 0.0);
        }
        else
        {
            valid = CloudHistTapAgrees(centerHxy, curSceneDist, isSky);
            [branch]
            if (valid)
                result = CloudHistoryTex.Load(int3(centerHxy, 0));
        }
    }
    ok = valid;
    return result;
}

CloudMarchOut ps_main(WeatherFullscreenVsOut inp)
{
    if (CloudPlanetCtr.w < 0.5 || CloudShellParams.w <= 1e-4)
        return MakeEmptyCloudOut(65000.0);

    int2 hxy = (int2)inp.pos.xy;
    int2 fullSize = max((int2)CloudTexSizeParams.xy, int2(1, 1));
    int2 halfSize = max((int2)CloudTexSizeParams.zw, int2(1, 1));

    // Exact fixed screen coordinate per half-res texel (ZERO pixel shifting / ZERO twitch)
    float2 uv = ((float2)hxy + 0.5) / (float2)halfSize;
    int2 fullXy = min(hxy * 2, fullSize - 1);

    float3 rayWorld = WeatherComputeScreenRayWorld(uv);
    float rayScaleSq = dot(rayWorld, rayWorld);
    float rayScale = rayScaleSq > 1e-6 ? sqrt(rayScaleSq) : 1.0;
    float3 rayDir = rayScaleSq > 1e-6 ? (rayWorld / rayScale) : float3(0.0, 0.0, -1.0);

    float rBase = max(CloudShellParams.x, 100.0);
    float rTop = max(CloudShellParams.y, rBase + 200.0);
    float rAnvil = max(CloudShellParams.z, rTop + 100.0);
    float rInner = max(rBase - CLOUD_VIRGA_DROP_METERS, 100.0);
    float rOuter = rAnvil;

    // Full-res opaque depth occlusion (exact 1:1 lock with VolumetricCloudsComposite.hlsl).
    // Use 1e-8 sky threshold (reversed-Z sky is exact 0.0), and classify opaque hits strictly beyond
    // this planet's outer cloud shell exit (e.g. a distant 52 km planet/moon) as effectiveSky so they
    // never trigger false depth-edge cliffs or dark rim rings in temporal reprojection.
    float outShell0, outShell1;
    bool hitOuterShell = IntersectSphereInterval(-CloudPlanetCtr.xyz, rayDir, rOuter, outShell0, outShell1);
    float farSkyCutoff = (hitOuterShell && outShell1 > 0.0) ? (outShell1 + 140.0) : 1e9;

    float hwDepth = DepthSrc.Load(int3(fullXy, 0));
    bool rawIsSky = (hwDepth <= 1e-8);
    float rawSceneDist = rawIsSky ? 1e6 : min(max(WeatherLinearizeDepth(clamp(hwDepth, 1e-8, 1.0)) * rayScale, 0.0), 1e6);
    bool isSky = rawIsSky || (rawSceneDist > farSkyCutoff);
    float sceneDist = isSky ? 1e6 : rawSceneDist;
    // Keep 65000.0 strictly reserved as the sky sentinel (prevWasSky >= 60000.0) so distant
    // orbital planet terrain (> 60 km) never triggers false sky/terrain temporal disocclusion!
    float curSceneDist = isSky ? 65000.0 : clamp(sceneDist, 0.0, 55000.0);

    float blockNearestHw;
    bool blockAnySky;
    bool hasDepthEdge;
    bool hasNearFgBlock;
    HalfResBlockDepthInfoEx(hxy, fullSize, rayScale, farSkyCutoff, blockNearestHw, blockAnySky, hasDepthEdge, hasNearFgBlock);

    // Air-tight foreground cutoff (3rd-person astronaut / cockpit frames < 14 m):
    // return exact 0 cloud + foreground aux depth BEFORE reprojection or raymarching!
    if (!isSky && sceneDist < 14.0)
        return MakeEmptyCloudOut(curSceneDist);

    // Scale max march distance dynamically with orbital camera distance so high orbit (80..600+ km)
    // never hard-clips the far planet limb, and ramp orbital limb/detail smoothing continuously across 12..42 km alt.
    float camDistFromCtr = CloudBasisUp.w > 1.0 ? CloudBasisUp.w : length(CloudPlanetCtr.xyz);
    float orbitalMaxDist = max(160000.0, camDistFromCtr + rOuter * 1.15);
    float maxMarchDist = min(sceneDist, orbitalMaxDist);
    float orbitView = CloudComputeOrbitView(camDistFromCtr, rBase, rAnvil);

    float2 iv0, iv1;
    int ivCount = ComputeCloudShellIntervals(CloudPlanetCtr.xyz, rayDir, rInner, rOuter, maxMarchDist, iv0, iv1);

    // Foreground geometry strictly below inner shell or orbital deep space -> exact 0 (zero ghost bleed)
    if (ivCount == 0)
        return MakeEmptyCloudOut(curSceneDist);

    // Cap long horizon chord length to keep step resolution sharp without losing silhouette depth
    float len0 = min(iv0.y - iv0.x, 65000.0);
    iv0.y = iv0.x + len0;
    float len1 = (ivCount > 1) ? min(iv1.y - iv1.x, 45000.0) : 0.0;
    if (ivCount > 1) iv1.y = iv1.x + len1;

    float totalLen = len0 + len1;
    if (totalLen <= 1.0)
        return MakeEmptyCloudOut(curSceneDist);

    float shellMidDist = iv0.x + len0 * 0.5;
    float camMove = length(CloudCameraDelta.xyz);
    float moveRatio = camMove / max(shellMidDist, 120.0);

    // Real previous cloud hit distance from MRT CloudAuxHistoryTex (t79); in orbit (> 59 km),
    // prefer the exact analytic shell midpoint so FP16 aux clamping never skews reprojection.
    float2 prevAuxSelf = CloudAuxHistoryTex.Load(int3(hxy, 0));
    // In-cloud 3P astronaut anti-ghosting: if this half-res pixel held near-foreground geometry (< 25 m)
    // last frame and now sees open cloud/sky/distant terrain (> 25 m), NEVER fall back to shellMidDist
    // reprojection (which jumps past the narrow astronaut silhouette and bleeds stale behind-astronaut history).
    bool uncoveredNearFg = (curSceneDist > 25.0) && (prevAuxSelf.y > 0.05 && prevAuxSelf.y < 25.0);
    float reprojDist = (prevAuxSelf.x > 10.0 && prevAuxSelf.x < 59000.0) ? prevAuxSelf.x : shellMidDist;

    // 2x2 temporal checkerboard gate: 1 of 4 pixels marches per steady frame, 3 of 4 reproject if valid.
    int2 cb = clamp((int2)CloudJitterParams.xy, int2(0, 0), int2(1, 1));
    float historyBlend = saturate(CloudJitterParams.z);
    bool isMarchPixel = (historyBlend <= 0.01)
        || (((hxy.x & 1) == cb.x) && ((hxy.y & 1) == cb.y))
        || (moveRatio > 0.00020)
        || hasDepthEdge
        || uncoveredNearFg;

    bool prevUvValid = false;
    float2 prevUvFast = float2(-1.0, -1.0);
    float2 prevAuxPt = float2(0.0, 0.0);
    bool depthDisocc = true;
    bool neighborDisocc = false;

    if (historyBlend > 0.01)
    {
        float3 prevPosFast = CloudDriftReproject(reprojDist * rayDir) + CloudCameraDelta.xyz;
        float4 prevClipFast = mul(float4(prevPosFast, 1.0), CloudPrevViewProj);
        if (prevClipFast.w > 1e-4)
        {
            float2 prevNdcFast = prevClipFast.xy / prevClipFast.w;
            prevUvFast = float2(prevNdcFast.x * 0.5 + 0.5, 0.5 - prevNdcFast.y * 0.5);
            prevUvValid = (prevUvFast.x > 0.003 && prevUvFast.x < 0.997 && prevUvFast.y > 0.003 && prevUvFast.y < 0.997);
        }

        if (prevUvValid)
        {
            int2 prevHxy = clamp((int2)(prevUvFast * (float2)halfSize), int2(0, 0), halfSize - 1);
            prevAuxPt = CloudAuxHistoryTex.Load(int3(prevHxy, 0));
            bool prevWasSky = (prevAuxPt.y >= 60000.0);
            depthDisocc = uncoveredNearFg
                || (isSky != prevWasSky)
                || (curSceneDist > 25.0 && prevAuxPt.y > 0.05 && prevAuxPt.y < 25.0)
                || (!isSky && abs(curSceneDist - prevAuxPt.y) > max(curSceneDist, prevAuxPt.y) * 0.15 + 15.0);

            // Depth cliffs on all 4 half-res neighbors (pine needles / astronaut silhouettes / ridge steps),
            // classifying distant planets beyond farSkyCutoff identically to sky, plus branchless prev near-fg min.
            // Keep [loop] instead of [unroll] so FXC O3 does not explode SSA CFG before the 60-step raymarcher.
            float minPrevNbDepth = 65000.0;
            static const int2 kNbOff[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
            [loop]
            for (int ni = 0; ni < 4; ni++)
            {
                int2 nh = clamp(hxy + kNbOff[ni], int2(0, 0), halfSize - 1);
                int2 nFull = min(nh * 2, fullSize - 1);
                float nHw = DepthSrc.Load(int3(nFull, 0));
                float nRawDist = (nHw <= 1e-8) ? 1e6 : (WeatherLinearizeDepth(clamp(nHw, 1e-8, 1.0)) * rayScale);
                bool nSky = (nHw <= 1e-8) || (nRawDist > farSkyCutoff);
                float nDepth = nSky ? 65000.0 : clamp(nRawDist, 0.0, 55000.0);
                bool distantMountain = isSky && !nSky && nDepth >= 1500.0;
                if (!distantMountain && (nSky != isSky || (!isSky && abs(curSceneDist - nDepth) > max(min(curSceneDist, nDepth) * 0.12, 8.0))))
                    neighborDisocc = true;

                int2 pnh = clamp(prevHxy + kNbOff[ni], int2(0, 0), halfSize - 1);
                float prevNbDepth = CloudAuxHistoryTex.Load(int3(pnh, 0)).y;
                minPrevNbDepth = min(minPrevNbDepth, prevNbDepth > 0.05 ? prevNbDepth : 65000.0);
            }
            if (curSceneDist > 25.0 && minPrevNbDepth < 25.0)
                neighborDisocc = true;
        }
    }
    float uvMotionPx = prevUvValid ? length((prevUvFast - uv) * (float2)halfSize) : 0.0;
    // Bypass 2x2 checkerboard reuse during camera pans (> 0.75 half-res px, safely above TAAU Halton <= 0.50),
    // WITHOUT dropping temporal accumulation weight on pure rotational pans (exact reprojection!).
    bool panSlides = uvMotionPx > 0.75;
    isMarchPixel = isMarchPixel || panSlides;

    // Disable ONLY the 3-of-4 zero-march shortcut on fast translation (no checkerboard drag),
    // while keeping smooth velocity-tapered post-march temporal stabilization active (no binary cliff on thin wisps).
    bool translationSlides = moveRatio > 0.00020;
    bool allowPostTemporal = (historyBlend > 0.01) && prevUvValid && !depthDisocc && !neighborDisocc
        && !(isSky ? hasNearFgBlock : hasDepthEdge);
    bool allowFastReproject = allowPostTemporal && !translationSlides && !panSlides;

    if (!isMarchPixel && allowFastReproject)
    {
        bool repOk;
        int2 repHxy;
        float4 reprojected = CloudSampleHistoryValidated(prevUvFast, halfSize, curSceneDist, isSky, repOk, repHxy);
        if (repOk)
        {
            float nearFadeRep = isSky ? 1.0 : smoothstep(14.0, 32.0, sceneDist);
            reprojected *= nearFadeRep;
            CloudMarchOut repOut;
            repOut.cloud = float4(clamp(reprojected.rgb, 0.0, 96.0), saturate(reprojected.a));
            float repHit = (prevAuxPt.x > 10.0) ? prevAuxPt.x : ((prevAuxSelf.x > 10.0) ? prevAuxSelf.x : 0.0);
            repOut.aux = float2(clamp(repHit, 0.0, 65000.0), curSceneDist);
            return repOut;
        }
    }

    float3 planetUp = CloudSafeNorm(CloudBasisUp.xyz, float3(0.0, 1.0, 0.0));
    float3 sunCol = max(FogParams0.xyz, float3(0.0, 0.0, 0.0));
    if (dot(sunCol, sunCol) < 1e-6)
        sunCol = float3(1.0, 0.98, 0.94);

#ifndef SHADER_WARP_TEST
    // Match SE 1.211's exact Lambertian snow/terrain HDR scale: directionalLightColor * diffuseFactor / PI
    float3 rawSeSun = max(frame_.Light.directionalLightColor, float3(0.0, 0.0, 0.0))
                    * max(frame_.Light.directionalLightDiffuseFactor, 0.5);
    float3 seSunIrr = rawSeSun * 0.31830989; // 1 / PI -> sunlit white cloud matches sunlit snow (~10-16 HDR at SunIntensity=50!)
    float seAmbFactor = max(frame_.Light.ambientDiffuseFactor, 0.25);
    float3 sunDir = CloudSafeNorm(-frame_.Light.directionalLightVec, CloudSafeNorm(ws_sunFlash.xyz, planetUp));
#else
    float3 seSunIrr = sunCol * 3.2;
    float seAmbFactor = 1.0;
    float3 sunDir = CloudSafeNorm(ws_sunFlash.xyz, planetUp);
#endif
    float sunLuma = clamp(dot(seSunIrr, float3(0.2126, 0.7152, 0.0722)), 0.35, 24.0);

    float3 cloudTint = max(CloudTintParams.rgb, float3(0.05, 0.05, 0.05));
    float cosTheta = dot(rayDir, sunDir);

    float quality = CloudLookParams.w;
    int baseMaxSteps = (quality < 0.5) ? 32 : ((quality < 1.5) ? 40 : 48);
    float farOrbitStepScale = lerp(1.0, 0.65, smoothstep(rAnvil * 2.5, rAnvil * 5.0, camDistFromCtr));
    int maxSteps = max(20, (int)(baseMaxSteps * farOrbitStepScale + 0.5));

    // Pre-compute planet spin trig ONCE per pixel
    float driftAngle = CloudCameraDelta.w;
    float sinD, cosD;
    sincos(driftAngle, sinD, cosD);

    float shellSpan = max(rTop - rBase, 300.0);
    float lightStepScale = clamp(shellSpan * 0.11, 75.0, 210.0);
    // Calibrated 4-tap optical-depth weights (sum=4.14 matching proven 6-tap 4.16 integral at 3.75x fewer 3D fetches!)
    static const float kSunOffsets[4]     = { 0.14, 0.44, 1.10, 2.55 };
    static const float kSunStepWeights[4] = { 0.28, 0.56, 1.15, 2.15 };
    static const float kExtinction = 0.0145;

    float3 accumRadiance = float3(0.0, 0.0, 0.0);
    float transmittance = 1.0;
    float hitDistAccum = 0.0;
    float hitWeightAccum = 0.0;

    g_cloudSunPattern = CloudRotateDrift(sunDir, sinD, cosD);
    float baseStep = max(totalLen / (float)maxSteps, 20.0);
    // Static 64x64 toroidal Ulichney Void-and-Cluster blue-noise dither (stage-scoped t85):
    // Combined with 26..55 m distance-adaptive near stepping and sky-only 5-tap cross-bilateral smoothing,
    // static blue noise delivers ZERO temporal flickering/buzzing during both hover AND high-speed flight
    // AND ZERO diagonal IGN striping!
    float noiseSeed = CloudOrderedDither(hxy, 0.0);

    // Distance-adaptive geometric step parameters (Schneider, Nubis Cubed, SIGGRAPH 2023):
    // Keeps step size tiny (26..55 m) right in front of the flying camera even on a 65 km horizon ray,
    // eliminating the 1,354 m near-cloud step-skipping flicker completely at ZERO extra GPU cost!
    float nearMinDt = (quality < 0.5) ? 42.0 : ((quality < 1.5) ? 32.0 : 26.0);
    float geomGrowth = (quality < 0.5) ? 0.082 : ((quality < 1.5) ? 0.062 : 0.052);

    // E3: storm/front state hoisted out of the inner loop (piecewise-linear between refresh points;
    // never evaluated at all when no sphere, front, storm formation or manual surge exists).
    bool stormPossible = CloudStormPossible();
    float stormSpacing = stormPossible ? CloudStormRefreshSpacing() : 1.0e9;
    CloudStormModCache stormA = CloudZeroStormCache();
    CloudStormModCache stormB = stormA;
    float stormTA = 0.0;
    float stormTB = 0.0;

    // E2: 3-tap (entry/mid/exit) weather-map pre-loop early-out. Exact when the fair deck is globally zero;
    // map-based empty skip is surface-only (orbitView <= 1e-3) because orbital Rossby belt modulation can
    // lift coverage inside storm tracks above the surface-baked CloudWeatherMap.R bound on Clear/Partly skies.
    bool useWeatherMapSkip = (orbitView <= 1e-3);
    if (!stormPossible)
    {
        bool fairDeckZero = saturate(CloudLookParams.x + CloudLookParams.y) <= 0.005;
        if (fairDeckZero)
            return MakeEmptyCloudOut(curSceneDist);
        bool anyCandidate = !useWeatherMapSkip || totalLen > 7200.0;
        if (!anyCandidate)
        {
            [loop]
            for (int pi = 0; pi < ivCount; pi++)
            {
                float2 piv = (pi == 0) ? iv0 : iv1;
                float covMax3 = max(CloudWeatherMapCoverage(piv.x * rayDir, sinD, cosD),
                                max(CloudWeatherMapCoverage((0.5 * (piv.x + piv.y)) * rayDir, sinD, cosD),
                                    CloudWeatherMapCoverage(piv.y * rayDir, sinD, cosD)));
                anyCandidate = anyCandidate || (covMax3 > CLOUD_EMPTY_COVERAGE);
            }
        }
        if (!anyCandidate)
            return MakeEmptyCloudOut(curSceneDist);
    }

    [loop]
    for (int ivIdx = 0; ivIdx < ivCount; ivIdx++)
    {
        if (transmittance < 0.03)
            break;

        float2 iv = (ivIdx == 0) ? iv0 : iv1;
        float tStart = iv.x;
        float tEnd = iv.y;
        if (tEnd <= tStart + 1.0)
            continue;

        int ivSteps = (ivCount == 1) ? maxSteps : max(8, (int)((tEnd - tStart) / baseStep + 1.0));
        ivSteps = min(ivSteps, maxSteps);
        float dtUniform = (tEnd - tStart) / (float)ivSteps;
        float farDtCap = (quality < 0.5) ? 1300.0 : ((quality < 1.5) ? 1100.0 : 950.0);
        float maxFarDt = min(max(dtUniform * 1.15, nearMinDt), farDtCap);

        float dtInit = min(dtUniform, clamp(nearMinDt + tStart * geomGrowth, nearMinDt, maxFarDt));
        // Keep full 0..1 toroidal 64x64 blue-noise start dither (cutting dither amplitude introduces
        // grazing-silhouette slice striations on 5.5 km anvil edges; longitudinal Nyquist shapeMip eliminates distant boiling).
        float t = tStart + noiseSeed * dtInit;
        float prevEmptyT = tStart;
        bool hadEmptySample = false;
        bool inCloud = false;
        int emptyStreak = 0;
        int fineStepsLeft = 0;

        if (stormPossible)
        {
            stormTA = tStart;
            stormTB = min(tStart + stormSpacing, tEnd);
            stormA = CloudZeroStormCache();
            CloudEvalStormCache(tStart * rayDir, stormA);
            stormB = CloudZeroStormCache();
            CloudEvalStormCache(stormTB * rayDir, stormB);
        }

        // E4: coarse-to-fine (surface-only; orbital short chords stay in fine mode to match Rossby belts).
        bool fineMode = !useWeatherMapSkip
            || CloudWeatherMapCoverage(t * rayDir, sinD, cosD) > CLOUD_EMPTY_COVERAGE
            || stormA.stormCovBoost > CLOUD_EMPTY_COVERAGE
            || stormA.virgaBoost > 0.42;
        float fineUntil = t + clamp(t * 0.085, 240.0, 1600.0);

        [loop]
        for (int s = 0; s < 84; s++)
        {
            if (t >= tEnd || transmittance < 0.03)
                break;

            float dtLocal = min(dtUniform, clamp(nearMinDt + t * geomGrowth, nearMinDt, maxFarDt));
            float dtCoarse = max(clamp(t * 0.085, 240.0, 1600.0), dtLocal);

            CloudStormModCache stormCache = stormA;
            if (stormPossible)
            {
                if (t > stormTB && stormTB < tEnd)
                {
                    if (t > stormTB + stormSpacing)
                    {
                        stormTA = t;
                        stormA = CloudZeroStormCache();
                        CloudEvalStormCache(t * rayDir, stormA);
                    }
                    else
                    {
                        stormA = stormB;
                        stormTA = stormTB;
                    }
                    stormTB = min(stormTA + stormSpacing, tEnd);
                    stormB = CloudZeroStormCache();
                    CloudEvalStormCache(stormTB * rayDir, stormB);
                }
                stormCache = CloudLerpStorm(stormA, stormB, saturate((t - stormTA) / max(stormTB - stormTA, 1.0)));
            }

            if (!fineMode)
            {
                // Coarse empty-space stride sampling ONLY the 2D weather map (+ hoisted storm envelope)
                float tN = min(t + dtCoarse, tEnd);
                float tMid = min(t + 0.5 * dtCoarse, tEnd);
                float stormMax = max(stormA.stormCovBoost, stormB.stormCovBoost);
                float virgaMax = max(max(stormA.virgaBoost, stormB.virgaBoost), stormMax);
                bool candidate = CloudWeatherMapCoverage(tN * rayDir, sinD, cosD) > CLOUD_EMPTY_COVERAGE
                    || CloudWeatherMapCoverage(tMid * rayDir, sinD, cosD) > CLOUD_EMPTY_COVERAGE
                    || stormMax > CLOUD_EMPTY_COVERAGE
                    || virgaMax > 0.42;
                if (candidate)
                {
                    // Keep the current coarse anchor. The first fine sample is evaluated at t,
                    // preventing neighboring pixels from entering fine mode hundreds of metres apart.
                    prevEmptyT = t;
                    fineMode = true;
                    fineUntil = tN + dtCoarse;
                    emptyStreak = 0;
                }
                else
                {
                    prevEmptyT = t;
                    hadEmptySample = true;
                    t = tN;
                }
                continue;
            }

            float3 pos = t * rayDir;
            float hFrac;
            float dens = SampleCloudDensityCore(pos, inCloud, stormCache, sinD, cosD, t, dtLocal, orbitView, rayDir, hFrac)
                       * CloudTerrainFeather(isSky, sceneDist, t);
            if (stormCache.mapCoverage > CLOUD_EMPTY_COVERAGE || stormCache.stormCovBoost > CLOUD_EMPTY_COVERAGE)
                fineUntil = max(fineUntil, t + dtCoarse);

            if (dens > 1e-3)
            {
                if (!inCloud)
                {
                    // Refine from the last evaluated empty position when entering from empty air
                    // (avoiding up to 1.30*dtLocal overshoot); preserve blue-noise phase if already inside cloud at tStart.
                    if (hadEmptySample && prevEmptyT < t)
                    {
                        float backT = lerp(prevEmptyT, t, 0.35);
                        t = max(tStart, min(backT, t));
                        pos = t * rayDir;
                    }
                    inCloud = true;
                    emptyStreak = 0;
                    fineStepsLeft = 4;
                    dens = SampleCloudDensityCore(pos, true, stormCache, sinD, cosD, t, dtLocal, orbitView, rayDir, hFrac)
                         * CloudTerrainFeather(isSky, sceneDist, t);
                }
                else
                {
                    emptyStreak = 0;
                }

                float stormDark = stormCache.stormDarken;
                float3 frontTint = stormCache.frontTint;
                float frontTintW = stormCache.frontTintWeight;

                float curStride = (fineStepsLeft > 0) ? (dtLocal * 0.5) : dtLocal;
                if (dens > 1e-4)
                {
                    float dtStep = min(curStride, tEnd - t);
                    float sigmaT = dens * kExtinction;

                    // Physical Kasten-Young air-mass sunset extinction (zenith white -> golden hour -> fiery amber-crimson)
                    float3 localUp = CloudSafeNorm(pos - CloudPlanetCtr.xyz, planetUp);
                    float sunElev = dot(localUp, sunDir);
                    float dayFactor = smoothstep(-0.14, 0.22, sunElev);
                    float sunsetWeight;
                    float3 atmoSunTint = ComputeAtmosphericSunTint(sunElev, sunsetWeight);
                    float3 effectiveSunIrr = seSunIrr * atmoSunTint;

                    // 4-tap ultra-fast sun-light transmittance march (2 fetches/tap = 8 fetches vs 30 previously!).
                    // At grazing horizon sun angles (dawn/dusk), gently lift the light-march ray upward (Nubis/RDR2
                    // grazing-sun stability bias) so horizontal taps don't strobe across discrete cloud turrets!
                    float3 lightMarchDir = CloudSafeNorm(sunDir + localUp * (0.14 * sunsetWeight), sunDir);
                    float sunTau = 0.0;
                    [unroll]
                    for (int ls = 0; ls < 4; ls++)
                    {
                        float3 lPos = pos + lightMarchDir * (kSunOffsets[ls] * lightStepScale);
                        float lDens = SampleCloudDensityLightTap(lPos, stormCache, sinD, cosD, t, max(dtLocal, lightStepScale), orbitView);
                        sunTau += lDens * kExtinction * (kSunStepWeights[ls] * lightStepScale);
                    }
                    // Slightly softer orbital self-extinction (0.92x) keeps sunlit satellite cloud tops crisp luminous
                    // snow-white instead of dull grey-beige or muddy dark maroon at the terminator.
                    // the relief's own shade: a fold turned from the sun is a few optical depths deeper than its neighbour
                    float effSunTau = sunTau * lerp(1.0, 0.92, orbitView) + max(g_cloudBump * 8.0 * smoothstep(0.04, 0.45, dens), -0.6 * sunTau);      // (a rim has no far side to be in the shade of)
                    // under a storm the sun has already crossed kilometres of anvil and deck that the short taps do not reach: thin places in the base
                    // are a little lighter, not lamps (its top stands in the sun)
                    effSunTau = max(effSunTau, 3.4 * stormDark * (1.0 - smoothstep(0.30, 0.62, hFrac)));
                    effSunTau = max(effSunTau, 0.0);

                    // 4-octave energy-conserving multi-scattering (Nubis / Wrenninge) with strong sun-to-shadow dynamic range
                    float powderMix = saturate(0.5 - 0.5 * cosTheta) * 0.78 + 0.22;
                    float powder0 = lerp(1.0, 1.0 - 0.52 * exp(-effSunTau * 1.8), powderMix);
                    float msEnergy = 0.0;
                    float octA = 1.0;
                    float octB = 1.0;
                    float octC = 1.0;
                    [unroll]
                    for (int oct = 0; oct < 4; oct++)
                    {
                        float pOct = lerp(
                            CloudHenyeyGreenstein(cosTheta, -0.25 * octC),
                            CloudHenyeyGreenstein(cosTheta, 0.84 * octC),
                            0.74);
                        float term = octA * exp(-effSunTau * octB) * pOct;
                        if (oct == 0)
                            term *= powder0;
                        msEnergy += term;
                        octA *= 0.48;
                        octB *= 0.45;
                        octC *= 0.50;
                    }
                    // Dedicated silver/golden-lining rim near the sun while thick cloud cores drop into crisp shadows
                    // Softened exponent at grazing sunset prevents twilight edge strobing across 4-frame checkerboard.
                    float rimExp = lerp(1.35, 1.05, sunsetWeight);
                    float rimGlow = exp(-effSunTau * rimExp) * pow(saturate(cosTheta), 10.0) * 1.75;
                    float scatterNorm = min(13.8 * msEnergy + rimGlow, 6.0);

                    float3 directSun = effectiveSunIrr * (dayFactor * scatterNorm);

                    // Luminous Rayleigh sky-blue ambient on cloud undersides & shaded sides (eliminates muddy brown daytime bases)
                    float3 daySkyCol = lerp(float3(0.26, 0.46, 0.84), float3(0.20, 0.24, 0.46), sunsetWeight * 0.78);
                    float orbitNightAtten = lerp(1.0, lerp(0.16, 1.0, smoothstep(-0.18, 0.10, sunElev)), orbitView);
                    float3 skyAmb = lerp(
                        float3(0.007, 0.011, 0.022) * orbitNightAtten,
                        daySkyCol * (sunLuma * lerp(0.30, 0.29, orbitView) * seAmbFactor),
                        dayFactor);
                    float3 dayGroundCol = lerp(float3(0.21, 0.35, 0.52), float3(0.36, 0.25, 0.24), sunsetWeight * 0.55);
                    float3 groundBounce = lerp(
                        float3(0.004, 0.006, 0.010) * orbitNightAtten,
                        dayGroundCol * (sunLuma * 0.17 * seAmbFactor),
                        dayFactor);
                    // (attenuated from orbit looking down; sunsetWeight^2 keeps mid-afternoon bases crisp blue-white while true sunsets glow gold)
                    float3 warmUnderGlow = float3(1.0, 0.48, 0.18)
                                         * (sunsetWeight * sunsetWeight * dayFactor * (1.0 - orbitView * 0.88)
                                            * smoothstep(0.55, 0.0, hFrac)
                                            * (0.35 + 0.65 * saturate(cosTheta))
                                            * exp(-effSunTau * 0.35)
                                            * (sunLuma * 0.62));
                    float3 moonRim = float3(0.020, 0.030, 0.050)
                                   * smoothstep(0.45, 1.0, hFrac)
                                   * (1.0 - dayFactor)
                                   * exp(-effSunTau * 0.5)
                                   * lerp(1.0, 0.14, orbitView);
                    float3 ambient = lerp(groundBounce, skyAmb, saturate(hFrac * 0.78 + 0.22))
                                   * (0.56 + 0.44 * exp(-effSunTau * 0.35)) * (1.0 - 0.42 * g_cloudCrevice * smoothstep(0.02, 0.30, dens))
                                   + warmUnderGlow
                                   + moonRim;

                    // Physically realistic storm albedo: dark brooding bases from below, bright sunlit convective
                    // anvil tops from above/orbit (while preserving chromatic dust/sand/alien/ash storm hues!).
                    float topLitFactor = smoothstep(0.32, 0.84, hFrac) * saturate(dayFactor);
                    float topBrighten = topLitFactor * lerp(0.35, 0.90, orbitView);
                    float frontChroma = max(frontTint.r, max(frontTint.g, frontTint.b)) - min(frontTint.r, min(frontTint.g, frontTint.b));
                    float neutralFront = 1.0 - smoothstep(0.08, 0.24, frontChroma);
                    float3 orbitalFrontTint = lerp(frontTint, max(frontTint, cloudTint * 0.92), topBrighten * neutralFront);
                    float3 baseTint = lerp(cloudTint, orbitalFrontTint, saturate(frontTintW * 0.72));
                    float effStormDark = stormDark * lerp(1.0, 0.26, topBrighten);
                    float3 albedo = baseTint * lerp(float3(1.0, 1.0, 1.0), float3(0.42, 0.46, 0.54), effStormDark);

                    // Instantaneous lightning flashes are applied statelessly in VolumetricCloudsComposite.hlsl
                    // so transient flashes NEVER bake into CloudHistoryTex (eliminating nested border L-frames,
                    // 3P astronaut disocclusion wakes, and post-flash depth-edge charcoal outlines).
                    // Luminous golden-peach orbital terminator top-scatter + subtle PUL-61 NaN-safe oblique Rayleigh limb
                    float3 orbitTermGlow = float3(1.0, 0.64, 0.30)
                        * (sunsetWeight * dayFactor * orbitView * smoothstep(0.20, 0.88, hFrac)
                           * (0.20 + 0.28 * saturate(cosTheta)) * exp(-effSunTau * 0.25) * sunLuma);
                    float muView = saturate(dot(localUp, -rayDir));
                    float oneMinusMu = saturate(1.0 - muView);
                    float orbitRayleigh = orbitView * dayFactor * (oneMinusMu * oneMinusMu * sqrt(max(oneMinusMu, 1e-6))) * 0.26;
                    float3 sampleScat = albedo * (directSun + ambient + orbitTermGlow);
                    sampleScat = lerp(sampleScat, float3(0.32, 0.56, 0.94) * (sunLuma * 0.26 * dayFactor), orbitRayleigh);

                    // Analytical step integration (Frostbite / Hillaire energy-conserving formulation)
                    float stepTrans = exp(-sigmaT * dtStep);
                    float3 integScat = sampleScat * (1.0 - stepTrans);
                    accumRadiance += transmittance * integScat;

                    float hitW = transmittance * (1.0 - stepTrans);
                    hitDistAccum += t * hitW;
                    hitWeightAccum += hitW;
                    transmittance *= stepTrans;
                }

                t += curStride;
                if (fineStepsLeft > 0) fineStepsLeft--;
            }
            else
            {
                if (inCloud)
                {
                    emptyStreak++;
                    float opEst = saturate(1.0 - transmittance);
                    int emptyNeed = (opEst > 0.003 && opEst < 0.25) ? 3 : 2;
                    if (emptyStreak >= emptyNeed)
                    {
                        inCloud = false;
                        fineStepsLeft = 0;
                    }
                }
                // Record the exact empty sample before advancing. Respect active entry fineStepsLeft so
                // bisected front-face steps stay at 0.5*dtLocal and never leap past the detected cloud edge.
                prevEmptyT = t;
                hadEmptySample = true;
                float emptyStride = inCloud ? ((fineStepsLeft > 0) ? (dtLocal * 0.5) : dtLocal) : (dtLocal * 1.30);
                if (inCloud && fineStepsLeft > 0) fineStepsLeft--;
                t += emptyStride;
                // E4: drop back to coarse stepping once past the candidate region (surface-only)
                if (useWeatherMapSkip && !inCloud && t >= fineUntil)
                    fineMode = false;
            }
        }
    }

    if (transmittance < 0.03)
        transmittance = 0.0;

    float opacity = saturate(1.0 - transmittance);
    // A grazing chord remains opaque even after density attenuation: fade its premultiplied output instead.
    float orbitLimbW = CloudComputeOrbitLimbWeight(camDistFromCtr, rBase, rAnvil);
    if (orbitLimbW > 1e-3 && isSky)
    {
        float rLimbSolid = CloudResolveSolidRadius(rBase, rTop);
        float3 ocPost = -CloudPlanetCtr.xyz;
        float bPost = dot(ocPost, rayDir);
        float3 pPeri = ocPost + rayDir * max(-bPost, 0.0);
        float rMinPost = length(pPeri);
        float innerOff, heightRange;
        if (CloudDecodeOrographic(innerOff, heightRange) && heightRange > 10.0 && rMinPost > 100.0)
            rLimbSolid = max(rLimbSolid, rBase + CloudTerrainRelBase(pPeri / rMinPost, innerOff, heightRange));
        float postDiscFade = CloudOrbitalDiscLimbFade(rMinPost, rLimbSolid);
        float postLimbEnvelope = lerp(1.0, postDiscFade, orbitLimbW);
        accumRadiance *= postLimbEnvelope;
        opacity *= postLimbEnvelope;
    }
    float outHitDist = (opacity > 1e-3 && hitWeightAccum > 1e-4) ? (hitDistAccum / hitWeightAccum) : 0.0;
    float meanHitDist = (outHitDist > 10.0) ? outHitDist : reprojDist;

    // Physical Rayleigh + warm golden-hour Mie aerial perspective on distant horizon clouds (10..55 km),
    // smoothly rolled off across rAnvil..rAnvil*1.15 so climbs never pop from 0.55 to 0.0 in one frame.
    if (opacity > 1e-4 && camDistFromCtr < rAnvil * 1.15)
    {
        float aerialFade = smoothstep(9000.0, 50000.0, meanHitDist) * 0.66
                         * (1.0 - smoothstep(rAnvil, rAnvil * 1.15, camDistFromCtr));
        float camSunElev = dot(planetUp, sunDir);
        float camDay = smoothstep(-0.14, 0.22, camSunElev);
        float camSunset;
        float3 camSunTint = ComputeAtmosphericSunTint(camSunElev, camSunset);
        float3 rayleighHaze = lerp(float3(0.30, 0.50, 0.86), float3(0.24, 0.30, 0.54), camSunset * 0.78);
        float3 mieHaze = camSunTint * lerp(float3(1.0, 0.82, 0.58), float3(1.15, 0.52, 0.16), camSunset)
                       * (pow(saturate(cosTheta), 2.5) * (0.45 + 1.15 * camSunset));
        float3 dayHorizon = (rayleighHaze + mieHaze) * (sunLuma * 0.22);
        float3 horizonCol = lerp(float3(0.006, 0.010, 0.020), dayHorizon, camDay);
        accumRadiance = lerp(accumRadiance, horizonCol * opacity, aerialFade);
    }

    float4 curCloud = float4(clamp(accumRadiance, 0.0, 96.0), opacity);

    // Smooth near-object fade [14..32 m] when flying inside a cloud so 3P astronaut stays clean
    if (!isSky)
    {
        float nearFade = smoothstep(14.0, 32.0, sceneDist);
        curCloud *= nearFade;
    }

    // Bauer (RDR2 SIGGRAPH 2019) smooth temporal accumulation with continuous velocity taper
    // (zero binary translationSlides cliff on thin wisps, depth-edge safe across trees/ridges).
    [branch]
    if (allowPostTemporal)
    {
        float3 prevPosCamRel = CloudDriftReproject(meanHitDist * rayDir) + CloudCameraDelta.xyz;
        float4 prevClip = mul(float4(prevPosCamRel, 1.0), CloudPrevViewProj);
        if (prevClip.w > 1e-4)
        {
            float2 prevNdc = prevClip.xy / prevClip.w;
            float2 prevUv = float2(prevNdc.x * 0.5 + 0.5, 0.5 - prevNdc.y * 0.5);
            if (prevUv.x > 0.002 && prevUv.x < 0.998 && prevUv.y > 0.002 && prevUv.y < 0.998)
            {
                bool histOk;
                int2 mPrevHxy;
                float4 prevCloud = CloudSampleHistoryValidated(prevUv, halfSize, curSceneDist, isSky, histOk, mPrevHxy);
                if (histOk)
                {
                    float alphaJump = abs(curCloud.a - prevCloud.a);
                    float3 lumaWeights = float3(0.2126, 0.7152, 0.0722);
                    float curLuma = dot(curCloud.rgb, lumaWeights);
                    float prevLuma = dot(prevCloud.rgb, lumaWeights);
                    float lumaJump = abs(curLuma - prevLuma) / max(max(curLuma, prevLuma), 0.25);
                    // Keep strong temporal accumulation (0.80) during pure rotational pans where CloudPrevViewProj
                    // reprojection is exact (averaging across 4-5 blue-noise texels to kill screen-door shimmer!);
                    // taper gently (0.80 -> 0.52) ONLY under real translation parallax (moveRatio).
                    float parallaxT = smoothstep(0.0004, 0.0060, moveRatio);
                    float baseBlend = lerp(0.80, 0.52, parallaxT);
                    // Deadband 0.04 on alphaJump lets small per-frame step-dither variance average out smoothly
                    // while still rejecting genuine disocclusion/silhouette ghosts.
                    float lumaReject = 0.20;
                    float antiGhostFactor = (1.0 - saturate((alphaJump - 0.04) * 1.5) * 0.45)
                                          * (1.0 - saturate((lumaJump - 0.45) * 0.75) * lumaReject);
                    float effBlend = baseBlend * antiGhostFactor;

                    // Gentle cardinal pre-stabilization ONLY under close-range translation parallax (never blur pans!).
                    float4 prevStab = prevCloud;
                    [branch]
                    if (parallaxT > 0.05)
                    {
                        static const int2 kStabOff[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
                        float4 sumH = prevCloud * 2.0;
                        float wH = 2.0;
                        [loop]
                        for (int si = 0; si < 4; si++)
                        {
                            int2 nh = clamp(mPrevHxy + kStabOff[si], int2(0, 0), halfSize - 1);
                            if (CloudHistTapAgrees(nh, curSceneDist, isSky))
                            {
                                sumH += CloudHistoryTex.Load(int3(nh, 0));
                                wH += 1.0;
                            }
                        }
                        prevStab = lerp(prevCloud, sumH / wH, parallaxT * 0.28);
                    }
                    curCloud = lerp(curCloud, prevStab, effBlend);
                }
            }
        }
    }

    // Final finite / range guard (zero NaNs or Infs; FP16 aux clamped strictly <= 65000.0)
    CloudMarchOut finalOut;
    finalOut.cloud = float4(clamp(curCloud.rgb, 0.0, 96.0), saturate(curCloud.a));
    finalOut.aux = float2(clamp(outHitDist, 0.0, 65000.0), curSceneDist);
    return finalOut;
}

CloudMarchOut __pixel_shader(WeatherFullscreenVsOut inp)
{
    return ps_main(inp);
}
