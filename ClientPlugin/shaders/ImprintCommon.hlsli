// RevaleWeather BT-3 Surface Imprints - shared atlas sampling + shading (included by WeatherCoat.hlsl)
// Requires WeatherCommon.hlsli (WeatherMacroLut t70, WeatherWrapSampler s10). Reserved slots:
//   b10: ImprintAtlasCB (112 B), t85: ImprintDataTex (R32_UINT), t86: ImprintAltTex (R32_FLOAT)
// Packed R32_UINT texel: bits 0..7 rut | 8..15 scorch | 16..23 thermalMelt | 24..27 softness | 28..30 matClass | 31 isTerrain.
// Atlas is hardware-toroidal: texel = (cell & mask). ImprintAltTex holds stampAltRel (m rel. PlanetRefRadius), -1e9 = empty.
// Intensity scales (ImpWeather.xyz) are applied inside SampleImprintBilateral4, so consumers use imp.rut/scorch/melt directly.

#ifndef REVALE_IMPRINT_COMMON_HLSLI
#define REVALE_IMPRINT_COMMON_HLSLI

#include "WeatherCommon.hlsli"

cbuffer ImprintAtlasCB : register(b10)
{
    float4 ImpOrigin;   // x=CamOffU, y=CamOffV, z=InvTexelSize, w=AtlasSizeF
    float4 ImpBounds;   // x=CenterWorldU, y=CenterWorldV, z=HalfSpanMeters, w=EnabledFlags (bit0 active, bit1 stencilOn, bit2 hasPlanet, bit3 debugOverlay)
    float4 ImpBasisE1;  // xyz=AtlasE1, w=CamAltRelAtlas
    float4 ImpBasisE2;  // xyz=AtlasE2, w=FadeStartRadius
    float4 ImpBasisUp;  // xyz=AtlasUp, w=InvFadeWidth
    float4 ImpWeather;  // x=RutIntensityScale, y=ScorchIntensityScale, z=MeltIntensityScale, w=TimeSeconds
    float4 ImpTuning;   // x=MaxDrawDist, y=EmissiveGlowScale, z=PuddleRutBoost, w=Pad0
};

Texture2D<uint>  ImprintDataTex : register(t85);
Texture2D<float> ImprintAltTex  : register(t86);

struct ImprintSample
{
    float rut;
    float scorch;
    float melt;
    float softness;
    float2 gradUV;      // d(rut)/d(u,v) per meter, atlas basis (E1,E2)
    float valid;        // 0..1 altitude-valid bilinear coverage
    float terrainFlag;
    float matClass;
};

void UnpackImprintTexel(uint p, out float rut, out float scorch, out float melt, out float softness, out float matClass, out float terrainFlag)
{
    rut = (float)(p & 255u) * (1.0 / 255.0);
    scorch = (float)((p >> 8) & 255u) * (1.0 / 255.0);
    melt = (float)((p >> 16) & 255u) * (1.0 / 255.0);
    softness = (float)((p >> 24) & 15u) * (1.0 / 15.0);
    matClass = (float)((p >> 28) & 7u);
    terrainFlag = (float)(p >> 31);
}

float ImprintAltWeight(float tapAlt, float pixelAlt)
{
    return (tapAlt > -1e8) ? (1.0 - smoothstep(0.65, 1.45, abs(pixelAlt - tapAlt))) : 0.0;
}

float4 ImprintRsms(uint p)
{
    return float4((float)(p & 255u) * (1.0 / 255.0),
                  (float)((p >> 8) & 255u) * (1.0 / 255.0),
                  (float)((p >> 16) & 255u) * (1.0 / 255.0),
                  (float)((p >> 24) & 15u) * (1.0 / 15.0));
}

