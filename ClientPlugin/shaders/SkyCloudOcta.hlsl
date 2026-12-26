// RevaleWeather Wave 4B: 256x256 R11G11B10_Float world-space octahedral sky+cloud+aurora env (zero cloud raymarch; 16-step aurora shell).
// Shared on RevRenderBus t100; local CB uses b10 (never include CloudCommon.hlsli — collides on b10).
// Aurora reflection sampling adapted from Space Engineers Aurora Borealis (https://github.com/viktor-ferenczi/se-aurora),
// MIT License — Copyright (c) 2026 (by Viktor Ferenczi). See THIRD-PARTY-NOTICES.md for the full license text.

#include "WeatherCommon.hlsli"

cbuffer SkyCloudOctaCB : register(b10)
{
    float4 OctaPlanetUp;      // xyz=planetUp, w=0
    float4 OctaSunDir;        // xyz=unit sunDir, w=sunElev
    float4 OctaSunIrradiance; // rgb=sunIrr, w=sunLuma
    float4 OctaPlanetCtrRel;  // xyz=planetCenter - camPos, w=hasCloudPlanet
    float4 OctaCloudShell;    // x=rBase, y=rTop, z=orbitFade, w=hasAurora
    float4 OctaParams0;       // x=CloudCoverage, y=CloudDriftTheta, z=InAtmo, w=HasSkyboxCube
    float4 OctaParams1;       // x=HasWeatherMap, y=DayWeight, z=HorizonGlow, w=Padding
    float4 OctaCloudTint;     // rgb=CloudTint, w=0
};

Texture3D<float4> OctaCloudShapeTex : register(t74);
TextureCube<float4> OctaCloudWeatherMap : register(t81);
TextureCube<float4> OctaSkyboxEnvCube : register(t84);

// Byte-for-byte AuroraPassCbData (208 B, 13 float4); AuroraPass's own CB is rebound here on b11 (SlotCloudEnvCb, free at AfterAtmosphere order 20).
cbuffer OctaAuroraCB : register(b11)
{
    float4 OctaAuCenterInner;
    float4 OctaAuPoleOuter;
    float4 OctaAuTangent1;
    float4 OctaAuTangent2;
    float4 OctaAuBandParams;
    float4 OctaAuNoiseParams;
    float4 OctaAuScrollOffsets;
    float4 OctaAuColumnScroll;
    float4 OctaAuColorIntensity;
    float4 OctaAuStepParams;
    float4 OctaAuPatchScroll;
    float4 OctaAuPatchParams;
    float4 OctaAuGroundParams;
};
Texture2D<float4> OctaAuroraNoiseTex : register(t80);
Texture2D<float4> OctaAuroraRampTex : register(t82);

float OctaSignNotZero(float x)
{
    return x < 0.0 ? -1.0 : 1.0;
}

// Matches C# SkyCloudOctaMath.OctaDecode bit-for-bit (world-space +Y pole).
float3 OctaDecode(float2 uv)
{
    float x = uv.x * 2.0 - 1.0;
    float z = uv.y * 2.0 - 1.0;
    float y = 1.0 - abs(x) - abs(z);
    if (y < 0.0)
    {
        float foldedX = (1.0 - abs(z)) * OctaSignNotZero(x);
        z = (1.0 - abs(x)) * OctaSignNotZero(z);
        x = foldedX;
    }
    float3 v = float3(x, y, z);
    float lenSq = dot(v, v);
    return lenSq > 1e-6 ? v * rsqrt(lenSq) : float3(0.0, 1.0, 0.0);
}

float3 OctaSafeNorm(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-6 ? v * rsqrt(lenSq) : fallback;
}

float3 OctaAtmoSunTint(float sunElev, out float sunsetWeight)
{
    float elevDeg = max(sunElev * 57.29578, -1.5);
    float airMass = 1.0 / max(
        sin(radians(max(elevDeg, 0.2))) + 0.50572 * pow(max(elevDeg + 6.07995, 0.5), -1.6364),
        0.025);
    airMass = clamp(airMass, 1.0, 26.0);
    sunsetWeight = saturate((airMass - 1.6) / 6.5);
    return exp(-max(airMass - 1.0, 0.0) * float3(0.052, 0.145, 0.34));
}

