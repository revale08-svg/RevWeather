// RevaleWeather Layer 2 — Volumetric Cloud Deck Shared HLSL Header
// Declares CloudPassCB (b10), cloud textures (t74..t76, t79..t81, t85), spherical shell
// ray-intersection helpers, storm-cell cumulonimbus/virga modulation, and
// 3D Perlin-Worley + Worley-FBM cloud density sampling.

#ifndef REVALE_CLOUD_COMMON_HLSLI
#define REVALE_CLOUD_COMMON_HLSLI

#include "WeatherCommon.hlsli"

// Exact 16-byte aligned CB matching C# CloudPassCbData (10 float4s = 160 B + float4x4 = 64 B = 224 bytes)
cbuffer CloudPassCB : register(b10)
{
    float4 CloudShellParams;    // x=baseRadius, y=topRadius, z=anvilTopRadius, w=orbitFade
    float4 CloudLookParams;     // x=baseCoverage, y=coverageBias, z=densityScale, w=qualityPreset (0=Low,1=Bal,2=High)
    float4 CloudTintParams;     // rgb=planetCloudTint, w=cloudShadowEnabled (0/1)
    float4 CloudJitterParams;   // xy=checker phase (shadow: snapped planet-tangent origin), z=historyBlend, w=debugMode
    float4 CloudTexSizeParams;  // x=fullW, y=fullH, z=halfW, w=halfH
    float4 CloudCameraDelta;    // xyz=curCamPos - prevCamPos, w=cloud drift angle theta (rad, wrapped mod 10*PI)
    float4 CloudPlanetCtr;      // xyz=cloudPlanetCenterCamRel, w=hasCloudPlanet
    float4 CloudBasisUp;        // xyz=cloudPlanetUp, w=camDistFromCloudCtr
    float4 CloudBasisE1;        // xyz=cloudPlanetE1, w=frame deltaTheta (shadow: cascade half-span)
    float4 CloudBasisE2;        // xyz=cloudPlanetE2, w=sunEnabled (0/1)
    float4x4 CloudPrevViewProj; // Transposed VRageMath Matrix matching mul(float4(pos,1), matrix)
};

// Exact 16-byte aligned CB matching C# CloudEnvCbData
// (2 + 8 + 8 + 8 = 26 float4s = 416 bytes)
cbuffer CloudEnvCB : register(b11)
{
    float4 CloudFormationParams;  // x=kind, y=strength, z=1 + synoptic blend (0=legacy), w=front count
    float4 CloudFormationExtra;   // x=frame phase, y=wind shear, z=virga boost, w=packed orographic parameters (0=none)
    float4 CloudFrontPosRad[8];   // xyz=center cam-rel, w=radius
    float4 CloudFrontTintInt[8];  // rgb=tint, w=intensity
    float4 CloudFrontMeta[8];     // x=formationKind, y=anvilScale, z=shelfStrength, w=virgaStrength
};

Texture3D<float4> CloudShapeTex      : register(t74);
Texture3D<float4> CloudDetailTex     : register(t75);
Texture2D<float4> CloudHistoryTex    : register(t76);
Texture2D<float> CloudBlueNoiseTex   : register(t85);
Texture2D<float2> CloudAuxHistoryTex : register(t79);

static const float CLOUD_VIRGA_DROP_METERS = 450.0;

// LenticularWind lookup: the longitude-wrapped sphere UV and the pole UV are sampled SEPARATELY and the SAMPLED
// values blended by poleBlend. Blending the UVs themselves would break the exact integer wrap across +-pi.
float4 CloudSampleLenticular3D(Texture3D<float4> tex, float3 uvSph, float3 uvPole, float poleBlend, float3 scale, float3 bias, float mip)
{
    float4 a = (poleBlend < 0.999) ? tex.SampleLevel(WeatherWrapSampler, uvSph * scale + bias, mip) : float4(0.0, 0.0, 0.0, 0.0);
    float4 b = (poleBlend > 0.001) ? tex.SampleLevel(WeatherWrapSampler, uvPole * scale + bias, mip) : float4(0.0, 0.0, 0.0, 0.0);
    return lerp(a, b, poleBlend);
}

// 64x64 toroidal void-and-cluster blue-noise texture supplied by stage-scoped t85 (R8_UNorm -> [0, 1]).
// Cell-centered into (0, 1); stationary cloud passes keep phase=0 for zero hover/sunset twitch.
float CloudOrderedDither(int2 p, float phase)
{
    float b = CloudBlueNoiseTex.Load(int3(p & 63, 0));
    return frac(b * (255.0 / 256.0) + (0.5 / 256.0) + frac(phase));
}

float CloudInterleavedGradientNoise(float2 xy)
{
    return CloudOrderedDither((int2)max(xy, float2(0.0, 0.0)), 0.0);
}

// Physical Kasten-Young atmospheric air-mass sunset extinction normalized at zenith (airMass=1 -> (1,1,1)).
// Shared by VolumetricClouds.hlsl and VolumetricCloudsComposite.hlsl for 100% consistent sunset physics.
float3 ComputeAtmosphericSunTint(float sunElev, out float sunsetWeight)
{
    float elevDeg = max(sunElev * 57.29578, -1.5);
    float airMass = 1.0 / max(
        sin(radians(max(elevDeg, 0.2))) + 0.50572 * pow(max(elevDeg + 6.07995, 0.5), -1.6364),
        0.025);
    airMass = clamp(airMass, 1.0, 26.0);
    sunsetWeight = saturate((airMass - 1.6) / 6.5);
    // Cap transmittance air-mass at 13.5 with multi-scatter/ozone lift so twilight & orbital terminator
    // clouds glow warm golden-apricot / coral-peach instead of collapsing to dark blood-rust brown.
    float tintAirMass = min(airMass, 13.5);
    return exp(-max(tintAirMass - 1.0, 0.0) * float3(0.040, 0.100, 0.215));
}

float3 CloudSafeNorm(float3 v, float3 fallback)
{
    float lenSq = dot(v, v);
    return lenSq > 1e-6 ? v * rsqrt(lenSq) : fallback;
}

// Fast branchless 2x2 nearest reverse-Z depth (larger hwDepth = closer foreground; 0 extra divisions).
float HalfResNearestHwDepth(int2 hxy, int2 fullSize)
{
    int2 maxXy = fullSize - 1;
    int2 baseXy = hxy * 2;
    float d00 = DepthSrc.Load(int3(min(baseXy, maxXy), 0));
    float d10 = DepthSrc.Load(int3(min(baseXy + int2(1, 0), maxXy), 0));
    float d01 = DepthSrc.Load(int3(min(baseXy + int2(0, 1), maxXy), 0));
    float d11 = DepthSrc.Load(int3(min(baseXy + int2(1, 1), maxXy), 0));
    return max(max(d00, d10), max(d01, d11));
}

// Reverse-Z 2x2 full-res block stats for a half-res texel (SE 1.211: larger hwDepth = closer foreground).
// Any opaque depth strictly beyond farSkyCutoff (e.g. a distant planet beyond our planet's outer cloud shell)
// is classified with sky so distant planets never trigger false depth-edge cliffs in cloud marching.
void HalfResBlockDepthInfoEx(int2 hxy, int2 fullSize, float rayScale, float farSkyCutoff,
    out float nearestHwDepth, out bool anySky, out bool hasDepthEdge, out bool hasNearFgBlock)
{
    int2 baseXy = hxy * 2;
    nearestHwDepth = 0.0;
    anySky = false;
    bool anyOpaque = false;
    bool hasNearFg = false;
    float minLin = 1e10;
    float maxLin = 0.0;

    [unroll]
    for (int oy = 0; oy <= 1; oy++)
    {
        [unroll]
        for (int ox = 0; ox <= 1; ox++)
        {
            int2 fxy = min(baseXy + int2(ox, oy), fullSize - 1);
            float hw = DepthSrc.Load(int3(fxy, 0));
            if (hw <= 1e-8)
            {
                anySky = true;
            }
            else
            {
                float lin = WeatherLinearizeDepth(clamp(hw, 1e-8, 1.0)) * rayScale;
                if (lin > farSkyCutoff)
                {
                    anySky = true;
                }
                else
                {
                    if (lin < 1500.0)
                        hasNearFg = true;
                    nearestHwDepth = max(nearestHwDepth, hw);
                    anyOpaque = true;
                    minLin = min(minLin, lin);
                    maxLin = max(maxLin, lin);
                }
            }
        }
    }

    hasDepthEdge = false;
    hasNearFgBlock = hasNearFg;
    if (anySky && anyOpaque)
        hasDepthEdge = true;
    else if (anyOpaque && (maxLin - minLin) > max(minLin * 0.15, 8.0))
        hasDepthEdge = true;
}

void HalfResBlockDepthInfo(int2 hxy, int2 fullSize, float rayScale,
    out float nearestHwDepth, out bool anySky, out bool hasDepthEdge)
{
    bool unusedNearFg;
    HalfResBlockDepthInfoEx(hxy, fullSize, rayScale, 1e9, nearestHwDepth, anySky, hasDepthEdge, unusedNearFg);
}

float CloudRemap(float val, float origLo, float origHi, float newLo, float newHi)
{
    float span = max(origHi - origLo, 1e-5);
    return newLo + ((val - origLo) / span) * (newHi - newLo);
}

float CloudRemapClamped(float val, float origLo, float origHi, float newLo, float newHi)
{
    float span = max(origHi - origLo, 1e-5);
    float t = saturate((val - origLo) / span);
    return lerp(newLo, newHi, t);
}

float CloudHenyeyGreenstein(float cosTheta, float g)
{
    float g2 = g * g;
    float denom = max(1.0 + g2 - 2.0 * g * cosTheta, 1e-3);
    return (1.0 - g2) / (12.5663706 * denom * sqrt(denom));
}

bool CloudDecodeOrographic(out float innerOff, out float heightRange);

// Orographic encoding belongs to the bound cloud planet even when the atmosphere's HasPlanet flag drops.
// The decoder returns a negative offset from cloud base.
float CloudResolveSolidRadius(float rBase, float rTop)
{
    float innerOff, heightRange;
    if (CloudDecodeOrographic(innerOff, heightRange))
        return rBase + innerOff;
    float3 pCtrDiff = ws_planetCtr.xyz - CloudPlanetCtr.xyz;
    bool sameCloudPlanet = (ws_planetCtr.w > 0.5) && (dot(pCtrDiff, pCtrDiff) < 1.0e6);
    return (sameCloudPlanet && ws_roofE1.w > 100.0 && ws_roofE1.w < rBase)
        ? ws_roofE1.w
        : max(rBase - (rTop - rBase) * 1.20, rBase * 0.90);
}

// Linear post-integration fade reaches exact zero before the solid disc limb.
float CloudOrbitalDiscLimbFade(float rMin, float rSolid)
{
    return 1.0 - smoothstep(0.92, 0.996, rMin / max(rSolid, 100.0));
}

