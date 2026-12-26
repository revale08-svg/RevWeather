// RevaleWeather Layer 1 — Pre-Lighting Deferred G-Buffer Weather Coating Pass
// Runs in RevRenderBus RenderStage.BeforeLighting (right before MyLightsRendering.Render).
// Reads shared resources from WeatherCommon.hlsli (b8, t66 Depth, t68 RoomMask, t69 RoofHeightmap,
// t70 MacroLUT, t71 RippleLUT, t73 CoverLUT, s10/s11) + borrowed GBuffer0/1/2 copies (t65, t67, t72).
// Writes modified GBuffer0/1/2 via MRT (SV_Target0..2).

#define REVALE_USE_WATER_SURFACE_MAP 1
#include "WeatherCommon.hlsli"
#include "ImprintCommon.hlsli"

Texture2D<float4> GBuffer0Src : register(t65);
Texture2D<float4> GBuffer1Src : register(t67);
Texture2D<float4> GBuffer2Src : register(t72);

struct MrtOut
{
    float4 gb0 : SV_Target0; // base_color (sRGB), LOD
    float4 gb1 : SV_Target1; // packed view normal (xy), AO (z), flags (w)
    float4 gb2 : SV_Target2; // metalness (x), gloss (y), emissive (z), coverage (w)
};

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

// Band-limited 2-layer concentric raindrop ripple tangent perturbation
float2 EvalRippleLayer(float2 uv, float speed, float timeOff, float tSec, float mip)
{
    float4 lut = WeatherRippleLut.SampleLevel(WeatherWrapSampler, uv, mip);
    float2 rdir = lut.xy * 2.0 - 1.0;
    float ph = lut.z;
    float rr = lut.w;

    float age = frac(tSec * speed + ph + timeOff);
    float waveR = age * 0.88;
    float diff = rr - waveR;
    float env = exp(-(diff * diff) * 27.04); // (diff * 5.2)^2
    float fadeAge = pow(1.0 - age, 1.35) * saturate(age * 9.0);
    float fadeRad = saturate((0.96 - rr) * 5.0) * saturate(rr * 6.5);
    float amp = sin(diff * 22.0) * env * fadeAge * fadeRad;
    return rdir * amp;
}

// Anti-tiled single ripple layer: rotate local cell offset, random time phase, inverse-rotate normal perturbation back
float2 EvalRippleLayerNoTile(float2 worldUv, float freq, float speed, float timeOff, float tSec, float mip)
{
    float2 p = worldUv * freq;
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
    float2 r0uv = float2(ca0 * dk0.x - sa0 * dk0.y, sa0 * dk0.x + ca0 * dk0.y) + h0v.xy;
    float2 r1uv = float2(ca1 * dk1.x - sa1 * dk1.y, sa1 * dk1.x + ca1 * dk1.y) + h1v.xy;
    float2 r2uv = float2(ca2 * dk2.x - sa2 * dk2.y, sa2 * dk2.x + ca2 * dk2.y) + h2v.xy;

    // Random per-cell time phase breaks temporal lockstep
    float2 n0 = EvalRippleLayer(r0uv, speed, timeOff + h0v.x * 0.97 + h0v.y * 0.53, tSec, mip);
    float2 n1 = EvalRippleLayer(r1uv, speed, timeOff + h1v.x * 0.97 + h1v.y * 0.53, tSec, mip);
    float2 n2 = EvalRippleLayer(r2uv, speed, timeOff + h2v.x * 0.97 + h2v.y * 0.53, tSec, mip);

    // Inverse-rotate tangent perturbation back to world (E1, E2) space
    float2 nb0 = float2(ca0 * n0.x + sa0 * n0.y, -sa0 * n0.x + ca0 * n0.y);
    float2 nb1 = float2(ca1 * n1.x + sa1 * n1.y, -sa1 * n1.x + ca1 * n1.y);
    float2 nb2 = float2(ca2 * n2.x + sa2 * n2.y, -sa2 * n2.x + ca2 * n2.y);

    float2 acc = nb0 * bary.x + nb1 * bary.y + nb2 * bary.z;
    float invNorm = rsqrt(max(dot(bary, bary), 0.3333333));
    return acc * invNorm;
}

float2 EvalPuddleRipples(float2 worldUv, float tSec, float mip)
{
    float2 n1 = EvalRippleLayerNoTile(worldUv, 0.42, 0.85, 0.0, tSec, mip);
    float2 n2 = EvalRippleLayerNoTile(worldUv + float2(7.31, 13.17), 0.538, 1.05, 0.43, tSec, mip);
    return n1 + n2 * 0.88;
}

// ----------------------------------------------------------------------------------------------------------------------
// Wave 4E shoreline wet band (Lagarde 2013 porosity darkening / Lekner & Dorf 1988 wet-surface optics)
// ----------------------------------------------------------------------------------------------------------------------
static const float SHORE_MAX_BAND = 4.5;     // OceanShoreState.MaxWetBandM
static const float SHORE_MAX_TROUGH = 2.6;   // max wave trough depth below mean sea that still receives shore wetness
static const float SHORE_DRAW_RANGE = 220.0; // OceanShoreState.ShoreDrawRangeM

// Hardware stencil of the live depth buffer (X24_TYPELESS_G8_UINT view); bit 0x20 = terrain (voxel) pixel.
Texture2D<uint2> StencilSrc : register(t84);

// ws_planetCtr.w = HasPlanet(1) + code (20-bit, v0.5.24):
//   bit 0        : stencil tagger live
//   bits  1.. 6  : ampProxy quantised 0.05..2.0 m (63 steps)
//   bits  7..12  : seaState01 quantised 0..1 (63 steps)
//   bit 13       : hasSwashPhase (Tidewright v0.2.12+)
//   bits 14..19  : swashPhase01 quantised 0..1 (63 steps)
// When bit13==0 the code is bit-identical to the pre-v0.5.24 13-bit layout.
void DecodeShoreParams(out float ampM, out float sea01, out bool stencilOn)
{
    float c = max(ws_planetCtr.w - 1.0, 0.0);
    uint code = (uint)(c + 0.5);
    stencilOn = (code & 1u) != 0u;
    ampM = lerp(0.05, 2.0, (float)((code >> 1) & 63u) * (1.0 / 63.0));
    sea01 = (float)((code >> 7) & 63u) * (1.0 / 63.0);
}

// Extended decode: also unpacks the Tidewright live swash phase (bits 13-19).
void DecodeShoreParamsEx(out float ampM, out float sea01, out bool stencilOn, out float swashPhase01, out bool hasSwash)
{
    float c = max(ws_planetCtr.w - 1.0, 0.0);
    uint code = (uint)(c + 0.5);
    stencilOn = (code & 1u) != 0u;
    ampM = lerp(0.05, 2.0, (float)((code >> 1) & 63u) * (1.0 / 63.0));
    sea01 = (float)((code >> 7) & 63u) * (1.0 / 63.0);
    hasSwash = (code & (1u << 13)) != 0u;
    swashPhase01 = (float)((code >> 14) & 63u) * (1.0 / 63.0);
}

