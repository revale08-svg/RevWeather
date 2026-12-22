// Ported from viktor-ferenczi/se-aurora (MIT License), AuroraBorealis.hlsl.
// RevRenderBus AfterAtmosphere order 5: b10, t80/t81, t65/t66/t67/t72, shared t101 (OpaqueDepthPyramid), s10/s11.
#include "WeatherCommon.hlsli"

cbuffer AuroraPassCB : register(b10)
{
    float4 CenterInner;
    float4 PoleOuter;
    float4 Tangent1;
    float4 Tangent2;
    float4 BandParams;
    float4 NoiseParams;
    float4 ScrollOffsets;
    float4 ColumnScroll;
    float4 ColorIntensity;
    float4 StepParams;
    float4 PatchScroll;
    float4 PatchParams;
    float4 GroundParams;
};
Texture2D<float4> PerlinTex : register(t80);
Texture2D<float4> ColorRamp : register(t81);
Texture2D<float4> Gbuffer0Tex : register(t65);
Texture2D<float4> Gbuffer1Tex : register(t67);
Texture2D<float4> Gbuffer2Tex : register(t72);
// RevRenderEngine OpaqueDepthPyramid (shared t101): mip0 .r = pre-water linear view Z; 0 when unbound.
Texture2D<float2> OpaqueDepthTex : register(t101);

float2 RaySphere(float3 rayDir, float radius)
{
    float b = dot(rayDir, CenterInner.xyz);
    float3 perp = CenterInner.xyz - rayDir * b;
    float disc = radius * radius - dot(perp, perp);
    if (disc < 0) return float2(-1, -1);
    float s = sqrt(disc);
    return float2(b - s, b + s);
}

float CurtainNoise(float2 uv1, float2 uv2)
{
    float a = PerlinTex.SampleLevel(WeatherWrapSampler, uv1, 0).r;
    float b = PerlinTex.SampleLevel(WeatherWrapSampler, uv2, 0).g;
    float noise = abs(a - b);
    noise = (noise - NoiseParams.z) * NoiseParams.w + NoiseParams.z;
    return 1 - saturate(noise);
}

float BandMask(float sinLat)
{
    float feather = BandParams.z;
    return smoothstep(BandParams.x - feather, BandParams.x + feather, sinLat)
         * (1 - smoothstep(BandParams.y - feather, BandParams.y + feather, sinLat));
}

float PatchMask(float2 uvBase)
{
    float a = PerlinTex.SampleLevel(WeatherWrapSampler, uvBase * PatchParams.x + PatchScroll.xy, 0).r;
    float b = PerlinTex.SampleLevel(WeatherWrapSampler, uvBase * PatchParams.y + PatchScroll.zw, 0).g;
    return smoothstep(PatchParams.z - PatchParams.w, PatchParams.z + PatchParams.w, (a + b) * 0.5);
}

float Hash21(float2 p)
{
    p = frac(p * float2(123.34, 456.21));
    p += dot(p, p + 45.32);
    return frac(p.x * p.y);
}