// Planet-radius-scaled orbital transition ramps for view and post-integration limb opacity.
float CloudComputeOrbitView(float camDistFromCtr, float rBase, float rAnvil)
{
    float orbScale = clamp(rBase / 63450.0, 0.25, 2.0);
    return smoothstep(rAnvil + 8000.0 * orbScale, rAnvil + 34000.0 * orbScale, camDistFromCtr);
}

float CloudComputeOrbitLimbWeight(float camDistFromCtr, float rBase, float rAnvil)
{
    float orbScale = clamp(rBase / 63450.0, 0.25, 2.0);
    // Begin outside the 12 km atmospheric horizon; finish before the 25 km orbit.
    return smoothstep(rAnvil + 5000.0 * orbScale, rAnvil + 16500.0 * orbScale, camDistFromCtr);
}

// Analytical ray-sphere intersection: oc = rayOrigin - sphereCenter, rd = unit rayDir
bool IntersectSphereInterval(float3 oc, float3 rd, float r, out float t0, out float t1)
{
    t0 = 0.0;
    t1 = 0.0;
    if (r <= 1.0)
        return false;

    float b = dot(oc, rd);
    float c = dot(oc, oc) - r * r;
    float disc = b * b - c;
    if (disc <= 0.0)
        return false;

    float sd = sqrt(disc);
    t0 = -b - sd;
    t1 = -b + sd;
    return (t1 > 0.0);
}

// Computes up to 2 valid [tStart, tEnd] intervals through the spherical cloud shell [rInner, rOuter]
// clipped to [0, maxDist]. Seamlessly handles cameras below rInner (surface), inside [rInner, rOuter]
// (flying through clouds), and above rOuter (orbit looking down at planet).
int ComputeCloudShellIntervals(
    float3 planetCtrCamRel,
    float3 rd,
    float rInner,
    float rOuter,
    float maxDist,
    out float2 iv0,
    out float2 iv1)
{
    iv0 = float2(0.0, 0.0);
    iv1 = float2(0.0, 0.0);

    if (rOuter <= rInner + 10.0 || maxDist <= 1.0)
        return 0;

    float3 oc = -planetCtrCamRel;
    float camR = sqrt(max(dot(oc, oc), 1.0));

    float out0, out1;
    if (!IntersectSphereInterval(oc, rd, rOuter, out0, out1))
        return 0;

    float oStart = max(0.0, out0);
    float oEnd = min(maxDist, out1);
    if (oEnd <= oStart + 1.0)
        return 0;

    float in0, in1;
    bool hitIn = IntersectSphereInterval(oc, rd, rInner, in0, in1);

    // Use the cloud planet's real solid-surface radius (-250 m margin) as rCore instead of rInner - 1200 m
    // (which floated ~1.5 km ABOVE the planet horizon and sliced a razor-sharp horizontal cut through sky clouds!).
    float rBaseRef = max(CloudShellParams.x, rInner);
    float rTopRef = max(CloudShellParams.y, rBaseRef + 200.0);
    float rSolid = CloudResolveSolidRadius(rBaseRef, rTopRef);
    float rCore = max(rSolid - 250.0, 100.0);
    float core0, core1;
    bool hitCore = IntersectSphereInterval(oc, rd, rCore, core0, core1) && (core0 > 0.0);

    int count = 0;

    if (camR < rInner)
    {
        // Guard against underground / backface-culled voxel cameras shooting through the solid planet core
        // to the opposite hemisphere's cloud shell: ws_roofE1.w is MinimumRadius, so camR < rSolid is strictly
        // underground (block all downward rays down to exact 0 deg, zero grazing slit); above ground, block
        // rays diving below rCore = rSolid - 250 m.
        float bRay = dot(oc, rd);
        float ocSq = dot(oc, oc);
        float rMinRay = sqrt((bRay < 0.0) ? max(ocSq - bRay * bRay, 0.0) : ocSq);
        if (bRay < 0.0 && (camR < rSolid || rMinRay < rCore))
            return 0;

        // Surface / below cloud base: ray exits inner sphere at in1 and outer sphere at out1
        float s0 = hitIn ? max(oStart, max(0.0, in1)) : oStart;
        if (oEnd > s0 + 1.0)
        {
            iv0 = float2(s0, oEnd);
            count = 1;
        }
    }
    else if (camR <= rOuter)
    {
        // Flying inside the cloud deck [rInner, rOuter]
        if (hitIn && in0 > 0.0)
        {
            float e0 = min(oEnd, in0);
            if (e0 > oStart + 1.0)
            {
                iv0 = float2(oStart, e0);
                count = 1;
            }
            if (!hitCore && in1 > 0.0)
            {
                float s1 = max(oStart, in1);
                if (oEnd > s1 + 1.0)
                {
                    if (count == 0) iv0 = float2(s1, oEnd);
                    else iv1 = float2(s1, oEnd);
                    count++;
                }
            }
        }
        else
        {
            iv0 = float2(oStart, oEnd);
            count = 1;
        }
    }
    else
    {
        // Orbital camera above rOuter looking down at planet or grazing limb
        if (hitIn && in0 > oStart)
        {
            float e0 = min(oEnd, in0);
            if (e0 > oStart + 1.0)
            {
                iv0 = float2(oStart, e0);
                count = 1;
            }
            if (!hitCore && in1 > oStart)
            {
                float s1 = max(oStart, in1);
                if (oEnd > s1 + 1.0)
                {
                    if (count == 0) iv0 = float2(s1, oEnd);
                    else iv1 = float2(s1, oEnd);
                    count++;
                }
            }
        }
        else
        {
            iv0 = float2(oStart, oEnd);
            count = 1;
        }
    }

    return count;
}

// Evaluates nearest 8 StormSpheres in b9, distant 45 km approaching weather fronts in b11,
// active weather formation morphing, and manual storm overrides.
void SampleCloudStormModEx(
    float3 posCamRel,
    out float stormCovBoost,
    out float anvilBoost,
    out float stormDarken,
    out float shelfDrop,
    out float preFrontCirrus,
    out float virgaBoost,
    out float3 frontTint,
    out float frontTintWeight)
{
    stormCovBoost = 0.0;
    anvilBoost = 0.0;
    stormDarken = 0.0;
    shelfDrop = 0.0;
    preFrontCirrus = 0.0;
    virgaBoost = 0.0;
    frontTint = float3(1.0, 1.0, 1.0);
    frontTintWeight = 0.0;

    float3 relCtr = posCamRel - CloudPlanetCtr.xyz;
    float r = sqrt(max(dot(relCtr, relCtr), 1.0));
    float3 localUp = relCtr / r;

    // 1. Local StormSpheres (b9, <= 12 km) — skipped when b11 CloudFronts (45 km superset) are present
    int frontCount = clamp((int)(CloudFormationParams.w + 0.5), 0, 8);
    int sphereCount = (frontCount > 0) ? 0 : clamp((int)FogParams1.y, 0, 8);
    [loop]
    for (int i = 0; i < sphereCount; i++)
    {
        float4 pr = StormSpheresPosRad[i];
        float4 td = StormSpheresTintDens[i];
        float spRad = pr.w;
        float spDens = td.w;
        if (spRad <= 1.0 || spDens <= 1e-6)
            continue;

        // Guard against antipodal storm projections on the far side of the planet
        float3 spUp = CloudSafeNorm(pr.xyz - CloudPlanetCtr.xyz, localUp);
        if (dot(localUp, spUp) < 0.45)
            continue;

        // Project delta perpendicular to localUp so storm columns extend upward into cloud base & anvil
        float3 delta = posCamRel - pr.xyz;
        float3 horizDelta = delta - localUp * dot(delta, localUp);
        float horizDist = sqrt(max(dot(horizDelta, horizDelta), 0.0));

        float innerR = spRad * 0.85;
        float outerR = max(spRad * 1.65, innerR + 100.0);
        float falloff = 1.0 - smoothstep(innerR, outerR, horizDist);
        if (falloff <= 1e-4)
            continue;

        float strength = saturate(smoothstep(0.0005, 0.012, spDens) * 0.75 + 0.25);
        float w = falloff * strength;

        stormCovBoost = max(stormCovBoost, w);
        anvilBoost = max(anvilBoost, smoothstep(0.20, 0.88, w));
        stormDarken = max(stormDarken, w * 0.78);
        virgaBoost = max(virgaBoost, w * 0.85);
    }

    // 2. Distant Approaching Weather Fronts (b11, up to 45 km):
    //    0..0.90*R towering core + hanging virga, 0.85..1.38*R lowered arcus/shelf lip (-180 m),
    //    1.25..2.35*R high-altitude pre-frontal cirrus anvil blowoff, plus storm albedo tint.
    [loop]
    for (int fi = 0; fi < frontCount; fi++)
    {
        float4 fpr = CloudFrontPosRad[fi];
        float4 fti = CloudFrontTintInt[fi];
        float4 fmeta = CloudFrontMeta[fi];
        float spRad = fpr.w;
        float fInt = saturate(fti.w);
        if (spRad <= 1.0 || fInt <= 0.01)
            continue;

        float3 spUp = CloudSafeNorm(fpr.xyz - CloudPlanetCtr.xyz, localUp);
        float cosAng = dot(localUp, spUp);
        if (cosAng < 0.20)
            continue;

        // Curved-sphere surface arc distance stays accurate from 0 km through deep orbit!
        float arcDist = r * acos(clamp(cosAng, -1.0, 1.0));
        float rFrac = arcDist / max(spRad, 100.0);
        if (rFrac >= 2.75)
            continue;

        // Deterministic world-locked cyclonic comma-spiral boundary warp (zero +-pi seam, zero extra texture fetches):
        // preserves dense storm cores overhead on the surface while breaking orbital edges into organic
        // swirling weather bands instead of a hard circular grey disc.
        float3 refAxis = (abs(spUp.y) < 0.90) ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
        float3 t1 = CloudSafeNorm(cross(refAxis, spUp), float3(1.0, 0.0, 0.0));
        float3 t2 = cross(spUp, t1);
        float3 tangentOff = localUp - spUp * cosAng;
        float tx = dot(tangentOff, t1);
        float ty = dot(tangentOff, t2);
        float ang = (tx * tx + ty * ty > 1e-10) ? atan2(ty, tx) : 0.0;
        float hemi = smoothstep(-0.12, 0.12, spUp.y) * 2.0 - 1.0; // smooth Coriolis fade (0 at equator): no hemisphere seam

        float swirlPhase = ang - hemi * rFrac * 1.55;
        float lobe2 = sin(swirlPhase * 2.0 + spUp.x * 5.3 + spUp.z * 3.7);
        float lobe3 = cos(ang * 3.0 - swirlPhase + spUp.y * 6.1);
        float lobe5 = sin(ang * 5.0 + spUp.z * 7.9 - spUp.x * 4.3);
        float edgeMorph = smoothstep(0.20, 0.68, rFrac);
        float organicWarp = (lobe2 * 0.28 + lobe3 * 0.16 + lobe5 * 0.09) * edgeMorph;
        float rWarped = rFrac / max(1.0 + organicWarp, 0.48);
        float spiralBand = smoothstep(0.15, 0.85, 0.5 + 0.5 * sin(swirlPhase * 2.0 + rFrac * 3.4));
        float bandMod = lerp(1.0, 0.48 + 0.52 * spiralBand, smoothstep(0.42, 0.98, rWarped));

        float fAnvil = saturate(fmeta.y);
        float fShelf = saturate(fmeta.z);
        float fVirga = saturate(fmeta.w);

        // Towering storm core with organically feathered spiral arms and clear inter-band breaks
        float coreW = (1.0 - smoothstep(0.44, 1.08, rWarped)) * bandMod * fInt;
        if (coreW > 1e-4)
        {
            stormCovBoost = max(stormCovBoost, coreW * 0.96);
            anvilBoost = max(anvilBoost, coreW * max(fAnvil, 0.35));
            stormDarken = max(stormDarken, coreW * 0.82);
            virgaBoost = max(virgaBoost, coreW * fVirga);
        }

        // Brooding lowered arcus / shelf cloud lip along the spiral leading edge (0.74*R .. 1.32*R)
        float shelfBell = smoothstep(0.72, 0.98, rWarped) * (1.0 - smoothstep(1.12, 1.34, rWarped));
        float shelfW = shelfBell * bandMod * fInt * fShelf;
        if (shelfW > 1e-4)
        {
            shelfDrop = max(shelfDrop, shelfW * 180.0);
            stormCovBoost = max(stormCovBoost, shelfW * 0.68);
            stormDarken = max(stormDarken, shelfW * 0.66);
        }

        // High-altitude pre-frontal cirrus anvil blowoff feathered along spiral arms (1.00*R .. 2.32*R)
        float blowoffBell = smoothstep(0.98, 1.30, rWarped) * (1.0 - smoothstep(1.85, 2.34, rWarped));
        float blowoffW = blowoffBell * lerp(0.50, 1.0, spiralBand) * fInt * max(fAnvil, 0.25);
        preFrontCirrus = max(preFrontCirrus, blowoffW);

        // Storm front albedo tint (ochre dust, charcoal ash, icy snow, slate storm, alien green)
        float tintW = max(coreW, shelfW * 0.85);
        if (tintW > frontTintWeight)
        {
            frontTintWeight = tintW;
            frontTint = max(fti.rgb, float3(0.15, 0.15, 0.15));
        }
    }

    // 3. Legacy formation fallback when no spatial storm representation is packed.
    int formKind = clamp((int)(CloudFormationParams.x + 0.5), 0, 7);
    float formStr = saturate(CloudFormationParams.y);
    float formVirga = saturate(CloudFormationExtra.z);
    if (frontCount == 0 && sphereCount == 0 && formStr > 0.01)
    {
        if (formKind == 2) // StratusFog
        {
            stormCovBoost = max(stormCovBoost, formStr * 0.68);
            shelfDrop = max(shelfDrop, formStr * 90.0);
            stormDarken = max(stormDarken, formStr * 0.18);
        }
        else if (formKind == 3) // NimbostratusRain
        {
            stormCovBoost = max(stormCovBoost, formStr * 0.86);
            anvilBoost = max(anvilBoost, formStr * 0.35);
            stormDarken = max(stormDarken, formStr * 0.56);
            virgaBoost = max(virgaBoost, formStr * max(formVirga, 0.82));
        }
        else if (formKind == 4) // CumulonimbusThunder
        {
            stormCovBoost = max(stormCovBoost, formStr * 0.96);
            anvilBoost = max(anvilBoost, formStr * 0.98);
            stormDarken = max(stormDarken, formStr * 0.74);
            virgaBoost = max(virgaBoost, formStr * max(formVirga, 0.95));
        }
        else if (formKind == 5) // SnowOvercast
        {
            stormCovBoost = max(stormCovBoost, formStr * 0.84);
            anvilBoost = max(anvilBoost, formStr * 0.25);
            stormDarken = max(stormDarken, formStr * 0.26);
            virgaBoost = max(virgaBoost, formStr * 0.60);
            if (formStr * 0.45 > frontTintWeight)
            {
                frontTintWeight = formStr * 0.45;
                frontTint = float3(0.84, 0.90, 0.98);
            }
        }
        else if (formKind == 6) // DustPyrocumulus
        {
            stormCovBoost = max(stormCovBoost, formStr * 0.86);
            anvilBoost = max(anvilBoost, formStr * 0.70);
            stormDarken = max(stormDarken, formStr * 0.62);
            virgaBoost = max(virgaBoost, formStr * 0.72);
            if (formStr * 0.55 > frontTintWeight)
            {
                frontTintWeight = formStr * 0.55;
                frontTint = float3(0.76, 0.56, 0.40);
            }
        }
        else if (formKind == 7) // AlienStorm
        {
            stormCovBoost = max(stormCovBoost, formStr * 0.88);
            anvilBoost = max(anvilBoost, formStr * 0.82);
            stormDarken = max(stormDarken, formStr * 0.48);
            virgaBoost = max(virgaBoost, formStr * 0.58);
        }
    }
}