// 2026-12-26 WET THINGS SPARKLED: a wet coat is a near mirror (gloss 0.9 and up) laid over a normal that turns within a pixel or two, on ripples far
// down a beach, on leaves, on armour edges. A one-pixel highlight lands on another pixel every frame, and no edge filter sees it. The turn of the
// normal over the neighbours is roughness this pixel cannot show: it goes into the lobe (Kaplanyan et al. 2016; Tokuyoshi and Kaplanyan 2019).
// Neighbours across a depth edge are another surface and do not count. A flat puddle or a smooth hull keeps its mirror.
float WeatherFilteredGloss(int2 xy, float2 encN, float hwDepth, float gloss, float glossBefore)
{
    if (gloss <= glossBefore + 0.02 || gloss < 0.35)
        return gloss;
    float3 n0 = UnpackNormalSafe(encN);
    float var = 0.0, cnt = 0.0;
    [unroll]
    for (int k = 0; k < 4; k++)
    {
        int2 q = xy + int2(k == 0 ? 1 : (k == 1 ? -1 : 0), k == 2 ? 1 : (k == 3 ? -1 : 0));
        float dq = DepthSrc.Load(int3(q, 0));
        if (abs(dq - hwDepth) > 0.04 * hwDepth)
            continue;
        float3 nq = UnpackNormalSafe(GBuffer1Src.Load(int3(q, 0)).xy), dn = nq - n0;
        float same = smoothstep(0.05, 0.30, dot(nq, n0));     // the next face round an armour edge is not roughness of this one
        var += dot(dn, dn) * same;
        cnt += same;
    }
    if (cnt < 0.5)
        return gloss;
    float rough = 1.0 - gloss, a2 = rough * rough;
    a2 = sqrt(saturate(a2 * a2 + min(0.5 * var / cnt, 0.18)));
    return max(min(gloss, 1.0 - sqrt(a2)), glossBefore);
}

// shoreDarkenMul: final albedo multiplier (already weighted, 1 = untouched); shoreTargetGloss: gloss at full weight;
// shoreWetWeight: 0..1 coverage. Rejects deep seabed, seaH > MaxWetBand, depth >= ShoreDrawRange and overhangs.
void ComputeShoreWetness(float3 posCamRel, float3 Nworld, float3 surfaceUp, float2 worldUV, float depth,
    float metalness, float gloss, float ao, float waterR,
    out float shoreDarkenMul, out float shoreTargetGloss, out float shoreWetWeight)
{
    shoreDarkenMul = 1.0;
    shoreTargetGloss = gloss;
    shoreWetWeight = 0.0;

    if (waterR <= 1.0 || ws_planetCtr.w <= 0.5)
        return;
    float3 toP = posCamRel - ws_planetCtr.xyz;
    float rP = length(toP);
    float seaH = rP - waterR;
    // The same height without the planet's radius in it. At 52 km a float steps by 4 mm and the step changes with every move of the camera,
    // which on a flat beach walks the wet line up and down by a hand. Camera height (packed in double) + the pixel's rise over it.
    if (ws_roofE1.w > 100.0)
    {
        float rC = length(ws_planetCtr.xyz);
        float rise = (dot(posCamRel, posCamRel) - 2.0 * dot(posCamRel, ws_planetCtr.xyz)) / max(rP + rC, 1.0);
        float fineH = ws_upAlt.w + (ws_roofE1.w - waterR) + rise;
        if (abs(fineH - seaH) < 0.25)
            seaH = fineH;
    }
    if (seaH < -SHORE_MAX_TROUGH || seaH > SHORE_MAX_BAND || depth >= SHORE_DRAW_RANGE)
        return;

    // Overhang suppression (zero at/below slopeCos -0.14; vertical 90 deg cliffs at 0.0 stay wet) and soft 1:1 cliff / beach transition around cos 45 deg = 0.7071
    float slopeCos = dot(Nworld, surfaceUp);
    float overhang = smoothstep(-0.14, 0.04, slopeCos);
    if (overhang <= 0.0)
        return;
    float cliff = 1.0 - smoothstep(0.62, 0.79, slopeCos);

    float ampM, sea01, swashPh01;
    bool stencilOn, hasSwashPh;
    DecodeShoreParamsEx(ampM, sea01, stencilOn, swashPh01, hasSwashPh);
    float ampN = saturate((ampM - 0.05) * (1.0 / 1.95));
    float energy = saturate(0.55 * ampN + 0.45 * sea01);

    // Wave trough: fade wetness smoothly from full (at sea level) to zero at -troughDepth
    float troughDepth = clamp(max(ampM * 1.35, 0.90), 0.90, SHORE_MAX_TROUGH);
    float subFade = smoothstep(-troughDepth, -troughDepth * 0.45, seaH);

    // A beach is wet as far as its waves run: Tidewright's sheet climbs 0.06..0.16 m in an ordinary sea and about 0.4 m in a storm. A straight
    // 0.30..0.90 m stood metres past the last wave on flat sand. Capillary rise adds a few centimetres. Cliff splash / surge 1.0..2.5 m.
    // Without Tidewright's live waves (no swash phase) there is no run-up to match: the wind's own 0.30..0.90 m, as before.
    float beachReach = hasSwashPh ? lerp(0.10, 0.90, pow(energy, 2.4)) : lerp(0.30, 0.90, energy);
    float reach = lerp(beachReach, lerp(1.0, 2.5, energy), cliff);
    reach *= (1.0 + (1.0 - ao) * 0.30); // G-buffer rock-crevice wicking

    // World-anchored, footprint-faded breakup (horizontal via worldUV, vertical via seaH): never a flat painted stripe.
    // Skip all LUT taps once noiseAmp fades to 0 beyond 200 m.
    float noiseAmp = 1.0 - smoothstep(60.0, 200.0, depth);
    float nMacro = 0.5, nMed = 0.5;
    float nF = 0.5;
    if (noiseAmp > 0.001)
    {
        float macroMip = clamp(log2(max(depth * 0.06, 1.0)), 0.0, 7.0);
        float4 nMacroS = WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(seaH * 0.4, -seaH * 0.3), 0.085, macroMip);
        float4 nMedS = WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(-seaH * 0.7, seaH * 0.5), 0.36, macroMip);
        float4 nFineS = WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(seaH * 1.1, seaH * 0.8), 1.65, macroMip);
        nMacro = nMacroS.r;
        nMed = nMedS.g;
        float nFine = nFineS.r;
        float n = saturate(nMacro * 0.48 + nMed * 0.34 + nFine * 0.18);
        nF = lerp(0.5, n, noiseAmp);
    }
    float breakup = lerp(lerp(0.68, 1.22, nF), lerp(0.50, 1.32, nF), cliff);
    reach *= breakup;

    float h01 = max(seaH, 0.0) / max(reach, 0.05); // wave-trough rock (seaH < 0) gets h01 == 0 -> full saturated wetness
    float damp = 1.0 - smoothstep(0.58, 1.0, h01); // capillary fringe coverage, 0 at the reach edge
    float distFade = 1.0 - smoothstep(150.0, SHORE_DRAW_RANGE, depth);
    float weight = damp * overhang * distFade * subFade;
    if (weight <= 0.0)
        return;

    // Lower saturated swash zone: ~4 s wave cycle moves its upper limit; sheen is strongest right after the wash.
    // Phase-locked to Tidewright's coastal wave solver when available (bit13=1); bit-identical fallback otherwise.
    // The sand's own noise no longer shifts the phase: it made patches of the beach shine and go dull on their own.
    float ph = hasSwashPh
        ? swashPh01
        : frac(ws_solid.w * 0.25 + nMacro * 0.55 + nMed * 0.22);
    float wash = 0.5 + 0.5 * cos(6.2831853 * ph);
    // A wave comes every few seconds and sand drains in minutes: the band the waves reach stays soaked, and only its edge breathes.
    float swashLimit = hasSwashPh ? lerp(0.52, 0.60, wash) : lerp(0.28, 0.58, wash);
    float swash = 1.0 - smoothstep(swashLimit - 0.10, swashLimit + 0.10, h01);

    float porosity = saturate((1.0 - metalness) * (1.0 - 0.75 * gloss));
    // Upper damp capillary fringe: porosity-driven darkening, minimal gloss (wet matte sand / basalt)
    float dampDark = 1.0 - 0.35 * damp * porosity * porosity;
    float upperGloss = saturate(gloss + 0.08 * damp * porosity);
    // Lower swash + Fluid Flux 2.0 receding wet-sand mirror: ~8 s exponential drying gloss film after the swash peak
    // One smooth swing a wave (0.72..1), so nothing pops as the phase wraps; 0 when no swash phase is active.
    float dry = hasSwashPh ? 0.72 + 0.28 * wash : 0.0;
    float film = dry * (1.0 - smoothstep(0.55, 0.95, h01)) * (1.0 - cliff);
    swash = max(swash, film);
    // Saturated sand: the pores are full, so the grains sit in water and the band is both darker and a mirror (Lekner & Dorf 1988)
    float swashDark = 1.0 - swash * 0.56 * porosity;
    float lowerGloss = max(gloss, lerp(0.90, 0.97, max(wash, film)));

    float rawMul = dampDark * swashDark;
    shoreDarkenMul = lerp(1.0, rawMul, weight);
    shoreTargetGloss = lerp(upperGloss, lowerGloss, swash);
    shoreWetWeight = weight;
}

