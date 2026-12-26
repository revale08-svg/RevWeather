// RevaleWeather Layer 2c — Fullscreen Depth-Aware Bilateral Cloud, Physical HDR Sun, Cirrus & Godrays Composite
// Runs at RevRenderBus RenderStage.AfterAtmosphere (Order 10) with BlendAlphaPremult into LBuffer
// (no DSV bound; reads full-res DepthSrc t66, current half-res cloud buffer t76, half-res analytical
// cirrus t82 and half-res godray visibility t83 produced by VolumetricCloudsHalf.hlsl).
// Smooths sky on a depth-checked 3x3 half-res footprint and preserves sharp opaque silhouettes,
// draws a physical limb-darkened HDR solar disc + tight atmospheric Mie aureole + golden-hour horizon
// glow BEHIND volumetric clouds (zero 180-deg washout, zero haze in deep space), layers the analytical
// rAnvil+600 m cirrus behind the volumetric deck (in front of it from orbit), composites volumetric
// clouds ON TOP (physically occluding the sun disc), and adds cloud-occluded crepuscular godrays (E5).

#include "CloudCommon.hlsli"

Texture2D<float4> CloudSkyHalfTex : register(t82); // premultiplied analytical cirrus (half-res)
Texture2D<float>  CloudGodrayTex  : register(t83); // crepuscular shaft visibility (half-res)

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

float3 EvalCloudBoltGlowAtHit(float3 rayDir, float hitDist, int lightCount, float camDist, float rOuterC)
{
    if (lightCount <= 0 || hitDist <= 10.0 || hitDist >= 59000.0)
        return float3(0.0, 0.0, 0.0);

    float3 lPosRef = hitDist * rayDir;
    float3 boltGlow = float3(0.0, 0.0, 0.0);
    static const float kMaxBoltLightR = 6000.0;
    static const float kInvMaxBoltR2 = 1.0 / (kMaxBoltLightR * kMaxBoltLightR);
    [loop]
    for (int lIdx = 0; lIdx < lightCount; lIdx++)
    {
        float4 lPosInt = LightningLightsPosInt[lIdx];
        float lInt = max(lPosInt.w, 0.0);
        if (lInt <= 1e-5)
            continue;

        float3 lDiff = lPosRef - lPosInt.xyz;
        float lDistSq = dot(lDiff, lDiff);
        float rNorm2 = lDistSq * kInvMaxBoltR2;
        if (rNorm2 >= 1.0)
            continue;
        float win = saturate(1.0 - rNorm2 * rNorm2);
        win *= win;
        float lAtten = (1.0 / (1.0 + lDistSq / (1800.0 * 1800.0))) * win;
        float3 lCol = max(LightningLightsCol[lIdx].xyz, float3(0.0, 0.0, 0.0));
        boltGlow += lCol * (lInt * lAtten * 3.5);
    }
    float aerialAtten = (camDist < rOuterC * 1.15) ? (1.0 - smoothstep(10000.0, 55000.0, hitDist) * 0.55) : 1.0;
    return boltGlow * aerialAtten;
}

// 2026-12-26: a bolt inside a cloud shows the cloud: thin places blaze, the thick heads in front stand dark against it. By distance alone it was a lamp
// behind a sheet. The cloud's own billows at the lit skin and halfway in: once a pixel, and only while something flashes.
float CloudBoltPattern(float3 rayDir, float hitDist)
{
    float sinD, cosD;
    sincos(CloudCameraDelta.w, sinD, cosD);
    float3 pw = CloudRotateDrift(hitDist * rayDir - CloudPlanetCtr.xyz, sinD, cosD), inward = CloudRotateDrift(rayDir, sinD, cosD);
    float big = dot(CloudShapeTex.SampleLevel(WeatherWrapSampler, (pw + inward * 420.0) / 6200.0, 1.0).gba, float3(0.44, 0.32, 0.24));
    float small = dot(CloudShapeTex.SampleLevel(WeatherWrapSampler, pw / 2100.0, 1.8).gba, float3(0.52, 0.30, 0.18));
    float thick = saturate(big * 0.80 + small * 0.20);
    return 0.30 + 1.7 * exp(-6.0 * max(thick - 0.34, 0.0)) * (0.80 + 0.20 * smoothstep(0.75, 0.35, small));
}