void SampleCloudStormMod(
    float3 posCamRel,
    out float stormCovBoost,
    out float anvilBoost,
    out float stormDarken)
{
    float shelfDrop, preFrontCirrus, virgaBoost, frontTintW;
    float3 frontTint;
    SampleCloudStormModEx(posCamRel, stormCovBoost, anvilBoost, stormDarken, shelfDrop, preFrontCirrus, virgaBoost, frontTint, frontTintW);
}

struct CloudStormModCache
{
    float stormCovBoost;
    float anvilBoost;
    float stormDarken;
    float shelfDrop;
    float preFrontCirrus;
    float virgaBoost;
    float3 frontTint;
    float frontTintWeight;
    float regimeCovBias;
    float effCloudType;
    float3 frontalCurlOffset;
    // Wave 1: weather-map genus, orographic state and map coverage reused by the 4 sun-light taps
    float genus;
    float terrainRel;   // hT - rBase on the planet-locked column (< -1e5 = no terrain)
    float oroDelta;     // signed orographic coverage delta (windward cap lift / leeward Foehn clearing)
    float mapCoverage;  // weather-map R (conservative max fair coverage) at the last primary sample
};

// Real planetary atmospheric circulation + baroclinic Rossby wave climatology (ZERO extra 3D texture fetches!):
// Models Earth-like 3-cell circulation scaled cleanly to any Space Engineers planet (9.5 km moon to 240 km super-Earth):
//   - Equatorial ITCZ convective belt (|lat| < 0.24): towering cumulus congestus clusters & tropical breaks
//   - Subtropical dry subsidence belt (|lat| ~ 0.34..0.54): crisp blue clearings + scattered shallow cumulus humilis
//   - Mid-latitude Ferrel storm track (|lat| ~ 0.56..0.84): Coriolis-curled Rossby frontal bands vs clear post-frontal sky
//   - Polar stable cap (|lat| > 0.84): cool lower-ceiling polar stratocumulus & icy upper cirrus
// 100% pure function of planet-rotated unitDir (zero +-pi seam, world-locked, bit-identical across camera motion).
void SamplePlanetaryCloudRegime(
    float3 unitDir,
    float3 globalWindDir,
    float planetScale,
    out float regimeCovBias,
    out float cloudType,
    out float cirrusBelt,
    out float altoBelt,
    out float3 frontalCurlOffset)
{
    float lat = unitDir.y;
    float absLat = abs(lat);
    float hemi = smoothstep(-0.12, 0.12, lat) * 2.0 - 1.0; // smooth Coriolis fade (0 at equator): no equatorial seamline

    // Seamless 3D spherical Rossby wave-3 and mesoscale wave-5 harmonics (zero +-pi seam, smooth planetary fronts!)
    float rossby3 = sin(unitDir.x * 3.1 + unitDir.z * 2.4 + lat * 4.2)
                  * cos(unitDir.z * 2.9 - unitDir.x * 2.1 - lat * 3.1);
    float mesoWave = sin(unitDir.x * 6.8 - unitDir.z * 5.2 + lat * 5.7)
                   * cos(unitDir.z * 6.1 + unitDir.x * 4.9 - lat * 4.3);

    // 4 real planetary climate zones (undulating organically with the baroclinic Rossby wave!)
    float itczLat = lat - rossby3 * 0.14;
    float itczW = exp(-itczLat * itczLat * 24.0);

    float dryDist = abs(absLat - (0.42 + rossby3 * 0.07));
    float dryBeltW = exp(-dryDist * dryDist * 42.0);

    float midDist = abs(absLat - 0.66);
    float midLatW = exp(-midDist * midDist * 38.0);

    float polarW = smoothstep(0.80, 0.94, absLat);

    // Sweeping mid-latitude frontal band vs crisp post-frontal clear corridor
    float frontalBand = smoothstep(-0.15, 0.55, rossby3 * 0.65 + mesoWave * 0.35);

    // Regional coverage swing (+-0.36) breaks uniform "oatmeal" into real sunny corridors, cumulus streets & frontal decks:
    //   - ITCZ: tropical convective clusters + breaks
    //   - Subtropics: dry sinking Hadley air -> crisp blue clearings + scattered humilis
    //   - Mid-latitudes: dramatic Rossby frontal bands vs clear post-frontal blue corridors
    //   - Poles: cold dry polar air -> light scattered polar clouds & clear high-latitude skies
    float polarDamp = 1.0 - polarW * 0.72;
    regimeCovBias =
          itczW * (0.16 + 0.14 * mesoWave)
        - dryBeltW * (0.24 - 0.10 * mesoWave)
        + midLatW * ((frontalBand - 0.42) * 0.48)
        - polarW * (0.12 - 0.08 * rossby3)
        + mesoWave * 0.14 * polarDamp;

    // Coexisting meteorological cloud genera [0=flat stratocumulus .. 0.55=fair cumulus .. 1.0=towering congestus]
    float rawType = 0.54
        + itczW * 0.38
        - dryBeltW * 0.16
        + midLatW * (0.22 * frontalBand - 0.18 * (1.0 - frontalBand))
        - polarW * 0.10
        + mesoWave * 0.22;
    cloudType = saturate(rawType);

    // Independent jet-stream ice cirrus & patchy mid-level altocumulus ("mackerel sky") corridors
    // Kept sparse/localized so clear blue sky returns exact 0.0 (preserving fast empty-space raymarch skip!)
    cirrusBelt = saturate(midLatW * 0.78 + dryBeltW * 0.32 + itczW * 0.25)
               * smoothstep(0.18, 0.72, rossby3 * 0.60 + mesoWave * 0.40);
    altoBelt = saturate(midLatW * 0.65 + dryBeltW * 0.35)
             * smoothstep(0.28, 0.74, mesoWave);

    // Coriolis comma-cyclone curl (opposite hemisphere twist in mid-latitude frontal troughs!)
    float3 meridianDir = CloudSafeNorm(cross(globalWindDir, unitDir), float3(0.0, 1.0, 0.0));
    float curlAmp = (midLatW * 3600.0 + itczW * 1200.0) * planetScale;
    frontalCurlOffset = (meridianDir * (rossby3 * hemi) + globalWindDir * (mesoWave * 0.60)) * curlAmp;
}

