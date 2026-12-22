// RevaleWeather Layer 2b' (Wave 1 / A2 + E5) — Half-Res Analytical Cirrus & Crepuscular Godray Visibility
// Runs at W/2 x H/2 right after the volumetric raymarch (reads the CURRENT half-res cloud buffer on t76).
//   SV_Target0 (t82): analytical single-layer high cirrus at rAnvil + 600 m (premultiplied rgb, a), one
//                     ray-sphere hit, CloudShapeTex/CloudDetailTex x weather-map B + pre-frontal anvil blowoff.
//   SV_Target1 (t83): 16-tap crepuscular shaft visibility (near-foreground < 120 m taps skipped, -1.0 sentinel when all taps are near-fg, point-loaded
//                     half-res cloud alpha so the astronaut cutout never fans), upsampled by the composite.

#include "CloudCommon.hlsli"

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

struct CloudHalfOut
{
    float4 cirrus : SV_Target0;
    float  godray : SV_Target1;
};

CloudHalfOut ps_main(WeatherFullscreenVsOut inp)
{
    CloudHalfOut o;
    o.cirrus = float4(0.0, 0.0, 0.0, 0.0);
    o.godray = 0.0;

    bool drawClouds = (CloudPlanetCtr.w > 0.5 && CloudShellParams.w > 1e-4);
    bool drawSun = (CloudBasisE2.w > 0.5);
    if (!drawClouds && !drawSun)
        return o;

    int2 hxy = (int2)inp.pos.xy;
    int2 fullSize = max((int2)CloudTexSizeParams.xy, int2(1, 1));
    int2 halfSize = max((int2)CloudTexSizeParams.zw, int2(1, 1));
    float2 uv = ((float2)hxy + 0.5) / (float2)halfSize;
    int2 fullXy = min(hxy * 2, fullSize - 1);

    float3 rayWorld = WeatherComputeScreenRayWorld(uv);
    float rayScaleSq = dot(rayWorld, rayWorld);
    float rayScale = rayScaleSq > 1e-6 ? sqrt(rayScaleSq) : 1.0;
    float3 rayDir = rayScaleSq > 1e-6 ? (rayWorld / rayScale) : float3(0.0, 0.0, -1.0);

    float rBaseH = max(CloudShellParams.x, 100.0);
    float rTopH = max(CloudShellParams.y, rBaseH + 200.0);
    float rCirrusOuter = max(CloudShellParams.z, rTopH + 100.0) + 600.0;
    float cOut0, cOut1;
    bool hitCirrusOuter = IntersectSphereInterval(-CloudPlanetCtr.xyz, rayDir, rCirrusOuter, cOut0, cOut1);
    float farSkyCutoff = (hitCirrusOuter && cOut1 > 0.0) ? (cOut1 + 140.0) : 1e9;

    float blockNearestHw;
    bool blockAnySky;
    bool blockDepthEdge;
    bool blockNearFg;
    HalfResBlockDepthInfoEx(hxy, fullSize, rayScale, farSkyCutoff, blockNearestHw, blockAnySky, blockDepthEdge, blockNearFg);
    float rawSceneDist = (blockNearestHw <= 1e-8) ? 1e7 : WeatherLinearizeDepth(clamp(blockNearestHw, 1e-8, 1.0)) * rayScale;
    bool isSky = (blockAnySky && (blockNearestHw <= 1e-8)) || (rawSceneDist > farSkyCutoff);
    float sceneDist = isSky ? 1e7 : rawSceneDist;

    float3 sunDir, seSunIrr;
    float sunLuma;
    CloudCirrusSunSetup(sunDir, seSunIrr, sunLuma);

    if (drawClouds)
        o.cirrus = CloudAnalyticCirrus(rayDir, sceneDist, isSky, sunDir, seSunIrr, sunLuma);

    // E5: 16-tap half-res crepuscular shaft visibility (composite applies masked 3x3 filter + focus/elevation/distance masks)
    float cosSun = dot(rayDir, sunDir);
    if (drawSun && cosSun > 0.42)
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
            // Keep CloudGodrayTex as pure 0..1 transmittance visibility (1.0 = unoccluded clear sky, -1.0 = near-fg sentinel);
            // smooth off-screen sunEdgeFade is applied to final godray radiance in VolumetricCloudsComposite.hlsl.
            if (sunUv.x >= -0.45 && sunUv.x <= 1.45 && sunUv.y >= -0.45 && sunUv.y <= 1.45)
            {
                float2 rayDelta = (sunUv - uv) / 16.0;
                float deltaLen = length(rayDelta);
                if (deltaLen > 0.028)
                {
                    rayDelta *= (0.028 / deltaLen);
                    deltaLen = 0.028;
                }
                float2 rayDir2D = deltaLen > 1e-5 ? (rayDelta / deltaLen) : float2(1.0, 0.0);

                // Clip the whole segment before jittering. Discarding taps after jittering
                // could leave alternating edge pixels with no valid taps when the sun is off-screen.
                float2 endUv = uv + rayDelta * 16.0;
                if (any(endUv < 0.0) || any(endUv > 1.0))
                {
                    float2 room = float2(rayDelta.x < 0.0 ? uv.x : 1.0 - uv.x,
                                         rayDelta.y < 0.0 ? uv.y : 1.0 - uv.y);
                    float2 fraction = room / max(abs(rayDelta) * 16.0, 1e-6);
                    rayDelta *= saturate(min(fraction.x, fraction.y));
                }
                float2 perpUv = float2(-rayDir2D.y, rayDir2D.x) * 0.004;

                // Static 64x64 toroidal Ulichney blue noise (stage-scoped t85; zero sunrise/sunset flicker)
                float ign = CloudOrderedDither(hxy, 0.0);
                float2 sampleUv = uv + rayDelta * ign;
                float illumDecay = 1.0;
                float shaftAccum = 0.0;
                float weightSum = 0.0;

                [loop]
                for (int tap = 0; tap < 16; tap++)
                {
                    int2 tapFullXy = clamp((int2)(sampleUv * (float2)fullSize), int2(0, 0), fullSize - 1);
                    int2 tapHalfXy = clamp(tapFullXy >> 1, int2(0, 0), halfSize - 1);
                    float tapNearestHw = HalfResNearestHwDepth(tapHalfXy, fullSize);
                    bool isNearFg = false;
                    float tapTerrainTrans = 1.0;
                    if (tapNearestHw > 1e-8)
                    {
                        float tapLin = WeatherLinearizeDepth(clamp(tapNearestHw, 1e-8, 1.0)) * rayScale;
                        if (tapLin < 120.0)
                            isNearFg = true;
                        else
                        {
                            // Occlude only terrain inside our own atmosphere; distant planets/moons cast no shaft cone.
                            float blocker = smoothstep(120.0, 420.0, tapLin) * (1.0 - smoothstep(12000.0, 20000.0, tapLin));
                            tapTerrainTrans = 1.0 - blocker;
                        }
                    }
                    if (!isNearFg)
                    {
                        float tapCloudTrans = 1.0;
                        if (drawClouds)
                        {
                            // Point-load half-res texels (never bilinear-bleed across zeroed astronaut cutouts!)
                            float cSum = saturate(CloudHistoryTex.Load(int3(tapHalfXy, 0)).a) * 0.50;
                            float cW = 0.50;

                            // Side taps: fast 2x2 nearest reverse-Z depth so a mixed foreground pine block is never admitted.
                            int2 h1 = clamp(((int2)(clamp(sampleUv + perpUv, 0.001, 0.999) * (float2)fullSize)) >> 1, int2(0, 0), halfSize - 1);
                            float n1Hw = HalfResNearestHwDepth(h1, fullSize);
                            if (n1Hw <= 1e-8 || WeatherLinearizeDepth(clamp(n1Hw, 1e-8, 1.0)) * rayScale >= 120.0)
                            {
                                cSum += saturate(CloudHistoryTex.Load(int3(h1, 0)).a) * 0.25;
                                cW += 0.25;
                            }

                            int2 h2 = clamp(((int2)(clamp(sampleUv - perpUv, 0.001, 0.999) * (float2)fullSize)) >> 1, int2(0, 0), halfSize - 1);
                            float n2Hw = HalfResNearestHwDepth(h2, fullSize);
                            if (n2Hw <= 1e-8 || WeatherLinearizeDepth(clamp(n2Hw, 1e-8, 1.0)) * rayScale >= 120.0)
                            {
                                cSum += saturate(CloudHistoryTex.Load(int3(h2, 0)).a) * 0.25;
                                cW += 0.25;
                            }

                            tapCloudTrans = 1.0 - (cSum / cW);
                        }

                        shaftAccum += tapTerrainTrans * tapCloudTrans * illumDecay;
                        weightSum += illumDecay;
                    }
                    sampleUv += rayDelta;
                    illumDecay *= 0.910;
                }

                // -1.0 sentinel in signed R16_Float when every radial tap hit near-foreground (<120 m); composite skips it.
                o.godray = weightSum > 1e-4 ? saturate(shaftAccum / weightSum) : -1.0;
            }
        }
    }

    return o;
}

CloudHalfOut __pixel_shader(WeatherFullscreenVsOut inp)
{
    return ps_main(inp);
}