// Altitude of the pixel relative to the planet reference radius (matches ImprintAltTex stampAltRel); flat-world fallback = camera-rel Y.
float ImprintPixelAltRel(float3 posCamRel)
{
    return (ws_planetCtr.w > 0.5 && ws_roofE1.w > 1.0) ? (length(posCamRel - ws_planetCtr.xyz) - ws_roofE1.w) : posCamRel.y;
}

bool ImprintStencilLive()
{
    return ((((uint)(ImpBounds.w + 0.5)) & 3u) == 3u);
}

bool ReadTerrainStencil(int2 xy)
{
    return (StencilSrc.Load(int3(xy, 0)).g & 0x20u) != 0u;
}

void EvaluateLocalizedCoating(float3 posCamRel, float2 worldUV, float depth,
    inout float wet, inout float puddle, inout float ripple, inout float wall,
    inout float snow, inout float dust, inout float ash)
{
    if (CoatingZoneMeta.y < 0.5)
        return;

    float4 strength = 0.0;
    float3 aux = 0.0;
    int count = min((int)CoatingZoneMeta.x, 8);
    [loop]
    for (int i = 0; i < count; i++)
    {
        float4 posRad = CoatingZonesPosRad[i];
        float r = posRad.w;
        float3 delta = posCamRel - posRad.xyz;
        float dSq = dot(delta, delta);
        float cutoff = r * 1.25;
        if (r <= 1.0 || dSq > cutoff * cutoff)
            continue;
        float d = sqrt(dSq);
        float dNoised = d;
        if (abs(d - r) < r * 0.35)
        {
            // Modulate the boundary distance only; never warp coating texture coordinates.
            float mip = clamp(log2(max(depth * 0.0017, 1.0)), 0.0, 7.0);
            float n = WeatherMacroLut.SampleLevel(WeatherWrapSampler, worldUV * 0.0017, mip).r;
            dNoised += (n * 2.0 - 1.0) * min(r * 0.08, 120.0);
        }
        float wZone = 1.0 - smoothstep(r * 0.72, r * 1.08, dNoised);
        strength = max(strength, CoatingZonesStrength[i] * wZone);
        aux = max(aux, CoatingZonesAux[i].xyz * wZone);
    }
    wet = strength.x;
    snow = strength.y;
    dust = strength.z;
    ash = strength.w;
    puddle = aux.x;
    ripple = aux.y;
    wall = aux.z;
}

