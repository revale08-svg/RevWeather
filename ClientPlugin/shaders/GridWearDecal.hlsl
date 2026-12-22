// RevaleWeather BT-3 - procedural grid wear decals (ballistic scorch, blast craters, laser sear, thruster pad scorch).
// Box-projected deferred decals drawn with DrawInstanced(36, activeCount, 0, 0) and NO vertex / index buffer.
//   vs_main (vs_5_0): procedural unit cube [-1,+1]^3, outward CCW (right-handed) winding. Pipeline uses CullMode.Front so only
//                     back faces rasterize -> the decal still covers pixels when the camera is inside the box.
//   ps_main (ps_5_0): reconstructs the scene pixel from DepthSrc (t66), transforms it into decal-local space and writes the
//                     three G-buffer targets with premultiplied blend (Keen GbufferWriteBlend / BlendDecalNormalColorExt).
// Reserved slots: b10 GridWearCB (48 B), t78 decals (VS), t85 decals (PS), t66 depth, t67 GBuffer1 copy, t70 macro LUT, s10 wrap.
// Layouts match ImprintTypes.cs (GridWearCbData 48 B, GridWearDecalGpu 128 B).

#include "WeatherCommon.hlsli"

cbuffer GridWearCB : register(b10)
{
    float ActiveCount;
    float TimeSeconds;
    float QualityLevel;     // < 1 skips the normal-gradient taps
    float StrengthScale;

    float MaxDrawDist;
    float EmissiveScale;
    float GwPad0;
    float GwPad1;

    float GwPad2;
    float GwPad3;
    float GwPad4;
    float GwPad5;
};

struct GridWearDecalGpu
{
    float4 WorldRow0;   // xyz = local->camRel row 0 (axes carry the half extents), w = CenterCamRelX
    float4 WorldRow1;   // w = CenterCamRelY
    float4 WorldRow2;   // w = CenterCamRelZ
    float4 InvRow0;     // camRel -> local [-1,+1]^3, row 0 (xyz, w = translation)
    float4 InvRow1;
    float4 InvRow2;
    float4 Params0;     // Kind, Opacity, HeatGlow01, Seed
    float4 Params1;     // ScorchDarkness, NormalDepth, EmissiveIntensity, SnowMelt01
};

StructuredBuffer<GridWearDecalGpu> GridWearDecalsVs : register(t78);
StructuredBuffer<GridWearDecalGpu> GridWearDecalsPs : register(t85);
Texture2D<float4> GBuffer1CopySrc : register(t67);

struct GridWearVsOut
{
    float4 pos : SV_Position;
    nointerpolation uint decalId : TEXCOORD0;
};

struct GridWearMrtOut
{
    float4 gb0 : SV_Target0; // color * alpha, alpha
    float4 gb1 : SV_Target1; // packed view normal (xy), ao, normal alpha
    float4 gb2 : SV_Target2; // metal * alpha, gloss * alpha, emissive * alpha, alpha
};

static const uint kCubeIdxPos[6] = { 0u, 1u, 2u, 0u, 2u, 3u };
static const uint kCubeIdxNeg[6] = { 0u, 2u, 1u, 0u, 3u, 2u };
static const float2 kCubeCorner[4] = { float2(-1.0, -1.0), float2(1.0, -1.0), float2(1.0, 1.0), float2(-1.0, 1.0) };

float4 GridWearProjectCamRel(float3 posCamRel)
{
#ifndef SHADER_WARP_TEST
    return mul(float4(posCamRel, 1.0), frame_.Environment.view_projection_matrix);
#else
    return float4(posCamRel.x / max(WarpFovTanX, 1e-4), posCamRel.y / max(WarpFovTanY, 1e-4), WarpNearPlane, -posCamRel.z);
#endif
}

