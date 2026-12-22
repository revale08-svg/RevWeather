// RevaleWeather Phase 5 (Pass B) — Depth-Aware Bilateral HDR Volumetric Spotlight Composite
// Runs at RevRenderBus RenderStage.AfterTransparent (Order 15) with additive HDR blend (One, One)
// into LBuffer (no DSV bound; reads full-res DepthSrc t66 and half-res VolLightTex t80).
// Locked registers (SharedGpuSlotMap):
//   b11: SpotlightVolCB (128 B; unbound in finally)
//   t66: Raw reversed-Z DepthSrc
//   t80: Half-res RGBA16F volumetric scatter texture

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

Texture2D<float4> VolLightTex : register(t80);

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

float4 ps_main(WeatherFullscreenVsOut inp) : SV_Target0
{
    float sigmaScatter = max(ScatterParams.x, 0.0);
    bool isDebugLights = (FrameMeta.z > 0.5);
    if (sigmaScatter <= 1e-6 && !isDebugLights)
        return float4(0.0, 0.0, 0.0, 1.0);

    int2 xy = (int2)inp.pos.xy;
    int2 fullSize = max((int2)(FullSizeAndKnee.xy + 0.5), int2(1, 1));
    int2 halfSize = max((int2)(CountsAndSize.zw + 0.5), int2(1, 1));
    int2 clampedXy = clamp(xy, int2(0, 0), fullSize - 1);

    float maxVolDist = max(ScatterParams.w, 1.0);
    float centerHw = DepthSrc.Load(int3(clampedXy, 0));
    bool centerIsSky = (centerHw <= 1e-6);
    float centerDepth = centerIsSky
        ? maxVolDist
        : min(max(WeatherLinearizeDepth(clamp(centerHw, 1e-6, 1.0)), 0.0), maxVolDist);

    // 3x3 (9-tap) depth-aware edge-preserving bilateral de-stipple upsample. Half-res march jitter + shadow-map
    // aliasing leaves salt-and-pepper grain along caster silhouettes inside beams; a Gaussian-weighted 3x3 over the
    // half-res buffer dissolves it while the depth term (sky/non-sky and >45% relative depth jumps rejected) keeps
    // opaque silhouettes razor sharp (zero foreground edge bleed). Tap depth = exact Pass A representative pixel (ht * 2).
    float2 halfCoord = ((float2)clampedXy + 0.5) * 0.5 - 0.5;
    int2 hc = clamp((int2)floor(halfCoord + 0.5), int2(0, 0), halfSize - 1);

    float3 accum = float3(0.0, 0.0, 0.0);
    float wSum = 0.0;
    float3 bilAccum = float3(0.0, 0.0, 0.0);
    float bilSum = 0.0;
    float bestDepthErr = 1e9;
    float3 bestDepthRgb = float3(0.0, 0.0, 0.0);

    [unroll]
    for (int dy = -1; dy <= 1; dy++)
    {
        [unroll]
        for (int dx = -1; dx <= 1; dx++)
        {
            int2 ht = clamp(hc + int2(dx, dy), int2(0, 0), halfSize - 1);
            float2 dd = (float2)(hc + int2(dx, dy)) - halfCoord;
            float bilW = exp(-dot(dd, dd) * 1.15);

            int2 repFullXy = min(ht * 2, fullSize - 1);
            float tapHw = DepthSrc.Load(int3(repFullXy, 0));
            bool tapIsSky = (tapHw <= 1e-6);
            float tapDepth = tapIsSky
                ? maxVolDist
                : min(max(WeatherLinearizeDepth(clamp(tapHw, 1e-6, 1.0)), 0.0), maxVolDist);

            float3 tapRgb = max(VolLightTex.Load(int3(ht, 0)).rgb, float3(0.0, 0.0, 0.0));
            if (!all(isfinite(tapRgb)))
                tapRgb = float3(0.0, 0.0, 0.0);

            bilAccum += tapRgb * bilW;
            bilSum += bilW;

            float depthErr = abs(tapDepth - centerDepth);
            if (depthErr < bestDepthErr)
            {
                bestDepthErr = depthErr;
                bestDepthRgb = tapRgb;
            }

            float relDiff = depthErr / max(min(centerDepth, tapDepth), 1.0);
            float depthW;
            if (centerIsSky != tapIsSky && relDiff > 0.25)
            {
                depthW = 0.0;
            }
            else if (relDiff > 0.45)
            {
                depthW = 0.0;
            }
            else
            {
                depthW = exp(-relDiff * 10.0);
            }

            float w = bilW * depthW;
            accum += tapRgb * w;
            wSum += w;
        }
    }

    float3 rgb;
    if (wSum > 1e-4)
    {
        rgb = accum / wSum;
    }
    else if (bestDepthErr < 1e8)
    {
        // Sharp silhouette pixel with zero same-depth half-res tap: prefer nearest depth tap over cross-edge bleed,
        // but never paint a far/bright background tap onto a thin near foreground silhouette (halo).
        bool thinFg = (!centerIsSky && centerDepth < 20.0 && bestDepthErr > centerDepth * 0.45);
        rgb = thinFg ? float3(0.0, 0.0, 0.0) : bestDepthRgb;
    }
    else
    {
        rgb = (bilSum > 1e-4) ? (bilAccum / bilSum) : float3(0.0, 0.0, 0.0);
    }

    if (!all(isfinite(rgb)))
        rgb = float3(0.0, 0.0, 0.0);
    rgb = max(rgb, float3(0.0, 0.0, 0.0));

    // C1-smooth chroma-preserving soft HDR knee shoulder preserving low/mid scatter and saturated block colors
    // while capping stacked beam peaks <= hdrKneeMax (default 2.5) so Hable tonemapping never bleaches hues white.
    float hdrKneeMax = max(FullSizeAndKnee.z, 0.5);
    float kneeStart = hdrKneeMax * 0.5;
    float peak = max(rgb.r, max(rgb.g, rgb.b));
    if (peak > kneeStart)
    {
        float excess = peak - kneeStart;
        float compressed = kneeStart + kneeStart * (excess / (excess + kneeStart));
        rgb *= (compressed / peak);
    }
    rgb = clamp(rgb, 0.0, hdrKneeMax);

    // /rw debug lights: clear false-color luminance heatmap to inspect cone bounds & shadow shafts
    if (isDebugLights)
    {
        float luma = dot(rgb, float3(0.2126, 0.7152, 0.0722));
        if (luma > 1e-5)
        {
            float h = saturate(log2(1.0 + luma * 48.0) * 0.36);
            float3 heat = lerp(float3(0.03, 0.12, 0.38), float3(0.05, 0.88, 0.96), saturate(h * 2.0));
            heat = lerp(heat, float3(1.0, 0.86, 0.12), saturate((h - 0.45) * 2.5));
            heat = lerp(heat, float3(1.0, 0.22, 0.14), saturate((h - 0.82) * 5.5));
            rgb = clamp(heat * (0.30 + 1.35 * h), 0.0, hdrKneeMax);
        }
        else
        {
            rgb = float3(0.0, 0.0, 0.0);
        }
    }

    return float4(rgb, 1.0);
}

float4 __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