float ComputeAuroraGroundShelter(float3 posCamRel, float3 normalW, float3 rayDir, float sceneDist)
{
    bool camInRoom = false;
    float roomExitDist = ComputeRoomRayExitDistance(rayDir, camInRoom);
    if (camInRoom && sceneDist <= roomExitDist + 0.30)
        return 1.0;

    float roomShelter = max(
        SampleRoomMask(posCamRel, normalW, 0.25),
        SampleRoomMask(posCamRel, -rayDir, 0.25));
    if (roomShelter < 0.99)
        roomShelter = max(roomShelter, SampleRoomMask(posCamRel, normalW, 0.85));
    if (roomShelter < 0.99)
        roomShelter = max(roomShelter, SampleRoomMask(posCamRel, normalW, 1.35));
    if (roomShelter >= 0.99)
        return 1.0;

    float roofShelter = SampleRoofShelter(posCamRel);
    float nDotRoofUp = dot(normalW, ws_roofUpAlt.xyz);
    if (roofShelter < 1.0 && nDotRoofUp < 0.7)
        roofShelter = max(roofShelter, SampleRoofShelter(posCamRel + normalW * 0.65));
    if (roofShelter < 1.0 && abs(nDotRoofUp) < 0.7)
        roofShelter = max(roofShelter, SampleRoofShelter(posCamRel + normalW * 1.25));
    if (roofShelter < 1.0 && nDotRoofUp < -0.25)
        roofShelter = max(roofShelter, SampleRoofShelter(posCamRel - ws_roofUpAlt.xyz * 1.45));
    if (roofShelter < 1.0 && roofShelter > 0.05 && SampleRoofShelter(float3(0.0, 0.0, 0.0)) > 0.5)
    {
        float3 backHoriz = -rayDir + ws_roofUpAlt.xyz * dot(rayDir, ws_roofUpAlt.xyz);
        float backLenSq = dot(backHoriz, backHoriz);
        if (backLenSq > 1e-4)
        {
            float3 backDir = backHoriz * rsqrt(backLenSq);
            float backStep = min(1.30, sceneDist * 0.5);
            roofShelter = max(roofShelter, SampleRoofShelter(posCamRel + backDir * backStep));
        }
    }
    return max(roomShelter, roofShelter);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

float4 __pixel_shader(WeatherFullscreenVsOut input) : SV_Target0
{
    float intensity = ColorIntensity.w * StepParams.z;
    if (intensity <= 0) discard;
    uint2 pixel = uint2(input.pos.xy);
    float2 uv = WeatherScreenToUv((float2)pixel);
    float3 rawRay = WeatherComputeScreenRayWorld(uv);
    float rayScale = length(rawRay);
    if (rayScale < 1e-6) discard;
    float3 rayDir = rawRay / rayScale;
    float innerR = CenterInner.w;
    float outerR = PoleOuter.w;
    float2 outerT = RaySphere(rayDir, outerR);
    if (outerT.y <= 0) discard;
    float tMin = max(outerT.x, 0);
    float tMax = outerT.y;
    float hwDepth = DepthSrc.Load(int3(pixel, 0));
    bool foreground = hwDepth > 1e-8;
    float currLinZ = foreground ? WeatherLinearizeDepth(clamp(hwDepth, 1e-8, 1.0)) : 1e30;
    float sceneDist = foreground ? currLinZ * rayScale : 1e30;
    if (foreground) tMax = min(tMax, sceneDist);

    // Viktor's hemispherical ground light; shelter/AO/cockpit gates prevent interior bleed.
    // Water: GBuffer holds the seabed under the water surface depth, so seabed light is extinguished by
    // Beer-Lambert water absorption (surface reflection comes from the SkyCloudOcta env map, not this pass).
    float3 ground = 0;
    if (GroundParams.x > 0 && foreground)
    {
        float3 posCamRel = rayDir * sceneDist;
        float3 q = posCamRel - CenterInner.xyz;
        float rq = length(q);
        if (rq < innerR && rq > 0)
        {
            float3 up = q / rq;
            float glow = BandMask(abs(dot(up, PoleOuter.xyz)));
            if (glow > 0)
            {
                float2 uvGround = float2(dot(up, Tangent1.xyz), dot(up, Tangent2.xyz));
                glow *= PatchMask(uvGround);
                glow *= CurtainNoise(uvGround * NoiseParams.x + ScrollOffsets.xy,
                                     uvGround * NoiseParams.y + ScrollOffsets.zw);
            }
            if (glow > 0)
            {
                // Pixel-exact water detection: RevRenderEngine pre-water linear Z (t101 .r, 0 when unbound).
                float opaqueLinZ = OpaqueDepthTex.Load(int3(pixel, 0)).r;
                float waterMask = 0.0;
                float optPath = 0.0;
                if (opaqueLinZ > 0.01)
                {
                    bool validWaterCompare = !(currLinZ > 50000.0 && opaqueLinZ > 60000.0);
                    float depthTol = max(0.10, currLinZ * 0.004);
                    float rawDiff = validWaterCompare ? max(0.0, opaqueLinZ - currLinZ) : 0.0;
                    waterMask = smoothstep(depthTol, depthTol * 2.5 + 0.15, rawDiff);
                    float waterPath = rawDiff * rayScale;
                    float waterDepthVert = waterPath * max(abs(dot(rayDir, up)), 0.15);
                    optPath = waterPath + waterDepthVert;
                }
                else if (WindDispParams.w > 100.0 && rq < WindDispParams.w - 0.15)
                {
                    float fbDepth = WindDispParams.w - rq;
                    waterMask = smoothstep(0.15, 0.75, fbDepth);
                    optPath = fbDepth * 2.0;
                }

                float4 gb1 = Gbuffer1Tex[pixel];
                float3 normal = WeatherViewNormalToWorld(UnpackNormalSafe(gb1.xy));
                float3 rawShelterN = lerp(normal, up, waterMask);
                float rawShelterLenSq = dot(rawShelterN, rawShelterN);
                float3 shelterNormal = rawShelterLenSq > 1e-6 ? rawShelterN * rsqrt(rawShelterLenSq) : up;
                float cockpitMask = CockpitFwdValid.w > 0.5 ? smoothstep(3.5, 7.5, sceneDist) : 1.0;
                float shelterFactor = ComputeAuroraGroundShelter(posCamRel, shelterNormal, rayDir, sceneDist);
                float3 glowColor = ColorRamp.SampleLevel(WeatherClampSampler, float2(0.15, 0.5), 0).rgb;

                float3 albedo = Gbuffer0Tex[pixel].rgb * (1 - Gbuffer2Tex[pixel].r);
                float skyVisibility = saturate(dot(normal, up) * 0.5 + 0.5);
                ground = albedo * glowColor * (glow * skyVisibility * GroundParams.x)
                    * saturate(gb1.z) * (1.0 - shelterFactor) * cockpitMask;
                if (waterMask > 1e-4)
                {
                    // Seabed light transmitted through a calm horizontal water surface. Surface reflection of the
                    // aurora is baked into SkyCloudOcta (t100) and reflected by RevaleTidewright with its real wave normals.
                    float ndv = saturate(dot(up, -rayDir));
                    float om = 1.0 - ndv;
                    float om2 = om * om;
                    float fresnel = 0.02 + 0.98 * (om2 * om2 * om);
                    float oneMinusF = 1.0 - fresnel;
                    float3 seabedTrans = exp(-float3(0.45, 0.24, 0.28) * optPath) * (oneMinusF * oneMinusF);
                    ground *= lerp(float3(1.0, 1.0, 1.0), seabedTrans, waterMask);
                }
            }
        }
    }
    if (tMax <= tMin) return float4(ground * intensity, 0);
    float seg0Start = tMin, seg0End = tMax;
    float seg1Start = 0, seg1End = 0;
    float2 innerT = RaySphere(rayDir, innerR);
    if (innerT.y > tMin && innerT.x < tMax)
    {
        seg0End = clamp(innerT.x, tMin, tMax);
        seg1Start = clamp(innerT.y, tMin, tMax);
        seg1End = tMax;
    }
    float len0 = max(seg0End - seg0Start, 0);
    float len1 = max(seg1End - seg1Start, 0);
    float marchLength = len0 + len1;
    if (marchLength <= 0) return float4(ground * intensity, 0);
    int steps = (int)StepParams.x;
    float stepLen = marchLength / steps;
    float jitter = Hash21(input.pos.xy) * StepParams.y;
    float shellThickness = outerR - innerR;
    float heightVariation = StepParams.w;
    float3 accum = 0;
    [loop]
    for (int i = 0; i < steps; i++)
    {
        float s = (i + jitter) * stepLen;
        float t = (s < len0) ? (seg0Start + s) : (seg1Start + (s - len0));
        float3 p = rayDir * t - CenterInner.xyz;
        float r = length(p);
        if (r <= 1e-4) continue;
        float3 dir = p / r;
        float bandMask = BandMask(abs(dot(dir, PoleOuter.xyz)));
        if (bandMask <= 0) continue;
        float2 uvBase = float2(dot(dir, Tangent1.xyz), dot(dir, Tangent2.xyz));
        float2 uv1 = uvBase * NoiseParams.x + ScrollOffsets.xy;
        float2 uv2 = uvBase * NoiseParams.y + ScrollOffsets.zw;
        float patchMask = PatchMask(uvBase);
        if (patchMask <= 0) continue;
        float curtain = CurtainNoise(uv1, uv2);
        if (curtain <= 0) continue;
        float4 columnNoise = PerlinTex.SampleLevel(WeatherWrapSampler, uvBase * ColumnScroll.z + ColumnScroll.xy, 0);
        float columnHeight = lerp(1 - heightVariation, 1, columnNoise.b);
        float columnOffset = columnNoise.a * heightVariation * 0.5;
        float h = (r - innerR) / shellThickness;
        float hRemapped = (h - columnOffset) / max(columnHeight, 1e-3);
        if (hRemapped < 0 || hRemapped > 1) continue;
        float4 ramp = ColorRamp.SampleLevel(WeatherClampSampler, float2(hRemapped, 0.5), 0);
        float emission = abs(GroundParams.y - 3.0) < 1e-4 ? curtain * curtain * curtain : pow(curtain, GroundParams.y);
        accum += ramp.rgb * (ramp.a * emission * bandMask * patchMask);
    }
    float3 optical = accum * (stepLen / shellThickness);
    float3 color = ColorIntensity.rgb * intensity * (1 - exp(-optical));
    return float4(color + ground * intensity, 0.0);
}