// Matches CloudCommon.hlsli CloudRotateDrift(v, sinD, cosD) exactly.
float3 OctaRotateDrift(float3 v, float sinD, float cosD)
{
    return float3(v.x * cosD - v.z * sinD, v.y, v.x * sinD + v.z * cosD);
}

float2 OctaAuRaySphere(float3 rayDir, float radius)
{
    float b = dot(rayDir, OctaAuCenterInner.xyz);
    float3 perp = OctaAuCenterInner.xyz - rayDir * b;
    float disc = radius * radius - dot(perp, perp);
    if (disc < 0.0) return float2(-1.0, -1.0);
    float s = sqrt(disc);
    return float2(b - s, b + s);
}

float OctaAuCurtainNoise(float2 uv1, float2 uv2)
{
    float a = OctaAuroraNoiseTex.SampleLevel(WeatherWrapSampler, uv1, 0).r;
    float b = OctaAuroraNoiseTex.SampleLevel(WeatherWrapSampler, uv2, 0).g;
    float noise = abs(a - b);
    noise = (noise - OctaAuNoiseParams.z) * OctaAuNoiseParams.w + OctaAuNoiseParams.z;
    return 1.0 - saturate(noise);
}

float OctaAuBandMask(float sinLat)
{
    float feather = OctaAuBandParams.z;
    return smoothstep(OctaAuBandParams.x - feather, OctaAuBandParams.x + feather, sinLat)
         * (1.0 - smoothstep(OctaAuBandParams.y - feather, OctaAuBandParams.y + feather, sinLat));
}

float OctaAuPatchMask(float2 uvBase)
{
    float a = OctaAuroraNoiseTex.SampleLevel(WeatherWrapSampler, uvBase * OctaAuPatchParams.x + OctaAuPatchScroll.xy, 0).r;
    float b = OctaAuroraNoiseTex.SampleLevel(WeatherWrapSampler, uvBase * OctaAuPatchParams.y + OctaAuPatchScroll.zw, 0).g;
    return smoothstep(OctaAuPatchParams.z - OctaAuPatchParams.w, OctaAuPatchParams.z + OctaAuPatchParams.w, (a + b) * 0.5);
}