// ---------------------------------------------------------------------------------------------------
// Wave 1 (Phase 1.5 Track A): orographic terrain cube (t80), 1 Hz spherical weather map (t81),
// 4-genus Nubis height-gradient table, Gal-Chen terrain-following warp and Clear-regime damping.
// t80/t81 live inside RevaleWeather's own t65..t98 band and are bound ONLY during AfterAtmosphere.
// ---------------------------------------------------------------------------------------------------
TextureCube<float>  CloudTerrainLut : register(t80); // R16_UNORM: (hT - innerRadius) / heightRange, planet-locked
TextureCube<float4> CloudWeatherMap : register(t81); // R=max fair coverage, G=genus, B=cirrus, A=0.50196+orographic delta (cloud-drift frame)

static const float CLOUD_EMPTY_COVERAGE = 0.02;
static const float CLOUD_ORO_ALPHA = 0.85;
static const float CLOUD_ORO_CUSHION = 300.0;
static const float CLOUD_ORO_DECAY = 1500.0;
static const float CLOUD_MAP_NEUTRAL_A = 0.50196078;
static const float CLOUD_NO_TERRAIN = -1.0e6;

// CloudFormationParams.z = 1 + synoptic regime blend (0 Clear .. 3 Overcast); 0 = legacy (no damping).
float CloudRegimeClearWeight()
{
    float z = CloudFormationParams.z;
    return (z > 0.5) ? saturate(2.0 - z) : 0.0;
}

// CloudFormationExtra.w = 1 + aQ * 2048 + bQ in 8 m units: aQ = (rBase - innerRadius) / 8, bQ = heightRange / 8.
// 0 = no terrain cube for this planet (flat fallback, zero warp, zero terrain fetches).
bool CloudDecodeOrographic(out float innerOff, out float heightRange)
{
    innerOff = 0.0;
    heightRange = 0.0;
    float w = CloudFormationExtra.w;
    if (w < 0.5)
        return false;
    float v = w - 1.0;
    float aQ = floor(v / 2048.0);
    float bQ = v - aQ * 2048.0;
    innerOff = -aQ * 8.0;
    heightRange = bQ * 8.0;
    return heightRange > 0.5;
}

// Terrain surface height above the cloud base (hT - rBase) along a planet-locked unit direction.
float CloudTerrainRelBase(float3 planetDir, float innerOff, float heightRange)
{
    return innerOff + CloudTerrainLut.SampleLevel(WeatherClampSampler, planetDir, 0.0) * heightRange;
}

// Gal-Chen & Somerville terrain-following warp: z_eff = r - CloudGalChenWarp(...)
float CloudGalChenWarp(float terrainRel, float r, float rBase, float orbitView)
{
    float lift = max(terrainRel + CLOUD_ORO_CUSHION, 0.0);
    if (lift <= 0.0)
        return 0.0;
    float decay = exp(-clamp(r - rBase, -600.0, 30000.0) / CLOUD_ORO_DECAY);
    return CLOUD_ORO_ALPHA * lerp(1.0, 0.55, saturate(orbitView)) * lift * decay;
}

// Rigid planet-spin cloud drift (identical to the density evaluator) and its inverse.
float3 CloudRotateDrift(float3 v, float sinD, float cosD)
{
    return float3(v.x * cosD - v.z * sinD, v.y, v.x * sinD + v.z * cosD);
}

float3 CloudUnrotateDrift(float3 v, float sinD, float cosD)
{
    return float3(v.x * cosD + v.z * sinD, v.y, -v.x * sinD + v.z * cosD);
}

// Wind-coupled drift (CPU CloudField.ComputeDriftTheta): theta wraps mod 10*PI so the 1.8x jet-stream cirrus
// angle and every integer-multiple oscillator below stay seamless across the wrap.
static const float CLOUD_CIRRUS_DRIFT_MUL = 1.8;

// Previous-frame position of the cloud pattern point that is at posCamRel now: the pattern rotates by
// dTheta per frame, so the history sample lives at R(dTheta) * (P - ctr) + ctr (camera delta added by caller).
float3 CloudDriftReproject(float3 posCamRel)
{
    float sD, cD;
    sincos(CloudBasisE1.w, sD, cD);
    return CloudPlanetCtr.xyz + CloudRotateDrift(posCamRel - CloudPlanetCtr.xyz, sD, cD);
}

// Vertical wind-shear scroll (m of extra shear at heightFrac = 1): smooth 30x oscillator of theta.
float CloudShearScroll(float theta)
{
    return 160.0 * sin(theta * 30.0);
}

// Internal billow evolution: circular 3D offset (meters) moving at ~1.5% of the drift speed (6x / 4x theta).
float3 CloudBillowShift(float theta, float rBase)
{
    float a1 = theta * 6.0;
    float a2 = theta * 4.0;
    return float3(sin(a1), cos(a2), sin(a1 + a2 + 1.3)) * (rBase * 0.0025);
}

// Weather-map R (conservative max fair coverage) for a camera-relative position.
float CloudWeatherMapCoverage(float3 posCamRel, float sinD, float cosD)
{
    float3 dirW = CloudSafeNorm(CloudRotateDrift(posCamRel - CloudPlanetCtr.xyz, sinD, cosD), float3(0.0, 1.0, 0.0));
    return CloudWeatherMap.SampleLevel(WeatherClampSampler, dirW, 0.0).r;
}

// 4-genus Nubis height-gradient table. Row = max(band(A), weightB * band(B)), band = smoothstep(x,y,h)*(1-smoothstep(z,w,h)).
//   Row 0 (0.00) Stratocumulus / Altocumulus twin sheets, Row 1 (0.33) Cumulus humilis (flat LCL base, domes to 0.35),
//   Row 2 (0.66) Cumulus congestus towers (0.05..0.80), Row 3 (1.00) Cumulonimbus column + anvil shelf (0.70..0.95).
static const float4 kGenusBandA[4] = {
    float4(0.03, 0.08, 0.16, 0.26),
    float4(0.04, 0.09, 0.20, 0.36),
    float4(0.04, 0.09, 0.56, 0.84),
    float4(0.03, 0.08, 0.80, 0.97)
};
static const float4 kGenusBandB[4] = {
    float4(0.46, 0.52, 0.62, 0.72),
    float4(0.50, 0.60, 0.70, 0.80),
    float4(0.50, 0.60, 0.70, 0.80),
    float4(0.68, 0.76, 0.90, 0.98)
};
static const float kGenusWeightB[4] = { 0.78, 0.0, 0.0, 1.0 };

float CloudGenusBand(float h, float4 k)
{
    return smoothstep(k.x, k.y, h) * (1.0 - smoothstep(k.z, k.w, h));
}

float CloudGenusRow(float h, int row)
{
    return max(CloudGenusBand(h, kGenusBandA[row]), kGenusWeightB[row] * CloudGenusBand(h, kGenusBandB[row]));
}

float CloudGenusProfile(float h, float genus)
{
    float g = saturate(genus) * 3.0;
    int i = min((int)g, 2);
    float f = g - (float)i;
    return lerp(CloudGenusRow(h, i), CloudGenusRow(h, i + 1), f);
}

// Planetary regime cloud type (0 flat .. 1 towering) -> genus axis of the height-gradient table.
float CloudTypeToGenus(float cloudType)
{
    return saturate(0.10 + 1.05 * cloudType);
}

CloudStormModCache CloudZeroStormCache()
{
    CloudStormModCache sm;
    sm.stormCovBoost = 0.0;
    sm.anvilBoost = 0.0;
    sm.stormDarken = 0.0;
    sm.shelfDrop = 0.0;
    sm.preFrontCirrus = 0.0;
    sm.virgaBoost = 0.0;
    sm.frontTint = float3(1.0, 1.0, 1.0);
    sm.frontTintWeight = 0.0;
    sm.regimeCovBias = 0.0;
    sm.effCloudType = 0.5;
    sm.frontalCurlOffset = float3(0.0, 0.0, 0.0);
    sm.genus = 0.5;
    sm.terrainRel = CLOUD_NO_TERRAIN;
    sm.oroDelta = 0.0;
    sm.mapCoverage = 1.0;
    return sm;
}

void CloudEvalStormCache(float3 posCamRel, inout CloudStormModCache sm)
{
    SampleCloudStormModEx(
        posCamRel,
        sm.stormCovBoost,
        sm.anvilBoost,
        sm.stormDarken,
        sm.shelfDrop,
        sm.preFrontCirrus,
        sm.virgaBoost,
        sm.frontTint,
        sm.frontTintWeight);
}

// E3: piecewise-linear storm/front state between refresh points along a ray (continuous, no banding).
CloudStormModCache CloudLerpStorm(CloudStormModCache a, CloudStormModCache b, float f)
{
    CloudStormModCache o = a;
    o.stormCovBoost = lerp(a.stormCovBoost, b.stormCovBoost, f);
    o.anvilBoost = lerp(a.anvilBoost, b.anvilBoost, f);
    o.stormDarken = lerp(a.stormDarken, b.stormDarken, f);
    o.shelfDrop = lerp(a.shelfDrop, b.shelfDrop, f);
    o.preFrontCirrus = lerp(a.preFrontCirrus, b.preFrontCirrus, f);
    o.virgaBoost = lerp(a.virgaBoost, b.virgaBoost, f);
    o.frontTint = lerp(a.frontTint, b.frontTint, f);
    o.frontTintWeight = lerp(a.frontTintWeight, b.frontTintWeight, f);
    return o;
}

// True when a spatial storm or the legacy formation fallback can modulate the deck.
bool CloudStormPossible()
{
    int frontCount = clamp((int)(CloudFormationParams.w + 0.5), 0, 8);
    int sphereCount = (frontCount > 0) ? 0 : clamp((int)FogParams1.y, 0, 8);
    int formKind = clamp((int)(CloudFormationParams.x + 0.5), 0, 7);
    bool stormFormation = formKind >= 2 && saturate(CloudFormationParams.y) > 0.01;
    return frontCount > 0 || sphereCount > 0 || stormFormation;
}

// Storm refresh spacing along a ray: 8 km for large fronts, finer for small local storm spheres.
float CloudStormRefreshSpacing()
{
    float spacing = 8000.0;
    int frontCount = clamp((int)(CloudFormationParams.w + 0.5), 0, 8);
    int sphereCount = (frontCount > 0) ? 0 : clamp((int)FogParams1.y, 0, 8);
    [loop]
    for (int i = 0; i < sphereCount; i++)
    {
        if (StormSpheresPosRad[i].w > 1.0)
            spacing = min(spacing, StormSpheresPosRad[i].w * 0.25);
    }
    [loop]
    for (int fi = 0; fi < frontCount; fi++)
    {
        if (CloudFrontPosRad[fi].w > 1.0)
            spacing = min(spacing, CloudFrontPosRad[fi].w * 0.25);
    }
    return clamp(spacing, 600.0, 8000.0);
}

