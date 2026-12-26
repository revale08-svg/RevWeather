// RevaleWeather Layer 2 (Wave 1 / E2) — 1 Hz GPU-Baked Spherical 2D Weather / Genus / Cirrus / Orographic Map
// Renders a 64 x 384 RGBA8 atlas (6 stacked 64x64 D3D11 cube faces +X,-X,+Y,-Y,+Z,-Z), copied into the
// TextureCube bound on t81 during AfterAtmosphere. Texel directions live in the cloud-drift frame (pWorld),
// exactly matching SampleCloudDensityCore's unitDir lookup; terrain is read planet-locked (drift undone).
//   R = conservative max fair coverage over the deck (2 heights x 5 dilated taps, +0.04 margin; 0 = provably empty)
//   G = genus axis (0 Sc/Ac, 0.33 Cu humilis, 0.66 Cu congestus, 1 Cb) incl. orographic cap bias
//   B = high cirrus weight (jet-stream belts), consumed by the analytical single-layer cirrus
//   A = 0.50196 + orographic coverage delta (windward cap lift +0.35, leeward Foehn clearing -0.30)

#include "CloudCommon.hlsli"

static const uint CLOUD_WEATHER_MAP_FACE = 64u;

WeatherFullscreenVsOut vs_main(uint vid : SV_VertexID)
{
    return WeatherFullscreenVS(vid);
}

WeatherFullscreenVsOut __vertex_shader(uint vid : SV_VertexID)
{
    return vs_main(vid);
}

// D3D11 TextureCube face direction for texture coordinate (u, v) in [0, 1] (matches OrographicTerrainMath.D3DCubeDirection).
float3 CloudD3DCubeDirection(int face, float u, float v)
{
    float s = 2.0 * u - 1.0;
    float t = 2.0 * v - 1.0;
    if (face == 0) return float3(1.0, -t, -s);
    if (face == 1) return float3(-1.0, -t, s);
    if (face == 2) return float3(s, 1.0, t);
    if (face == 3) return float3(s, -1.0, -t);
    if (face == 4) return float3(s, -t, 1.0);
    return float3(-s, -t, -1.0);
}

float CloudBakeFairCoverage(float3 dirW, float r, float baseCov, float regimeTerm, float oroDelta, float3 curl, float planetScale)
{
    float3 pMacro = dirW * r + curl;
    float syn1 = CloudShapeTex.SampleLevel(WeatherWrapSampler, pMacro / (26000.0 * planetScale), 0.0).r;
    float syn2 = CloudShapeTex.SampleLevel(WeatherWrapSampler, (pMacro * 1.15 + float3(3700.0, 1100.0, 5300.0)) / (9800.0 * planetScale), 0.0).r;
    float macroField = smoothstep(0.20, 0.80, syn1 * 0.62 + syn2 * 0.38);
    float streetStr;
    if (CloudWindStreets(streetStr))
        macroField = max(macroField * 0.9, CloudStreetField(dirW, max(CloudShellParams.x, 100.0), syn1, macroField, streetStr));
    return saturate(baseCov + (macroField - CLOUD_COV_PIVOT) * CLOUD_COV_GAIN + regimeTerm + oroDelta);
}