float4 ps_main(WeatherFullscreenVsOut inp) : SV_Target0
{
    bool drawClouds = (CloudPlanetCtr.w > 0.5 && CloudShellParams.w > 1e-4);
    bool drawSun = (CloudBasisE2.w > 0.5);
    bool drawRainbow = (saturate(CockpitEyeCamRel.w) > 0.01);
    if (!drawClouds && !drawSun && !drawRainbow)
        return float4(0.0, 0.0, 0.0, 0.0);

    int2 xy = (int2)inp.pos.xy;
    int2 fullSize = max((int2)CloudTexSizeParams.xy, int2(1, 1));
    int2 halfSize = max((int2)CloudTexSizeParams.zw, int2(1, 1));
    int2 clampedXy = clamp(xy, int2(0, 0), fullSize - 1);

    float fullHwDepth = DepthSrc.Load(int3(clampedXy, 0));
    bool fullIsSky = (fullHwDepth <= 1e-8);
    float fullLinDepth = fullIsSky ? 1e6 : WeatherLinearizeDepth(clamp(fullHwDepth, 1e-8, 1.0));

    float2 uv = WeatherScreenToUv((float2)clampedXy);
    float3 rayWorld = WeatherComputeScreenRayWorld(uv);
    float rayScaleSq = dot(rayWorld, rayWorld);
    float rayScale = rayScaleSq > 1e-6 ? sqrt(rayScaleSq) : 1.0;
    float3 rayDir = rayScaleSq > 1e-6 ? (rayWorld / rayScale) : float3(0.0, 0.0, -1.0);
    float fullRayDist = fullIsSky ? 1e6 : (fullLinDepth * rayScale);

    int nearFgCardinalCount = 0;
    if (fullIsSky)
    {
        static const int2 kCard[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
        [unroll]
        for (int ci = 0; ci < 4; ci++)
        {
            int2 nxy = clamp(clampedXy + kCard[ci], int2(0, 0), fullSize - 1);
            float nHw = DepthSrc.Load(int3(nxy, 0));
            if (nHw > 1e-8)
            {
                float nLin = WeatherLinearizeDepth(clamp(nHw, 1e-8, 1.0)) * rayScale;
                if (nLin < 120.0)
                    nearFgCardinalCount++;
            }
        }
    }
    // True enclosed foliage pinhole: at least 2 cardinal neighbours are near foreground (clean horizons/rooflines have 1).
    bool skyPinholeNearFg = (nearFgCardinalCount >= 2);

    float4 cloud = float4(0.0, 0.0, 0.0, 0.0);
    if (drawClouds)
    {
        float camDist = CloudBasisUp.w > 1.0 ? CloudBasisUp.w : length(CloudPlanetCtr.xyz);
        float rBaseC = max(CloudShellParams.x, 100.0);
        float rTopC = max(CloudShellParams.y, rBaseC + 200.0);
        float rOuterC = max(CloudShellParams.z, rTopC + 100.0);
        float rInner = max(rBaseC - CLOUD_VIRGA_DROP_METERS, 100.0);
        int lightCount = clamp((int)FogParams1.z, 0, 4);
        float globalFlash = max(ws_sunFlash.w, 0.0);

        // Classify opaque pixels strictly beyond this planet's outer cloud shell exit (e.g. a distant 52 km
        // planet/moon) as effectiveSky for volumetric cloud upsampling (keeps fullIsSky strict for solar disc
        // occlusion so distant moons still eclipse the sun).
        float outC0, outC1;
        bool hitOuterC = IntersectSphereInterval(-CloudPlanetCtr.xyz, rayDir, rOuterC, outC0, outC1);
        float farSkyCutoff = (hitOuterC && outC1 > 0.0) ? (outC1 + 140.0) : 1e9;
        bool fullEffectiveSky = fullIsSky || (fullRayDist > farSkyCutoff);

        // Symmetric outside-shell guard: foreground geometry strictly below rInner (surface view) OR strictly
        // above rOuterC (orbital ship/station in front of the planet cloud shell) receives exact 0 cloud bleed.
        bool fgStrictlyBelowShell = false;
        float shellEntry = 0.0;
        if (!fullEffectiveSky && camDist < rInner)
        {
            float3 hitPos = fullLinDepth * rayWorld;
            float hitR = length(hitPos - CloudPlanetCtr.xyz);
            fgStrictlyBelowShell = (hitR < rInner);
            if (!fgStrictlyBelowShell)
            {
                float inC0, inC1;
                if (IntersectSphereInterval(-CloudPlanetCtr.xyz, rayDir, rInner, inC0, inC1) && inC1 > 0.0)
                    shellEntry = inC1;
            }
        }
        bool fgStrictlyAboveShell = !fullEffectiveSky && (camDist > rOuterC) && (!hitOuterC || fullRayDist <= outC0);
        if (!fgStrictlyAboveShell && camDist > rOuterC && hitOuterC)
            shellEntry = max(0.0, outC0);
        bool fgStrictlyOutsideShell = fgStrictlyBelowShell || fgStrictlyAboveShell;

        float cloudHitDist = 0.0;
        float3 boltGlowAccum = float3(0.0, 0.0, 0.0);

        // Air-tight foreground cutoff: 3rd-person astronaut / cockpit frames < 14 m OR opaque foreground
        // strictly outside the cloud shell -> exact 0 (zero cloud bleed on foreground or orbital silhouettes!)
        bool pinholeResolved = false;
        if (fullEffectiveSky)
        {
            int2 centerH = clamp(clampedXy >> 1, int2(0, 0), halfSize - 1);
            if (fullIsSky && skyPinholeNearFg)
            {
                // 1-px sky pinhole enclosed by foliage: nearest SKY-VALID half-res tap among the 2x2 surrounding taps
                // (never an opaque-representative cell, which would cut a black hole into the sky).
                float2 pHalf = ((float2)clampedXy + 0.5) * 0.5 - 0.5;
                int2 p0 = (int2)floor(pHalf);
                float2 pf = saturate(pHalf - (float2)p0);
                float bestW = -1.0;
                [unroll]
                for (int py = 0; py <= 1; py++)
                {
                    [unroll]
                    for (int px = 0; px <= 1; px++)
                    {
                        int2 pt = clamp(p0 + int2(px, py), int2(0, 0), halfSize - 1);
                        float pDepth = DepthSrc.Load(int3(min(pt * 2, fullSize - 1), 0));
                        float2 pAux = CloudAuxHistoryTex.Load(int3(pt, 0));
                        bool pEffSky = (pDepth <= 1e-8) || (pAux.y >= 60000.0 && (WeatherLinearizeDepth(clamp(pDepth, 1e-8, 1.0)) * rayScale) > 140.0);
                        float pw = ((px == 0) ? (1.0 - pf.x) : pf.x) * ((py == 0) ? (1.0 - pf.y) : pf.y);
                        if (pEffSky && pw > bestW)
                        {
                            bestW = pw;
                            cloud = CloudHistoryTex.Load(int3(pt, 0));
                            cloudHitDist = pAux.x;
                            if (lightCount > 0 && cloud.a > 1e-4)
                                boltGlowAccum = EvalCloudBoltGlowAtHit(rayDir, cloudHitDist, lightCount, camDist, rOuterC) * cloud.a;
                            pinholeResolved = true;
                        }
                    }
                }
            }
            if (!pinholeResolved)
            {
                // Phase-continuous sharpened 3x3 half-res tent filter (0.22/0.56/0.22 vs legacy 0.25/0.50/0.25)
                // preserves smooth zero-halftone cloud alpha (kills 64x64 blue-noise dither stipple) while
                // tracking the 4 cardinal sky-valid taps at ZERO extra texture loads for clamped RGB-only CAS
                // micro-contrast on surface cumulus silhouettes & sunlit turrets.
                float2 halfCoord = ((float2)clampedXy + 0.5) * 0.5 - 0.5;
                int2 center = centerH;
                float2 p = halfCoord - float2(center);
                float2 lo = 0.22 - 0.5 * p;
                float2 hi = 0.22 + 0.5 * p;
                float4 sum = 0.0;
                float weight = 0.0;
                float hitDistSum = 0.0;
                float hitDistW = 0.0;
                float3 boltSum = float3(0.0, 0.0, 0.0);
                float3 cardMinRgb = float3(1e9, 1e9, 1e9);
                float3 cardMaxRgb = float3(0.0, 0.0, 0.0);
                float3 cardAvgRgb = float3(0.0, 0.0, 0.0);
                int validCard = 0;
                [unroll]
                for (int y = -1; y <= 1; ++y)
                {
                    [unroll]
                    for (int x = -1; x <= 1; ++x)
                    {
                        int2 tap = clamp(center + int2(x, y), int2(0, 0), halfSize - 1);
                        float depth = DepthSrc.Load(int3(min(tap * 2, fullSize - 1), 0));
                        float2 tAux = CloudAuxHistoryTex.Load(int3(tap, 0));
                        bool tapEffSky = (depth <= 1e-8) || (tAux.y >= 60000.0 && (WeatherLinearizeDepth(clamp(depth, 1e-8, 1.0)) * rayScale) > 140.0);
                        if (tapEffSky)
                        {
                            float w = (x < 0 ? lo.x : (x > 0 ? hi.x : 0.56))
                                    * (y < 0 ? lo.y : (y > 0 ? hi.y : 0.56));
                            float4 tc = CloudHistoryTex.Load(int3(tap, 0));
                            sum += tc * w;
                            weight += w;
                            if ((x == 0) != (y == 0))
                            {
                                cardMinRgb = min(cardMinRgb, tc.rgb);
                                cardMaxRgb = max(cardMaxRgb, tc.rgb);
                                cardAvgRgb += tc.rgb;
                                validCard++;
                            }
                            float tHit = tAux.x;
                            if (tHit > 10.0 && tHit < 59000.0 && tc.a > 1e-3)
                            {
                                float hw = w * tc.a;
                                hitDistSum += tHit * hw;
                                hitDistW += hw;
                            }
                            if (lightCount > 0 && tc.a > 1e-4)
                                boltSum += EvalCloudBoltGlowAtHit(rayDir, tHit, lightCount, camDist, rOuterC) * (tc.a * w);
                        }
                    }
                }
                cloud = weight > 1e-4 ? sum / weight : 0.0;
                cloudHitDist = hitDistW > 1e-4 ? (hitDistSum / hitDistW) : 0.0;
                if (lightCount > 0 && weight > 1e-4)
                    boltGlowAccum = boltSum / weight;

                // Clamped RGB-only CAS micro-contrast strictly below rTopC (0.0 at cirrus/orbit; zero alpha stipple or ringing).
                float casAtmoW = 1.0 - smoothstep(rTopC * 0.96, rTopC * 1.005, camDist);
                if (casAtmoW > 0.01 && validCard == 4 && cloud.a > 0.02)
                {
                    float3 cMin = min(cardMinRgb, cloud.rgb);
                    float3 cMax = max(cardMaxRgb, cloud.rgb);
                    float3 avgRgb = cardAvgRgb * 0.25;
                    float sharpK = 0.24 * casAtmoW;
                    cloud.rgb = max(clamp(cloud.rgb + (cloud.rgb - avgRgb) * sharpK, cMin, cMax), float3(0.0, 0.0, 0.0));
                }
            }
        }
        else if (!fgStrictlyOutsideShell && fullRayDist >= 14.0)
        {
            // Orbital planet disc strictly behind the cloud shell: require orbital camera altitude (> rOuterC + 1.5 km)
            // AND pixel hit strictly below rBaseC (so ships inside the deck at transitional altitudes keep depth-aware
            // bilateral upsampling), using the phase-continuous 3x3 separable tent filter with foreground tap rejection.
            float3 fullHitPos = fullLinDepth * rayWorld;
            float fullHitR = length(fullHitPos - CloudPlanetCtr.xyz);
            bool fullOrbitBehindShell = (camDist > rOuterC + 1500.0) && hitOuterC
                && (fullRayDist > outC0 + 200.0) && (fullHitR < rBaseC);
            if (fullOrbitBehindShell)
            {
                int2 center = clamp(clampedXy >> 1, int2(0, 0), halfSize - 1);
                float2 halfCoord = ((float2)clampedXy + 0.5) * 0.5 - 0.5;
                float2 p = halfCoord - float2(center);
                float2 lo = 0.25 - 0.5 * p;
                float2 hi = 0.25 + 0.5 * p;
                float4 sum = float4(0.0, 0.0, 0.0, 0.0);
                float weight = 0.0;
                float hitDistSum = 0.0;
                float hitDistW = 0.0;
                float3 boltSum = float3(0.0, 0.0, 0.0);
                [unroll]
                for (int ty = -1; ty <= 1; ++ty)
                {
                    [unroll]
                    for (int tx = -1; tx <= 1; ++tx)
                    {
                        int2 tap = clamp(center + int2(tx, ty), int2(0, 0), halfSize - 1);
                        float tHw = DepthSrc.Load(int3(min(tap * 2, fullSize - 1), 0));
                        bool tRawSky = (tHw <= 1e-8);
                        float tRayDist = tRawSky ? 1e6 : (WeatherLinearizeDepth(clamp(tHw, 1e-8, 1.0)) * rayScale);
                        float2 tAux = CloudAuxHistoryTex.Load(int3(tap, 0));
                        bool tIsSky = tRawSky || (tAux.y >= 60000.0 && tRayDist > 140.0);
                        // Accept on-planet disc (matching planet distance) and open-space limb taps; strictly reject foreground ships!
                        bool tBehindPlanet = tIsSky
                            || (tRayDist > outC0 + 200.0 && abs(tRayDist - fullRayDist) <= max(fullRayDist * 0.15, 2500.0));
                        if (tBehindPlanet)
                        {
                            float w = (tx < 0 ? lo.x : (tx > 0 ? hi.x : 0.5))
                                    * (ty < 0 ? lo.y : (ty > 0 ? hi.y : 0.5));
                            float4 tc = CloudHistoryTex.Load(int3(tap, 0));
                            sum += tc * w;
                            weight += w;
                            float tHit = tAux.x;
                            if (tHit > 10.0 && tHit < 59000.0 && tc.a > 1e-3)
                            {
                                float hw = w * tc.a;
                                hitDistSum += tHit * hw;
                                hitDistW += hw;
                            }
                            if (lightCount > 0 && tc.a > 1e-4)
                                boltSum += EvalCloudBoltGlowAtHit(rayDir, tHit, lightCount, camDist, rOuterC) * (tc.a * w);
                        }
                    }
                }
                cloud = weight > 1e-4 ? (sum / weight) : float4(0.0, 0.0, 0.0, 0.0);
                cloudHitDist = hitDistW > 1e-4 ? (hitDistSum / hitDistW) : 0.0;
                if (lightCount > 0 && weight > 1e-4)
                    boltGlowAccum = boltSum / weight;
            }
            else
            {
            // 4-tap depth-aware bilateral upsample across the 2x2 surrounding half-res texels.
            // Uses CloudAuxHistoryTex (t79: x=cloudHitDist, y=sceneDist) so distant terrain ridges strictly
            // BEHIND a cloud deck blend seamlessly with sky cloud taps (eliminating the 1-px dark ridge crack),
            // while foreground geometry IN FRONT OF or INSIDE clouds keeps strict zero-bleed rejection.
            float2 halfCoord = ((float2)xy + 0.5) * 0.5 - 0.5;
            int2 h0 = clamp((int2)floor(halfCoord), int2(0, 0), halfSize - 1);
            float2 f = saturate(halfCoord - (float2)h0);

            float4 accum = float4(0.0, 0.0, 0.0, 0.0);
            float wSum = 0.0;
            float hitDistSum = 0.0;
            float hitDistW = 0.0;
            float3 boltSum = float3(0.0, 0.0, 0.0);
            float bestSkyBilW = -1.0;
            float4 bestSkyCloud = float4(0.0, 0.0, 0.0, 0.0);
            float bestSkyHitDist = 0.0;
            bool bestOpaqueValid = false;
            float bestOpaqueErr = 1e20;
            float4 bestOpaqueCloud = float4(0.0, 0.0, 0.0, 0.0);
            float bestOpaqueHitDist = 0.0;
            float bestOpaqueDist = 1.0;
            bool fullStrictlyBehindAnyTapCloud = false;

            [unroll]
            for (int dy = 0; dy <= 1; dy++)
            {
                [unroll]
                for (int dx = 0; dx <= 1; dx++)
                {
                    int2 ht = clamp(h0 + int2(dx, dy), int2(0, 0), halfSize - 1);
                    float bx = (dx == 0) ? (1.0 - f.x) : f.x;
                    float by = (dy == 0) ? (1.0 - f.y) : f.y;
                    float bilW = bx * by;

                    // Match the exact fixed full-res depth pixel raymarched by VolumetricClouds.hlsl
                    int2 repFullXy = min(ht * 2, fullSize - 1);
                    float hHwDepth = DepthSrc.Load(int3(repFullXy, 0));
                    bool hRawSky = (hHwDepth <= 1e-8);
                    float hLinDepth = hRawSky ? 1e6 : WeatherLinearizeDepth(clamp(hHwDepth, 1e-8, 1.0));
                    float hRayDist = hRawSky ? 1e6 : (hLinDepth * rayScale);

                    float4 c = CloudHistoryTex.Load(int3(ht, 0));
                    float2 hAux = CloudAuxHistoryTex.Load(int3(ht, 0));
                    bool hIsSky = hRawSky || (hAux.y >= 60000.0 && hRayDist > 140.0);
                    float hCloudHitDist = hAux.x;
                    bool fullBehindTapCloud = hCloudHitDist > 10.0 && fullRayDist > hCloudHitDist + 140.0;
                    bool tapBehindTapCloud = (hIsSky || (hCloudHitDist > 10.0 && hRayDist > hCloudHitDist + 140.0));
                    if (fullBehindTapCloud)
                        fullStrictlyBehindAnyTapCloud = true;

                    if (hIsSky && bilW > bestSkyBilW)
                    {
                        bestSkyBilW = bilW;
                        bestSkyCloud = c;
                        bestSkyHitDist = hCloudHitDist;
                    }
                    else if (!hIsSky && hRayDist >= 14.0 && fullRayDist > shellEntry && hRayDist > shellEntry
                        && (hRayDist <= fullRayDist || (hCloudHitDist > 10.0 && hCloudHitDist < fullRayDist)))
                    {
                        float dErr = abs(fullRayDist - hRayDist);
                        if (dErr < bestOpaqueErr)
                        {
                            bestOpaqueErr = dErr;
                            bestOpaqueValid = true;
                            bestOpaqueCloud = c;
                            bestOpaqueHitDist = hCloudHitDist;
                            bestOpaqueDist = hRayDist;
                        }
                    }

                    float depthW;
                    if (fullBehindTapCloud && tapBehindTapCloud)
                    {
                        // Distant terrain ridge strictly BEHIND the cloud deck: sky or distant-valley taps
                        // on the same cloud layer occlude the ridge identically (no 1-pixel dark slit!).
                        depthW = 1.0;
                    }
                    else if (hIsSky)
                    {
                        // Strict zero weight across sky-vs-foreground boundaries (NEVER paint sky clouds onto foreground!)
                        depthW = 0.0;
                    }
                    else if (abs(fullRayDist - hRayDist) > max(fullRayDist * 0.08, 4.0))
                    {
                        depthW = 0.0;
                    }
                    else
                    {
                        float denom = max(fullRayDist * 0.06, 3.0);
                        depthW = exp(-abs(fullRayDist - hRayDist) / denom);
                    }

                    float w = bilW * depthW;
                    accum += c * w;
                    wSum += w;
                    if (w > 1e-5 && hCloudHitDist > 10.0 && hCloudHitDist < 59000.0 && c.a > 1e-3)
                    {
                        float hw = w * c.a;
                        hitDistSum += hCloudHitDist * hw;
                        hitDistW += hw;
                    }
                    if (lightCount > 0 && w > 1e-5 && c.a > 1e-4)
                        boltSum += EvalCloudBoltGlowAtHit(rayDir, hCloudHitDist, lightCount, camDist, rOuterC) * (c.a * w);
                }
            }

            if (wSum > 1e-4)
            {
                cloud = accum / wSum;
                cloudHitDist = hitDistW > 1e-4 ? (hitDistSum / hitDistW) : 0.0;
                if (lightCount > 0)
                    boltGlowAccum = boltSum / wSum;
            }
            else if (bestSkyBilW >= 0.0 && bestSkyHitDist > 10.0 && fullRayDist > bestSkyHitDist + 140.0)
            {
                // Distant terrain pixel strictly behind cloud layer whose 4 taps missed same-depth -> use sky cloud
                cloud = bestSkyCloud;
                cloudHitDist = bestSkyHitDist;
                if (lightCount > 0 && cloud.a > 1e-4)
                    boltGlowAccum = EvalCloudBoltGlowAtHit(rayDir, cloudHitDist, lightCount, camDist, rOuterC) * cloud.a;
            }
            else if (bestOpaqueValid)
            {
                // In-cloud terrain-over-terrain isolated ridge pixel whose 4 half-res reps missed its exact depth:
                // only reached when the tap's cloud actually sits in front of fullRayDist inside the shell, scaled
                // strictly by in-shell depth ratio and clamped hit distance (zero orbital or foreground bleed).
                float distRatio = saturate((fullRayDist - shellEntry) / max(bestOpaqueDist - shellEntry, 1.0));
                cloud = bestOpaqueCloud * distRatio;
                cloudHitDist = min(bestOpaqueHitDist, fullRayDist);
                if (lightCount > 0 && cloud.a > 1e-4)
                    boltGlowAccum = EvalCloudBoltGlowAtHit(rayDir, cloudHitDist, lightCount, camDist, rOuterC) * cloud.a;
            }
            else
            {
                // Foreground pixel with zero matching foreground half-res taps -> exact 0 (NEVER fall back to sky!)
                cloud = float4(0.0, 0.0, 0.0, 0.0);
            }

            // Cross-bilateral de-stipple only for terrain strictly behind the clouds.
            if (fullStrictlyBehindAnyTapCloud)
            {
                static const int2 kCross[4] = { int2(-1, 0), int2(1, 0), int2(0, -1), int2(0, 1) };
                int2 centerH = clamp(clampedXy >> 1, int2(0, 0), halfSize - 1);
                float4 smoothAccum = cloud;
                float3 smoothBolt = boltGlowAccum;
                float smoothW = 1.0;
                [unroll]
                for (int k = 0; k < 4; k++)
                {
                    int2 nh = clamp(centerH + kCross[k], int2(0, 0), halfSize - 1);
                    int2 nRepFull = min(nh * 2, fullSize - 1);
                    float nHw = DepthSrc.Load(int3(nRepFull, 0));
                    bool nRawSky = (nHw <= 1e-8);
                    float nRayDist = nRawSky ? 1e6 : (WeatherLinearizeDepth(clamp(nHw, 1e-8, 1.0)) * rayScale);
                    float2 nAux = CloudAuxHistoryTex.Load(int3(nh, 0));
                    bool neighborIsSky = nRawSky || (nAux.y >= 60000.0 && nRayDist > 140.0);
                    float nCloudHit = nAux.x;
                    bool fullBehindNeighborCloud = (nCloudHit > 10.0 && fullRayDist > nCloudHit + 140.0);
                    bool neighborBehindCloud = (!neighborIsSky && fullBehindNeighborCloud && nRayDist > nCloudHit + 140.0);
                    if ((neighborIsSky && fullBehindNeighborCloud) || neighborBehindCloud)
                    {
                        float4 nc = CloudHistoryTex.Load(int3(nh, 0));
                        float wCross = 0.34 * (1.0 - smoothstep(0.28, 0.42, abs(nc.a - cloud.a)));
                        smoothAccum += nc * wCross;
                        if (lightCount > 0 && nc.a > 1e-4)
                            smoothBolt += EvalCloudBoltGlowAtHit(rayDir, nCloudHit, lightCount, camDist, rOuterC) * (nc.a * wCross);
                        smoothW += wCross;
                    }
                }
                cloud = smoothAccum / smoothW;
                if (lightCount > 0)
                    boltGlowAccum = smoothBolt / smoothW;
            }
            }
        }

        // Smooth near-object fade [14..32 m] when flying inside the cloud deck so 3P astronaut stays clean
        float nearFade = 1.0;
        if (!fullEffectiveSky && !fgStrictlyOutsideShell && fullRayDist < 32.0)
        {
            nearFade = smoothstep(14.0, 32.0, fullRayDist);
            cloud *= nearFade;
            boltGlowAccum *= nearFade;
        }

        float orbitFade = saturate(CloudShellParams.w);
        cloud.rgb = clamp(cloud.rgb * orbitFade, 0.0, 96.0);
        cloud.a = saturate(cloud.a * orbitFade);
        boltGlowAccum *= orbitFade;
        [branch]
        if (dot(boltGlowAccum, boltGlowAccum) > 1e-7 && cloudHitDist > 10.0 && cloudHitDist < 59000.0)
            boltGlowAccum *= CloudBoltPattern(rayDir, cloudHitDist);

        // Stateless full-res lightning flash illumination on clouds (zero temporal history contamination:
        // per-tap localized 6 km Karis bolt glow already accumulated above, plus camera-local globalFlash
        // gated strictly on globalFlash > 1e-4 so distant fair-weather bolts pay zero SampleCloudStormMod cost).
        if (cloud.a > 1e-4)
        {
            float3 flashAdd = boltGlowAccum;
            if (globalFlash > 1e-4)
            {
                float effHitDist = cloudHitDist;
                if (effHitDist <= 10.0 || effHitDist >= 59000.0)
                {
                    float2 liv0, liv1;
                    float maxL = min(fullEffectiveSky ? 1e6 : fullRayDist, max(160000.0, camDist + rOuterC * 1.15));
                    int livCount = ComputeCloudShellIntervals(CloudPlanetCtr.xyz, rayDir, rInner, rOuterC, maxL, liv0, liv1);
                    effHitDist = (livCount > 0) ? (liv0.x + 0.5 * min(liv0.y - liv0.x, 65000.0)) : 2000.0;
                }
                float lStormCov, lAnvilB, lStormDark;
                SampleCloudStormMod(effHitDist * rayDir, lStormCov, lAnvilB, lStormDark);
                float aerialAtten = (camDist < rOuterC * 1.15) ? (1.0 - smoothstep(10000.0, 55000.0, effHitDist) * 0.55) : 1.0;
                flashAdd += float3(0.68, 0.80, 1.0) * (globalFlash * 0.14 * (0.08 + 0.92 * lStormDark) * cloud.a * aerialAtten);
            }
            cloud.rgb = clamp(cloud.rgb + flashAdd, 0.0, 96.0);
        }

        // /rw debug clouds: clean false-color cloud opacity + storm-cell coverage overlay
        int dbgMode = (int)(CloudJitterParams.w + 0.5);
        if (dbgMode == 7 || dbgMode == 10)
        {
            float3 probePos = rayDir * min(fullLinDepth, 6000.0);
            float stormCov, anvilB, stormD;
            SampleCloudStormMod(probePos, stormCov, anvilB, stormD);

            float3 opCol = lerp(float3(0.04, 0.14, 0.36), float3(0.10, 0.85, 0.95), saturate(cloud.a * 1.4));
            opCol = lerp(opCol, float3(1.0, 0.78, 0.12), saturate((cloud.a - 0.5) * 2.0));
            opCol = lerp(opCol, float3(0.95, 0.20, 0.85), stormCov * 0.75);
            float dbgAlpha = clamp(max(cloud.a * 0.80, stormCov * 0.35), 0.12, 0.80);
            return float4(opCol * dbgAlpha, dbgAlpha);
        }
    }

    float3 sunBehindClouds = float3(0.0, 0.0, 0.0);
    float3 godrays = float3(0.0, 0.0, 0.0);
    float3 rainbowRgb = float3(0.0, 0.0, 0.0);
    float rainbowMoisture = saturate(CockpitEyeCamRel.w);

    if (drawSun || rainbowMoisture > 0.01)
    {
#ifndef SHADER_WARP_TEST
        float3 sunDir = CloudSafeNorm(-frame_.Light.directionalLightVec, CloudSafeNorm(ws_sunFlash.xyz, float3(0.0, 1.0, 0.0)));
        float3 rawSeSun = max(frame_.Light.directionalLightColor, float3(0.0, 0.0, 0.0))
                        * max(frame_.Light.directionalLightDiffuseFactor, 0.5);
        float3 seSunIrr = rawSeSun * 0.31830989; // 1 / PI calibrated to SE LBuffer HDR scale
#else
        float3 sunDir = CloudSafeNorm(ws_sunFlash.xyz, float3(0.0, 1.0, 0.0));
        float3 sunColW = max(FogParams0.xyz, float3(0.0, 0.0, 0.0));
        if (dot(sunColW, sunColW) < 1e-6)
            sunColW = float3(1.0, 0.98, 0.94);
        float3 seSunIrr = sunColW * 3.2;
#endif

        // Determine if camera is near a solid body (planet or airless moon) and whether inside an atmosphere.
        bool hasBody = (ws_planetCtr.w > 0.5 && ws_roofE1.w > 100.0);
        float inAtmo = 0.0;
        float3 localUp = float3(0.0, 1.0, 0.0);
        float camR = 0.0;
        if (hasBody)
        {
            float3 camFromPlanet = -ws_planetCtr.xyz;
            camR = length(camFromPlanet);
            localUp = camR > 1.0 ? (camFromPlanet / camR) : CloudSafeNorm(ws_upAlt.xyz, float3(0.0, 1.0, 0.0));
            if (ws_roofE2.w > ws_roofE1.w + 100.0)
            {
                // Smooth quadratic atmospheric density ramp from exact 0 at top of visual atmosphere to 1 near surface:
                // eliminates the abrupt space->planet glare & godray pop in upper orbit.
                float atmoFrac = saturate((ws_roofE2.w - camR) / max(ws_roofE2.w - ws_roofE1.w, 500.0));
                float atmoRamp = smoothstep(0.0, 1.0, atmoFrac);
                inAtmo = atmoRamp * atmoRamp;
            }
        }

        float cosSun = dot(rayDir, sunDir);
        float sunAngle = acos(clamp(cosSun, -1.0, 1.0));
        float sunElev = dot(localUp, sunDir);
        float rayElev = dot(localUp, rayDir);

        // On planetary terrain (within ~1.5 km of MinimumRadius), surrounding hills sit near the
        // player's elevation and SE transitions to starry night around sunElev <= -0.03; clamp the
        // surface horizon dip so standing on a 1 km hill never creates a fake -10 deg dip that blasts
        // sunset glare & phantom godrays across dark night skies, while high flight/orbit (> 1.5 km)
        // retains full curved-limb horizon dip.
        float effGroundR = ws_roofE1.w + min(max(camR - ws_roofE1.w, 0.0), 1500.0);
        float groundRatio = (camR > effGroundR) ? (effGroundR / camR) : 1.0;
        float horizDip = (inAtmo > 0.01 && camR > effGroundR)
            ? -sqrt(saturate(1.0 - groundRatio * groundRatio))
            : 0.0;
        // True geometric limb dip (no 1.5 km clamp) for both the golden sunset band and airless-body eclipse gating.
        float limbRatio = ws_roofE1.w / max(camR, ws_roofE1.w + 1.0);
        float bodyLimb = hasBody ? -sqrt(saturate(1.0 - limbRatio * limbRatio)) : 0.0;
        float limb = (inAtmo > 0.01) ? bodyLimb : 0.0;

        // Shared physical Kasten-Young air-mass sunset extinction (pure white in deep space, golden-crimson at low sun)
        float sunsetWeight = 0.0;
        float3 atmoSunTint = ComputeAtmosphericSunTint(sunElev, sunsetWeight);
        float3 discTint = lerp(float3(1.0, 0.99, 0.96), atmoSunTint, inAtmo);

        // 1. Physical limb-darkened 2x HDR solar disc with live boiling granulation, chromospheric prominences,
        //    solar-wind corona & tight atmospheric aureole / golden horizon (ONLY on sky pixels when drawSun is enabled)
        if (drawSun && fullIsSky)
        {
            // 2x solar disc (angRadius = 0.0136 rad, ~44 px diameter at 1080p) so animated photosphere & prominences shine clearly
            static const float kSunAngRad = 0.0136;
            float aaWidth = clamp(1.3 / max(CloudTexSizeParams.y, 1.0), 0.0006, 0.0024);
            float discMask = 1.0 - smoothstep(kSunAngRad - aaWidth, kSunAngRad + aaWidth, sunAngle);
            // Continuous across inAtmo == 0..1: gates out solar disc & vacuum corona when eclipsed behind a planet or airless moon.
            float effDiscDip = lerp(bodyLimb, horizDip, inAtmo);
            float discVis = hasBody ? smoothstep(effDiscDip - 0.015, effDiscDip + 0.015, sunElev) : 1.0;
            float tSun = ws_solid.w;

            // Stable world-aligned tangent basis orthogonal to sunDir
            float3 sunE1 = cross(abs(sunDir.y) < 0.95 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0), sunDir);
            sunE1 = sunE1 * rsqrt(max(dot(sunE1, sunE1), 1e-8));
            float3 sunE2 = cross(sunDir, sunE1);
            float sx = dot(rayDir, sunE1);
            float sy = dot(rayDir, sunE2);
            float phi = (abs(sx) + abs(sy) > 1e-6) ? atan2(sy, sx) : 0.0;

            if (discMask > 1e-4)
            {
                float rho = saturate(sunAngle / kSunAngRad);
                float mu = sqrt(saturate(1.0 - rho * rho));
                // Physical Eddington limb darkening calibrated so boiling convection cells & golden-orange plasma
                // remain vividly readable under SE HDR bloom & auto-exposure instead of clipping to flat white.
                float ld = 0.22 + 0.78 * sqrt(mu);

                // Multi-scale domain-warped boiling solar convection cells (5..13 cycles across disc radius)
                float2 gq = float2(sx, sy) * (1.0 / kSunAngRad);
                float2 sp = gq / (0.50 + 0.50 * mu);
                float2 warp = float2(
                    sin(sp.y * 4.8 + tSun * 0.52) + 0.55 * cos(sp.x * 6.4 - tSun * 0.41),
                    cos(sp.x * 5.2 - tSun * 0.46) + 0.55 * sin(sp.y * 6.7 + tSun * 0.56));
                float2 gp = sp + warp * 0.20;
                float cell1 = sin(gp.x * 7.8 + tSun * 0.62) * cos(gp.y * 7.2 - tSun * 0.54);
                float cell2 = sin((gp.x * 0.78 + gp.y * 0.62) * 13.5 - tSun * 0.78)
                            * cos((gp.x * 0.62 - gp.y * 0.78) * 12.2 + tSun * 0.66);
                float faculae = 0.5 + 0.5 * sin(gp.x * 3.8 - gp.y * 4.5 + tSun * 0.36);
                float gran = cell1 * 0.60 + cell2 * 0.40;
                // High-contrast boiling plasma modulation: glowing white-gold hot granules vs deeper amber intergranular lanes
                float granMul = 1.0 + (0.44 * gran + 0.16 * (faculae - 0.5)) * (0.45 + 0.55 * mu);

                // Rich solar-photosphere palette: hot cream-gold peaks -> molten gold mid-disc -> fiery orange-red limb
                float3 hotCore = float3(1.00, 0.94, 0.74);
                float3 midGold = float3(1.00, 0.58, 0.14);
                float3 edgeAmber = float3(0.98, 0.24, 0.03);
                float limbT = saturate(1.0 - mu);
                float3 limbCol = limbT < 0.50
                    ? lerp(hotCore, midGold, limbT / 0.50)
                    : lerp(midGold, edgeAmber, (limbT - 0.50) / 0.50);
                // Deepen intergranular convective lanes into molten burnt-orange so surface turbulence reads clearly
                float laneTint = saturate(-gran * 1.15);
                limbCol = lerp(limbCol, float3(0.88, 0.22, 0.02), laneTint * 0.68);
                // Bright active-region faculae flares
                float flareBoost = smoothstep(0.45, 0.95, gran) * faculae;
                limbCol = lerp(limbCol, float3(1.00, 0.98, 0.88), flareBoost * 0.45);

                float discPeak = lerp(3.8, 4.6, inAtmo);
                float3 discCol = discTint * limbCol * (discPeak * ld * granMul * discMask * discVis);

                // Animated fiery chromospheric rim & boiling spicules at rho = 0.80..1.0
                float spicule = 0.50 + 0.30 * sin(phi * 11.0 + tSun * 0.85) + 0.20 * cos(phi * 19.0 - tSun * 1.05);
                float chromo = smoothstep(0.78, 0.985, rho) * (0.55 + 0.85 * spicule) * (1.0 - inAtmo * 0.65);
                discCol += float3(1.00, 0.32, 0.04) * (chromo * 2.8 * discMask * discVis);
                sunBehindClouds += seSunIrr * discCol;
            }
            // Vacuum K-corona, lively solar-wind streamers, dancing chromospheric prominences & delicate optical starburst
            // (exact 0 eclipsed / beyond cosSun 0.90 / full atmosphere)
            if (inAtmo < 0.99 && cosSun > 0.90 && discVis > 1e-4)
            {
                float vac = (1.0 - inAtmo) * discVis;
                float u = sunAngle / kSunAngRad;
                // Start K-corona softly outside the solar limb (u > 0.96) so it never washes out photosphere granulation inside the disc!
                float limbOut = smoothstep(0.86, 1.08, u);
                float inv = 1.0 / (1.0 + u * u * 0.52);
                float kCorona = inv * inv * inv * lerp(0.18, 1.0, limbOut);
                float outerInv = 1.0 / (1.0 + u * u * 0.14);
                float fCorona = outerInv * outerInv * exp(-sunAngle * 11.5);
                float coronaTaper = smoothstep(0.90, 0.975, cosSun);

                // Dancing chromospheric prominence arcs leaping cleanly past the solar limb (u = 0.98..1.32)
                float promWave = 0.50 + 0.32 * sin(phi * 5.0 + tSun * 0.52) * cos(phi * 3.0 - tSun * 0.34)
                               + 0.22 * sin(phi * 11.0 - tSun * 0.78);
                float promHeight = 1.06 + 0.24 * saturate(promWave);
                float promBand = smoothstep(0.96, 1.02, u) * (1.0 - smoothstep(1.02, promHeight, u));
                float promLobe = smoothstep(0.40, 0.82, promWave);
                sunBehindClouds += seSunIrr * float3(1.00, 0.34, 0.05) * (promBand * promLobe * 2.4 * vac);

                // Animated multi-harmonic radial coronal streamers & outward-streaming solar-wind density ripples
                float streamer = 0.44 + 0.24 * cos(3.0 * phi + tSun * 0.15)
                               + 0.17 * cos(7.0 * phi - tSun * 0.19)
                               + 0.13 * cos(13.0 * phi + 1.3 + tSun * 0.25)
                               + 0.08 * cos(21.0 * phi - tSun * 0.17);
                float fineRays = 0.50 + 0.30 * cos(17.0 * phi + 0.7 - tSun * 0.22) + 0.20 * cos(29.0 * phi - 1.1 + tSun * 0.28);
                streamer = max(streamer, 0.0);
                fineRays = max(fineRays, 0.0);
                float windRipple = 0.80 + 0.20 * sin(u * 2.4 - tSun * 0.95 + phi * 2.0);
                float plumeBand = smoothstep(0.96, 1.38, u) * (1.0 - smoothstep(5.5, 9.5, u));
                float plume = lerp(1.0, (0.35 + 1.70 * streamer + 0.45 * fineRays * streamer) * windRipple, plumeBand);
                float3 coronaCol = lerp(float3(1.00, 0.86, 0.62), float3(1.00, 0.68, 0.38), saturate((u - 1.0) * 0.22));
                float3 outerCol = lerp(float3(1.00, 0.90, 0.76), float3(0.72, 0.85, 1.00), saturate(u * 0.12));
                sunBehindClouds += seSunIrr * coronaCol * (2.5 * kCorona * plume * coronaTaper * vac);
                sunBehindClouds += seSunIrr * outerCol * (0.24 * fCorona * (0.65 + 0.70 * streamer) * windRipple * coronaTaper * vac);

                // Camera-aligned distortion-free angular offset for delicate, fast-tapering optical diffraction needles
                float3 camR3 = WeatherComputeScreenRayWorld(float2(0.75, 0.5)) - WeatherComputeScreenRayWorld(float2(0.25, 0.5));
                float3 camU3 = WeatherComputeScreenRayWorld(float2(0.5, 0.25)) - WeatherComputeScreenRayWorld(float2(0.5, 0.75));
                camR3 = camR3 * rsqrt(max(dot(camR3, camR3), 1e-8));
                camU3 = camU3 * rsqrt(max(dot(camU3, camU3), 1e-8));
                float3 dOff = rayDir - sunDir * cosSun;
                float ax = dot(dOff, camR3);
                float ay = dot(dOff, camU3);
                float3 burstRgb = float3(0.0, 0.0, 0.0);
                [unroll]
                for (int sk = 0; sk < 3; sk++)
                {
                    // 0 = delicate horizontal anamorphic visor glint, 1/2 = razor-fine +-60 deg diffraction needles
                    float ang = (sk == 0) ? 0.0 : ((sk == 1) ? 1.0471976 : -1.0471976);
                    float sa, ca;
                    sincos(ang, sa, ca);
                    float along = abs(ax * ca + ay * sa);
                    float perp = ax * sa - ay * ca;
                    // Razor-fine anti-aliased core width (>= pixel angular width so diagonals NEVER staircase-alias!)
                    float minW = aaWidth * 0.95;
                    float baseW = (sk == 0) ? max(0.00145, minW) : max(0.00105, minW);
                    float wdt = max(minW * 0.85, baseW / (1.0 + along * 5.5));
                    float lenK = (sk == 0) ? 32.0 : 54.0;
                    float expK = (sk == 0) ? 16.0 : 36.0;
                    float amp = (sk == 0) ? 0.62 : 0.30;
                    float fall = exp(-along * expK) / (1.0 + along * lenK);
                    float s = amp * exp(-(perp * perp) / (wdt * wdt)) * fall;
                    float tip = saturate(along * ((sk == 0) ? 9.0 : 16.0));
                    float3 skCol = (sk == 0)
                        ? lerp(float3(1.0, 0.96, 0.86), float3(0.45, 0.76, 1.0), tip)
                        : lerp(float3(1.0, 0.94, 0.80), float3(0.68, 0.86, 1.0), tip);
                    burstRgb += skCol * s;
                }
                float burstGate = vac * smoothstep(0.90, 0.975, cosSun);
                sunBehindClouds += seSunIrr * burstRgb * burstGate;
            }
            // Tight blazing solar corona, Mie aureole & golden-hour sunset horizon band
            // (ZERO in deep space, ZERO on airless moons, ZERO 90/180-deg washout, ZERO in starry night!)
            if (inAtmo > 0.01 && cosSun > 0.20)
            {
                float sunAboveHoriz = smoothstep(horizDip - 0.045, horizDip + 0.04, sunElev);
                float angleKill = smoothstep(0.20, 0.62, cosSun);

                float innerCorona = exp(-sunAngle * 20.0) * 2.1 * angleKill;
                float mieHalo = (pow(saturate(cosSun), 12.0) * 0.40 + pow(saturate(cosSun), 64.0) * 1.05) * angleKill;
                float3 aureoleCol = lerp(float3(1.0, 0.95, 0.84), float3(1.0, 0.56, 0.18), sunsetWeight * 0.92)
                                  * lerp(float3(1.0, 1.0, 1.0), atmoSunTint, 0.35);
                sunBehindClouds += seSunIrr * aureoleCol * ((innerCorona + mieHalo) * inAtmo * sunAboveHoriz * 0.42);

                // Rich golden-apricot sunset horizon scattering band behind mountain silhouettes,
                // fading upward into crisp twilight steel-blue sky!
                float r = rayElev - limb;
                float limbDecay = 1.0 / (1.0 + abs(limb) * 2.0);
                float horizElevBand = exp(-max(r, -0.02) * 7.0 * limbDecay) * smoothstep(-0.12, 0.005, r);
                // Smooth below-limb golden blend so the glow hugs the curved limb seamlessly
                horizElevBand = max(horizElevBand, 0.35 * smoothstep(limb - 0.08, limb, rayElev) * exp(-max(r, 0.0) * 7.0 * limbDecay));
                // Solar gate for the golden band only: starts at horizDip so it reaches exact 0 below the horizon,
                // keeping the band anchored to the true limb without glowing into the night sky.
                float goldenSun = smoothstep(horizDip, horizDip + 0.055, sunElev);
                float horizAzim = (0.22 + 0.78 * pow(saturate(cosSun), 2.5)) * angleKill;
                float3 goldenBandCol = lerp(float3(1.0, 0.70, 0.32), float3(1.0, 0.44, 0.14), sunsetWeight);
                sunBehindClouds += seSunIrr * goldenBandCol * (sunsetWeight * horizElevBand * horizAzim * goldenSun * inAtmo * 0.92);
            }
        }

        // 2. Crepuscular godrays (E5): shaft visibility comes from the 16-tap half-res pass (near foreground
        //    < 120 m taps skipped, -1.0 sentinel when all taps hit near-fg); masked 3x3 subpixel filter here.
        float godrayAtmo = inAtmo * smoothstep(0.06, 0.48, inAtmo);
        if (drawSun && godrayAtmo > 1e-4 && cosSun > 0.42 && sunElev > horizDip - 0.01)
        {
            // Smooth off-screen edge taper eliminates hard godray pop when panning the sun past the [-0.45..1.45] shaft margin,
            // while keeping CloudGodrayTex (t83) as pure 0..1 transmittance visibility (kept flat around the unroll loop for fast FXC compile).
            float sunEdgeFade = 0.0;
            {
                float3 sunWorldPos = sunDir * 1000.0;
#ifndef SHADER_WARP_TEST
                float4 sunClip = mul(float4(sunWorldPos, 1.0), frame_.Environment.view_projection_matrix);
#else
                float4 sunClip = mul(float4(sunWorldPos, 1.0), CloudPrevViewProj);
#endif
                if (sunClip.w > 1e-4)
                {
                    float2 sunNdc = sunClip.xy / sunClip.w;
                    float2 sunUv = float2(sunNdc.x * 0.5 + 0.5, 0.5 - sunNdc.y * 0.5);
                    sunEdgeFade = smoothstep(-0.45, -0.05, sunUv.x) * (1.0 - smoothstep(1.05, 1.45, sunUv.x))
                                * smoothstep(-0.45, -0.05, sunUv.y) * (1.0 - smoothstep(1.05, 1.45, sunUv.y));
                }
            }
            // Subpixel-weighted 3x3 point-load filter over the half-res shaft buffer: dissolves 64x64 blue-noise stipple
            // while skipping -1.0 near-foreground-only texels so astronauts/struts never cast dark OR bright rims.
            float2 gHalf = ((float2)clampedXy + 0.5) * 0.5 - 0.5;
            int2 gCenter = clamp(clampedXy >> 1, int2(0, 0), halfSize - 1);
            float2 gp = gHalf - (float2)gCenter;
            float2 gLo = 0.25 - 0.5 * gp;
            float2 gHi = 0.25 + 0.5 * gp;
            float gSum = 0.0;
            float gW = 0.0;
            [unroll]
            for (int gy = -1; gy <= 1; ++gy)
            {
                [unroll]
                for (int gx = -1; gx <= 1; ++gx)
                {
                    int2 gTap = clamp(gCenter + int2(gx, gy), int2(0, 0), halfSize - 1);
                    float gVal = CloudGodrayTex.Load(int3(gTap, 0));
                    if (gVal >= 0.0)
                    {
                        float gw = (gx < 0 ? gLo.x : (gx > 0 ? gHi.x : 0.5))
                                 * (gy < 0 ? gLo.y : (gy > 0 ? gHi.y : 0.5));
                        gSum += gVal * gw;
                        gW += gw;
                    }
                }
            }
            // When every 3x3 half-res godray tap was -1.0 (fully shadowed by near foreground like a 3P astronaut),
            // fall back to local cloud transmittance (1 - cloud.a) instead of 1.0 so clear sky stays seamless
            // while dense overcast clouds never emit a false bright clear-sky godray rim around the astronaut.
            float shaftVis = gW > 1e-4 ? saturate(gSum / gW) : (1.0 - cloud.a);
            float angularFocus = pow(saturate((cosSun - 0.42) / 0.58), 1.6);
            float elevVis = smoothstep(horizDip - 0.01, horizDip + 0.055, sunElev);
            float distMask = fullIsSky ? 1.0 : (smoothstep(360.0, 2600.0, fullLinDepth) * 0.55);
            float3 shaftCol = lerp(float3(1.0, 0.96, 0.88), float3(1.0, 0.58, 0.22), sunsetWeight * 0.92)
                            * lerp(float3(1.0, 1.0, 1.0), atmoSunTint, 0.25);
            float shaftStrength = 0.34 * (1.0 + 1.25 * sunsetWeight);
            godrays = seSunIrr * shaftCol * (shaftVis * sunEdgeFade * angularFocus * elevVis * godrayAtmo * distMask * shaftStrength);
            // Only an enclosed foliage pinhole (>= 3 near-fg cardinals) darkens shafts; an open 3P astronaut edge never gets a dark rim.
            if (fullIsSky && nearFgCardinalCount >= 3)
                godrays *= 0.35;
        }

        // 3. Physical atmospheric double rainbow (antisolar primary 40.4..42.4 deg + reversed secondary 50.2..53.4 deg)
        //    Liquid rain/shower & post-rain mist only (CockpitEyeCamRel.w = rainbowMoisture); zero pow() (PUL-61 clean).
        if (rainbowMoisture > 0.01 && inAtmo > 0.08)
        {
            float antiCos = dot(rayDir, -sunDir);
            if (antiCos > 0.52)
            {
                float antiDeg = acos(clamp(antiCos, -1.0, 1.0)) * 57.2957795;

                // Primary bow (silky continuous dispersion: red outside ~42.30 deg -> orange -> green -> cyan -> violet inside ~40.15 deg)
                float dR1 = (antiDeg - 42.30) * (1.0 / 0.48);
                float dO1 = (antiDeg - 41.78) * (1.0 / 0.46);
                float dG1 = (antiDeg - 41.25) * (1.0 / 0.46);
                float dC1 = (antiDeg - 40.72) * (1.0 / 0.46);
                float dV1 = (antiDeg - 40.18) * (1.0 / 0.50);
                float3 primarySpec = float3(1.00, 0.14, 0.04) * exp(-dR1 * dR1)
                                   + float3(1.00, 0.62, 0.06) * exp(-dO1 * dO1)
                                   + float3(0.24, 0.96, 0.22) * exp(-dG1 * dG1)
                                   + float3(0.08, 0.64, 1.00) * exp(-dC1 * dC1)
                                   + float3(0.46, 0.16, 0.98) * exp(-dV1 * dV1);
                // Delicate supernumerary inner interference band + very subtle bright inner disc glow (Alexander's contrast)
                float dSup = (antiDeg - 39.45) * (1.0 / 0.38);
                primarySpec += float3(0.42, 0.80, 0.72) * (exp(-dSup * dSup) * 0.14);
                float innerGlow = smoothstep(43.2, 37.5, antiDeg) * 0.012;

                // Secondary double bow (~22% strength, physically REVERSED: red inside ~50.6 deg -> violet outside ~53.0 deg)
                float dR2 = (antiDeg - 50.65) * (1.0 / 0.64);
                float dG2 = (antiDeg - 51.80) * (1.0 / 0.66);
                float dV2 = (antiDeg - 52.95) * (1.0 / 0.68);
                float3 secondarySpec = (float3(1.00, 0.22, 0.06) * exp(-dR2 * dR2)
                                      + float3(0.32, 0.92, 0.26) * exp(-dG2 * dG2)
                                      + float3(0.42, 0.22, 0.96) * exp(-dV2 * dV2)) * 0.22;

                float rbSunGate = smoothstep(0.015, 0.10, sunElev) * (1.0 - smoothstep(0.48, 0.66913, sunElev));
                float rbAtmoGate = smoothstep(0.50, 0.80, inAtmo);
                float rbDistGate = fullIsSky ? 1.0 : smoothstep(220.0, 1200.0, fullLinDepth);
                // Anchored to the TRUE local horizontal plane (rayElev = 0), never the dipped horizon: the bow is a
                // 42 deg cone about the antisolar point (-sunElev), so rays below horizontal would curl it past 180 deg.
                float rbHorizGate = smoothstep(-0.015, 0.065, rayElev);
                float3 rbPlanetDelta = CloudPlanetCtr.xyz - ws_planetCtr.xyz;
                bool rbSamePlanet = ws_planetCtr.w > 0.5
                    && dot(rbPlanetDelta, rbPlanetDelta) < 10000.0;
                float rbCamR = length(-ws_planetCtr.xyz);
                float rbAltGate = rbSamePlanet && CloudShellParams.x > 0.0
                    ? (1.0 - smoothstep(CloudShellParams.x - 350.0, CloudShellParams.x + 150.0, rbCamR))
                    : (ws_planetCtr.w > 0.5 && ws_roofE1.w > 100.0
                        ? 1.0 - smoothstep(ws_roofE1.w + 3500.0, ws_roofE1.w + 5500.0, rbCamR)
                        : 0.0);
                float rbStrength = rainbowMoisture * rbSunGate * rbAtmoGate * rbDistGate * rbHorizGate * rbAltGate;

                float3 rbTint = lerp(float3(1.0, 1.0, 1.0), atmoSunTint, 0.55);
                rainbowRgb = (primarySpec + secondarySpec + float3(innerGlow, innerGlow, innerGlow))
                           * rbTint * seSunIrr * (rbStrength * (0.14 + 0.12 * (1.0 - cloud.a)));
            }
        }
    }

    // 3. Analytical single-layer cirrus (half-res, rAnvil + 600 m). Sky pixels upsample bilinearly; opaque
    //    pixels only receive it when the geometry lies strictly beyond the cirrus layer hit.
    float4 cirrus = float4(0.0, 0.0, 0.0, 0.0);
    bool camBelowCirrus = true;
    float wBelow = 1.0;
    if (drawClouds)
    {
        float rCirrus = max(CloudShellParams.z, max(CloudShellParams.y, CloudShellParams.x + 200.0) + 100.0) + 600.0;
        float3 ocC = -CloudPlanetCtr.xyz;
        float camR = sqrt(max(dot(ocC, ocC), 1.0));
        camBelowCirrus = camR < rCirrus;
        wBelow = smoothstep(-1500.0, 1500.0, rCirrus - camR);
        if (fullIsSky)
        {
            cirrus = CloudSkyHalfTex.SampleLevel(WeatherClampSampler, uv, 0.0);
        }
        else
        {
            float c0, c1;
            if (IntersectSphereInterval(ocC, rayDir, rCirrus, c0, c1))
            {
                // Same thin-slab weighting as VolumetricCloudsHalf.hlsl: either shell hit may sit in front of the geometry
                float wSlab = smoothstep(-300.0, 300.0, rCirrus - camR);
                bool hitFront = (wSlab > 1e-3 && c1 > 0.0 && fullRayDist > c1)
                             || (wSlab < 0.999 && c0 > 0.0 && fullRayDist > c0);
                // Inside the +-300 m slab both roots contribute to the half-res texel. If this opaque pixel sits between the
                // roots, the half-res value (computed for a neighbouring sky/farther pixel) still contains the occluded
                // far hit: re-evaluate the sheet at full res against THIS pixel's depth so only the unoccluded root draws.
                bool bothRoots = wSlab > 1e-3 && wSlab < 0.999 && c0 > 0.0 && c1 > 0.0;
                bool orbitCirrusSmooth = (camR > rCirrus + 300.0 && !bothRoots && hitFront && c0 > 0.0);
                bool allCirrusBehind = orbitCirrusSmooth;
                if (orbitCirrusSmooth)
                {
                    int2 cirrusH0 = clamp((int2)floor(((float2)clampedXy + 0.5) * 0.5 - 0.5), int2(0, 0), halfSize - 1);
                    [unroll]
                    for (int cy = 0; cy <= 1; cy++)
                    {
                        [unroll]
                        for (int cx = 0; cx <= 1; cx++)
                        {
                            int2 ct = clamp(cirrusH0 + int2(cx, cy), int2(0, 0), halfSize - 1);
                            float cd = HalfResNearestHwDepth(ct, fullSize);
                            float cRay = cd <= 1e-8 ? 1e6 : WeatherLinearizeDepth(clamp(cd, 1e-8, 1.0)) * rayScale;
                            allCirrusBehind = allCirrusBehind && cRay > c0;
                        }
                    }
                }
                if (bothRoots)
                {
                    float3 cSunDir, cSunIrr;
                    float cSunLuma;
                    CloudCirrusSunSetup(cSunDir, cSunIrr, cSunLuma);
                    cirrus = CloudAnalyticCirrus(rayDir, fullRayDist, fullIsSky, cSunDir, cSunIrr, cSunLuma);
                }
                else if (hitFront)
                {
                    if (allCirrusBehind)
                        cirrus = CloudSkyHalfTex.SampleLevel(WeatherClampSampler, uv, 0.0);
                    else
                        cirrus = CloudSkyHalfTex.Load(int3(clamp(clampedXy >> 1, int2(0, 0), halfSize - 1), 0));
                }
            }
        }
        cirrus = float4(clamp(cirrus.rgb, 0.0, 96.0), saturate(cirrus.a));
    }

    // Premultiplied alpha composite: clouds sit physically ON TOP of sun disc, aureole & cirrus (cirrus on top
    // of the deck when viewed from above). BlendAlphaPremult: LBuffer_new = rgb + LBuffer_old * (1 - alpha).
    // Keep cloud HDR clamped to 96.0 while giving the solar disc 384.0 headroom so live SE
    // (SunIntensity=50 -> seSunIrr~15.9) preserves Eddington limb darkening and golden-hour tint.
    float cloudTrans = 1.0 - cloud.a;
    float3 cloudClamped = clamp(cloud.rgb, 0.0, 96.0);
    float3 belowFormula = (sunBehindClouds * (1.0 - cirrus.a) + cirrus.rgb) * cloudTrans + cloudClamped;
    float3 aboveFormula = (sunBehindClouds * cloudTrans + cloudClamped) * (1.0 - cirrus.a) + cirrus.rgb;
    float3 layered = lerp(aboveFormula, belowFormula, wBelow);
    float3 finalRgb = clamp(layered + godrays + rainbowRgb, 0.0, 384.0);
    float finalA = saturate(1.0 - cloudTrans * (1.0 - cirrus.a));
    return float4(finalRgb, finalA);
}

float4 __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
