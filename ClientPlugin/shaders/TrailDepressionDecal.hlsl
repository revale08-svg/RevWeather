// RevaleWeather v0.5.3 - high-res trail depression decals (footprints, wheels, landing gears, magnetic plates).
// Re-projects Keen's trail decal boxes (captured by TrailBatchCapture) and shades a depression + raised rim using a
// Poisson-integrated depth bake of Keen's own NormalmapTexture (TrailDepthBake.hlsl). Albedo is darkened/tinted adaptively
// from the post-WeatherCoat GBuffer0 copy (snow -> glacier blue, other terrain -> compacted / muddy earth).
//   vs_main (vs_5_0): procedural unit cube [-0.5,+0.5]^3, outward CCW winding, drawn with CullMode.Front.
//   ps_main (ps_5_0): box-projects from DepthSrc (t66), blends GB0 (rgb), GB1 (AO in .b, min-blend) and GB2 (gloss in .g).
// Reserved slots: b10 TrailDepressionCB (48 B), t78 instances (VS), t85 instances (PS), t65 GB0 copy, t66 depth, t67 GB1 copy,
//                 t86 baked depth/rim, t87 Keen normal map, t88 Keen alpha mask, s11 clamp.
// Layouts match TrailBatchCapture.cs (TrailDepressionCbData 48 B, TrailInstanceGpu 112 B).

#include "WeatherCommon.hlsli"

cbuffer TrailDepressionCB : register(b10)
{
    uint BaseInstance;
    uint InstanceCount;
    float StrengthScale;
    float RainWetness;

    float SnowLevel;
    float HasNormalMap;
    float HasAlphaMask;
    float MaxDrawDist;

    float TdPad0;
    float TdPad1;
    float TdPad2;
    float TdPad3;
};

struct TrailInstanceGpu
{
    float4 WorldRow0;   // xyz = local[-0.5,+0.5]^3 -> camRel row 0 (axes carry full extents), w = translation
    float4 WorldRow1;
    float4 WorldRow2;
    float4 InvRow0;     // camRel -> local row 0 (xyz, w = translation)
    float4 InvRow1;
    float4 InvRow2;
    float4 Params0;     // x = FadeAlpha, y = KindFlags, zw = reserved
};

StructuredBuffer<TrailInstanceGpu> TrailInstancesVs : register(t78);
StructuredBuffer<TrailInstanceGpu> TrailInstancesPs : register(t85);
Texture2D<float4> GBuffer0CopySrc : register(t65);
Texture2D<float4> GBuffer1CopySrc : register(t67);
Texture2D<float4> TrailDepthTex : register(t86);
Texture2D<float4> TrailNormalTex : register(t87);
Texture2D<float> TrailAlphaTex : register(t88);

struct TrailVsOut
{
    float4 pos : SV_Position;
    nointerpolation uint instanceIdx : TEXCOORD0;
};

struct TrailMrtOut
{
    float4 gb0 : SV_Target0; // linear albedo, alpha (SrcAlpha / InvSrcAlpha, RGB only)
    float4 gb1 : SV_Target1; // .b = AO (Min blend, Blue only)
    float4 gb2 : SV_Target2; // .g = gloss (SrcAlpha / InvSrcAlpha, Green only)
};

static const uint kCubeIdxPos[6] = { 0u, 1u, 2u, 0u, 2u, 3u };
static const uint kCubeIdxNeg[6] = { 0u, 2u, 1u, 0u, 3u, 2u };
static const float2 kCubeCorner[4] = { float2(-1.0, -1.0), float2(1.0, -1.0), float2(1.0, 1.0), float2(-1.0, 1.0) };

float4 TrailProjectCamRel(float3 posCamRel)
{
#ifndef SHADER_WARP_TEST
    return mul(float4(posCamRel, 1.0), frame_.Environment.view_projection_matrix);
#else
    return float4(posCamRel.x / max(WarpFovTanX, 1e-4), posCamRel.y / max(WarpFovTanY, 1e-4), WarpNearPlane, -posCamRel.z);
#endif
}