// Deterministic 16-step mid-bin march of the same two-segment polar shell as Aurora.hlsl (no jitter: no speckle in the env map).
// Gain 0.28 (x SE AmbientSpecularFactor 2.4 ~= 0.67) keeps water reflections subtle; horizonFade avoids neon grazing bands.
float3 EvaluateOctaAurora(float3 rayDir, float rayElev)
{
    if (OctaCloudShell.w <= 0.5 || rayElev <= 0.015)
        return float3(0.0, 0.0, 0.0);
    // Prefer dry-unattenuated intensity in GroundParams.z so underwater Snell's window stays seamless across the waterline.
    float baseInt = OctaAuGroundParams.z > 1e-4 ? OctaAuGroundParams.z : OctaAuColorIntensity.w;
    float intensity = baseInt * OctaAuStepParams.z;
    if (intensity <= 1e-4)
        return float3(0.0, 0.0, 0.0);
    float innerR = OctaAuCenterInner.w;
    float outerR = OctaAuPoleOuter.w;
    if (outerR <= innerR + 1.0)
        return float3(0.0, 0.0, 0.0);

    float2 outerT = OctaAuRaySphere(rayDir, outerR);
    if (outerT.y <= 0.0)
        return float3(0.0, 0.0, 0.0);
    float tMin = max(outerT.x, 0.0);
    float tMax = outerT.y;
    float seg0Start = tMin, seg0End = tMax;
    float seg1Start = 0.0, seg1End = 0.0;
    float2 innerT = OctaAuRaySphere(rayDir, innerR);
    if (innerT.y > tMin && innerT.x < tMax)
    {
        seg0End = clamp(innerT.x, tMin, tMax);
        seg1Start = clamp(innerT.y, tMin, tMax);
        seg1End = tMax;
    }
    float len0 = max(seg0End - seg0Start, 0.0);
    float len1 = max(seg1End - seg1Start, 0.0);
    float marchLength = len0 + len1;
    if (marchLength <= 0.0)
        return float3(0.0, 0.0, 0.0);

    const int steps = 16;
    float stepLen = marchLength / steps;
    float shellThickness = outerR - innerR;
    float heightVariation = OctaAuStepParams.w;
    float3 accum = float3(0.0, 0.0, 0.0);
    [loop]
    for (int i = 0; i < steps; i++)
    {
        float s = (i + 0.5) * stepLen;
        float t = (s < len0) ? (seg0Start + s) : (seg1Start + (s - len0));
        float3 p = rayDir * t - OctaAuCenterInner.xyz;
        float r = length(p);
        if (r <= 1e-4) continue;
        float3 dir = p / r;
        float bandMask = OctaAuBandMask(abs(dot(dir, OctaAuPoleOuter.xyz)));
        if (bandMask <= 0.0) continue;
        float2 uvBase = float2(dot(dir, OctaAuTangent1.xyz), dot(dir, OctaAuTangent2.xyz));
        float patchMask = OctaAuPatchMask(uvBase);
        if (patchMask <= 0.0) continue;
        float curtain = OctaAuCurtainNoise(uvBase * OctaAuNoiseParams.x + OctaAuScrollOffsets.xy,
                                           uvBase * OctaAuNoiseParams.y + OctaAuScrollOffsets.zw);
        if (curtain <= 0.0) continue;
        float4 columnNoise = OctaAuroraNoiseTex.SampleLevel(WeatherWrapSampler, uvBase * OctaAuColumnScroll.z + OctaAuColumnScroll.xy, 0);
        float columnHeight = lerp(1.0 - heightVariation, 1.0, columnNoise.b);
        float columnOffset = columnNoise.a * heightVariation * 0.5;
        float h = (r - innerR) / shellThickness;
        float hRemapped = (h - columnOffset) / max(columnHeight, 1e-3);
        if (hRemapped < 0.0 || hRemapped > 1.0) continue;
        float4 ramp = OctaAuroraRampTex.SampleLevel(WeatherClampSampler, float2(hRemapped, 0.5), 0);
        float emission = abs(OctaAuGroundParams.y - 3.0) < 1e-4 ? curtain * curtain * curtain : pow(curtain, OctaAuGroundParams.y);
        accum += ramp.rgb * (ramp.a * emission * bandMask * patchMask);
    }
    float3 optical = accum * (stepLen / shellThickness);
    float3 auroraRgb = OctaAuColorIntensity.rgb * intensity * (1.0 - exp(-optical));
    float horizonFade = smoothstep(0.015, 0.14, rayElev);
    return auroraRgb * (0.28 * horizonFade);
}