MrtOut __pixel_shader(WeatherFullscreenVsOut inp)
{
    int2 xy = (int2)inp.pos.xy;
    float4 gb0 = GBuffer0Src.Load(int3(xy, 0));
    float4 gb1 = GBuffer1Src.Load(int3(xy, 0));
    float4 gb2 = GBuffer2Src.Load(int3(xy, 0));

    MrtOut res;
    res.gb0 = gb0;
    res.gb1 = gb1;
    res.gb2 = gb2;

    float hwDepth = DepthSrc.Load(int3(xy, 0));
    if (hwDepth <= 1e-7) // PUL-61: reversed-Z sky guard
        return res;

    float depth;
    float3 Vworld;
    float3 posCamRel = WeatherReconstructPosCamRel((float2)xy, hwDepth, depth, Vworld);
    if (depth >= ws_lods1.y)
        return res;

    int debugMode = (int)ws_windDbg.w;

    // Ocean & manifest/inland/Hydro lake exclusion:
    // - Global ocean: WindDispParams.w = sea radius. Submerged pixels never receive weather coatings
    //   (early-out before normal unpack, shelter taps, and LUT fetches); puddles / ripples / wall streaks /
    //   snow / dust / ash fade out over the last 0.5 m above the waterline (dryFade). The shoreline wet band
    //   itself is stencil-gated below (ComputeShoreWetness).
    // - Local lakes / Hydro water: WaterSurfaceMap (t77/b11) gives per-basin water surface radius so
    //   underwater lakebeds get zero puddles/ripples/streaks/snow/imprints without touching dry valleys.
    float dryFade = 1.0;
    float wallDryFade = 1.0;
    float globalSeaR = WindDispParams.w;
    bool hasPlanet = ws_planetCtr.w > 0.5;
    bool hasSea = globalSeaR > 1.0 && hasPlanet && debugMode == 0;
    float effectiveWaterR = hasSea ? globalSeaR : 0.0;
    bool submergedPixel = false;
    float pixelR = hasPlanet ? length(posCamRel - ws_planetCtr.xyz) : 0.0;
    if (hasPlanet && debugMode == 0)
    {
        float localWaterR = SampleEffectiveLocalWaterRadius(posCamRel);
        if (localWaterR > effectiveWaterR + 0.05)
            effectiveWaterR = localWaterR;
    }
    bool hasWater = effectiveWaterR > 1.0 && hasPlanet && debugMode == 0;
    if (hasWater)
    {
        float waterH = pixelR - effectiveWaterR;
        if (waterH < -SHORE_MAX_TROUGH)
            return res;
        if (waterH < 0.0)
        {
            dryFade = 0.0;
            wallDryFade = 0.0;
            submergedPixel = true;
        }
        else
        {
            dryFade = smoothstep(0.0, 0.45, waterH);
            wallDryFade = smoothstep(0.0, 0.25, waterH);
        }
    }

    float3 nView = UnpackNormalSafe(gb1.xy);
    float3 Nworld = WeatherViewNormalToWorld(nView);

    // Unpack PBR material properties (preserving LOD, flags, emissive, coverage)
    float3 baseColor = gb0.rgb;
    float ao = gb1.z;
    float metalness = gb2.x;
    float gloss = gb2.y;
    float emissive = gb2.z;

    // Protect LCD screens, glowing lights, thrusters, and neon from coating
    float coatAllowed = 1.0 - smoothstep(0.04, 0.25, emissive);
    if (coatAllowed < 0.005 && debugMode == 0)
        return res;

    float3 planetUp = ws_upAlt.xyz;
    float3 planetE1 = ws_e1Roof.xyz;
    float3 planetE2 = ws_e2Rooms.xyz;
    float3 windDir = ws_windDbg.xyz;

    // World-anchored planet-tangent planar coordinates (zero camera swimming)
    float2 worldUV = float2(
        ws_offsets.x + dot(posCamRel, planetE1),
        ws_offsets.y + dot(posCamRel, planetE2));

    // True spherical radial Up for distant valleys & mountain ranges (eliminates planet-curvature slope drift)
    float3 surfaceUp = ComputePlanetUp(posCamRel);

    // Shoreline wet band: evaluated ONLY on terrain pixels (stencil bit 0x20) and ONLY when the tagger was live when the
    // constants were packed (fail-closed: untagged frames get no shoreline wetting at all).
    float shoreMul = 1.0;
    float shoreGloss = gloss;
    float shoreW = 0.0;
    bool isTerrainPixel = true;
    bool stencilRead = false;
    if (hasWater)
    {
        float shoreAmpM, shoreSea01;
        bool shoreStencilOn;
        DecodeShoreParams(shoreAmpM, shoreSea01, shoreStencilOn);
        if (shoreStencilOn)
        {
            bool isTerrain = ReadTerrainStencil(xy);
            isTerrainPixel = isTerrain;
            stencilRead = true;
            if (isTerrain)
            {
                ComputeShoreWetness(posCamRel, Nworld, surfaceUp, worldUV, depth, metalness, gloss, ao, effectiveWaterR, shoreMul, shoreGloss, shoreW);
                if (submergedPixel && CockpitUpPad.w > 0.25)
                {
                    float uwShoreFade = 1.0 - smoothstep(0.25, 0.75, CockpitUpPad.w);
                    shoreW *= uwShoreFade;
                    shoreMul = lerp(1.0, shoreMul, uwShoreFade);
                }
                shoreW *= coatAllowed;
                shoreMul = lerp(1.0, shoreMul, coatAllowed);
            }
        }
    }
    if (submergedPixel && shoreW <= 0.001 && debugMode == 0)
        return res;
    if (!stencilRead && ImprintStencilLive())
        isTerrainPixel = ReadTerrainStencil(xy);
    // Distance LOD fades (zero pop-in seams)
    float detailFade = 1.0 - smoothstep(ws_lods0.x, ws_lods0.y, depth);
    float shelterFade = 1.0 - smoothstep(ws_lods0.z, ws_lods0.w, depth);
    float farFade = 1.0 - smoothstep(ws_lods1.x, ws_lods1.y, depth);

    // Dual shelter check (skipped beyond ShelterFadeEnd for speed)
    float roomShelter = 0.0;
    float roofShelter = 0.0;
    if (shelterFade > 0.01)
    {
        roomShelter = SampleRoomMask(posCamRel, Nworld, 0.25);
        if (roomShelter < 0.99)
        {
            // Keep v0.5.23 horizontal cliff bias strictly on steep terrain pixels so grid floors are never
            // lifted +0.35 m toward low ceilings and interior grid walls never bleed outside windows.
            float3 roofSamplePos = posCamRel;
            if (isTerrainPixel)
            {
                float3 horizN = Nworld - surfaceUp * dot(Nworld, surfaceUp);
                float hLenSq = dot(horizN, horizN);
                if (hLenSq > 0.04)
                    roofSamplePos += horizN * (0.35 * rsqrt(hLenSq));
            }
            roofShelter = SampleRoofShelter(roofSamplePos);
        }
    }
    float totalShelter = max(roomShelter, roofShelter) * shelterFade;
    float exposure = (1.0 - totalShelter) * coatAllowed * farFade;

    if (debugMode == 1) { res.gb0.rgb = lerp(float3(0.05, 0.45, 0.90), float3(0.95, 0.12, 0.08), totalShelter); return res; }
    if (debugMode == 2) { res.gb0.rgb = lerp(float3(0.05, 0.15, 0.25), float3(0.10, 0.95, 0.25), roomShelter); return res; }
    if (debugMode == 3) { res.gb0.rgb = lerp(float3(0.05, 0.15, 0.25), float3(0.95, 0.65, 0.08), roofShelter); return res; }

    // BT-3 surface imprints (valid = 0 when disabled / out of range / empty: zero impact on the legacy paths below)
    ImprintSample imp = SampleImprintBilateral4(posCamRel, ImprintPixelAltRel(posCamRel), depth);
    if (!stencilRead && !ImprintStencilLive())
        isTerrainPixel = (imp.terrainFlag > 0.5);

    if (exposure < 0.005 && shoreW < 0.001 && imp.valid <= 0.004 && debugMode == 0)
        return res;


    float upDot = dot(Nworld, surfaceUp);
    float3 outColor = baseColor;
    float outMetal = metalness;
    float outGloss = gloss;
    float3 outN = Nworld;

    // ------------------------------------------------------------------
    // Mode 1: Rain Wetness, Puddles (V1 Crisp Scale), Ripples & True-Downhill Wall Streaks
    // ------------------------------------------------------------------
    float wetLevel = ws_rain.x;
    float puddleLevel = ws_rain.y;
    float rippleLevel = ws_rain.z;
    float wallLevel = ws_rain.w;
    float snowLevel = ws_solid.x;
    float dustLevel = ws_solid.y;
    float ashLevel = ws_solid.z;
    EvaluateLocalizedCoating(posCamRel, worldUV, depth,
        wetLevel, puddleLevel, rippleLevel, wallLevel, snowLevel, dustLevel, ashLevel);

    // Outside all zones, preserve the original packed normal/material bits, unless another effect owns this pixel.
    if (CoatingZoneMeta.y >= 0.5 && debugMode == 0 && shoreW <= 0.001 && imp.valid <= 0.004
        && max(max(wetLevel, puddleLevel), max(max(snowLevel, dustLevel), ashLevel)) <= 0.005)
        return res;

    wetLevel = wetLevel * exposure;
    puddleLevel = puddleLevel * exposure * dryFade;
    rippleLevel = rippleLevel * exposure * detailFade * dryFade;
    wallLevel = wallLevel * exposure * detailFade * wallDryFade;
    snowLevel = snowLevel * exposure * dryFade;
    dustLevel = dustLevel * exposure * dryFade;
    ashLevel = ashLevel * exposure * dryFade;

    // Submerged below sea level: force all weather coatings & imprints to 0 (only ComputeShoreWetness applies)
    if (submergedPixel)
    {
        wetLevel = 0.0; puddleLevel = 0.0; rippleLevel = 0.0; wallLevel = 0.0;
        snowLevel = 0.0; dustLevel = 0.0; ashLevel = 0.0;
        imp.valid = 0.0;
    }
    float puddleMaskVis = 0.0;

    if (wetLevel > 0.005 || puddleLevel > 0.005)
    {
        float macroMip = clamp(log2(max(depth * 0.06, 1.0)), 0.0, 7.0);

        // Wetness affects upward + sloped + vertical surfaces, fading smoothly under overhangs/undersides
        float wetSlope = smoothstep(-0.25, 0.20, upDot);
        float wetMask = wetLevel * wetSlope;

        // Color-agnostic Lagarde porosity darkening: matte porous materials darken richly, bare metals barely darken
        float porosity = saturate((1.0 - outMetal) * (1.0 - outGloss * 0.75));
        float3 darkened = pow(max(outColor, 1e-4), 1.65) * 0.52;
        float darkenFactor = (porosity * 0.85 + 0.12 * outMetal) * wetMask;
        outColor = lerp(outColor, darkened, darkenFactor);

        // Wet clearcoat sheen
        float wetTargetGloss = max(outGloss, lerp(0.76, 0.93, outMetal));
        outGloss = lerp(outGloss, wetTargetGloss, wetMask);

        // Crisp standing puddles (0.075 + 0.23), fading gracefully past 120m so distant terrain stays clean wet
        float puddleFarFade = 1.0 - smoothstep(110.0, 280.0, depth);
        float flatMask = smoothstep(0.76, 0.93, upDot) * puddleFarFade;
        if (puddleLevel > 0.005 && flatMask > 0.005)
        {
            float4 macroCoarse = WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV, 0.075, macroMip);
            float4 macroMed = WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(11.3, 17.7), 0.23, macroMip);
            float pField = macroCoarse.r * 0.72 + macroMed.g * 0.28 + (1.0 - ao) * 0.24;
            if (imp.valid > 0.004 && (isTerrainPixel || snowLevel > 0.1))
                pField += imp.rut * imp.valid * ImpTuning.z;
            float pThresh = 1.0 - puddleLevel * 0.60;
            float pMask = smoothstep(pThresh, pThresh + 0.14, pField) * flatMask;
            puddleMaskVis = pMask;

            // Capillary meniscus damp rim just outside puddle edge
            float rim = smoothstep(pThresh - 0.10, pThresh, pField) * (1.0 - pMask) * flatMask;
            outColor *= (1.0 - rim * 0.22);

            // Color-agnostic bare-metal puddle bed darkening
            float3 puddleBed = outColor * lerp(0.82, 0.22, outMetal);
            outColor = lerp(outColor, puddleBed, pMask);
            outMetal = lerp(outMetal, 0.0, pMask * 0.90);
            outGloss = lerp(outGloss, 0.975, pMask);

            // Flatten normal toward surfaceUp inside standing water
            outN = normalize(lerp(outN, surfaceUp, pMask * 0.94));

            // Concentric raindrop ripples (0..38m, band-limited)
            if (rippleLevel > 0.01 && pMask > 0.05)
            {
                float ripMip = clamp(log2(max(depth * 0.22, 1.0)), 0.0, 5.0);
                float2 rip = EvalPuddleRipples(worldUV, ws_solid.w, ripMip) * (0.20 * rippleLevel * pMask);
                outN = normalize(outN + planetE1 * rip.x + planetE2 * rip.y);
            }
        }

        // Lever-arm-free 16-direction downhill rain streaks on vertical walls & angled slopes
        float wallSlope = smoothstep(-0.22, -0.02, upDot) * (1.0 - smoothstep(0.78, 0.94, upDot));
        if (wallLevel > 0.01 && wallSlope > 0.01)
        {
            float2 hDir = float2(dot(Nworld, planetE1), dot(Nworld, planetE2));
            float hLenSq = dot(hDir, hDir);
            if (hLenSq > 0.0025)
            {
                float alt = ws_upAlt.w + dot(posCamRel, planetUp);
                float ang = atan2(hDir.y, hDir.x);
                float sec = ang * 2.54647909; // 8 / PI -> 16 compass directions (22.5 deg apart)
                float k0 = floor(sec);
                float k1 = k0 + 1.0;
                float blend = smoothstep(0.15, 0.85, frac(sec));

                float s0, c0, s1, c1;
                sincos(k0 * 0.39269908, s0, c0); // PI / 8
                sincos(k1 * 0.39269908, s1, c1);

                float2 f0 = float2(c0, s0);
                float2 t0 = float2(-s0, c0);
                float2 f1 = float2(c1, s1);
                float2 t1 = float2(-s1, c1);

                float2 uvStatic0 = float2(dot(worldUV, t0) * 0.62, (dot(worldUV, f0) * 0.55 - alt * 0.85) * 0.34);
                float2 uvStatic1 = float2(dot(worldUV, t1) * 0.62, (dot(worldUV, f1) * 0.55 - alt * 0.85) * 0.34);
                // Realistic clinging gravity flow: ~0.33 m/s rivulets + ~0.47 m/s intermittent beads (was 1.90 m/s)
                float vScrollMain = -ws_solid.w * 0.095;
                float vScrollBead = -ws_solid.w * 0.135;

                // smoothstep(0.15, 0.85, frac(sec)) is exact 0.0/1.0 on sector plateaus -> zero-jump skip on aligned walls
                float4 riv0 = (blend < 1.0) ? WeatherSampleNoTileRivulet(WeatherMacroLut, WeatherWrapSampler, uvStatic0, vScrollMain, vScrollBead, macroMip) : float4(0.5, 0.5, 0.5, 0.5);
                float4 riv1 = (blend > 0.0) ? WeatherSampleNoTileRivulet(WeatherMacroLut, WeatherWrapSampler, uvStatic1, vScrollMain, vScrollBead, macroMip) : float4(0.5, 0.5, 0.5, 0.5);
                float4 riv = lerp(riv0, riv1, blend);

                float rivMain = riv.x;
                float rivSlopeH = riv.y - riv.x;
                float beadNoise = riv.z;
                float dampFilm = riv.w;

                float wallWeight = wallSlope * wallLevel;
                float rivCore = smoothstep(0.48, 0.84, rivMain) * wallWeight;
                float trailSkirt = smoothstep(0.32, 0.72, rivMain) * (0.65 + 0.35 * dampFilm) * wallWeight;
                float beadMask = smoothstep(0.58, 0.90, beadNoise) * smoothstep(0.42, 0.76, rivMain) * wallWeight;

                // Restrained damp darkening on rivulet tracks (clean on painted armor); sliding beads drive
                // crisp clearcoat specular & rounded liquid meniscus highlights rather than muddy dark blotches
                outColor *= (1.0 - saturate(trailSkirt * 0.07 + rivCore * 0.12));
                outGloss = lerp(outGloss, 0.965, saturate(trailSkirt * 0.38 + rivCore * 0.82));
                outGloss = lerp(outGloss, 0.992, beadMask * 0.92);

                // True 3D cylindrical rivulet cross-section normal + downward meniscus bulge on sliding beads
                float2 tAvg = normalize(lerp(t0, t1, blend));
                float3 tWorld = planetE1 * tAvg.x + planetE2 * tAvg.y;
                float3 downProj = Nworld * dot(Nworld, surfaceUp) - surfaceUp;
                float downLenSq = dot(downProj, downProj);
                float3 downWall = downLenSq > 1e-4 ? downProj * rsqrt(downLenSq) : -surfaceUp;
                float3 rivNormalDelta = tWorld * clamp(rivSlopeH * 1.85, -0.22, 0.22) * wallWeight
                                      + downWall * (beadMask * 0.18);
                outN = normalize(outN + rivNormalDelta);
            }
        }
    }

    // ------------------------------------------------------------------
    // Mode 1b: Shoreline wet band (terrain-only via stencil 0x20). Combined with rain by "max darkness" so wave wetting and
    // rain wetting never double-darken; gloss takes the max of both.
    // ------------------------------------------------------------------
    if (shoreW > 0.001)
    {
        float baseLum = dot(baseColor, float3(0.3333333, 0.3333333, 0.3333333));
        float curLum = dot(outColor, float3(0.3333333, 0.3333333, 0.3333333));
        float rainMul = curLum / max(baseLum, 1e-4);
        outColor *= min(shoreMul / max(rainMul, 1e-3), 1.0);
        outGloss = max(outGloss, lerp(gloss, shoreGloss, shoreW));
    }

    // ------------------------------------------------------------------
    // Mode 2: Real Geometry-Driven Snow Blanket + Sastrugi Wind Relief
    // ------------------------------------------------------------------
    float snowMaskVis = 0.0;
    float dustMask = 0.0;
    float ashMask = 0.0;
    if (snowLevel > 0.005)
    {
        float coverMip = clamp(log2(max(depth * 0.015, 1.0)), 0.0, 7.0);
        float farMip = clamp(log2(max(depth * 0.003, 1.0)), 0.0, 7.0);
        // Stochastic Kuhn-triangle anti-tiling (replaces v0.5.16 golden-angle cross-fade)
        float4 covNear = WeatherSampleNoTile(WeatherCoverLut, WeatherWrapSampler, worldUV, 0.022, coverMip);
        float4 covFar = WeatherSampleNoTile(WeatherCoverLut, WeatherWrapSampler, worldUV + float2(37.1, 71.3), 0.0051, farMip);
        float broadVar = WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(53.7, 19.3), 0.0085, farMip).r;
        // Lee-side drifting / windward scouring variation, plus a broad patchy accumulation term.
        float leeDot = dot(Nworld, windDir);
        float snowDepthVar = (covNear.r * 0.55 + covFar.r * 0.45 - 0.5) * 0.30
            + (broadVar - 0.5) * 0.10 + saturate(leeDot) * 0.05 - saturate(-leeDot) * 0.04;

        float3 snowBiasDir = normalize(surfaceUp + windDir * 0.14);
        float slopeDot = dot(Nworld, snowBiasDir);
        float slopeSnow = smoothstep(0.42 - snowLevel * 0.14, 0.86 - snowLevel * 0.08, slopeDot + snowDepthVar * 0.65);

        float accumFill = smoothstep(0.14, 0.62, snowLevel * 1.18 + (1.0 - ao) * 0.24 + snowDepthVar);
        float snowMask = saturate(slopeSnow * accumFill);
        float snowMaskPre = snowMask;
        snowMask *= saturate(1.0 - imp.melt * 1.35 * imp.valid);
        snowMaskVis = snowMask;

        if (snowMask > 0.005)
        {
            float sastrugi = covNear.g * 0.65 + covFar.g * 0.35;
            float3 snowAlbedo = lerp(float3(0.77, 0.84, 0.93), float3(0.84, 0.89, 0.96), sastrugi);
            outColor = lerp(outColor, snowAlbedo, snowMask);
            outMetal = lerp(outMetal, 0.0, snowMask);

            float sparkle = 0.0;
            if (detailFade > 0.01)
            {
                float spNoise = WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(dot(Vworld, planetE1), dot(Vworld, planetE2)) * 0.078, 1.15, 0.0).b;
                sparkle = pow(saturate(spNoise), 11.0) * detailFade * 0.65;
            }
            outGloss = lerp(outGloss, saturate(0.26 + sparkle), snowMask);

            float sastNearFade = 1.0 - smoothstep(45.0, 140.0, depth);
            float sastRelief = lerp(covFar.g, covNear.g, 0.35 + 0.65 * sastNearFade);
            float sastSlope = (sastRelief - 0.5) * 0.14 * snowMask * (0.25 + 0.75 * sastNearFade);
            float3 wp = cross(surfaceUp, windDir);
            float wpLenSq = dot(wp, wp);
            float3 windPerp = wpLenSq > 1e-5 ? wp * rsqrt(wpLenSq) : planetE1;
            float snowFlat = lerp(0.18, 0.48, smoothstep(18.0, 60.0, depth));
            outN = normalize(lerp(outN, surfaceUp, snowMask * snowFlat) + windPerp * sastSlope);
        }

        // Pad / exhaust melt: snow is removed above; the exposed patch is dark and wet
        float meltAmt = imp.melt * snowLevel * imp.valid;
        if (meltAmt > 0.05)
        {
            float meltWet = smoothstep(0.05, 0.30, meltAmt) * snowMaskPre;
            outColor *= lerp(1.0, 0.58, meltWet);
            outGloss = max(outGloss, lerp(outGloss, 0.88, meltWet));
        }
    }

    // ------------------------------------------------------------------
    // Mode 3a: Mars / Pertam Dust — Fine Powdery Translucent Veil + Heavy Crevice Settling
    // ------------------------------------------------------------------
    if (dustLevel > 0.005)
    {
        float dustMip = clamp(log2(max(depth * 0.025, 1.0)), 0.0, 7.0);
        float dustFarMip = clamp(log2(max(depth * 0.004, 1.0)), 0.0, 7.0);
        float dVeilA = WeatherSampleNoTile(WeatherCoverLut, WeatherWrapSampler, worldUV + float2(13.7, 29.1), 0.031, dustMip).b;
        float dVeilB = WeatherSampleNoTile(WeatherCoverLut, WeatherWrapSampler, worldUV + float2(61.3, 41.9), 0.0073, dustFarMip).b;
        float dVeil = dVeilA * 0.58 + dVeilB * 0.42;

        float3 dustDir = normalize(surfaceUp + windDir * 0.24);
        float dustSlope = smoothstep(0.08, 0.72, dot(Nworld, dustDir));
        float creviceBias = (1.0 - ao) * 0.52;
        dustMask = saturate(smoothstep(0.18, 0.85, dustLevel * (0.68 + dVeil * 0.55) + creviceBias) * dustSlope) * 0.78;

        float3 dustTint = lerp(float3(0.46, 0.23, 0.11), float3(0.38, 0.17, 0.08), dVeilA);
        outColor = lerp(outColor, dustTint, dustMask);
        outMetal = lerp(outMetal, 0.0, dustMask * 0.92);
        outGloss = lerp(outGloss, 0.09 + dVeil * 0.05, dustMask);
    }

    // ------------------------------------------------------------------
    // Mode 3b: Volcanic Ash — Coarse Speckled Charcoal Fallout & Soot Grime
    // ------------------------------------------------------------------
    if (ashLevel > 0.005)
    {
        float ashMip = clamp(log2(max(depth * 0.035, 1.0)), 0.0, 7.0);
        float ashFarMip = clamp(log2(max(depth * 0.005, 1.0)), 0.0, 7.0);
        float ashFine = WeatherSampleNoTile(WeatherCoverLut, WeatherWrapSampler, worldUV + float2(7.9, 23.3), 0.058, ashMip).a;
        float ashBroad = WeatherSampleNoTile(WeatherCoverLut, WeatherWrapSampler, worldUV + float2(47.1, 83.7), 0.011, ashFarMip).a;
        float ashPat = ashFine * 0.62 + ashBroad * 0.38;

        float3 ashDir = normalize(surfaceUp + windDir * 0.12);
        float ashSlope = smoothstep(0.18, 0.78, dot(Nworld, ashDir));
        ashMask = saturate(smoothstep(0.16, 0.78, ashLevel * (0.65 + ashPat * 0.62) + (1.0 - ao) * 0.42) * ashSlope) * 0.90;

        float3 ashTint = lerp(float3(0.038, 0.038, 0.042), float3(0.085, 0.084, 0.088), smoothstep(0.55, 0.95, ashFine));
        outColor = lerp(outColor, ashTint, ashMask);
        outMetal = lerp(outMetal, 0.0, ashMask);
        outGloss = lerp(outGloss, 0.06 + ashFine * 0.04, ashMask);
    }

    // ------------------------------------------------------------------
    // Mode 4: BT-3 surface imprints (ruts, scorch, hot melt glow) over the finished coat
    // ------------------------------------------------------------------
    ApplyImprintShading(imp, posCamRel, worldUV, surfaceUp, depth, isTerrainPixel,
        max(snowMaskVis, max(dustMask, ashMask)), wetLevel, outColor, outMetal, outGloss, ao, outN, emissive);

    // Debug overlays for live in-game verification
    if (debugMode == 4) { res.gb0.rgb = lerp(float3(0.05, 0.05, 0.08), float3(0.15, 0.85, 1.0), puddleMaskVis); return res; }
    if (debugMode == 5) { res.gb0.rgb = lerp(float3(0.05, 0.05, 0.08), float3(0.10, 0.55, 0.95), wetLevel); return res; }
    if (debugMode == 6) { res.gb0.rgb = lerp(float3(0.05, 0.05, 0.08), float3(0.95, 0.98, 1.0), snowMaskVis); return res; }
    if (debugMode == 7) { res.gb0.rgb = outN * 0.5 + 0.5; return res; }
    if (debugMode == 13) { res.gb0.rgb = float3(imp.rut, imp.scorch, imp.melt); return res; }

    // Re-encode modified normal back into SE1 view-space spheremap format (NaN-safe for upward views)
    float3 outNView = WeatherWorldNormalToView(outN);
    res.gb0 = float4(saturate(outColor), gb0.a);
    res.gb1 = float4(PackNormalSafe(outNView), saturate(ao), gb1.w);
    outGloss = WeatherFilteredGloss(xy, gb1.xy, hwDepth, outGloss, gloss);
    res.gb2 = float4(saturate(outMetal), saturate(outGloss), saturate(emissive), gb2.w);
    return res;
}

