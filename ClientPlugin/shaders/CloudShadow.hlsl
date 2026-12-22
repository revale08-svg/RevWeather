// RevaleWeather Wave 4B: planet-locked cloud transmittance, one draw per t102 array slice.
// Near/far cover +/-2.4/24 km; fog and other consumers project onto the same cloud-base sphere.
// Output: R16_Float transmittance in [0.0, 1.0] (1.0 = full sunlight, 0.0 = opaque heavy overcast shadow).

#include "CloudCommon.hlsli"

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

float ps_main(WeatherFullscreenVsOut inp) : SV_Target0
{
    if (CloudPlanetCtr.w < 0.5 || CloudShellParams.w <= 1e-4 || CloudTintParams.w < 0.5)
        return 1.0;

    float3 up = CloudSafeNorm(CloudBasisUp.xyz, float3(0.0, 1.0, 0.0));
    float3 e1 = CloudSafeNorm(CloudBasisE1.xyz, float3(1.0, 0.0, 0.0));
    float3 e2 = CloudSafeNorm(CloudBasisE2.xyz, float3(0.0, 0.0, 1.0));
    float3 sunDir = CloudSafeNorm(ws_sunFlash.xyz, up);

    float sunDotUp = dot(sunDir, up);
    // Smooth horizon fade across [-0.08..0.04] (~-4.6..+2.3 deg): low overcast sun at 2.3-13 deg still
    // casts full cloud shadow, while transitioning smoothly across sunrise/sunset into night with zero snap.
    float horizonFade = smoothstep(-0.08, 0.04, sunDotUp);
    if (horizonFade <= 1e-4)
        return 1.0;

    float halfSpan = CloudBasisE1.w > 1.0 ? CloudBasisE1.w : 2400.0;
    float2 origin = CloudBasisE1.w > 1.0 ? CloudJitterParams.xy :
        float2(dot(-CloudPlanetCtr.xyz, e1), dot(-CloudPlanetCtr.xyz, e2));
    float2 worldUV = origin + (inp.uv * 2.0 - 1.0) * halfSpan;

    float rBase = max(CloudShellParams.x, 100.0);
    float rTop = max(CloudShellParams.y, rBase + 200.0);
    float shellThick = max(rTop - rBase, 200.0);

    float3 relHoriz = e1 * worldUV.x + e2 * worldUV.y;
    float wSq = max(rBase * rBase - dot(relHoriz, relHoriz), 1.0);
    float3 pBaseRelCtr = relHoriz + up * sqrt(wSq);
    float3 basePos = pBaseRelCtr + CloudPlanetCtr.xyz;
    float invSunCos = 1.0 / max(dot(sunDir, pBaseRelCtr / rBase), 0.14);
    float sinD, cosD;
    sincos(CloudCameraDelta.w, sinD, cosD);

    // 4-height taps (matched extinction coefficient to VolumetricClouds.hlsl kExtinction = 0.0145)
    static const float kFracs[4] = { 0.16, 0.38, 0.62, 0.84 };
    float tapSegLen = (shellThick / 4.0) * min(invSunCos, 4.5);
    float tau = 0.0;

    [unroll]
    for (int i = 0; i < 4; i++)
    {
        float3 stepSun = sunDir * (shellThick * kFracs[i] * invSunCos);
        float dens = SampleCloudShadowDensity(basePos + stepSun, pBaseRelCtr + stepSun, sinD, cosD);
        tau += dens * 0.0145 * tapSegLen;
    }

    // Smooth optical-depth extinction knee: solid opaque overcast (rawTrans <= 0.02) drives direct sun
    // transmittance to exact 0.0; clear/partly-cloudy gaps (rawTrans >= 0.14) stay 100% physical Beer-Lambert.
    float rawTrans = saturate(exp(-tau));
    float shadowTrans = rawTrans * smoothstep(0.02, 0.14, rawTrans);
    return lerp(1.0, shadowTrans, horizonFade);
}

float __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