// ---------------------------------------------------------------------------------------------------
// 2026-12-26 THE SHAPE, in one place: the march, its sun taps and the weather map must all see the same cloud. (HighWinds drew one field, stretched
// 3.6 times along the wind, and shaded it with another: the dark patches fell anywhere, as black smoke.)
// ---------------------------------------------------------------------------------------------------
static const float CLOUD_COV_PIVOT = 0.63;       // firmer skins and a wide foot fill more sky: the same coverage number keeps the same share of blue
static const float CLOUD_COV_GAIN = 0.92;        // how far the synoptic field swings coverage: clusters and clear lanes, not an even scatter of scraps
static float g_cloudCrevice = 0.0;               // 0 on a billow, 1 in the fold between two: set by the last detailed density sample
static float g_cloudBump = 0.0;                  // > 0: the detail rises toward the sun from here (that side is in its shade)
static float3 g_cloudSunPattern = float3(0.0, 0.0, 0.0);  // the sun's direction in the drifting pattern's frame

bool CloudWindStreets(out float strength)
{
    int formKind = clamp((int)(CloudFormationParams.x + 0.5), 0, 7);
    strength = formKind == 1 ? saturate(CloudFormationParams.y) : 0.0;
    return strength > 0.01;
}
// Wind over the sea and warm land rolls the lowest kilometre into streets along itself, two to three times as far apart as it is deep (LeMone 1973).
// The wind here blows along the parallels, so a street is a band of latitude, wandering with the synoptic field.
float CloudStreetField(float3 unitDir, float rBase, float syn1, float macroField, float strength)
{
    float across = asin(clamp(unitDir.y, -1.0, 1.0)) * rBase;
    float street = smoothstep(0.12, 0.88, 0.5 + 0.5 * sin(across * (6.2831853 / 4600.0) + (syn1 - 0.5) * 4.0));
    return lerp(macroField, saturate(macroField * 0.34 + street * 0.72), strength);
}
// Cumulus stands on the condensation level: wide and flat at the foot, drawn in toward the top.
float CloudFootFill(float h) { return 0.13 * (1.0 - smoothstep(0.04, 0.24, h)) - 0.07 * smoothstep(0.30, 0.85, h); }
// The billows' own octaves (about 1200, 600 and 300 m). The coarse one had five eighths of the say and the heads came out as one round lump.
float CloudBillowFbm(float4 shape, float orbitView) { return dot(shape.gba, lerp(float3(0.44, 0.32, 0.24), float3(0.625, 0.25, 0.125), orbitView)); }
// A droplet cloud is opaque within tens of metres of its skin. The noise alone thinned out over hundreds: a soft smear with no surface to light.
float CloudSkin(float d) { return d * (1.5 - 0.5 * d); }