GridWearVsOut vs_main(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    GridWearVsOut o;
    o.pos = float4(0.0, 0.0, 0.0, 0.0);
    o.decalId = iid;

    if (iid >= (uint)(ActiveCount + 0.5))
        return o;

    GridWearDecalGpu d = GridWearDecalsVs[iid];

    // Conservative bounding radius (sum of axis lengths >= box half diagonal): cull beyond the draw distance
    float3 center = float3(d.WorldRow0.w, d.WorldRow1.w, d.WorldRow2.w);
    float radius = length(d.WorldRow0.xyz) + length(d.WorldRow1.xyz) + length(d.WorldRow2.xyz);
    if (length(center) - radius > MaxDrawDist)
        return o;

    uint face = vid / 6u;
    uint k = vid - face * 6u;
    uint axis = face >> 1;
    bool positive = (face & 1u) != 0u;
    float sgn = positive ? 1.0 : -1.0;
    uint ci = positive ? kCubeIdxPos[k] : kCubeIdxNeg[k];
    float2 c = kCubeCorner[ci];

    float3 local = (axis == 0u) ? float3(sgn, c.x, c.y)
                 : ((axis == 1u) ? float3(c.y, sgn, c.x) : float3(c.x, c.y, sgn));

    float3 posCamRel = float3(
        dot(d.WorldRow0.xyz, local) + d.WorldRow0.w,
        dot(d.WorldRow1.xyz, local) + d.WorldRow1.w,
        dot(d.WorldRow2.xyz, local) + d.WorldRow2.w);

    o.pos = GridWearProjectCamRel(posCamRel);
    return o;
}

float2 GwRot(float2 p, float a)
{
    float s, c;
    sincos(a, s, c);
    return float2(p.x * c - p.y * s, p.x * s + p.y * c);
}

// Heat ramp: black -> crimson -> orange -> white-gold
float3 GwHeatRamp(float h)
{
    float3 c = lerp(float3(0.0, 0.0, 0.0), float3(0.55, 0.04, 0.02), smoothstep(0.05, 0.30, h));
    c = lerp(c, float3(1.0, 0.38, 0.05), smoothstep(0.30, 0.60, h));
    c = lerp(c, float3(1.0, 0.86, 0.52), smoothstep(0.60, 0.95, h));
    return c;
}

// Relief height (negative = recessed). hi = high-frequency noise tap (differenced for the normal), rrN = jag factor.
float GwHeight(int kind, float2 uv, float rrN, float hi)
{
    float r = length(uv);
    float h = 0.0;
    if (kind == 0)
    {
        h = -(1.0 - smoothstep(0.0, 0.45, r)) * 0.35
            - smoothstep(0.66, 0.84, hi) * (1.0 - smoothstep(0.0, 0.75, r)) * 0.5;
    }
    else if (kind == 1)
    {
        float rr = r * rrN;
        float core = 1.0 - smoothstep(0.10, 0.55, rr);
        float rim = smoothstep(0.30, 0.50, rr) * (1.0 - smoothstep(0.50, 0.85, rr));
        h = rim * 0.55 - core * 0.8 + (hi - 0.5) * 0.35 * (1.0 - smoothstep(0.2, 0.9, rr));
    }
    else if (kind == 2)
    {
        float dy = abs(uv.y);
        float lf = 1.0 - smoothstep(0.60, 0.98, abs(uv.x));
        h = -(1.0 - smoothstep(0.0, 0.14, dy)) * lf * 0.9
            + smoothstep(0.10, 0.20, dy) * (1.0 - smoothstep(0.20, 0.45, dy)) * lf * 0.25;
    }
    else if (kind == 3 || kind == 4)
    {
        h = -(1.0 - smoothstep(0.08, 0.82, r)) * 0.22
            + smoothstep(0.35, 0.92, r) * (1.0 - smoothstep(0.72, 0.98, r)) * 0.18
            + (hi - 0.5) * 0.16 * (1.0 - smoothstep(0.15, 0.95, r));
    }
    else if (kind == 5)
    {
        h = -(1.0 - smoothstep(0.18, 0.88, r)) * 0.10
            + smoothstep(0.55, 0.90, r) * 0.14 * (1.0 - smoothstep(0.78, 0.98, r))
            + (hi - 0.5) * 0.10 * (1.0 - smoothstep(0.2, 0.95, r));
    }
    else
    {
        h = -(1.0 - smoothstep(0.10, 0.90, r)) * 0.12 + (hi - 0.5) * 0.12 * (1.0 - smoothstep(0.2, 0.95, r));
    }
    return h;
}