// 4-tap altitude-weighted bilateral sample. Empty (-1e9) and other-storey taps get zero weight and are renormalised away
// (only when wSum > 1e-4), so a +12 m stamp is an exact 0 on 0 m ground and an empty neighbour never drags a valid stamp.
ImprintSample SampleImprintBilateral4(float3 posCamRel, float pixelAltRel, float depth)
{
    ImprintSample s = (ImprintSample)0;
    if ((((uint)(ImpBounds.w + 0.5)) & 1u) == 0u || depth > ImpTuning.x)
        return s;

    float2 pUV = ImpOrigin.xy + float2(dot(posCamRel, ImpBasisE1.xyz), dot(posCamRel, ImpBasisE2.xyz));

    float edgeDist = max(abs(pUV.x - ImpBounds.x), abs(pUV.y - ImpBounds.y));
    float edgeEnd = max(ImpBounds.z - 1.0 / ImpOrigin.z, ImpBasisE2.w + 1e-3);
    float edgeFade = 1.0 - smoothstep(ImpBasisE2.w, edgeEnd, edgeDist);
    edgeFade *= 1.0 - smoothstep(ImpTuning.x * 0.8, ImpTuning.x, depth);
    if (edgeFade <= 0.0)
        return s;

    float2 tc = pUV * ImpOrigin.z - 0.5;
    int2 c0 = (int2)floor(tc);
    float2 f = tc - (float2)c0;

    uint mask = (uint)(ImpOrigin.w + 0.5) - 1u;
    int2 t00 = int2((int)((uint)(c0.x) & mask),       (int)((uint)(c0.y) & mask));
    int2 t10 = int2((int)((uint)(c0.x + 1) & mask),   (int)((uint)(c0.y) & mask));
    int2 t01 = int2((int)((uint)(c0.x) & mask),       (int)((uint)(c0.y + 1) & mask));
    int2 t11 = int2((int)((uint)(c0.x + 1) & mask),   (int)((uint)(c0.y + 1) & mask));

    uint d00 = ImprintDataTex.Load(int3(t00, 0));
    uint d10 = ImprintDataTex.Load(int3(t10, 0));
    uint d01 = ImprintDataTex.Load(int3(t01, 0));
    uint d11 = ImprintDataTex.Load(int3(t11, 0));
    float a00 = ImprintAltTex.Load(int3(t00, 0));
    float a10 = ImprintAltTex.Load(int3(t10, 0));
    float a01 = ImprintAltTex.Load(int3(t01, 0));
    float a11 = ImprintAltTex.Load(int3(t11, 0));

    float aw00 = ImprintAltWeight(a00, pixelAltRel);
    float aw10 = ImprintAltWeight(a10, pixelAltRel);
    float aw01 = ImprintAltWeight(a01, pixelAltRel);
    float aw11 = ImprintAltWeight(a11, pixelAltRel);

    float w00 = (1.0 - f.x) * (1.0 - f.y) * aw00;
    float w10 = f.x * (1.0 - f.y) * aw10;
    float w01 = (1.0 - f.x) * f.y * aw01;
    float w11 = f.x * f.y * aw11;
    float wSum = w00 + w10 + w01 + w11;
    if (wSum <= 1e-4)
        return s;

    float4 v00 = ImprintRsms(d00);
    float4 v10 = ImprintRsms(d10);
    float4 v01 = ImprintRsms(d01);
    float4 v11 = ImprintRsms(d11);
    float4 acc = (v00 * w00 + v10 * w10 + v01 * w01 + v11 * w11) * (1.0 / wSum);

    // Dominant (highest-weight) tap supplies material class / terrain flag.
    uint dDom = d00;
    float wDom = w00;
    if (w10 > wDom) { dDom = d10; wDom = w10; }
    if (w01 > wDom) { dDom = d01; wDom = w01; }
    if (w11 > wDom) { dDom = d11; wDom = w11; }

    // Finite-difference rut gradient from the same 4 taps. Empty taps are rut 0 (valid); occupied taps on another
    // storey are invalid and force that difference to 0 (no fake berm spikes at bridge edges).
    bool ok00 = (a00 <= -1e8) || aw00 > 0.01;
    bool ok10 = (a10 <= -1e8) || aw10 > 0.01;
    bool ok01 = (a01 <= -1e8) || aw01 > 0.01;
    bool ok11 = (a11 <= -1e8) || aw11 > 0.01;
    float r00 = v00.x;
    float r10 = v10.x;
    float r01 = v01.x;
    float r11 = v11.x;
    float gu0 = (ok00 && ok10) ? (r10 - r00) : 0.0;
    float gu1 = (ok01 && ok11) ? (r11 - r01) : 0.0;
    float gv0 = (ok00 && ok01) ? (r01 - r00) : 0.0;
    float gv1 = (ok10 && ok11) ? (r11 - r10) : 0.0;

    s.rut = saturate(acc.x * ImpWeather.x) * edgeFade;
    s.scorch = saturate(acc.y * ImpWeather.y) * edgeFade;
    s.melt = saturate(acc.z * ImpWeather.z) * edgeFade;
    s.softness = acc.w;
    s.gradUV = float2(lerp(gu0, gu1, f.y), lerp(gv0, gv1, f.x)) * (ImpOrigin.z * edgeFade * ImpWeather.x);
    s.valid = saturate(wSum);
    s.terrainFlag = (float)(dDom >> 31);
    s.matClass = (float)((dDom >> 28) & 7u);
    return s;
}