// Core volumetric cloud density evaluator using pre-cached storm-front state, pre-computed planet-spin
// trig (sinD/cosD), weather map (t81), orographic warp (t80), and continuous distance/orbital LOD anti-aliasing.
float SampleCloudDensityCorePlanetRelative(
    float3 relCtr,
    bool sampleDetail,
    inout CloudStormModCache sm,
    float sinD,
    float cosD,
    float sampleDist,
    float stepDt,
    float orbitView,
    float3 rayDir,
    out float heightFrac)
{
    heightFrac = 0.0;
    sm.mapCoverage = 1.0;
    sm.terrainRel = CLOUD_NO_TERRAIN;
    sm.oroDelta = 0.0;

    float rSq = dot(relCtr, relCtr);
    if (rSq <= 1.0)
        return 0.0;
    float r = sqrt(rSq);

    float stormCovBoost = sm.stormCovBoost;
    float anvilBoost = sm.anvilBoost;
    float shelfDrop = sm.shelfDrop;
    float virgaBoost = sm.virgaBoost;

    float rBase = max(CloudShellParams.x, 100.0);
    float rTop = max(CloudShellParams.y, rBase + 200.0);
    float rAnvil = max(CloudShellParams.z, rTop + 100.0);
    float effBase = max(rBase - shelfDrop, 100.0);
    float effTop = lerp(rTop, rAnvil, anvilBoost);
    float shellThick = max(effTop - effBase, 200.0);

    // Rigidly rotate planet-relative point around fixed planet spin axis (0,1,0) at the wind-coupled drift angle theta (14-38 m/s equatorial):
    // 100% invariant to camera position, camera orientation, player movement, and spectator camera!
    float3 pWorld = CloudRotateDrift(relCtr, sinD, cosD);
    float3 globalWindDir = CloudSafeNorm(float3(-pWorld.z, 0.0, pWorld.x), float3(1.0, 0.0, 0.0));
    float3 unitDir = pWorld / r;

    // 1 Hz weather map: coverage bound, genus, orographic windward/leeward delta (1 cube fetch)
    float4 wm = CloudWeatherMap.SampleLevel(WeatherClampSampler, unitDir, 0.0);
    sm.mapCoverage = wm.r;
    float oroDelta = wm.a - CLOUD_MAP_NEUTRAL_A;
    sm.oroDelta = oroDelta;

    // Gal-Chen terrain-following warp on the planet-locked column (never the drifting pWorld)
    float warp = 0.0;
    float innerOff, heightRange;
    if (CloudDecodeOrographic(innerOff, heightRange))
    {
        sm.terrainRel = CloudTerrainRelBase(relCtr / r, innerOff, heightRange);
        warp = CloudGalChenWarp(sm.terrainRel, r, rBase, orbitView);
    }
    float zEff = r - warp;

    // Prevent volumetric clouds AND storm virga shafts from ever spawning inside solid tall mountain voxels
    // (even when camera clips underground and backface-culled terrain leaves hwDepth==0). Smoothly fades out
    // across orbitView 0.15..0.50 to avoid any binary altitude pop on climb/descent.
    float terrainClearFade = 1.0;
    if (sm.terrainRel > -1.0e5 && orbitView < 0.55)
    {
        float hTerrain = rBase + sm.terrainRel;
        terrainClearFade = lerp(smoothstep(0.0, 260.0, r - hTerrain), 1.0, smoothstep(0.15, 0.50, orbitView));
        if (terrainClearFade <= 1e-4)
            return 0.0;
    }

    // Subtle hanging virga / rain shafts below effBase under strong storms & rain fronts.
    float effVirgaDrive = max(stormCovBoost, virgaBoost);
    if (zEff < effBase)
    {
        if (effVirgaDrive <= 0.42 || zEff < effBase - CLOUD_VIRGA_DROP_METERS)
            return 0.0;

        float virgaDepth = saturate((effBase - zEff) / CLOUD_VIRGA_DROP_METERS);
        float virgaEnv = (1.0 - virgaDepth) * (1.0 - virgaDepth) * smoothstep(0.42, 0.88, effVirgaDrive);
        float3 localUp = pWorld / r;
        // Stretch virga vertically along localUp to create natural falling curtain streaks
        float3 pVirga = (pWorld - localUp * (r * 0.80)) / 1400.0;
        float4 vShape = CloudShapeTex.SampleLevel(WeatherWrapSampler, pVirga, 0.0);
        float streak = smoothstep(0.38, 0.78, vShape.g * 0.65 + vShape.b * 0.35);
        heightFrac = 0.0;
        return max(0.0, streak * virgaEnv * 0.14 * terrainClearFade * saturate(1.0 - orbitView) * max(CloudLookParams.z, 0.1));
    }

    if (zEff > effTop)
    {
        heightFrac = 1.0;
        return 0.0;
    }

    heightFrac = saturate((zEff - effBase) / shellThick);

    // Longitudinal Nyquist footprint: activates cleanly once march stride exceeds 380 m (~8-9 km distance),
    // keeping near/mid-range clouds (0..8 km, incl. 5.5 km anvil flybys) 100% sharp while pre-filtering
    // distant 14..55 km horizon steps against sub-step Worley lobe aliasing.
    float refHeight = max(CloudTexSizeParams.y, 720.0);
    float pixelWorld = max(sampleDist, 0.0) * (2.2 / refHeight);
    float nyquistWorld = max(pixelWorld, max(stepDt - 380.0, 0.0) * 0.60);

    // Gentle grazing perspective taper without crushing the cloud deck below high mountain rims;
    // sky-limb extinction belongs after integration via CloudOrbitalDiscLimbFade.
    float limbTopScale = 1.0;
    if (orbitView > 1e-3)
    {
        float muView = saturate(dot(relCtr / r, -rayDir));
        limbTopScale = lerp(1.0, lerp(0.85, 1.0, smoothstep(0.15, 0.55, muView)), orbitView);
    }

    int formKind = clamp((int)(CloudFormationParams.x + 0.5), 0, 7);
    float formStr = saturate(CloudFormationParams.y);
    float formShear = max(CloudFormationExtra.y, 0.20);

    // LenticularWind (1): true 3.6x zonal wind stretch + crisp cross-wind standing-wave ribbons
    // (Exact integer longitude tiling around 2*pi + smooth pole UV blend -> 100% world-locked with zero +-pi seam!)
    float3 pStretched = pWorld;
    float3 lenticularSphUv = float3(0.0, 0.0, 0.0);
    float3 lenticularPoleUv = float3(0.0, 0.0, 0.0);
    float lenticularPoleBlend = 0.0;
    bool useLenticularUv = false;      // the stretched ribbons are retired: CloudStreetField
    float streetStr;
    bool windStreets = CloudWindStreets(streetStr);
    float lenticularBand = 0.5;
    if (useLenticularUv)
    {
        float poleBlend = smoothstep(0.88, 0.97, abs(unitDir.y));
        float lon = atan2(pWorld.z, pWorld.x);
        float lat = asin(clamp(pWorld.y / r, -1.0, 1.0));
        float3 sphUv = float3(
            (lon / 6.2831853) * 50.0,
            (lat * rBase) / 2600.0,
            (r - effBase) / 4800.0);
        float3 poleUv = float3(
            pWorld.x / (4800.0 * 4.5),
            pWorld.z / 2600.0,
            (r - effBase) / 4800.0);
        lenticularSphUv = sphUv;
        lenticularPoleUv = poleUv;
        lenticularPoleBlend = poleBlend;
        float bandSph = smoothstep(0.18, 0.82, 0.5 + 0.5 * sin((lat * rBase) / 1350.0));
        float bandPole = smoothstep(0.18, 0.82, 0.5 + 0.5 * sin(pWorld.z / 1350.0));
        lenticularBand = lerp(bandSph, bandPole, poleBlend);
    }

    float baseCov = saturate(CloudLookParams.x + CloudLookParams.y);
    if (baseCov <= 0.005 && stormCovBoost <= 0.005)
        return 0.0;

    float planetScale = clamp(rBase / 63450.0, 0.25, 2.0);
    float regimeCovBias, cloudType, cirrusBelt, altoBelt;
    float3 frontalCurlOffset;
    SamplePlanetaryCloudRegime(unitDir, globalWindDir, planetScale, regimeCovBias, cloudType, cirrusBelt, altoBelt, frontalCurlOffset);
    float effCloudType = lerp(cloudType, 0.95, stormCovBoost);
    if (formKind == 2 && formStr > 0.01)
        effCloudType = lerp(effCloudType, 0.18, formStr);
    else if (useLenticularUv)
        effCloudType = lerp(effCloudType, 0.36, formStr);

    float genus = wm.g;
    if (formKind == 2 && formStr > 0.01)
        genus = lerp(genus, 0.20, formStr);
    else if (useLenticularUv)
        genus = lerp(genus, 0.45, formStr);
    genus = lerp(genus, 1.0, stormCovBoost);

    sm.regimeCovBias = regimeCovBias;
    sm.effCloudType = effCloudType;
    sm.genus = genus;
    sm.frontalCurlOffset = frontalCurlOffset * (useLenticularUv ? (1.0 - formStr) : 1.0);

    float3 pMacro = pStretched + sm.frontalCurlOffset;
    float syn1Scale = 26000.0 * planetScale;
    float syn2Scale = 9800.0 * planetScale;
    float syn1Mip = clamp(log2(max(1.0, pixelWorld / max(syn1Scale * (1.0 / 128.0), 1.0))), 0.0, 2.5);
    float syn2Mip = clamp(log2(max(1.0, pixelWorld / max(syn2Scale * (1.0 / 128.0), 1.0))), 0.0, 2.8);
    // Keep syn1/syn2/shape 3D texture coordinates 100% camera-independent (strict world-locked!):
    // never scale coordinates by orbitView, which would slide/shred clouds during climbs and descents.
    float syn1 = CloudShapeTex.SampleLevel(WeatherWrapSampler, pMacro / syn1Scale, syn1Mip).r;
    float syn2 = CloudShapeTex.SampleLevel(WeatherWrapSampler, (pMacro * 1.15 + float3(3700.0, 1100.0, 5300.0)) / syn2Scale, syn2Mip).r;
    if (useLenticularUv)
    {
        float3 lentOff = float3(heightFrac * 0.14 * formShear, 0.0, 0.0);
        float syn1L = CloudSampleLenticular3D(CloudShapeTex, lenticularSphUv + lentOff, lenticularPoleUv + lentOff,
            lenticularPoleBlend, float3(0.12, 0.48, 0.25), float3(0.0, 0.0, 0.0), syn1Mip).r;
        float syn2L = CloudSampleLenticular3D(CloudShapeTex, lenticularSphUv + lentOff, lenticularPoleUv + lentOff,
            lenticularPoleBlend, float3(0.22, 0.92, 0.50), float3(0.37, 0.11, 0.53), syn2Mip).r;
        syn1 = lerp(syn1, syn1L, formStr);
        syn2 = lerp(syn2, syn2L, formStr);
    }
    float syn1W = lerp(0.62, 0.78, orbitView);
    float synoptic = syn1 * syn1W + syn2 * (1.0 - syn1W);
    float macroField = smoothstep(0.20, 0.80, synoptic);
    if (windStreets)
        macroField = CloudStreetField(unitDir, rBase, syn1, macroField, streetStr * (1.0 - orbitView));
    if (orbitView > 1e-3)
    {
        // Mean-neutral curved Rossby-wave weather belts (evaluated strictly on world-locked unitDir.y
        // and syn1/syn2 so clouds NEVER slide or shred while climbing/descending!).
        float latPhase = unitDir.y * 13.5 + (syn1 - 0.5) * 3.4 + (syn2 - 0.5) * 1.0;
        float zonalBelt = smoothstep(0.10, 0.88, 0.5 + 0.5 * sin(latPhase));
        float orbMacro = saturate(macroField * (0.28 + 1.44 * zonalBelt));
        macroField = lerp(macroField, orbMacro, orbitView * 0.82);
    }

    float regimeWeight = lerp(0.40, 1.0, 1.0 - smoothstep(0.65, 0.95, baseCov))
                       * (useLenticularUv ? (1.0 - formStr * 0.90) : 1.0)
                       * (1.0 - 0.75 * CloudRegimeClearWeight());
    float fairCov = (baseCov <= 0.005) ? 0.0 : saturate(baseCov + (macroField - CLOUD_COV_PIVOT) * CLOUD_COV_GAIN + regimeCovBias * regimeWeight + oroDelta);
    float effCov = lerp(fairCov, max(fairCov, 0.95), stormCovBoost);
    if (effCov <= CLOUD_EMPTY_COVERAGE && (baseCov <= 0.05 || altoBelt <= 0.20 || useLenticularUv))
        return 0.0;

    float hEval = heightFrac / max(limbTopScale, 0.34);
    float anvilCap = (anvilBoost > 0.05)
        ? (anvilBoost * 0.82 * smoothstep(0.62, 0.78, heightFrac) * (1.0 - smoothstep(0.88, 0.99, heightFrac)) * limbTopScale)
        : 0.0;
    float heightProfile = saturate(max(CloudGenusProfile(hEval, genus), anvilCap));
    float altoProfile = (baseCov > 0.05 && altoBelt > 0.22 && !useLenticularUv)
        ? (altoBelt * smoothstep(0.46, 0.56, heightFrac) * (1.0 - smoothstep(0.64, 0.76, heightFrac)) * (1.0 - stormCovBoost))
        : 0.0;
    if (heightProfile <= 1e-4 && altoProfile <= 1e-4)
        return 0.0;

    // Strict world-locked shapeCellScale & shapePos (ZERO altitude-dependent coordinate drift!).
    float shapeCellScale = 4800.0 * clamp(planetScale, 0.65, 1.35);
    float maxShapeMip = lerp(3.4, 2.30, orbitView);
    float shapeMip = clamp(log2(max(1.0, nyquistWorld / max(shapeCellScale * (1.0 / 128.0), 1.0))), 0.0, maxShapeMip);
    float shearScroll = CloudShearScroll(CloudCameraDelta.w);
    float shearScale = useLenticularUv ? ((380.0 + shearScroll) * (1.0 + formShear * 0.75)) : (380.0 + shearScroll);
    float3 shear = globalWindDir * (heightFrac * shearScale);
    float3 shapePos = pStretched + shear + CloudBillowShift(CloudCameraDelta.w, rBase);
    float4 shape = CloudShapeTex.SampleLevel(WeatherWrapSampler, shapePos / shapeCellScale, shapeMip);
    if (useLenticularUv)
    {
        float3 lentOff = float3(heightFrac * 0.14 * formShear, 0.0, 0.0);
        float4 shapeL = CloudSampleLenticular3D(CloudShapeTex, lenticularSphUv + lentOff, lenticularPoleUv + lentOff,
            lenticularPoleBlend, float3(1.0, 1.0, 1.0), float3(0.0, 0.0, 0.0), shapeMip);
        shape = lerp(shape, shapeL, formStr);
    }
    float shapeR = saturate(0.5 + (shape.r - 0.5) * (1.0 + min(shapeMip, 2.30) * 0.20));
    float lowFreqFbm = CloudBillowFbm(shape, orbitView);
    // In orbit, trade hard cellular Worley chunks for silky wispy multi-octave FBM structure (weight-only, zero coord slide).
    if (orbitView > 1e-3 && !useLenticularUv)
    {
        float orbWispy = saturate(shapeR * 0.22 + shape.g * 0.48 + lowFreqFbm * 0.30);
        shapeR = lerp(shapeR, orbWispy, orbitView * 0.88);
    }
    float fbmCarve = (formKind == 2 && formStr > 0.01) ? lerp(0.82, 0.52, formStr) : lerp(0.84, 0.98, effCloudType);
    fbmCarve = lerp(fbmCarve, fbmCarve * 0.50, orbitView * 0.85);
    shapeR = saturate(shapeR + CloudFootFill(heightFrac) * (1.0 - orbitView));
    float baseCloud = CloudRemapClamped(shapeR, -(1.0 - lowFreqFbm) * fbmCarve, 1.0, 0.0, 1.0);
    if (orbitView > 1e-3)
    {
        // Sculpt soft continuous sweeping frontal rivers while sweeping stray dots from clear ocean corridors.
        float orbitBandMask = smoothstep(0.28, 0.76, macroField);
        float ribbonTex = saturate(shape.g * 0.60 + lowFreqFbm * 0.40);
        float ribbonCore = orbitBandMask * (0.38 + 0.62 * ribbonTex);
        float drySuppress = smoothstep(0.20, 0.54, macroField);
        float orbBlended = lerp(baseCloud * drySuppress, max(baseCloud * 0.82, ribbonCore * 0.94), orbitBandMask);
        baseCloud = lerp(baseCloud, orbBlended, orbitView * 0.82);
    }
    baseCloud *= heightProfile;

    float covThreshold = saturate(1.0 - effCov * 1.06);
    float cloudDensity = CloudRemapClamped(baseCloud, covThreshold, 1.0, 0.0, 1.0) * saturate(effCov * 1.18);
    if (altoProfile > 1e-3)
    {
        float altoPatch = smoothstep(0.50, 0.84, shape.g * 0.62 + syn2 * 0.38);
        cloudDensity = max(cloudDensity, altoPatch * altoProfile * 0.22 * saturate(baseCov * 1.8));
    }
    if (orbitView > 1e-3 && effCov > CLOUD_EMPTY_COVERAGE)
    {
        // Soft translucent wispy orbital skirt/veil trailing off sweeping weather bands over blue ocean.
        float orbitVeil = smoothstep(0.42, 0.86, heightFrac) * smoothstep(0.22, 0.76, macroField) * shape.g * 0.20 * saturate(effCov * 1.45) * orbitView;
        cloudDensity = max(cloudDensity, orbitVeil);
    }

    // a body too thin to keep its shape is on its way out: no trail of scraps round every cloud
    cloudDensity *= lerp(smoothstep(-0.02, 0.10, cloudDensity), 1.0, max(orbitView, saturate(altoProfile * 4.0)));

    float detailDistFade = (1.0 - smoothstep(18000.0, 38000.0, sampleDist))
                         * (1.0 - smoothstep(620.0, 1050.0, max(stepDt, 0.0)));
    [branch]
    if (sampleDetail && detailDistFade > 0.02 && cloudDensity > 1e-4)
    {
        float detailMip = clamp(log2(max(1.0, nyquistWorld / 16.875)), 0.0, 2.5);
        float3 detailCoord = (pStretched + (shape.gba - 0.5) * 190.0) / 540.0;
        float4 det = CloudDetailTex.SampleLevel(WeatherWrapSampler, detailCoord, detailMip);
        if (useLenticularUv)
        {
            float4 detL = CloudSampleLenticular3D(CloudDetailTex, lenticularSphUv, lenticularPoleUv, lenticularPoleBlend,
                float3(1.8, 8.2, 4.5), float3(0.0, 0.0, 0.0), detailMip);
            det = lerp(det, detL, formStr);
        }
        float highFreqFbm = det.r * 0.625 + det.g * 0.25 + det.b * 0.125;
        float turretMask = smoothstep(0.45, 0.90, heightFrac) * 0.35;
        // the folds go into the body too, or the lit side of a big cloud is a smooth balloon
        float edgeMask = saturate(max(1.0 - smoothstep(0.28, 0.86, cloudDensity), 0.46) + turretMask);
        // 2026-12-26 THE CAULIFLOWER: round billows from the shape volume's own cells, read again at a quarter of its size (about 300, 150 and 75 m).
        // The detail volume has threads, not heads: good for torn wisps, woolly as a surface. Read a second time 55 m toward the sun, the pair says
        // which side of a head is lit.
        float billowFade = (1.0 - smoothstep(9000.0, 26000.0, sampleDist)) * (1.0 - orbitView) * (1.0 - smoothstep(260.0, 560.0, max(stepDt, 0.0)));
        float highFreqMod = lerp(1.0 - highFreqFbm, highFreqFbm, saturate(heightFrac * 3.5));
        [branch]
        if (billowFade > 0.02)
        {
            const float kBillowTile = 1180.0;
            // half resolution, one jittered march: a head smaller than two of its pixels is noise, so the finest level is left out from the start
            float billowMip = clamp(log2(max(1.0, 2.0 * nyquistWorld / (kBillowTile / 128.0))) + 1.2, 0.0, 4.0);
            float3 bp = (pWorld + shear * 0.5 + (det.rgb - 0.5) * 46.0 + (shape.gba - 0.5) * 220.0) / kBillowTile;      // bent by the big shape: a wide deck from above showed the tile
            float b0 = dot(CloudShapeTex.SampleLevel(WeatherWrapSampler, bp, billowMip).gba, float3(0.52, 0.30, 0.18));
            float b1 = dot(CloudShapeTex.SampleLevel(WeatherWrapSampler, bp + g_cloudSunPattern * (55.0 / kBillowTile), billowMip).gba, float3(0.52, 0.30, 0.18));
            float fold = smoothstep(0.80, 0.26, b0);      // smooth at both ends: a clamped one ruled hard rims that crawl at half resolution
            highFreqMod = lerp(highFreqMod, fold * 0.74 + highFreqMod * 0.16, billowFade * lerp(0.55, 0.90, saturate(heightFrac * 2.5)));
            float nearFade = smoothstep(40.0, 300.0, sampleDist);      // inside a cloud there is only white: no lit and shaded folds an arm's length away
            g_cloudBump = (b1 - b0) * billowFade * nearFade;
            g_cloudCrevice = fold * billowFade * nearFade;
        }
        float erodeAmt = lerp(0.37, 0.49, effCloudType);
        if (formKind == 1 && formStr > 0.01) erodeAmt = lerp(erodeAmt, 0.24, formStr);
        else if (formKind == 6 && formStr > 0.01) erodeAmt = lerp(erodeAmt, 0.54, formStr);
        cloudDensity = CloudRemapClamped(cloudDensity, highFreqMod * erodeAmt * edgeMask * detailDistFade, 1.0, 0.0, 1.0);
    }

    cloudDensity = lerp(CloudSkin(saturate(cloudDensity)), cloudDensity, orbitView);
    float combined = cloudDensity * terrainClearFade * max(CloudLookParams.z, 0.1);
    return clamp(combined, 0.0, 2.0);
}