TrailVsOut vs_main(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    TrailVsOut o;
    o.pos = float4(0.0, 0.0, 0.0, 0.0);
    o.instanceIdx = BaseInstance + iid;

    if (iid >= InstanceCount)
        return o;

    TrailInstanceGpu d = TrailInstancesVs[BaseInstance + iid];

    float3 center = float3(d.WorldRow0.w, d.WorldRow1.w, d.WorldRow2.w);
    float radius = 0.5 * (length(d.WorldRow0.xyz) + length(d.WorldRow1.xyz) + length(d.WorldRow2.xyz));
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
    local *= 0.5;

    float3 posCamRel = float3(
        dot(d.WorldRow0.xyz, local) + d.WorldRow0.w,
        dot(d.WorldRow1.xyz, local) + d.WorldRow1.w,
        dot(d.WorldRow2.xyz, local) + d.WorldRow2.w);

    o.pos = TrailProjectCamRel(posCamRel);
    return o;
}

TrailMrtOut ps_main(TrailVsOut inp)
{
    TrailMrtOut o;
    o.gb0 = float4(0.0, 0.0, 0.0, 0.0);
    o.gb1 = float4(0.0, 0.0, 1.0, 1.0);
    o.gb2 = float4(0.0, 0.0, 0.0, 0.0);

    int2 xy = (int2)inp.pos.xy;
    float hwDepth = DepthSrc.Load(int3(xy, 0));
    if (hwDepth <= 1e-7) // reversed-Z sky guard
        discard;

    float depth;
    float3 posCamRel;
#ifndef SHADER_WARP_TEST
    {
        // Exact Keen Decals.hlsl pixel alignment
        float2 sc = inp.pos.xy - frame_.Screen.offset;
        float2 screenUv = sc / frame_.Screen.resolution;
        float3 Vinv = view_to_world(compute_screen_ray(screenUv));
        depth = compute_depth(hwDepth);
        posCamRel = Vinv * depth - frame_.Environment.eye_offset_in_world;
    }
#else
    {
        float3 Vworld;
        posCamRel = WeatherReconstructPosCamRel((float2)xy, hwDepth, depth, Vworld);
    }
#endif
    if (depth > MaxDrawDist)
        discard;

    TrailInstanceGpu d = TrailInstancesPs[inp.instanceIdx];

    float3 localPos = float3(
        dot(d.InvRow0.xyz, posCamRel) + d.InvRow0.w,
        dot(d.InvRow1.xyz, posCamRel) + d.InvRow1.w,
        dot(d.InvRow2.xyz, posCamRel) + d.InvRow2.w);
    clip(0.5 - abs(localPos));

    // Keen Decals.hlsl:126-130 depth-axis border fade
    float absZ = abs(localPos.z);
    float borderFade = absZ > 0.3 ? saturate((0.5 - absZ) / 0.2) : 1.0;

    float4 gb1 = GBuffer1CopySrc.Load(int3(xy, 0));
    float3 Nworld = WeatherViewNormalToWorld(UnpackNormalSafe(gb1.xy));
    float3 decalAxisZ = -float3(d.WorldRow0.z, d.WorldRow1.z, d.WorldRow2.z);
    float3 decalN = decalAxisZ * rsqrt(max(dot(decalAxisZ, decalAxisZ), 1e-8));
    float angleFade = smoothstep(0.28, 0.45, abs(dot(Nworld, decalN)));
    if (angleFade <= 0.0)
        discard;

    float2 texcoord = localPos.xy * -1.0 + 0.5; // Keen Decals.hlsl:139

    float2 depthRim = TrailDepthTex.SampleLevel(WeatherClampSampler, texcoord, 0.0).rg;
    float dep = depthRim.r;
    float rim = depthRim.g;

    if (HasAlphaMask > 0.5)
        dep = max(dep, TrailAlphaTex.SampleLevel(WeatherClampSampler, texcoord, 0.0) * 0.85);

    if (HasNormalMap > 0.5)
    {
        float3 nmRgb = TrailNormalTex.SampleLevel(WeatherClampSampler, texcoord, 0.0).rgb;
        float2 nmXY = (nmRgb.rg - 128.0 / 255.0) * 2.0;
        float microCrevice = saturate(length(nmXY) * 1.35) * 0.18;
        dep = saturate(dep + microCrevice * smoothstep(0.06, 0.28, dep));
    }

    float fade = saturate(d.Params0.x) * borderFade * angleFade;
    float strength = clamp(StrengthScale, 0.2, 2.0);
    float w = saturate(dep * fade * strength);
    float rimW = saturate(rim * fade * strength);
    if (w < 0.004 && rimW < 0.008)
        discard;

    // Adaptive terrain classification from the post-WeatherCoat linear albedo
    float3 gb0 = GBuffer0CopySrc.Load(int3(xy, 0)).rgb;
    float luma = dot(gb0, float3(0.2126, 0.7152, 0.0722));
    float maxC = max(gb0.r, max(gb0.g, gb0.b));
    float minC = min(gb0.r, min(gb0.g, gb0.b));
    float sat = (maxC - minC) / max(maxC, 1e-4);
    float coolRatio = gb0.b / max(gb0.r, 1e-4);
    // Snow gate from measured SE 1.211 voxel albedo: Snow_01 luma 0.831 / coolRatio 1.166, AlienSnow 0.835 / 1.013,
    // WeatherCoat snow ~0.83 / ~1.15; MoonSoil_01 luma 0.313 / coolRatio 0.905 must classify as earth (0.000).
    // Accumulated snow lowers the luma gate because snow-covered terrain is only partly brightened.
    float snowLo = lerp(0.46, 0.32, smoothstep(0.25, 0.70, SnowLevel));
    float snowHi = lerp(0.68, 0.52, smoothstep(0.25, 0.70, SnowLevel));
    float snowClass = smoothstep(snowLo, snowHi, luma)
                    * (1.0 - smoothstep(0.14, 0.38, sat))
                    * smoothstep(0.94, 1.01, coolRatio);

    // Snow: shadowed glacier-blue depression + bright skylit lip on the displaced rim
    float3 snowDryMul = float3(0.26, 0.45, 0.80);
    float3 snowWetMul = float3(0.22, 0.36, 0.62);
    float3 snowMul = lerp(snowDryMul, snowWetMul, saturate(RainWetness * 0.7));
    float3 snowTarget = gb0 * lerp(float3(1.0, 1.0, 1.0), snowMul, saturate(dep * 1.08));
    snowTarget += float3(0.045, 0.055, 0.070) * rimW * (1.0 - dep);

    // Dirt / grass / sand / regolith: compacted darker trough, muddy in rain
    float3 dryEarthMul = float3(0.46, 0.43, 0.39);
    float3 wetMudMul = float3(0.28, 0.27, 0.25);
    float3 earthMul = lerp(dryEarthMul, wetMudMul, saturate(RainWetness * 0.85));
    float3 earthTarget = gb0 * lerp(float3(1.0, 1.0, 1.0), earthMul, saturate(dep * 0.96));

    // GB0 blend (SrcAlpha / InvSrcAlpha): result = lerp(dst, targetColor, colorAlpha) with colorAlpha <= 0.92. targetColor is
    // derived from the copied pre-decal albedo (never from the live target), so overlapping boxes converge asymptotically and
    // monotonically toward the same targetColor and can never blacken past it.
    float3 targetColor = saturate(lerp(earthTarget, snowTarget, snowClass));
    float colorAlpha = saturate(max(w * 0.92, rimW * snowClass * 0.55));

    // AO: Min blend, outside the depression w = 0 -> 1.0 leaves the destination untouched
    float targetAo = lerp(1.0, lerp(0.54, 0.44, snowClass), w);

    float targetGloss = lerp(0.84, 0.68, snowClass);
    float glossAlpha = saturate(w * RainWetness * 0.78);

    o.gb0 = float4(targetColor, colorAlpha);
    o.gb1 = float4(0.0, 0.0, targetAo, 1.0);
    o.gb2 = float4(0.0, targetGloss, 0.0, glossAlpha);
    return o;
}