void ApplyImprintShading(ImprintSample imp, float3 posCamRel, float2 worldUV, float3 surfaceUp, float depth,
    bool isTerrainPixel, float coatCoverMask, float wetLevel,
    inout float3 outColor, inout float outMetal, inout float outGloss, inout float outAo, inout float3 outN, inout float outEmissive)
{
    if (imp.valid <= 0.004)
        return;

    // Bare grid steel gets no ruts (only scorch / melt); snow- or dust-covered pads and all terrain do.
    float rutGate = isTerrainPixel ? 1.0 : smoothstep(0.08, 0.28, coatCoverMask);
    float rut = imp.rut * imp.valid * rutGate;
    float scorch = imp.scorch * imp.valid;
    float melt = imp.melt * imp.valid;
    if (rut <= 0.002 && scorch <= 0.002 && melt <= 0.002)
        return;

    // Close-up churn breakup from the macro LUT (world-anchored, fades to flat with distance)
    float mip = clamp(log2(max(depth * 0.05, 1.0)), 0.0, 5.0);
    float detailAmt = 1.0 - smoothstep(30.0, 90.0, depth);
    float4 mA = float4(0.5, 0.5, 0.5, 0.5);
    float4 mB = float4(0.5, 0.5, 0.5, 0.5);
    if (detailAmt > 0.001)
    {
        mA = lerp(float4(0.5, 0.5, 0.5, 0.5), WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(0.07, 0.18), 2.3, mip), detailAmt);
        mB = lerp(float4(0.5, 0.5, 0.5, 0.5), WeatherSampleNoTile(WeatherMacroLut, WeatherWrapSampler, worldUV + float2(0.08, 0.04), 7.9, mip), detailAmt);
    }
    float grain = mA.g * 0.55 + mB.b * 0.45;

    if (rut > 0.002)
    {
        float rutEff = saturate(rut * (0.80 + 0.40 * grain));
        float snowMat = (abs(imp.matClass - 1.0) < 0.5) ? 1.0 : 0.0;
        float snowK = max(snowMat, smoothstep(0.35, 0.70, coatCoverMask));

        float3 mud = outColor * (0.40 + 0.16 * grain) * (1.0 - 0.28 * saturate(wetLevel));
        float3 snowTrough = outColor * float3(0.56, 0.65, 0.78);
        outColor = lerp(outColor, lerp(mud, snowTrough, snowK), rutEff);

        float glossDry = lerp(outGloss * 0.7, max(outGloss, 0.30), snowK);
        float glossWet = max(outGloss, 0.88 + 0.095 * saturate(wetLevel * rutEff));
        float glossRut = lerp(glossDry, glossWet, saturate(wetLevel * 1.2));
        outGloss = lerp(outGloss, glossRut, rutEff);
        outMetal *= (1.0 - rutEff * 0.5);
        outAo *= (1.0 - rutEff * 0.38);

        // Trough walls / side berms catch low sun and headlights via the analytic rut gradient
        float bermStrength = 0.11 * lerp(1.0, 0.6, imp.softness);
        float3 tilt = (ImpBasisE1.xyz * imp.gradUV.x + ImpBasisE2.xyz * imp.gradUV.y) * bermStrength;
        float tiltLen = length(tilt);
        if (tiltLen > 0.85)
            tilt *= 0.85 / tiltLen;
        outN = normalize(outN + tilt);
    }

    if (scorch > 0.002)
    {
        float sc = saturate(scorch * (0.75 + 0.50 * mA.r));
        float3 soot = float3(0.032, 0.030, 0.034) * (0.75 + 0.50 * mB.g);
        outColor = lerp(outColor, soot, sc * 0.96);
        outGloss = lerp(outGloss, 0.08, sc);
        outMetal *= (1.0 - sc * 0.7);
        outAo *= (1.0 - sc * 0.22);
    }

    if (melt > 0.62)
    {
        float heat = smoothstep(0.62, 0.98, melt);
        float3 ember = lerp(float3(1.0, 0.34, 0.05), float3(1.0, 0.78, 0.38), heat * heat);
        float flick = 0.88 + 0.12 * sin(ImpWeather.w * 5.0 + mA.b * 12.0);
        outColor = lerp(outColor, ember * 0.55, heat * 0.45);
        outEmissive = max(outEmissive, heat * heat * 0.85 * ImpTuning.y * flick);
    }
}

#endif