float4 ps_main(WeatherFullscreenVsOut inp) : SV_Target0
{
    uint2 px = (uint2)inp.pos.xy;
    int face = (int)min(px.y / CLOUD_WEATHER_MAP_FACE, 5u);
    float invFace = 1.0 / (float)CLOUD_WEATHER_MAP_FACE;
    float u = ((float)px.x + 0.5) * invFace;
    float v = ((float)(px.y % CLOUD_WEATHER_MAP_FACE) + 0.5) * invFace;
    float3 dirW = normalize(CloudD3DCubeDirection(face, u, v));

    float rBase = max(CloudShellParams.x, 100.0);
    float rTop = max(CloudShellParams.y, rBase + 200.0);
    float baseCov = saturate(CloudLookParams.x + CloudLookParams.y);
    float planetScale = clamp(rBase / 63450.0, 0.25, 2.0);
    float driftAngle = CloudCameraDelta.w;
    float sinD, cosD;
    sincos(driftAngle, sinD, cosD);
    float3 windW = CloudSafeNorm(float3(-dirW.z, 0.0, dirW.x), float3(1.0, 0.0, 0.0));

    float regimeCovBias, cloudType, cirrusBelt, altoBelt;
    float3 curl;
    SamplePlanetaryCloudRegime(dirW, windW, planetScale, regimeCovBias, cloudType, cirrusBelt, altoBelt, curl);

    int formKind = clamp((int)(CloudFormationParams.x + 0.5), 0, 7);
    float formStr = saturate(CloudFormationParams.y);
    bool useLenticular = (formKind == 1 && formStr > 0.01);
    curl *= useLenticular ? (1.0 - formStr) : 1.0;

    // Orographic windward cap lift / leeward Foehn clearing from the planet-locked terrain cube (0 extra march fetches)
    float oroDelta = 0.0;
    float lift = 0.0;
    float innerOff, heightRange;
    if (CloudDecodeOrographic(innerOff, heightRange))
    {
        float3 dirP = CloudUnrotateDrift(dirW, sinD, cosD);
        // The weather map lives in the drifting pattern frame, where a fixed world point moves along +windW; the
        // cloud pattern therefore travels along -windW in the planet (terrain) frame. Orographic lift builds on the
        // slope the clouds actually travel UP, so the probe direction is the physical travel direction.
        float3 windP = -CloudUnrotateDrift(windW, sinD, cosD);
        float hRel = CloudTerrainRelBase(dirP, innerOff, heightRange);
        const float eps = 0.0123; // ~1 terrain texel (pi/2 / 128 rad)
        float hFwd = CloudTerrainRelBase(normalize(dirP + windP * eps), innerOff, heightRange);
        float hBack = CloudTerrainRelBase(normalize(dirP - windP * eps), innerOff, heightRange);
        float slope = (hFwd - hBack) / (2.0 * eps * rBase); // s = grad(hT) . wind (m/m)
        lift = saturate((hRel + 600.0) / 900.0) * saturate(slope / 0.08);
        float rainShadow = saturate(-slope / 0.08) * saturate((hRel - innerOff) / 1500.0);
        oroDelta = 0.35 * lift - 0.30 * rainShadow;
    }

    float regimeWeight = lerp(0.40, 1.0, 1.0 - smoothstep(0.65, 0.95, baseCov))
                       * (useLenticular ? (1.0 - formStr * 0.90) : 1.0)
                       * (1.0 - 0.75 * CloudRegimeClearWeight());
    float regimeTerm = regimeCovBias * regimeWeight;

    float maxCov = 0.0;
    if (baseCov > 0.005)
    {
        float dil = 0.75 * invFace;
        [unroll]
        for (int hi = 0; hi < 2; hi++)
        {
            float r = rBase + (rTop - rBase) * (hi == 0 ? 0.25 : 0.75);
            [unroll]
            for (int k = 0; k < 5; k++)
            {
                float2 o = (k == 0) ? float2(0.0, 0.0)
                         : ((k == 1) ? float2(dil, 0.0)
                         : ((k == 2) ? float2(-dil, 0.0)
                         : ((k == 3) ? float2(0.0, dil) : float2(0.0, -dil))));
                float3 d = normalize(CloudD3DCubeDirection(face, u + o.x, v + o.y));
                maxCov = max(maxCov, CloudBakeFairCoverage(d, r, baseCov, regimeTerm, oroDelta, curl, planetScale));
            }
        }
        if (baseCov > 0.05 && altoBelt > 0.20 && !useLenticular)
            maxCov = max(maxCov, 0.5);
    }

    float coverageBound = (maxCov > 0.005) ? saturate(maxCov + 0.04) : 0.0;
    float genus = CloudTypeToGenus(cloudType);
    genus = lerp(genus, min(genus, 0.33), lift);
    float cirrus = (baseCov > 0.05 && !useLenticular && cirrusBelt > 0.32) ? (cirrusBelt * saturate(baseCov * 1.5)) : 0.0;
    return float4(coverageBound, genus, cirrus, saturate(CLOUD_MAP_NEUTRAL_A + oroDelta));
}

float4 __pixel_shader(WeatherFullscreenVsOut inp) : SV_Target0
{
    return ps_main(inp);
}