float SampleCloudDensityCorePlanetRelative(
    float3 relCtr,
    bool sampleDetail,
    inout CloudStormModCache sm,
    float sinD,
    float cosD,
    float sampleDist,
    float orbitView,
    float3 rayDir,
    out float heightFrac)
{
    return SampleCloudDensityCorePlanetRelative(relCtr, sampleDetail, sm, sinD, cosD,
        sampleDist, 0.0, orbitView, rayDir, heightFrac);
}

// Ultra-fast 2-fetch density evaluator for volumetric sun-light transmittance taps: reuses the primary
// step's regime, genus, orographic delta and terrain column (skips detail, 2nd synoptic octave, weather map).
float SampleCloudDensityCore(float3 posCamRel, bool sampleDetail, inout CloudStormModCache sm,
    float sinD, float cosD, float sampleDist, float stepDt, float orbitView, float3 rayDir, out float heightFrac)
{
    return SampleCloudDensityCorePlanetRelative(posCamRel - CloudPlanetCtr.xyz, sampleDetail,
        sm, sinD, cosD, sampleDist, stepDt, orbitView, rayDir, heightFrac);
}

float SampleCloudDensityCore(float3 posCamRel, bool sampleDetail, inout CloudStormModCache sm,
    float sinD, float cosD, float sampleDist, float orbitView, float3 rayDir, out float heightFrac)
{
    return SampleCloudDensityCore(posCamRel, sampleDetail, sm, sinD, cosD, sampleDist,
        0.0, orbitView, rayDir, heightFrac);
}


float SampleCloudDensityLightTap(
    float3 posCamRel,
    CloudStormModCache sm,
    float sinD,
    float cosD,
    float sampleDist,
    float stepDt,
    float orbitView)
{
    float3 relCtr = posCamRel - CloudPlanetCtr.xyz;
    float rSq = dot(relCtr, relCtr);
    if (rSq <= 1.0)
        return 0.0;
    float r = sqrt(rSq);

    float rBase = max(CloudShellParams.x, 100.0);
    float rTop = max(CloudShellParams.y, rBase + 200.0);
    float rAnvil = max(CloudShellParams.z, rTop + 100.0);
    float effBase = max(rBase - sm.shelfDrop, 100.0);
    float effTop = lerp(rTop, rAnvil, sm.anvilBoost);
    float zEff = r;
    if (sm.terrainRel > -1.0e5)
        zEff = r - CloudGalChenWarp(sm.terrainRel, r, rBase, orbitView);
    if (zEff < effBase || zEff > effTop)
        return 0.0;

    float heightFrac = saturate((zEff - effBase) / max(effTop - effBase, 200.0));

    float baseCov = saturate(CloudLookParams.x + CloudLookParams.y);
    if (baseCov <= 0.005 && sm.stormCovBoost <= 0.005)
        return 0.0;

    float3 pWorld = CloudRotateDrift(relCtr, sinD, cosD);
    float3 globalWindDir = CloudSafeNorm(float3(-pWorld.z, 0.0, pWorld.x), float3(1.0, 0.0, 0.0));
    float planetScale = clamp(rBase / 63450.0, 0.25, 2.0);

    float refHeight = max(CloudTexSizeParams.y, 720.0);
    float pixelWorld = max(sampleDist, 0.0) * (2.2 / refHeight);
    float nyquistWorld = max(pixelWorld, max(stepDt - 380.0, 0.0) * 0.60);
    float syn1Scale = 26000.0 * planetScale;
    float syn1Mip = clamp(log2(max(1.0, pixelWorld / max(syn1Scale * (1.0 / 128.0), 1.0))), 0.0, 2.5);

    float3 pMacro = pWorld + sm.frontalCurlOffset;
    float syn1 = CloudShapeTex.SampleLevel(WeatherWrapSampler, pMacro / syn1Scale, syn1Mip).r;
    float macroField = smoothstep(0.20, 0.80, syn1);
    float3 unitDirL = pWorld / r;
    float streetStrL;
    if (CloudWindStreets(streetStrL))
        macroField = CloudStreetField(unitDirL, rBase, syn1, macroField, streetStrL * (1.0 - orbitView));
    if (orbitView > 1e-3)
    {
        float latPhase = unitDirL.y * 13.5 + (syn1 - 0.5) * 3.4;
        float zonalBelt = smoothstep(0.10, 0.88, 0.5 + 0.5 * sin(latPhase));
        float orbMacro = saturate(macroField * (0.28 + 1.44 * zonalBelt));
        macroField = lerp(macroField, orbMacro, orbitView * 0.82);
    }

    float regimeWeight = lerp(0.40, 1.0, 1.0 - smoothstep(0.65, 0.95, baseCov)) * (1.0 - 0.75 * CloudRegimeClearWeight());
    float fairCov = (baseCov <= 0.005) ? 0.0 : saturate(baseCov + (macroField - CLOUD_COV_PIVOT) * CLOUD_COV_GAIN + sm.regimeCovBias * regimeWeight + sm.oroDelta);
    float effCov = lerp(fairCov, max(fairCov, 0.95), sm.stormCovBoost);
    if (effCov <= CLOUD_EMPTY_COVERAGE)
        return 0.0;

    float anvilCap = (sm.anvilBoost > 0.05)
        ? (sm.anvilBoost * 0.82 * smoothstep(0.62, 0.78, heightFrac) * (1.0 - smoothstep(0.88, 0.99, heightFrac)))
        : 0.0;
    float heightProfile = saturate(max(CloudGenusProfile(heightFrac, sm.genus), anvilCap));
    if (heightProfile <= 1e-4)
        return 0.0;

    float3 shear = globalWindDir * (heightFrac * (380.0 + CloudShearScroll(CloudCameraDelta.w)))
                 + CloudBillowShift(CloudCameraDelta.w, rBase);
    float shapeCellScale = 4800.0 * clamp(planetScale, 0.65, 1.35);
    float maxShapeMip = lerp(3.4, 2.30, orbitView);
    float shapeMip = clamp(log2(max(1.0, nyquistWorld / max(shapeCellScale * (1.0 / 128.0), 1.0))), 0.0, maxShapeMip);
    float3 shapePos = pWorld + shear;
    float4 shape = CloudShapeTex.SampleLevel(WeatherWrapSampler, shapePos / shapeCellScale, shapeMip);
    float shapeR = saturate(0.5 + (shape.r - 0.5) * (1.0 + min(shapeMip, 2.30) * 0.20));
    float lowFreqFbm = CloudBillowFbm(shape, orbitView);
    if (orbitView > 1e-3)
    {
        float orbWispy = saturate(shapeR * 0.22 + shape.g * 0.48 + lowFreqFbm * 0.30);
        shapeR = lerp(shapeR, orbWispy, orbitView * 0.88);
    }
    float fbmCarve = lerp(0.84, 0.98, sm.effCloudType);
    fbmCarve = lerp(fbmCarve, fbmCarve * 0.50, orbitView * 0.85);
    shapeR = saturate(shapeR + CloudFootFill(heightFrac) * (1.0 - orbitView));
    float baseCloud = CloudRemapClamped(shapeR, -(1.0 - lowFreqFbm) * fbmCarve, 1.0, 0.0, 1.0);
    if (orbitView > 1e-3)
    {
        float orbitBandMask = smoothstep(0.28, 0.76, macroField);
        float ribbonTex = saturate(shape.g * 0.60 + lowFreqFbm * 0.40);
        float ribbonCore = orbitBandMask * (0.38 + 0.62 * ribbonTex);
        float drySuppress = smoothstep(0.20, 0.54, macroField);
        float orbBlended = lerp(baseCloud * drySuppress, max(baseCloud * 0.82, ribbonCore * 0.94), orbitBandMask);
        baseCloud = lerp(baseCloud, orbBlended, orbitView * 0.82);
    }
    baseCloud *= heightProfile;
    float covThreshold = saturate(1.0 - effCov * 1.06);
    float cloudDensity = CloudRemapClamped(baseCloud, covThreshold, 1.0, 0.0, 1.0) * saturate(effCov * 1.18);
    if (orbitView > 1e-3)
    {
        float orbitVeil = smoothstep(0.42, 0.86, heightFrac) * smoothstep(0.22, 0.76, macroField) * shape.g * 0.20 * saturate(effCov * 1.45) * orbitView;
        cloudDensity = max(cloudDensity, orbitVeil);
        // The orbital disc envelope is applied to premultiplied radiance and opacity after integration.
    }
    if (sm.terrainRel > -1.0e5 && orbitView < 0.55)
    {
        float tClear = lerp(smoothstep(0.0, 260.0, r - (rBase + sm.terrainRel)), 1.0, smoothstep(0.15, 0.50, orbitView));
        cloudDensity *= tClear;
    }
    cloudDensity = lerp(CloudSkin(saturate(cloudDensity)), cloudDensity, orbitView);
    return clamp(cloudDensity * max(CloudLookParams.z, 0.1), 0.0, 2.0);
}
float SampleCloudDensityLightTap(
    float3 posCamRel,
    CloudStormModCache sm,
    float sinD,
    float cosD,
    float sampleDist,
    float orbitView)
{
    return SampleCloudDensityLightTap(posCamRel, sm, sinD, cosD, sampleDist, 0.0, orbitView);
}