// ======================================================================================================================
// Clear-day bandwidth-lean shore-only pass (Wave 4E, Path B)
// Bound with: hardware stencil test (ref 0x20, read-only DSV) discarding sky / hulls / docks before this PS runs, GB1 live
// (t67), GB2 copy (t72), depth (t66). RT0 = GB0 sRGB with (DestColor, Zero) multiply on RGB only; RT1 = GB2 with a
// green-only write (gloss). Zero GB0 / GB1 copies. Every discard leaves both targets bit-exact.
// ======================================================================================================================
struct ShoreMrtOut
{
    float4 gb0Mul : SV_Target0;   // rgb multiplier (linear space blend), alpha untouched via blend
    float4 gb2Gloss : SV_Target1; // .g = new gloss (write mask Green)
};

ShoreMrtOut ShoreOnlyPS(WeatherFullscreenVsOut inp)
{
    ShoreMrtOut o;
    o.gb0Mul = float4(1.0, 1.0, 1.0, 1.0);
    o.gb2Gloss = float4(0.0, 0.0, 0.0, 0.0);

    int2 xy = (int2)inp.pos.xy;
    float hwDepth = DepthSrc.Load(int3(xy, 0));
    if (hwDepth <= 1e-7)
        discard;

    if (ws_planetCtr.w <= 0.5)
        discard;

    float depth;
    float3 Vworld;
    float3 posCamRel = WeatherReconstructPosCamRel((float2)xy, hwDepth, depth, Vworld);
    if (depth >= SHORE_DRAW_RANGE)
        discard;

    float effectiveWaterR = WindDispParams.w > 1.0 ? WindDispParams.w : 0.0;
    float localWaterR = SampleEffectiveLocalWaterRadius(posCamRel);
    if (localWaterR > effectiveWaterR + 0.05)
        effectiveWaterR = localWaterR;
    if (effectiveWaterR <= 1.0)
        discard;

    float seaH = length(posCamRel - ws_planetCtr.xyz) - effectiveWaterR;
    if (seaH < -SHORE_MAX_TROUGH || seaH > SHORE_MAX_BAND)
        discard;

    float4 gb1 = GBuffer1Src.Load(int3(xy, 0));
    float4 gb2 = GBuffer2Src.Load(int3(xy, 0));

    // Protect LCD screens, glowing lights, thrusters, and neon from coating
    float coatAllowed = 1.0 - smoothstep(0.04, 0.25, gb2.z);
    if (coatAllowed < 0.005)
        discard;

    float3 Nworld = WeatherViewNormalToWorld(UnpackNormalSafe(gb1.xy));
    float3 surfaceUp = ComputePlanetUp(posCamRel);
    float2 worldUV = float2(
        ws_offsets.x + dot(posCamRel, ws_e1Roof.xyz),
        ws_offsets.y + dot(posCamRel, ws_e2Rooms.xyz));

    float darkenMul, targetGloss, wetWeight;
    ComputeShoreWetness(posCamRel, Nworld, surfaceUp, worldUV, depth, gb2.x, gb2.y, gb1.z, effectiveWaterR, darkenMul, targetGloss, wetWeight);
    if (seaH < 0.0 && CockpitUpPad.w > 0.25)
    {
        float uwShoreFade = 1.0 - smoothstep(0.25, 0.75, CockpitUpPad.w);
        wetWeight *= uwShoreFade;
        darkenMul = lerp(1.0, darkenMul, uwShoreFade);
    }
    wetWeight *= coatAllowed;
    if (wetWeight <= 0.001)
        discard;

    float m = lerp(1.0, darkenMul, coatAllowed);
    o.gb0Mul = float4(m, m, m, 1.0);
    o.gb2Gloss = float4(0.0, saturate(WeatherFilteredGloss(xy, gb1.xy, hwDepth, lerp(gb2.y, targetGloss, wetWeight), gb2.y)), 0.0, 0.0);
    return o;
}