GridWearMrtOut ps_main(GridWearVsOut inp)
{
    GridWearMrtOut o;
    o.gb0 = float4(0.0, 0.0, 0.0, 0.0);
    o.gb1 = float4(0.0, 0.0, 0.0, 0.0);
    o.gb2 = float4(0.0, 0.0, 0.0, 0.0);

    int2 xy = (int2)inp.pos.xy;
    float hwDepth = DepthSrc.Load(int3(xy, 0));
    if (hwDepth <= 1e-7) // reversed-Z sky guard
        discard;

    float depth;
    float3 Vworld;
    float3 posCamRel = WeatherReconstructPosCamRel((float2)xy, hwDepth, depth, Vworld);
    if (depth > MaxDrawDist)
        discard;

    GridWearDecalGpu d = GridWearDecalsPs[inp.decalId];

    float3 localPos = float3(
        dot(d.InvRow0.xyz, posCamRel) + d.InvRow0.w,
        dot(d.InvRow1.xyz, posCamRel) + d.InvRow1.w,
        dot(d.InvRow2.xyz, posCamRel) + d.InvRow2.w);
    clip(1.0 - abs(localPos));

    float4 gb1 = GBuffer1CopySrc.Load(int3(xy, 0));
    float3 Nworld = WeatherViewNormalToWorld(UnpackNormalSafe(gb1.xy));
    float3 decalAxisZ = float3(d.WorldRow0.z, d.WorldRow1.z, d.WorldRow2.z);
    float3 decalNormal = decalAxisZ * rsqrt(max(dot(decalAxisZ, decalAxisZ), 1e-8));
    float angleFade = smoothstep(0.22, 0.50, abs(dot(Nworld, decalNormal)));
    if (angleFade <= 0.0)
        discard;

    int kind = (int)(d.Params0.x + 0.5);
    float opacity = d.Params0.y;
    float heatGlow = saturate(d.Params0.z);
    float seed = d.Params0.w;
    float scorchDark = d.Params1.x;
    float normalDepth = d.Params1.y;
    float emissiveIntensity = d.Params1.z;
    float snowMelt = saturate(d.Params1.w);

    float2 uv = localPos.xy;
    float r = length(uv);
    float2 uvN = GwRot(uv, frac(seed * 0.6180339) * 6.2831853);
    float2 off = float2(frac(seed * 7.131), frac(seed * 3.713));
    float4 nA = WeatherMacroLut.SampleLevel(WeatherWrapSampler, uvN * 1.3 + off, 0.0);
    float4 nB = WeatherMacroLut.SampleLevel(WeatherWrapSampler, uvN * 2.7 + off.yx + float2(0.31, 0.77), 0.0);
    float hiScale = 5.3;
    float2 hiOff = off + float2(0.53, 0.19);
    float nHi = WeatherMacroLut.SampleLevel(WeatherWrapSampler, uvN * hiScale + hiOff, 0.0).g;

    float nLow = nA.r;
    float nMid = nB.b;
    float rrN = 1.0 + (nLow - 0.5) * 0.55;

    float radialBound = 1.0 - smoothstep(0.76, 0.96, r);
    float depthFade = 1.0 - smoothstep(0.55, 1.0, abs(localPos.z));
    float fade = radialBound * depthFade;
    if (kind == 2)
    {
        float edge = max(abs(uv.x), abs(uv.y));
        fade = (1.0 - smoothstep(0.78, 1.0, edge)) * depthFade;
    }

    float rays = 0.5;
    if (kind == 3 || kind == 4 || kind == 5)
    {
        float2 dir = uv / max(r, 1e-3);
        float rayA = WeatherMacroLut.SampleLevel(WeatherWrapSampler, dir * 1.15 + float2(r * 0.35, -r * 0.25) + off, 0.0).g;
        float rayB = WeatherMacroLut.SampleLevel(WeatherWrapSampler, GwRot(dir, 1.05) * 2.40 + float2(r * 0.65, r * 0.40) + off.yx, 0.0).r;
        rays = rayA * 0.58 + rayB * 0.42;
    }

    float cov = 0.0;
    float soot = 0.0;
    float heat = 0.0;
    float gouge = 0.0;
    float ao = 1.0;
    bool customAlbedo = false;
    float3 color = float3(0.0, 0.0, 0.0);
    float metal = 0.0;
    float gloss = 0.1;

    if (kind == 0)
    {
        float sc = 1.0 - smoothstep(0.12, 0.95 * (0.8 + 0.2 * nLow), r);
        gouge = smoothstep(0.62, 0.84, nHi) * (1.0 - smoothstep(0.0, 0.8, r));
        cov = saturate(sc + gouge * 0.5);
        soot = sc;
        heat = heatGlow * (1.0 - smoothstep(0.0, 0.24, r)) * (0.6 + 0.4 * nMid);
        ao = 1.0 - 0.45 * sc - 0.30 * gouge;
    }
    else if (kind == 1)
    {
        float rr = r * rrN;
        float halo = 1.0 - smoothstep(0.30, 1.0, rr);
        float core = 1.0 - smoothstep(0.10, 0.55, rr);
        float ridged = 1.0 - abs(nMid * 2.0 - 1.0);
        float fissure = smoothstep(0.88, 0.985, ridged) * (1.0 - smoothstep(0.35, 0.80, rr));
        gouge = smoothstep(0.70, 0.90, nHi) * halo * (1.0 - core);
        cov = saturate(halo * 1.1);
        soot = saturate(halo * 0.65 + core * 0.60);
        heat = heatGlow * saturate(fissure + core * core * 0.35);
        ao = 1.0 - 0.65 * core - 0.20 * halo;
    }
    else if (kind == 2)
    {
        float dy = abs(uv.y);
        float lf = 1.0 - smoothstep(0.60, 0.98, abs(uv.x));
        float w = 0.12 * (0.8 + 0.4 * nLow);
        float trench = (1.0 - smoothstep(0.0, w, dy)) * lf;
        float border = (1.0 - smoothstep(w, w * 4.5, dy)) * lf;
        cov = saturate(border + trench);
        soot = saturate(border * 0.85);
        heat = heatGlow * trench * (0.7 + 0.3 * nMid);
        gouge = trench * 0.6;
        ao = 1.0 - 0.35 * trench - 0.15 * border;
    }
    else if (kind == 5)
    {
        soot = 0.0;
        heat = 0.0;
        float scour = lerp(0.38, 0.62, nLow);
        cov = scour;
        customAlbedo = true;
        color = (snowMelt > 0.1)
            ? float3(0.16, 0.17, 0.19) * (0.88 + 0.12 * nMid)
            : float3(0.28, 0.25, 0.22) * (0.90 + 0.10 * rays);
        metal = 0.03;
        gloss = 0.22;
        ao = 1.0 - 0.22 * scour;
    }
    else if (kind == 3 || kind == 4)
    {
        float rWarp = r * (0.86 + 0.36 * rays + (nLow - 0.5) * 0.22);
        float meltRing = 0.0;
        if (snowMelt > 0.02)
            meltRing = (1.0 - smoothstep(0.58, 0.94, r * (0.94 + 0.16 * (rays - 0.5)))) * snowMelt;
        float sootCore = (1.0 - smoothstep(0.22, 0.82, rWarp))
            + smoothstep(0.46, 0.86, rays) * (1.0 - smoothstep(0.32, 0.92, r)) * 0.68;
        sootCore = saturate(sootCore);
        float heatCore = heatGlow * (
            (1.0 - smoothstep(0.0, 0.42, rWarp)) * (0.55 + 0.45 * nMid)
            + smoothstep(0.45, 0.92, rays) * (1.0 - smoothstep(0.08, 0.48, r)) * 0.52);
        cov = saturate(max(sootCore, meltRing * 0.90) + heatCore * 0.35);
        soot = sootCore;
        heat = heatCore;
        customAlbedo = true;
        float wetGrain = 0.55 + 0.90 * saturate(nA.g * 0.55 + nB.b * 0.45);
        float3 meltCol = float3(0.072, 0.066, 0.060) * wetGrain;
        float3 charEdge = float3(0.032, 0.025, 0.020) * (0.70 + 0.60 * nB.g);
        float3 sootCol = float3(0.012, 0.011, 0.012) * (0.65 + 0.70 * nHi);
        float3 darkSoot = lerp(charEdge, sootCol, smoothstep(0.25, 0.85, sootCore));
        color = lerp(meltCol, darkSoot, smoothstep(0.08, 0.78, sootCore));
        gloss = lerp(lerp(0.84, 0.93, nMid), 0.06, smoothstep(0.15, 0.82, sootCore));
        metal = lerp(0.02, 0.04, meltRing);
        ao = 1.0 - 0.66 * saturate(sootCore) - 0.14 * meltRing;
    }
    else
    {
        float rWarp = r * (0.86 + 0.36 * rays + (nLow - 0.5) * 0.22);
        cov = (1.0 - smoothstep(0.08, 0.98, rWarp)) * radialBound;
        soot = cov * 0.90;
        heat = heatGlow * (1.0 - smoothstep(0.0, 0.38, r)) * (0.5 + 0.5 * nMid);
        ao = 1.0 - 0.30 * cov;
    }

    cov = max(cov, heat);

    float alpha = saturate(cov * opacity * StrengthScale * fade * angleFade);
    if (alpha <= 0.003)
        discard;

    float flick = 0.90 + 0.10 * sin(TimeSeconds * 4.0 + nA.b * 10.0);
    float heatS = saturate(heat);
    float emissive = 0.0;

    if (!customAlbedo)
    {
        float darkness = saturate(soot * scorchDark);
        float3 charCol = float3(0.060, 0.046, 0.036);
        float3 sootCol = float3(0.020, 0.018, 0.017) * (0.6 + 0.8 * nB.g);
        color = lerp(charCol, sootCol, darkness);
        float3 steel = float3(0.34, 0.33, 0.32);
        color = lerp(color, steel, saturate(gouge) * 0.55 * (1.0 - darkness * 0.5));
        float3 hotCol = GwHeatRamp(heatS * flick);
        color = lerp(color, hotCol, smoothstep(0.05, 0.40, heatS));
        emissive = smoothstep(0.10, 0.90, heatS) * emissiveIntensity * EmissiveScale * flick;
        metal = saturate(gouge) * 0.60 * (1.0 - darkness * 0.6);
        gloss = lerp(0.10, 0.50, saturate(gouge));
        gloss = lerp(gloss, 0.35, smoothstep(0.2, 0.8, heatS));
    }
    else if (kind != 5)
    {
        float3 hotCol = GwHeatRamp(heatS * flick);
        color = lerp(color, hotCol, smoothstep(0.08, 0.85, heatS));
        emissive = smoothstep(0.08, 0.85, heatS) * emissiveIntensity * EmissiveScale * flick;
        gloss = lerp(gloss, 0.35, smoothstep(0.2, 0.8, heatS));
    }

    // Relief normal: finite-difference of the analytic height, tilted along the decal tangents
    float3 outN = Nworld;
    if (QualityLevel >= 1.0 && normalDepth > 0.001)
    {
        float e = 0.025;
        float hiX = WeatherMacroLut.SampleLevel(WeatherWrapSampler, GwRot(uv + float2(e, 0.0), frac(seed * 0.6180339) * 6.2831853) * hiScale + hiOff, 0.0).g;
        float hiY = WeatherMacroLut.SampleLevel(WeatherWrapSampler, GwRot(uv + float2(0.0, e), frac(seed * 0.6180339) * 6.2831853) * hiScale + hiOff, 0.0).g;
        float h0 = GwHeight(kind, uv, rrN, nHi);
        float hx = GwHeight(kind, uv + float2(e, 0.0), rrN, hiX);
        float hy = GwHeight(kind, uv + float2(0.0, e), rrN, hiY);
        float2 grad = float2(hx - h0, hy - h0) * (1.0 / e);
        float3 tx = float3(d.WorldRow0.x, d.WorldRow1.x, d.WorldRow2.x);
        float3 ty = float3(d.WorldRow0.y, d.WorldRow1.y, d.WorldRow2.y);
        tx *= rsqrt(max(dot(tx, tx), 1e-8));
        ty *= rsqrt(max(dot(ty, ty), 1e-8));
        outN = normalize(Nworld - (tx * grad.x + ty * grad.y) * (0.22 * normalDepth));
    }

    float3 outNView = WeatherWorldNormalToView(outN);
    float aoOut = saturate(ao);

    o.gb0 = float4(saturate(color) * alpha, alpha);
    o.gb1 = float4(PackNormalSafe(outNView), aoOut, alpha);
    o.gb2 = float4(saturate(metal) * alpha, saturate(gloss) * alpha, saturate(emissive) * alpha, alpha);
    return o;
}