// Bake the density from an exact planet-relative point. Only storm positions are camera-relative.
float SampleCloudShadowDensity(float3 posCamRel, float3 relCtr, float sinD, float cosD)
{
    CloudStormModCache sm = CloudZeroStormCache();
    if (CloudStormPossible())
        CloudEvalStormCache(posCamRel, sm);
    float heightFrac;
    return SampleCloudDensityCorePlanetRelative(relCtr, false, sm, sinD, cosD,
        0.0, 0.0, float3(0.0, -1.0, 0.0), heightFrac);
}

// ---- Analytical single-layer cirrus (shared by VolumetricCloudsHalf.hlsl and the composite re-evaluation) ----
static const float CLOUD_CIRRUS_TANGENT_DISC = 1.6e7; // (4 km)^2 squared half-chord scale of the tangent fade

// Analytical single-layer cirrus at rAnvil + 600 m evaluated at ONE shell hit; returns premultiplied radiance + alpha.
float4 CloudCirrusAtHit(float3 rayDir, float tHit, float sceneDist, bool isSky, float3 sunDir, float3 sunIrr, float sunLuma, float rBase, float rCirrus)
{
    float3 oc = -CloudPlanetCtr.xyz;
    float rAnvil = max(rCirrus - 600.0, rBase + 100.0);
    float camDistFromCtr = sqrt(max(dot(oc, oc), 1.0));
    float orbitView = CloudComputeOrbitView(camDistFromCtr, rBase, rAnvil);
    float orbitLimbW = CloudComputeOrbitLimbWeight(camDistFromCtr, rBase, rAnvil);
    float rTopC = max(CloudShellParams.y, rBase + 200.0);
    float rSolid = CloudResolveSolidRadius(rBase, rTopC);
    float bImp = dot(oc, rayDir);
    float3 pPeri = oc + rayDir * max(-bImp, 0.0);
    float rMin = length(pPeri);
    float rLimbSolid = rSolid;
    float innerOff, heightRange;
    if (isSky && CloudDecodeOrographic(innerOff, heightRange) && heightRange > 10.0 && rMin > 100.0)
        rLimbSolid = max(rSolid, rBase + CloudTerrainRelBase(pPeri / rMin, innerOff, heightRange));
    float discLimbFade = isSky ? CloudOrbitalDiscLimbFade(rMin, rLimbSolid) : 1.0;
    // Fade as the hit approaches the camera so the sheet dissolves instead of popping at the layer crossing
    float crossFade = smoothstep(250.0, 3000.0, tHit);

    // Never draw the far-side cirrus through the solid planet (both from orbit and when underground inside voxels)
    float rCore = max(rSolid - 250.0, 100.0);
    if (camDistFromCtr < rCirrus && bImp < 0.0 && (camDistFromCtr < rSolid || rMin < rCore))
        return float4(0.0, 0.0, 0.0, 0.0);
    float c0, c1;
    if (IntersectSphereInterval(oc, rayDir, rCore, c0, c1) && c0 > 0.0 && c0 < tHit)
        return float4(0.0, 0.0, 0.0, 0.0);

    float3 hitPos = rayDir * tHit;
    float3 relCtr = hitPos - CloudPlanetCtr.xyz;
    float rHit = max(length(relCtr), 1.0);
    float3 localUp = relCtr / rHit;
    float sinD, cosD;
    sincos(CloudCameraDelta.w, sinD, cosD);
    float3 pMap = CloudRotateDrift(relCtr, sinD, cosD);
    float4 wm = CloudWeatherMap.SampleLevel(WeatherClampSampler, pMap / rHit, 0.0);
    // Jet-stream cirrus filaments drift at 1.8x the cumulus angle (weather-map belt stays in the cumulus frame)
    float sinC, cosC;
    sincos(CloudCameraDelta.w * CLOUD_CIRRUS_DRIFT_MUL, sinC, cosC);
    float3 pWorld = CloudRotateDrift(relCtr, sinC, cosC);

    float preFront = 0.0;
    if (CloudStormPossible())
    {
        CloudStormModCache sm = CloudZeroStormCache();
        CloudEvalStormCache(hitPos, sm);
        preFront = saturate(sm.preFrontCirrus);
    }
    float drive = max(preFront, wm.b);
    float driveW = smoothstep(0.10, 0.20, drive);
    if (driveW <= 1e-4)
        return float4(0.0, 0.0, 0.0, 0.0);

    float planetScale = clamp(rBase / 63450.0, 0.25, 2.0);
    float cScale = 4800.0 * clamp(planetScale, 0.55, 1.45);
    float3 windDir = CloudSafeNorm(float3(-pWorld.z, 0.0, pWorld.x), float3(1.0, 0.0, 0.0));
    // 3x along-wind filament stretch
    float3 pStretch = pWorld - windDir * (dot(pWorld, windDir) * 0.667);
    float pixelWorld = tHit * (2.2 / max(CloudTexSizeParams.y, 720.0));
    float cMip = clamp(log2(max(1.0, pixelWorld / (cScale * (1.0 / 128.0)))), 2.0, 4.0);
    float cShape = CloudShapeTex.SampleLevel(WeatherWrapSampler, (pStretch / cScale) * 0.45, cMip).g;
    float cDet = CloudDetailTex.SampleLevel(WeatherWrapSampler, (pStretch / cScale) * 1.35, min(cMip, 3.0)).r;
    float cWisp = smoothstep(0.64 - drive * 0.16, 0.88, cShape * 0.58 + cDet * 0.42);
    float cAmp = lerp(0.048 * saturate(drive * 1.5), 0.145, preFront);
    float mu = abs(dot(localUp, rayDir));
    float tau = cWisp * cAmp * 0.0145 * 450.0 / max(mu, 0.12);
    float alpha = min(1.0 - exp(-tau), 0.85) * saturate(CloudShellParams.w) * driveW * crossFade * lerp(1.0, discLimbFade, orbitLimbW);
    if (alpha <= 1e-4)
        return float4(0.0, 0.0, 0.0, 0.0);

    float sunElev = dot(localUp, sunDir);
    float dayFactor = smoothstep(-0.14, 0.22, sunElev);
    float sunsetWeight;
    float3 sunTint = ComputeAtmosphericSunTint(sunElev, sunsetWeight);
    // Thin ice: forward-scattering HG (g = 0.6), normalized so isotropic = 1
    float hg = CloudHenyeyGreenstein(dot(rayDir, sunDir), 0.6) * 12.5663706;
    float orbitNightAtten = lerp(1.0, lerp(0.16, 1.0, smoothstep(-0.18, 0.10, sunElev)), orbitView);
    float3 skyAmb = lerp(float3(0.007, 0.011, 0.022) * orbitNightAtten, float3(0.20, 0.36, 0.72) * (sunLuma * 0.22), dayFactor);
    float3 rgb = (sunIrr * sunTint * (dayFactor * (0.55 + 0.35 * hg)) + skyAmb) * max(CloudTintParams.rgb, float3(0.05, 0.05, 0.05));
    return float4(clamp(rgb * alpha, 0.0, 96.0), alpha);
}

// Thin-slab crossing: both shell hits contribute, weighted by which side of rCirrus the camera is on
// (smooth over +-300 m), so the sheet never pops when the camera passes through it.
float4 CloudAnalyticCirrus(float3 rayDir, float sceneDist, bool isSky, float3 sunDir, float3 sunIrr, float sunLuma)
{
    float rBase = max(CloudShellParams.x, 100.0);
    float rTop = max(CloudShellParams.y, rBase + 200.0);
    float rAnvil = max(CloudShellParams.z, rTop + 100.0);
    float rCirrus = rAnvil + 600.0;

    float3 oc = -CloudPlanetCtr.xyz;
    float t0, t1;
    if (!IntersectSphereInterval(oc, rayDir, rCirrus, t0, t1))
        return float4(0.0, 0.0, 0.0, 0.0);
    float camR = sqrt(max(dot(oc, oc), 1.0));
    float wB = smoothstep(-300.0, 300.0, rCirrus - camR);

    // Grazing/tangent fade: the shell hit is only valid while the ray pierces the sphere. The squared half-chord
    // (disc, linear in ray angle) fades the sheet to exactly 0 as the ray approaches tangency, so the mu floor
    // (0.12) can never leave a bright last sample that snaps to zero when the discriminant crosses zero.
    float bProj = dot(oc, rayDir);
    float3 perp = oc - rayDir * bProj;
    float disc = rCirrus * rCirrus - dot(perp, perp);
    float tangentFade = smoothstep(0.0, CLOUD_CIRRUS_TANGENT_DISC, disc);
    if (tangentFade <= 0.0)
        return float4(0.0, 0.0, 0.0, 0.0);

    float4 res = float4(0.0, 0.0, 0.0, 0.0);
    if (wB > 1e-3 && t1 > 0.0 && t1 < sceneDist)
        res += CloudCirrusAtHit(rayDir, t1, sceneDist, isSky, sunDir, sunIrr, sunLuma, rBase, rCirrus) * wB;
    if (wB < 0.999 && t0 > 0.0 && t0 < sceneDist)
        res += CloudCirrusAtHit(rayDir, t0, sceneDist, isSky, sunDir, sunIrr, sunLuma, rBase, rCirrus) * (1.0 - wB);
    return res * tangentFade;
}

// Sun direction / irradiance used by the cirrus shading (matches the half-res pass exactly).
void CloudCirrusSunSetup(out float3 sunDir, out float3 seSunIrr, out float sunLuma)
{
#ifndef SHADER_WARP_TEST
    sunDir = CloudSafeNorm(-frame_.Light.directionalLightVec, CloudSafeNorm(ws_sunFlash.xyz, float3(0.0, 1.0, 0.0)));
    seSunIrr = max(frame_.Light.directionalLightColor, float3(0.0, 0.0, 0.0))
             * max(frame_.Light.directionalLightDiffuseFactor, 0.5) * 0.31830989;
#else
    sunDir = CloudSafeNorm(ws_sunFlash.xyz, float3(0.0, 1.0, 0.0));
    float3 sunColW = max(FogParams0.xyz, float3(0.0, 0.0, 0.0));
    if (dot(sunColW, sunColW) < 1e-6)
        sunColW = float3(1.0, 0.98, 0.94);
    seSunIrr = sunColW * 3.2;
#endif
    sunLuma = clamp(dot(seSunIrr, float3(0.2126, 0.7152, 0.0722)), 0.35, 24.0);
}

#endif