float3 EvaluateOctaSky(float3 rayDir)
{
    float3 up = OctaSafeNorm(OctaPlanetUp.xyz, float3(0.0, 1.0, 0.0));
    float3 sunDir = OctaSafeNorm(OctaSunDir.xyz, up);
    float sunElev = OctaSunDir.w;
    float dayWeight = saturate(OctaParams1.y);
    float inAtmo = saturate(OctaParams0.z);
    float horizonGlow = saturate(OctaParams1.z);

    float rayElev = dot(rayDir, up);
    float cosSun = dot(rayDir, sunDir);

    float sunsetWeight = 0.0;
    float3 sunTint = OctaAtmoSunTint(sunElev, sunsetWeight);
    float3 sunIrr = max(OctaSunIrradiance.rgb, float3(0.0, 0.0, 0.0));
    float sunLuma = max(OctaSunIrradiance.w, 1e-4);

    // Analytical Rayleigh zenith-to-horizon sky dome
    float horizonBand = pow(saturate(1.0 - max(rayElev, 0.0)), 2.4);
    float3 zenithDay = float3(0.10, 0.28, 0.78);
    float3 horizonDay = lerp(float3(0.46, 0.64, 0.88), float3(0.95, 0.52, 0.22), sunsetWeight * 0.85);
    float3 daySky = lerp(zenithDay, horizonDay, horizonBand) * (0.45 + 0.55 * saturate(sunLuma));

    // Twilight / sunset horizon glow strongest near the sun azimuth and low elevation
    float twiNorm = (sunElev - 0.02) / 0.14;
    float twilight = exp(-twiNorm * twiNorm);
    float sunAzimWeight = 0.25 + 0.75 * saturate(cosSun * 0.5 + 0.5);
    float3 sunsetGlow = sunTint * float3(1.15, 0.58, 0.22) * (horizonBand * (twilight * 0.95 + sunsetWeight * 0.55) * (0.35 + 0.65 * horizonGlow) * sunAzimWeight);

    // Deep indigo night sky
    float3 nightSky = lerp(float3(0.005, 0.009, 0.026), float3(0.012, 0.018, 0.042), horizonBand);

    float3 sky = lerp(nightSky, daySky, dayWeight) + sunsetGlow * saturate(sunElev + 0.22) * 3.0;
    sky *= inAtmo;

    // Mie forward-scattering solar aureole (clamped for R11G11B10_Float stability)
    if (cosSun > 0.05 && dayWeight > 0.01 && rayElev > -0.05)
    {
        float sunAngle = acos(clamp(cosSun, -1.0, 1.0));
        float mie = exp(-sunAngle * 14.0) * 1.10 + pow(saturate(cosSun), 40.0) * 0.65;
        float3 aureoleCol = lerp(float3(1.0, 0.95, 0.88), float3(1.0, 0.54, 0.20), sunsetWeight * 0.92);
        sky += sunIrr * aureoleCol * (mie * dayWeight * 0.35 * smoothstep(-0.05, 0.06, rayElev));
    }

    // Smooth below-horizon ocean / ground bounce
    if (rayElev < 0.05 && inAtmo > 0.01)
    {
        float below = smoothstep(0.05, -0.18, rayElev);
        float3 bounceDay = lerp(float3(0.06, 0.11, 0.18), float3(0.26, 0.16, 0.10), sunsetWeight * 0.75);
        float3 bounceNight = float3(0.003, 0.005, 0.012);
        float3 groundBounce = lerp(bounceNight, bounceDay, dayWeight);
        sky = lerp(sky, groundBounce, below * 0.92);
    }

    // Optional Wave 4 / Keen FarCubemapFinal skybox cube (stars / Milky Way at night & in orbit)
    if (OctaParams0.w > 0.5)
    {
        float3 cube = OctaSkyboxEnvCube.SampleLevel(WeatherClampSampler, rayDir, 1.0).rgb;
        if (all(isfinite(cube)))
        {
            cube = clamp(cube, 0.0, 32.0);
            if (inAtmo > 0.01)
                cube *= lerp(1.0, 0.22, inAtmo); // FarCubemapFinal is baked at 2.0 vs live 0.40.
            float spaceWeight = saturate(1.0 - smoothstep(0.04, 0.42, dayWeight) * inAtmo);
            sky = lerp(sky, max(sky, cube), spaceWeight);
        }
    }

    // Real aurora baked into the env map so RevaleTidewright's FFT-wave Fresnel reflection of t100 picks it up.
    // Placed after stars and before the cloud deck so overcast clouds occlude it in reflections.
    float3 au = EvaluateOctaAurora(rayDir, rayElev);
    if (all(isfinite(au)))
        sky += max(au, float3(0.0, 0.0, 0.0));

    // Cheap single-shell analytical cloud hit at rMid = 0.5 * (rBase + rTop) (ZERO raymarch!)
    float coverage = saturate(OctaParams0.x);
    float orbitFade = saturate(OctaCloudShell.z);
    if (OctaPlanetCtrRel.w > 0.5 && coverage > 0.015 && orbitFade > 1e-4 && inAtmo > 0.01 && rayElev > 0.01)
    {
        float rBase = max(OctaCloudShell.x, 100.0);
        float rTop = max(OctaCloudShell.y, rBase + 200.0);
        float rMid = 0.5 * (rBase + rTop);
        float3 oc = -OctaPlanetCtrRel.xyz; // camPos - planetCenter
        float b = dot(oc, rayDir);
        float c = dot(oc, oc) - rMid * rMid;
        float disc = b * b - c;
        if (disc > 0.0)
        {
            float sd = sqrt(disc);
            float tHit = (-b - sd > 0.0) ? (-b - sd) : (-b + sd);
            if (tHit > 0.0)
            {
                float3 relHit = oc + rayDir * tHit; // hitPos - planetCenter
                float rHit = max(length(relHit), 1.0);
                float sinD, cosD;
                sincos(OctaParams0.y, sinD, cosD);
                float3 pDrift = OctaRotateDrift(relHit, sinD, cosD);
                float3 uMap = pDrift / rHit;

                float fairCov = coverage;
                if (OctaParams1.x > 0.5)
                {
                    float wmCov = OctaCloudWeatherMap.SampleLevel(WeatherClampSampler, uMap, 0.0).r;
                    fairCov = saturate(lerp(coverage, max(wmCov, coverage * 0.45), 0.82));      // the sea shows the same clusters and lanes as the sky over it
                }

                float cloudMask;
                if (OctaParams1.w > 0.5)
                {
                    float planetScale = clamp(rBase / 63450.0, 0.65, 1.35);
                    float3 shapeUvw = pDrift / (4800.0 * planetScale);
                    float4 shape = OctaCloudShapeTex.SampleLevel(WeatherWrapSampler, shapeUvw, 0.85);
                    float shape2 = OctaCloudShapeTex.SampleLevel(WeatherWrapSampler, pDrift / (2200.0 * planetScale), 1.0).g;
                    float shapeMix = saturate(shape.r * 0.68 + shape2 * 0.32);
                    float covThresh = saturate(1.0 - fairCov * 1.05);
                    cloudMask = smoothstep(covThresh * 0.75, min(covThresh * 0.75 + 0.35, 1.0), shapeMix);
                }
                else
                {
                    cloudMask = smoothstep(0.15, 0.75, fairCov);
                }
                float horizonFade = smoothstep(0.01, 0.14, rayElev);
                float overcastSolid = smoothstep(0.75, 0.85, fairCov);
                cloudMask = lerp(cloudMask, 1.0, overcastSolid);
                float cloudAlpha = saturate(cloudMask * saturate(fairCov * 1.35) * horizonFade * orbitFade);

                float3 cloudTint = max(OctaCloudTint.rgb, float3(0.35, 0.38, 0.42));
                float hg = 0.45 + 0.55 * pow(saturate(cosSun * 0.5 + 0.5), 2.0);
                float3 directCol = sunIrr * sunTint * (dayWeight * (0.28 + 0.24 * hg));
                float3 ambCol = lerp(float3(0.012, 0.018, 0.036) * (0.88 + 0.12 * cloudMask), float3(0.18, 0.26, 0.40) * (0.5 + 0.5 * saturate(sunLuma)), dayWeight);
                float3 cloudRgb = (directCol + ambCol) * cloudTint;
                sky = lerp(sky, cloudRgb, cloudAlpha);
            }
        }
    }

    if (!all(isfinite(sky)))
        sky = float3(0.0, 0.0, 0.0);
    return clamp(sky, 0.0, 32.0);
}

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
    float3 rayDir = OctaDecode(inp.uv);
    float3 rgb = EvaluateOctaSky(rayDir);
    return float4(rgb, 1.0);
}

float4 __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