// ======================================================================================================================
// Clear-day lean imprint pass (BT-3): only touches pixels with a valid imprint sample and/or a shoreline wet band.
// Same G-buffer copies / MRT contract as __pixel_shader; every early-out returns the untouched copies.
// ======================================================================================================================
MrtOut ImprintOnlyPS(WeatherFullscreenVsOut inp)
{
    int2 xy = (int2)inp.pos.xy;
    float4 gb0 = GBuffer0Src.Load(int3(xy, 0));
    float4 gb1 = GBuffer1Src.Load(int3(xy, 0));
    float4 gb2 = GBuffer2Src.Load(int3(xy, 0));

    MrtOut res;
    res.gb0 = gb0;
    res.gb1 = gb1;
    res.gb2 = gb2;

    float hwDepth = DepthSrc.Load(int3(xy, 0));
    if (hwDepth <= 1e-7) // reversed-Z sky guard
        return res;

    float depth;
    float3 Vworld;
    float3 posCamRel = WeatherReconstructPosCamRel((float2)xy, hwDepth, depth, Vworld);
    if (depth > max(ImpTuning.x, SHORE_DRAW_RANGE))
        return res;

    float globalSeaR = WindDispParams.w;
    bool hasPlanet = ws_planetCtr.w > 0.5;
    bool hasSea = globalSeaR > 1.0 && hasPlanet;
    float effectiveWaterR = hasSea ? globalSeaR : 0.0;
    bool submergedPixel = false;
    float pixelR = hasPlanet ? length(posCamRel - ws_planetCtr.xyz) : 0.0;
    if (hasPlanet)
    {
        float localWaterR = SampleEffectiveLocalWaterRadius(posCamRel);
        if (localWaterR > effectiveWaterR + 0.05)
            effectiveWaterR = localWaterR;
    }
    bool hasWater = effectiveWaterR > 1.0 && hasPlanet;
    if (hasWater)
    {
        float waterH = pixelR - effectiveWaterR;
        if (waterH < -SHORE_MAX_TROUGH)
            return res;
        if (waterH < 0.0)
            submergedPixel = true;
    }

    // Protect LCD screens, glowing lights, thrusters, and neon
    float coatAllowed = 1.0 - smoothstep(0.04, 0.25, gb2.z);
    if (coatAllowed < 0.005)
        return res;

    ImprintSample imp = SampleImprintBilateral4(posCamRel, ImprintPixelAltRel(posCamRel), depth);
    if (submergedPixel)
        imp.valid = 0.0;

    float3 Nworld = WeatherViewNormalToWorld(UnpackNormalSafe(gb1.xy));
    float3 surfaceUp = ComputePlanetUp(posCamRel);
    float2 worldUV = float2(
        ws_offsets.x + dot(posCamRel, ws_e1Roof.xyz),
        ws_offsets.y + dot(posCamRel, ws_e2Rooms.xyz));

    bool isTerrainPixel = true;
    bool stencilRead = false;
    float shoreMul = 1.0;
    float shoreGloss = gb2.y;
    float shoreW = 0.0;
    if (hasWater)
    {
        float shoreAmpM, shoreSea01;
        bool shoreStencilOn;
        DecodeShoreParams(shoreAmpM, shoreSea01, shoreStencilOn);
        if (shoreStencilOn)
        {
            bool isTerrain = ReadTerrainStencil(xy);
            isTerrainPixel = isTerrain;
            stencilRead = true;
            if (isTerrain)
            {
                ComputeShoreWetness(posCamRel, Nworld, surfaceUp, worldUV, depth, gb2.x, gb2.y, gb1.z, effectiveWaterR, shoreMul, shoreGloss, shoreW);
                if (submergedPixel && CockpitUpPad.w > 0.25)
                {
                    float uwShoreFade = 1.0 - smoothstep(0.25, 0.75, CockpitUpPad.w);
                    shoreW *= uwShoreFade;
                    shoreMul = lerp(1.0, shoreMul, uwShoreFade);
                }
                shoreW *= coatAllowed;
                shoreMul = lerp(1.0, shoreMul, coatAllowed);
            }
        }
    }

    if (imp.valid <= 0.004 && shoreW <= 0.001)
        return res;

    if (!stencilRead && ImprintStencilLive())
        isTerrainPixel = ReadTerrainStencil(xy);
    else if (!stencilRead && !ImprintStencilLive())
        isTerrainPixel = (imp.terrainFlag > 0.5);

    float3 outColor = gb0.rgb;
    float outMetal = gb2.x;
    float outGloss = gb2.y;
    float outAo = gb1.z;
    float outEmissive = gb2.z;
    float3 outN = Nworld;

    if (shoreW > 0.001)
    {
        outColor *= shoreMul;
        outGloss = max(outGloss, lerp(gb2.y, shoreGloss, shoreW));
    }

    if ((int)ws_windDbg.w == 13)
    {
        res.gb0.rgb = float3(imp.rut, imp.scorch, imp.melt);
        return res;
    }

    ApplyImprintShading(imp, posCamRel, worldUV, surfaceUp, depth, isTerrainPixel, 0.0, 0.0,
        outColor, outMetal, outGloss, outAo, outN, outEmissive);

    float3 outNView = WeatherWorldNormalToView(outN);
    res.gb0 = float4(saturate(outColor), gb0.a);
    res.gb1 = float4(PackNormalSafe(outNView), saturate(outAo), gb1.w);
    outGloss = WeatherFilteredGloss(xy, gb1.xy, hwDepth, outGloss, gb2.y);
    res.gb2 = float4(saturate(outMetal), saturate(outGloss), saturate(outEmissive), gb2.w);
    return res;
}
