// RevaleWeather Layer 5a: 3D World Glass Weather (Exterior Windows, Skylights & Cockpit Canopies)
// Self-contained HLSL snippet embedded inline into Geometry/Materials/Glass/Pixel.hlsl via RevRenderBus ShaderPatcher.
// Zero external includes, unique rwg_/Rwg prefixes, zero symbol collisions.
// Reserved slots: b8, b9, t65 (LBuffer HDR scene refraction), t66 (Depth anti-ghosting), t68, t69, t70, t71, t73, s10, s11.
//
// Physics model (Kaneda et al. 1999 + capillary length l_c = 2.7 mm):
//   - Anchored rigidly to mesh UV (pixel.custom.texcoord0) scaled to physical meters via local Jacobian (ddx/ddy),
//     eliminating world-space lever-arm twitch during rover driving, suspension bumps, or gyro adjustments.
//   - 4-probe (+/-0.35m & +/-1.05m) RoomMask + 1.05m outward RoofHeightmap (1.65..3.0m clearance) so sloped
//     cockpit canopies never self-mask a fake dry zone while interior glass dividers & hangars stay 100% dry.
//   - 3 millimeter-scale liquid tiers: fine micro-condensation, 2x2 smooth-min coalesced organic beads, and
//     5-stage coalescence-triggered sliding drops (2 drops swell -> fuse -> exceed critical radius -> slide along
//     gravity -> absorb pinned collector drops along the path -> trail occasional delicate meandering rivulets).

#ifndef DEPTH_ONLY

cbuffer RevaleGlassSharedCB : register(b8)
{
    float4 rwg_rain;       // x=Wetness, y=PuddleLevel, z=RippleIntensity, w=WallStreakIntensity
    float4 rwg_solid;      // x=SnowLevel, y=DustLevel, z=AshLevel, w=TimeSeconds
    float4 rwg_upAlt;      // xyz=PlanetUp, w=CamAltRel
    float4 rwg_e1Roof;     // xyz=PlanetE1, w=RoofSpanInv
    float4 rwg_e2Rooms;    // xyz=PlanetE2, w=RoomGridCount
    float4 rwg_windDbg;    // xyz=WindDir, w=DebugMode
    float4 rwg_offsets;    // x=AnchorOffU, y=AnchorOffV, z=RoofCamOffU, w=RoofCamOffV
    float4 rwg_lods0;      // x=DetailFadeStart, y=DetailFadeEnd, z=ShelterFadeStart, w=ShelterFadeEnd
    float4 rwg_lods1;      // x=FarFadeStart, y=MaxDistance, z=RoofValid, w=WindGust
    float4 rwg_roofUpAlt;  // xyz=LatchedRoofUp, w=RoofCamAltRel
    float4 rwg_roofE1;     // xyz=LatchedRoofE1, w=PlanetRefRadius
    float4 rwg_roofE2;     // xyz=LatchedRoofE2, w=PlanetAtmoRadius
    float4 rwg_planetCtr;  // xyz=PlanetCenterCamRel, w=HasPlanet
    float4 rwg_camAnchor;  // xyz=CamFromAnchor, w=SmoothedIntensity
    float4 rwg_sunFlash;   // xyz=SunDirection, w=LightningFlashIntensity
    float4 rwg_fogSummary; // xyz=FogColor, w=FogDensity
};

cbuffer RevaleGlassDynamicCB : register(b9)
{
    float4 rwg_stormPosRad[8];
    float4 rwg_stormTintDens[8];
    float4 rwg_lightPosInt[4];
    float4 rwg_lightCol[4];
    float4 rwg_fogParams0;
    float4 rwg_fogParams1;
    float4 rwg_precipParams0;
    float4 rwg_precipParams1; // x=visorIntensity, y=worldGlassIntensity, z=shelterState, w=hasActivePrecipitation
    float4 rwg_camVelMeta;    // xyz=cameraVelocity, w=hasActiveFog
    float4 rwg_windDispParams;
    float4 rwg_cockpitFwdValid; // xyz=cockpit block forward (world), w=hasCockpitFrame (0/1)
    float4 rwg_cockpitUpPad;    // xyz=cockpit block up (world), w=0
    float4 rwg_cockpitEyeRel;   // xyz=neutral cockpit seat eye - cameraPos, w=0
};

Texture2D<float4>        RwgSceneTex     : register(t65);
Texture2D<float>         RwgDepthTex     : register(t66);
StructuredBuffer<float4> RwgRoomMaskBuf  : register(t68);
Texture2D<float>         RwgRoofHeightTex: register(t69);
Texture2D<float4>        RwgMacroLut     : register(t70);
Texture2D<float4>        RwgRippleLut    : register(t71);
Texture2D<float4>        RwgCoverLut     : register(t73);

SamplerState RwgWrapSampler  : register(s10);
SamplerState RwgClampSampler : register(s11);

float2 rwg_hash22(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yzx + 33.33);
    return frac((p3.xx + p3.yz) * p3.zy);
}

float3 rwg_hash32(float2 p)
{
    float3 p3 = frac(float3(p.xyx) * float3(0.1031, 0.1030, 0.0973));
    p3 += dot(p3, p3.yxz + 33.33);
    return frac((p3.xxy + p3.yzz) * p3.zyx);
}

// ---------------------------------------------------------------------------
// Stochastic hex-tile sampler (Quilez 2017 Technique 3 — triangular simplex bombing)
// Breaks exact tile repetition WITHOUT any domain coordinate warping:
//   - Maps uv into a triangular simplex grid at scale 1/freq per cell
//   - 3 triangle vertices (i0, i1, i2) with pow(w,4)-sharpened barycentric weights
//   - Each vertex gets a hash-random 2D offset + 2D rotation (cos a, sin a)
//   - Preserves exact 1:1 isotropic crystal geometry (ZERO stretching/shearing/swirls)
// ---------------------------------------------------------------------------
float4 RwgSampleFrostNoTile(Texture2D<float4> tex, SamplerState smp, float2 uv, float freq)
{
    float2 p = uv * freq;
    float2 pi = floor(p);
    float2 pf = p - pi;

    float2 i0 = pi;
    float2 i1 = pi + (pf.x > pf.y ? float2(1.0, 0.0) : float2(0.0, 1.0));
    float2 i2 = pi + 1.0;

    float3 bary = pf.x > pf.y
        ? float3(1.0 - pf.x, pf.x - pf.y, pf.y)
        : float3(1.0 - pf.y, pf.y - pf.x, pf.x);
    bary = bary * bary; bary = bary * bary;
    bary /= (bary.x + bary.y + bary.z);

    float3 h0 = rwg_hash32(i0 + 0.5);
    float3 h1 = rwg_hash32(i1 + 0.5);
    float3 h2 = rwg_hash32(i2 + 0.5);

    float sa, ca;
    sincos(h0.z * 6.2831853, sa, ca);
    float2 r0 = float2(ca * uv.x - sa * uv.y, sa * uv.x + ca * uv.y) * freq + h0.xy;
    sincos(h1.z * 6.2831853, sa, ca);
    float2 r1 = float2(ca * uv.x - sa * uv.y, sa * uv.x + ca * uv.y) * freq + h1.xy;
    sincos(h2.z * 6.2831853, sa, ca);
    float2 r2 = float2(ca * uv.x - sa * uv.y, sa * uv.x + ca * uv.y) * freq + h2.xy;

    return tex.SampleLevel(smp, r0, 0.0) * bary.x
         + tex.SampleLevel(smp, r1, 0.0) * bary.y
         + tex.SampleLevel(smp, r2, 0.0) * bary.z;
}

// Same as RwgSampleFrostNoTile but rotates CoverLut .gb slope vectors back by -a before blending
// so specular glints and HDR frosted refraction stay 100% physically aligned.
// CoverLut channels: .r = crystal density, .gb = normal slope [0..1]->[-1..1], .a = sparkle grain.
float4 RwgSampleFrostNoTileNormal(Texture2D<float4> tex, SamplerState smp, float2 uv, float freq)
{
    float2 p = uv * freq;
    float2 pi = floor(p);
    float2 pf = p - pi;

    float2 i0 = pi;
    float2 i1 = pi + (pf.x > pf.y ? float2(1.0, 0.0) : float2(0.0, 1.0));
    float2 i2 = pi + 1.0;

    float3 bary = pf.x > pf.y
        ? float3(1.0 - pf.x, pf.x - pf.y, pf.y)
        : float3(1.0 - pf.y, pf.y - pf.x, pf.x);
    bary = bary * bary; bary = bary * bary;
    bary /= (bary.x + bary.y + bary.z);

    float3 h0 = rwg_hash32(i0 + 0.5);
    float3 h1 = rwg_hash32(i1 + 0.5);
    float3 h2 = rwg_hash32(i2 + 0.5);

    float4 result = (float4)0;
    float sa, ca;

    sincos(h0.z * 6.2831853, sa, ca);
    float4 s0 = tex.SampleLevel(smp, float2(ca * uv.x - sa * uv.y, sa * uv.x + ca * uv.y) * freq + h0.xy, 0.0);
    float2 sl0 = s0.gb * 2.0 - 1.0;
    s0.g = ( ca * sl0.x + sa * sl0.y) * 0.5 + 0.5;
    s0.b = (-sa * sl0.x + ca * sl0.y) * 0.5 + 0.5;
    result += s0 * bary.x;

    sincos(h1.z * 6.2831853, sa, ca);
    float4 s1 = tex.SampleLevel(smp, float2(ca * uv.x - sa * uv.y, sa * uv.x + ca * uv.y) * freq + h1.xy, 0.0);
    float2 sl1 = s1.gb * 2.0 - 1.0;
    s1.g = ( ca * sl1.x + sa * sl1.y) * 0.5 + 0.5;
    s1.b = (-sa * sl1.x + ca * sl1.y) * 0.5 + 0.5;
    result += s1 * bary.y;

    sincos(h2.z * 6.2831853, sa, ca);
    float4 s2 = tex.SampleLevel(smp, float2(ca * uv.x - sa * uv.y, sa * uv.x + ca * uv.y) * freq + h2.xy, 0.0);
    float2 sl2 = s2.gb * 2.0 - 1.0;
    s2.g = ( ca * sl2.x + sa * sl2.y) * 0.5 + 0.5;
    s2.b = (-sa * sl2.x + ca * sl2.y) * 0.5 + 0.5;
    result += s2 * bary.z;

    return result;
}

bool rwg_LookupRoomCellInGrid(int g, int cx, int cy, int cz)
{
    static const int HeaderSize = 7;
    static const int CellsOffset = 1 + 16 * HeaderSize;

    int hBase = 1 + g * HeaderSize;
    float4 minV = RwgRoomMaskBuf[hBase + 4];
    float4 maxV = RwgRoomMaskBuf[hBase + 5];
    if (cx < (int)minV.x || cx > (int)maxV.x ||
        cy < (int)minV.y || cy > (int)maxV.y ||
        cz < (int)minV.z || cz > (int)maxV.z)
        return false;

    int start = (int)minV.w;
    int count = (int)maxV.w;
    int lo = 0;
    int hi = count - 1;
    [loop]
    for (int iter = 0; iter < 16; iter++)
    {
        if (lo > hi) break;
        int mid = (lo + hi) >> 1;
        float4 cell = RwgRoomMaskBuf[CellsOffset + start + mid];
        int mx = (int)cell.x;
        int my = (int)cell.y;
        int mz = (int)cell.z;
        if (cx == mx && cy == my && cz == mz)
            return true;

        bool less = (cx < mx) || (cx == mx && (cy < my || (cy == my && cz < mz)));
        if (less) hi = mid - 1;
        else lo = mid + 1;
    }
    return false;
}

bool rwg_IsPointInRoom(float3 testPos)
{
    int gridCount = min((int)rwg_e2Rooms.w, 16);
    if (gridCount <= 0)
        return false;

    static const int HeaderSize = 7;
    [loop]
    for (int g = 0; g < gridCount; g++)
    {
        int hBase = 1 + g * HeaderSize;
        float4 h6 = RwgRoomMaskBuf[hBase + 6];
        float3 bd = testPos - h6.xyz;
        if (dot(bd, bd) > h6.w)
            continue;

        float4 h0 = RwgRoomMaskBuf[hBase + 0];
        float3 ax = RwgRoomMaskBuf[hBase + 1].xyz;
        float3 ay = RwgRoomMaskBuf[hBase + 2].xyz;
        float3 az = RwgRoomMaskBuf[hBase + 3].xyz;
        float3 rel = testPos - h0.xyz;
        float invS = h0.w;

        int cx = (int)floor(dot(rel, ax) * invS + 0.5);
        int cy = (int)floor(dot(rel, ay) * invS + 0.5);
        int cz = (int)floor(dot(rel, az) * invS + 0.5);

        if (rwg_LookupRoomCellInGrid(g, cx, cy, cz))
            return true;
    }
    return false;
}

// Overhead roof shelter check for glass: requires a genuine overhead roof >= 1.65..3.0 m above the
// glass pixel (so a cockpit's own top frame/bezel 0.4..1.0 m above never casts a fake dry band on the windshield!).
float rwg_SampleRoofShelter(float3 posW)
{
    if (rwg_lods1.z < 0.5)
        return 0.0;

    float du = dot(posW, rwg_roofE1.xyz);
    float dv = dot(posW, rwg_roofE2.xyz);
    float2 roofUv = float2(rwg_offsets.z + du, rwg_offsets.w + dv) * rwg_e1Roof.w;
    if (roofUv.x <= 0.01 || roofUv.x >= 0.99 || roofUv.y <= 0.01 || roofUv.y >= 0.99)
        return 0.0;

    float2 texel = roofUv * 128.0 - 0.5;
    int2 c0 = clamp((int2)floor(texel), int2(0, 0), int2(127, 127));
    int2 c1 = min(c0 + int2(1, 1), int2(127, 127));
    float2 f = frac(texel);

    float h00 = RwgRoofHeightTex.Load(int3(c0.x, c0.y, 0));
    float h10 = RwgRoofHeightTex.Load(int3(c1.x, c0.y, 0));
    float h01 = RwgRoofHeightTex.Load(int3(c0.x, c1.y, 0));
    float h11 = RwgRoofHeightTex.Load(int3(c1.x, c1.y, 0));

    float pixelAlt = rwg_roofUpAlt.w + dot(posW, rwg_roofUpAlt.xyz);
    float s00 = h00 > -1e5 ? smoothstep(1.65, 3.00, h00 - pixelAlt) : 0.0;
    float s10 = h10 > -1e5 ? smoothstep(1.65, 3.00, h10 - pixelAlt) : 0.0;
    float s01 = h01 > -1e5 ? smoothstep(1.65, 3.00, h01 - pixelAlt) : 0.0;
    float s11 = h11 > -1e5 ? smoothstep(1.65, 3.00, h11 - pixelAlt) : 0.0;

    return lerp(lerp(s00, s10, f.x), lerp(s01, s11, f.x), f.y);
}

// Fixed meandering capillary path along a pane column (function of y & seed ONLY — NEVER oscillates sideways in time!)
float rwg_MeanderPathX(float y, float3 rnd)
{
    return (rnd.x - 0.5) * 0.34
         + sin(y * 7.8 + rnd.x * 19.3) * 0.14
         + sin(y * 16.5 + rnd.y * 13.7) * 0.055
         + sin(y * 29.3 + rnd.z * 11.1) * 0.020;
}

// Exact analytic polynomial smooth-min merge for two droplets (rhoA, dirA) and (rhoB, dirB)
void rwg_SminMerge(inout float rhoA, inout float2 dirA, float rhoB, float2 dirB, float k)
{
    float h = saturate(0.5 + 0.5 * (rhoB - rhoA) / k);
    rhoA = lerp(rhoB, rhoA, h) - k * h * (1.0 - h);
    dirA = lerp(dirB, dirA, h);
}

// ---------------------------------------------------------------------------
// Layer C: Rigid-Grid 3x3 Furmidge (1962) + Kaneda (1999) Coalescence & Gravity-Vector Sliding
//   - Operates 100% in rigid mesh UV (ZERO coordinate rotation/twitch when ship or rover rolls/pitches!)
//   - Furmidge (1962) contact-angle hysteresis: critical radius R_c ~ 1 / sqrt(sin(alpha)),
//     terminal velocity v ~ (R^3 * sin(alpha) - R * R_c^2) / R -> small drops stay pinned,
//     medium drops creep slowly, heavy coalesced drops race visibly faster along live flowDown2D!
//   - Kaneda (1999) coalescence: feeder drop swells & fuses via smin into anchor drop ->
//     R_new = (R1^3 + R2^3)^(1/3) breaks R_c -> slides along live flowDown2D with perpendicular
//     surface-affinity meandering, absorbing a pinned collector bead ahead and pulling a delicate
//     sinuous capillary rivulet + pinned tear-off micro-beads!
// Returns float4(domeDirU, domeDirV, rho, wipeMask) in rigid mesh-UV tangent space.
// ---------------------------------------------------------------------------
float4 rwg_FurmidgeSlideLayer(
    float2 rigidUv,
    float cellScale,
    float2 flowDown2D,
    float2 flowRight2D,
    float timeSec,
    float seedOffset,
    float slopeGravity,
    float airTilt,
    float rainFill,
    float pxSize,
    float rivuletChance,
    out float maskOut,
    out float sizeOut)
{
    float nyquist = smoothstep(0.95, 0.22, pxSize * cellScale);
    if (nyquist <= 0.002)
    {
        maskOut = 0.0;
        sizeOut = 0.0;
        return float4(0.0, 0.0, 1.0, 0.0);
    }

    float2 p = rigidUv * cellScale;
    float2 baseCell = floor(p);

    // Physical Furmidge driving force sin(alpha) + aerodynamic slipstream
    float effSlope = saturate(smoothstep(0.14, 0.65, slopeGravity) + airTilt * 1.15);
    // Furmidge critical radius R_c ~ 1 / sqrt(sin(alpha)) in cell units
    float rCrit = 0.145 / sqrt(max(effSlope, 0.06));

    float bestRho = 2.0;
    float2 bestDir = float2(0.0, 0.0);
    float bestEnv = 0.0;
    float bestSize = 0.0;
    float wipeAccum = 0.0;

    [loop]
    for (int oy = -1; oy <= 1; oy++)
    {
        [loop]
        for (int ox = -1; ox <= 1; ox++)
        {
            float2 cid = baseCell + float2((float)ox, (float)oy);
            float3 rnd = rwg_hash32(cid + seedOffset);
            float active = step(lerp(0.68, 0.18, rainFill), rnd.x);
            if (active < 0.5)
                continue;

            // Drop's rigid anchor point inside its mesh cell
            float2 anchor = cid + 0.5 + (rnd.xy - 0.5) * 0.52;
            float2 relAnchor = p - anchor;

            // Quick reject if pixel is completely outside this cell's sliding footprint along flowDown2D
            float projAlong = dot(relAnchor, flowDown2D);
            float projAcross = dot(relAnchor, flowRight2D);
            if (projAlong < -0.42 || projAlong > 1.38 || abs(projAcross) > 0.52)
                continue;

            // Skewed physical drop size (0.11..0.24 cell units): small drops stay pinned, larger drops break R_c!
            float sizeRand = rnd.z * rnd.z;
            float baseR = (0.115 + 0.115 * sizeRand) * lerp(0.82, 1.06, rainFill);

            // Furmidge mass-dependent excess driving force -> big drops slide MUCH faster than medium drops!
            float mergedR = baseR * 1.18; // (1 + 0.65^3)^(1/3) ~ 1.18 volume conservation on coalescence
            float excessForce = max(0.0, mergedR * mergedR * mergedR * effSlope - mergedR * rCrit * rCrit * 0.35);
            float dropSpeed = clamp((excessForce / max(mergedR, 0.05)) * 18.0, 0.0, 1.25);

            // Cadence scales physically with Furmidge terminal velocity!
            float cycleRate = 0.07 + 0.24 * dropSpeed + 0.04 * rnd.y;
            float u = frac(timeSec * cycleRate + rnd.x * 2.13 + rnd.y * 1.37 + rnd.z * 0.71);
            float lifeEnv = smoothstep(0.0, 0.07, u) * (1.0 - smoothstep(0.88, 1.0, u));
            if (lifeEnv <= 0.005)
                continue;

            // Stage 1-2: Anchor & feeder swell and coalesce via smin
            float grow1 = smoothstep(0.00, 0.26, u);
            float grow2 = smoothstep(0.05, 0.28, u);
            float mergeT = smoothstep(0.20, 0.36, u);
            float mergedDone = smoothstep(0.34, 0.40, u);

            // Stage 3: Furmidge mass-dependent run distance along LIVE gravity vector flowDown2D!
            float runT = saturate((u - 0.36) / 0.54);
            float maxTravel = min(1.32, 0.24 + 1.12 * saturate(dropSpeed * 1.25)) * step(0.04, dropSpeed);
            float stickSlip = pow(runT, 1.32) + 0.024 * sin(runT * 12.56637) * (1.0 - runT);
            float travel = maxTravel * saturate(stickSlip);

            // Fixed meandering affinity function of travel distance & cell seed (NEVER oscillates sideways in time!)
            float meanderHead = sin(travel * 7.5 + rnd.x * 19.3) * 0.085 + sin(travel * 15.2 + rnd.y * 11.7) * 0.032;
            float meanderHere = sin(saturate(projAlong) * 7.5 + rnd.x * 19.3) * 0.085 + sin(saturate(projAlong) * 15.2 + rnd.y * 11.7) * 0.032;

            // Pinned collector bead ahead along path (eaten & increases drop volume!)
            float nodePos = maxTravel * (0.48 + 0.16 * rnd.y);
            float eaten = smoothstep(nodePos - 0.05, nodePos + 0.03, travel) * step(0.18, maxTravel);

            float rHead = baseR * lerp(0.48, 0.86, grow1);
            rHead = lerp(rHead, mergedR, mergeT);
            rHead *= (1.0 + 0.12 * eaten);

            // 1. Primary teardrop head
            float dAlong = projAlong - travel;
            float dAcross = projAcross - meanderHead;
            float moveElong = lerp(0.96, 0.70, saturate(runT * 2.2) * step(0.08, maxTravel));
            float taper = lerp(0.85, 1.12, smoothstep(-rHead * 1.1, rHead * 0.9, dAlong));
            float2 dHead = float2(dAcross / taper, dAlong * moveElong);
            float angH = atan2(dHead.y, dHead.x);
            float effRH = max(rHead * (1.0 + 0.07 * sin(angH * 2.0 + rnd.z * 12.56) + 0.04 * sin(angH * 3.0 + rnd.x * 9.42)), 1e-4);
            float rhoC = length(dHead) / effRH;
            float2 dirFlow = length(dHead) > 1e-5 ? (dHead / effRH) : float2(0.0, 0.0);

            // 2. Feeder bead visibly coalescing into anchor during Stage 1-2
            if (mergedDone < 0.99 && grow2 > 0.01)
            {
                float sideSign = (rnd.z > 0.5) ? 1.0 : -1.0;
                float fOffAcross = sideSign * (baseR * 1.15) * (1.0 - mergeT * mergeT);
                float fOffAlong = -(baseR * 0.35) * (1.0 - mergeT * mergeT);
                float2 dFeed = float2(projAcross - fOffAcross, projAlong - fOffAlong);
                float rFeed = baseR * 0.68 * grow2 * (1.0 - mergedDone);
                if (rFeed > 0.008)
                {
                    float rhoF = length(dFeed) / rFeed;
                    float2 dirF = length(dFeed) > 1e-5 ? (dFeed / rFeed) : float2(0.0, 0.0);
                    rwg_SminMerge(rhoC, dirFlow, rhoF, dirF, 0.28);
                }
            }

            // 3. Pinned collector drop waiting ahead on path until absorbed
            float remainCol = (1.0 - eaten) * smoothstep(0.03, 0.18, u) * step(0.18, maxTravel);
            if (remainCol > 0.02)
            {
                float nodeMeander = sin(nodePos * 7.5 + rnd.x * 19.3) * 0.085 + sin(nodePos * 15.2 + rnd.y * 11.7) * 0.032;
                float2 dNode = float2(projAcross - nodeMeander, projAlong - nodePos);
                float rNode = baseR * (0.56 + 0.18 * rnd.y) * remainCol;
                float rhoN = length(dNode) / max(rNode, 1e-4);
                float2 dirN = length(dNode) > 1e-5 ? (dNode / max(rNode, 1e-4)) : float2(0.0, 0.0);
                rwg_SminMerge(rhoC, dirFlow, rhoN, dirN, 0.24);
            }

            // 4. Delicate sinuous capillary rivulet tail + pinned tear-off micro-beads behind moving drops
            float inTrack = smoothstep(-0.02, 0.03, projAlong) * (1.0 - smoothstep(travel, travel + 0.04, projAlong));
            float distBehind = saturate((travel - projAlong) / max(travel + 0.08, 0.08));
            float trailLife = (1.0 - distBehind * 0.50) * inTrack * smoothstep(0.04, 0.18, travel) * lifeEnv;
            float dxTail = projAcross - meanderHere;

            float isRiv = step(1.0 - rivuletChance * lerp(0.68, 1.25, rainFill), rnd.z);
            if (isRiv > 0.5 && trailLife > 0.03)
            {
                float pinch = 0.5 + 0.5 * sin(projAlong * 22.0 + rnd.x * 13.1) * cos(projAlong * 9.5 + rnd.z * 8.7);
                float tailW = (0.048 + 0.042 * pinch) * (1.0 - distBehind * 0.34) * lerp(0.84, 1.18, rainFill);
                float rhoTail = abs(dxTail) / max(tailW, 1e-4);
                float2 dirTail = float2(clamp(dxTail / max(tailW, 1e-4), -1.0, 1.0), -0.10 * (1.0 - saturate(rhoTail)));
                rwg_SminMerge(rhoC, dirFlow, rhoTail, dirTail, 0.28);
            }

            if (trailLife > 0.03)
            {
                float pinSub = 7.5;
                float pinCell = floor(projAlong * pinSub);
                float pinFrac = frac(projAlong * pinSub) - 0.5;
                float2 pinRnd = rwg_hash22(float2(cid.x * 3.1 + cid.y * 7.3 + seedOffset, pinCell));
                float2 dPin = float2(dxTail + (pinRnd.y - 0.5) * 0.024, pinFrac / pinSub);
                float rPin = (0.032 + 0.026 * pinRnd.x) * step(0.38, pinRnd.x);
                if (rPin > 1e-4)
                {
                    float rhoPin = length(dPin) / rPin;
                    if (rhoPin < rhoC)
                    {
                        rhoC = rhoPin;
                        dirFlow = dPin / rPin;
                    }
                }
            }

            wipeAccum = max(wipeAccum, smoothstep(0.18, 0.035, abs(dxTail)) * trailLife);

            if (rhoC < bestRho)
            {
                bestRho = rhoC;
                // Convert flow-aligned gradient back to rigid mesh-UV space
                bestDir = flowRight2D * dirFlow.x + flowDown2D * dirFlow.y;
                bestEnv = lifeEnv;
                bestSize = saturate(rHead * 4.2);
            }
        }
    }

    float aa = clamp(fwidth(bestRho) * 1.15, 0.035, 0.42);
    maskOut = (1.0 - smoothstep(1.0 - aa, 1.0, bestRho)) * bestEnv * nyquist;
    sizeOut = bestSize;
    return float4(bestDir.x, bestDir.y, saturate(bestRho), wipeAccum);
}

// ---------------------------------------------------------------------------
// Layer B: 2x2 Smooth-Min Coalescing Organic Millimeter Beads (100% Rigidly Anchored to Mesh UV!)
// Neighboring beads grow & visibly fuse across cell edges via exact analytic smin -> zero clipping!
// ---------------------------------------------------------------------------
float4 rwg_CoalescedBlobLayer(float2 uv, float scale, float timeSec, float seedOffset, float density, float flatBoost, float pxSize, out float maskOut)
{
    float2 p = uv * scale;
    float2 baseCell = floor(p - 0.5);

    float dMin = 2.0;
    float2 gradMin = float2(0.0, 0.0);
    float k = lerp(0.10, 0.16, flatBoost);
    float maxR = 0.001;

    [unroll]
    for (int oy = 0; oy <= 1; oy++)
    {
        [unroll]
        for (int ox = 0; ox <= 1; ox++)
        {
            float2 cid = baseCell + float2((float)ox, (float)oy);
            float3 rnd = rwg_hash32(cid + seedOffset);
            float active = step(lerp(0.60, 0.16, density), rnd.x);
            if (active < 0.5)
                continue;

            float life = frac(timeSec * (0.04 + 0.045 * rnd.y) + rnd.x * 3.17 + rnd.z * 2.13);
            float swell = smoothstep(0.0, 0.24, life) * (1.0 - smoothstep(0.88, 1.0, life));

            float2 center = cid + 0.5 + (rnd.xy - 0.5) * 0.56;
            float2 d = p - center;

            float r = (0.11 + 0.125 * rnd.z * rnd.z) * lerp(0.42, 1.0, swell) * lerp(0.88, 1.18, flatBoost);
            float lenD = length(d);
            float ang = atan2(d.y, d.x);

            float lobe = 1.0
                + 0.13 * sin(ang * 2.0 + rnd.x * 12.566)
                + 0.09 * sin(ang * 3.0 - rnd.y * 18.849)
                + 0.05 * sin(ang * 4.0 + rnd.z * 25.132);
            float effR = max(r * lobe, 0.002);

            float sd = lenD - effR;
            float2 g = lenD > 1e-5 ? (d / effR) : float2(0.0, 0.0);

            float h = saturate(0.5 + 0.5 * (sd - dMin) / k);
            dMin = lerp(sd, dMin, h) - k * h * (1.0 - h);
            gradMin = lerp(g, gradMin, h);
            maxR = max(maxR, lerp(effR, maxR, h));
        }
    }

    float inside = saturate(-dMin / max(maxR * 0.92, 0.04));
    float rho = saturate(1.0 - inside);
    float aa = clamp(max(fwidth(dMin), pxSize * scale * 1.15) * 1.25, 0.010, 0.14);
    float m = 1.0 - smoothstep(-aa, aa * 0.35, dMin);
    float nyquist = smoothstep(0.95, 0.25, pxSize * scale);
    maskOut = m * nyquist;
    return float4(gradMin.x, gradMin.y, rho, maxR);
}

// ---------------------------------------------------------------------------
// Layer A: Dense Multi-Scale Crisp Millimeter Micro-Condensation Beads (100% Rigidly Anchored!)
// ---------------------------------------------------------------------------
float4 rwg_MicroBeadOctave(float2 uv, float scale, float timeSec, float seedOffset, float density, float pxSize, out float maskOut)
{
    float2 p = uv * scale;
    float2 cid = floor(p);
    float2 local = frac(p) - 0.5;
    float3 rnd = rwg_hash32(cid + seedOffset);

    float active = step(lerp(0.56, 0.08, density), rnd.x);
    float life = frac(timeSec * (0.055 + 0.065 * rnd.y) + rnd.x * 4.71 + rnd.z * 2.39);
    float swell = smoothstep(0.0, 0.18, life) * (1.0 - smoothstep(0.90, 1.0, life)) * active;

    float r = (0.105 + 0.135 * rnd.z * rnd.z) * lerp(0.55, 1.0, swell);
    float maxJ = max(0.45 - r, 0.02);
    float2 pos = (rnd.xy - 0.5) * (2.0 * maxJ);
    float2 d = local - pos;

    float lenD = length(d);
    float ang = atan2(d.y, d.x);
    float effR = max(r * (1.0 + 0.06 * sin(ang * 2.0 + rnd.z * 12.56)), 1e-4);
    float rho = lenD / effR;
    float2 domeDir = lenD > 1e-5 ? (d / effR) : float2(0.0, 0.0);

    float aa = clamp(fwidth(rho) * 1.15, 0.04, 0.42);
    float nyquist = smoothstep(0.85, 0.22, pxSize * scale);
    maskOut = (1.0 - smoothstep(1.0 - aa, 1.0, rho)) * step(0.05, swell) * nyquist;
    return float4(domeDir.x, domeDir.y, saturate(rho), r);
}

void RevaleApplyWorldGlassWeather(
    float3 posW,
    float3 screenPos,
    float2 meshUv,
    float3 viewVector,
    inout float3 glassNormal,
    out float glossAdd,
    out float3 dropRgb,
    out float dropMask,
    out float3 overlayRgb,
    out float overlayA,
    out bool debugActive)
{
    glossAdd = 0.0;
    dropRgb = float3(0.0, 0.0, 0.0);
    dropMask = 0.0;
    overlayRgb = float3(0.0, 0.0, 0.0);
    overlayA = 0.0;
    debugActive = false;

    bool isDebug = (abs(rwg_windDbg.w - 11.0) < 0.5);
    float glassScale = rwg_precipParams1.y;
    if (!isDebug && (glassScale <= 0.001 || rwg_planetCtr.w < 0.5))
        return;

    // Dedicated ~5-second glass rain evaporation channel packed into rwg_lightCol[1].w
    // and dedicated ~10s build / 12s defrost glass frost channel packed into rwg_lightCol[3].w
    // (decoupled from slow 320s terrain Wetness and 60s/380s terrain Snow!).
    float rainChannel = saturate(rwg_lightCol[1].w);
    float inClosedCockpit = rwg_lightCol[2].w > 0.5 ? 1.0 : 0.0;
    float snowChannel = saturate(rwg_lightCol[3].w);
    float dustChannel = rwg_solid.y;
    float ashChannel = rwg_solid.z;
    if (!isDebug && max(max(rainChannel, snowChannel), max(dustChannel, ashChannel)) <= 0.001)
        return;

    float dist = length(posW);
    float distFade = 1.0 - smoothstep(120.0, 200.0, dist);
    if (!isDebug && distFade <= 0.001)
        return;

    float nLenSq = dot(glassNormal, glassNormal);
    float3 faceN = nLenSq > 1e-6 ? glassNormal * rsqrt(nLenSq) : float3(0.0, 1.0, 0.0);

    float3 pUp = rwg_upAlt.xyz;
    if (rwg_planetCtr.w > 0.5)
    {
        float3 radial = posW - rwg_planetCtr.xyz;
        float rSq = dot(radial, radial);
        if (rSq > 1.0)
            pUp = radial * rsqrt(rSq);
    }

    // 6-probe exterior vs interior masking (+/-0.35 m near, +/-0.90 m mid & +/-1.45 m far):
    // - True interior glass divider between airtight rooms (>=2.5 m cell each side) is enclosed CONTINUOUSLY at
    //   0.35 m, 0.90 m AND 1.45 m on both sides -> 100% dry!
    // - Sloped small-grid (3x4x4) AND large-grid (2.5 m) cockpit windshields exit into outdoor air
    //   at 1.45 m outward -> 100% properly classified as exterior exposed with ZERO fake clear band!
    // - A3 small-grid guard: at 0.5 m/cell, +/-1.45 m spans 2.9 cells, so a canopy pane with ANOTHER sealed
    //   compartment ~3 cells beyond the hull (nose bay, hinged subgrid, docked ship) used to satisfy the old
    //   near+far pair across an outdoor gap and get misread as an interior divider. The mid probe requires the
    //   room to be CONTINUOUS across the span, so an exterior canopy pane can never be classified as interior.
    float3 posPlusNear  = posW + faceN * 0.35;
    float3 posMinusNear = posW - faceN * 0.35;
    float3 posPlusMid   = posW + faceN * 0.90;
    float3 posMinusMid  = posW - faceN * 0.90;
    float3 posPlusFar   = posW + faceN * 1.45;
    float3 posMinusFar  = posW - faceN * 1.45;

    bool enclosedPlus  = rwg_IsPointInRoom(posPlusNear)  && rwg_IsPointInRoom(posPlusMid)  && rwg_IsPointInRoom(posPlusFar);
    bool enclosedMinus = rwg_IsPointInRoom(posMinusNear) && rwg_IsPointInRoom(posMinusMid) && rwg_IsPointInRoom(posMinusFar);

    float exposure = 1.0;
    if (enclosedPlus && enclosedMinus)
    {
        // Interior glass partition between two airtight rooms (or cockpit inside airtight hangar) -> 100% dry
        exposure = 0.0;
    }
    else if (enclosedPlus || enclosedMinus)
    {
        // Exterior boundary window / skylight / cockpit canopy: probe roof shelter 1.05m outward (clear of own frame!)
        float3 posExt = enclosedPlus ? posMinusFar : posPlusFar;
        float3 extN = enclosedPlus ? -faceN : faceN;
        float roofSh = rwg_SampleRoofShelter(posExt);
        float vertFactor = 1.0 - saturate(abs(dot(extN, pUp)));
        float windCatch = saturate(dot(rwg_windDbg.xyz, -extN)) * vertFactor;
        exposure = saturate(1.0 - roofSh);
        if (roofSh > 0.05 && roofSh < 0.95)
            exposure = saturate(exposure + (1.0 - roofSh) * 0.18 * windCatch);
    }
    else
    {
        // Unpressurized exterior glass (open skylight, railing, rover buggy canopy): clear of own bezel at 1.05m
        float roofPlus = rwg_SampleRoofShelter(posPlusFar);
        float roofMinus = rwg_SampleRoofShelter(posMinusFar);
        float roofSh = min(roofPlus, roofMinus);
        exposure = saturate(1.0 - roofSh);
    }

    if (isDebug)
    {
        debugActive = true;
        if (exposure > 0.5)
        {
            overlayRgb = float3(0.05, 0.95, 1.0);
            overlayA = 0.65;
        }
        else if (exposure < 0.1)
        {
            overlayRgb = float3(0.05, 0.45, 0.10);
            overlayA = 0.55;
        }
        else
        {
            overlayRgb = float3(1.0, 0.85, 0.10);
            overlayA = 0.60;
        }
        return;
    }

    exposure *= distFade;
    if (exposure <= 0.001)
        return;

    // -----------------------------------------------------------------------
    // Rigid Mesh-UV Physical Meter Anchoring via Local Jacobian (ddx / ddy)
    // Eliminates world-space swimming & 2048m lever-arm twitch on moving/rotating rovers & ships!
    // -----------------------------------------------------------------------
    float3 dPosX = ddx(posW);
    float3 dPosY = ddy(posW);
    float2 dUvX  = ddx(meshUv);
    float2 dUvY  = ddy(meshUv);
    float det = dUvX.x * dUvY.y - dUvX.y * dUvY.x;

    // Screen-space orthonormal basis for convex-lens refraction (immune to looking straight down or roll!)
    float3 sRightRaw = dPosX - viewVector * dot(dPosX, viewVector);
    float3 sDownRaw  = dPosY - viewVector * dot(dPosY, viewVector);
    float sRLen = dot(sRightRaw, sRightRaw);
    float sDLen = dot(sDownRaw, sDownRaw);

    // Local gravity tangent on the glass pane
    float3 downProj = (-pUp) - faceN * dot(-pUp, faceN);
    float downLenSq = dot(downProj, downProj);
    float slopeGravity = downLenSq > 1e-4 ? saturate(sqrt(downLenSq)) : 0.0;
    float3 tDownGrav;
    if (downLenSq > 1e-4)
    {
        tDownGrav = downProj * rsqrt(downLenSq);
    }
    else
    {
        float3 refAxis = abs(faceN.y) < 0.9 ? float3(0.0, 1.0, 0.0) : float3(1.0, 0.0, 0.0);
        tDownGrav = normalize(cross(refAxis, faceN));
    }
    float3 tRightGrav = normalize(cross(faceN, tDownGrav));

    float3 uAxisW;
    float3 vAxisW;
    float2 rigidMetersUv;
    float pxSize;

    // Check if meshUv has a clean non-degenerate Jacobian (true for all SE windows, skylights & cockpits)
    if (abs(det) > 1e-10)
    {
        float invDet = 1.0 / det;
        float3 Tu = ( dPosX * dUvY.y - dPosY * dUvX.y) * invDet;
        float3 Tv = (-dPosX * dUvY.x + dPosY * dUvX.x) * invDet;
        float lenU = length(Tu);
        float lenV = length(Tv);

        if (lenU > 0.02 && lenU < 64.0 && lenV > 0.02 && lenV < 64.0)
        {
            uAxisW = Tu / lenU;
            vAxisW = Tv / lenV;
            // Rigidly glued to the window's own mesh surface in physical meters!
            // Keep coordinates local near (0..~2m) using frac-free continuous meshUv * physical meter span.
            rigidMetersUv = float2(meshUv.x * lenU, meshUv.y * lenV);
            pxSize = max(length(dPosX), length(dPosY));
        }
        else
        {
            float3 posAnchor = posW + rwg_camAnchor.xyz;
            uAxisW = tRightGrav;
            vAxisW = tDownGrav;
            rigidMetersUv = float2(dot(posAnchor, uAxisW), dot(posAnchor, vAxisW));
            pxSize = max(length(dPosX), length(dPosY));
        }
    }
    else
    {
        float3 posAnchor = posW + rwg_camAnchor.xyz;
        uAxisW = tRightGrav;
        vAxisW = tDownGrav;
        rigidMetersUv = float2(dot(posAnchor, uAxisW), dot(posAnchor, vAxisW));
        pxSize = max(length(dPosX), length(dPosY));
    }

    pxSize = clamp(pxSize, 0.0002, 0.25);

    float3 sRight = sRLen > 1e-10 ? (sRightRaw * rsqrt(sRLen)) : tRightGrav;
    float3 sDown  = sDLen > 1e-10 ? (sDownRaw  * rsqrt(sDLen)) : tDownGrav;

    float timeSec = rwg_solid.w;
    float rainAmt = saturate(rainChannel * glassScale) * exposure;
    float snowAmt = saturate(snowChannel * glassScale) * exposure;
    float dustAmt = saturate(dustChannel * glassScale) * exposure;
    float ashAmt  = saturate(ashChannel  * glassScale) * exposure;

    float3 perturbedN = faceN;

    // --- 1. Rain / Thunderstorm / Hail: True Millimeter Cockpit Drops + Rigid Furmidge Gravity Sliding ---
    if (rainAmt > 0.002)
    {
        // Physical contact-angle hysteresis deadband: nearly-horizontal glass (tilt < ~11 deg, sin(alpha) < 0.20)
        // never slides due to tiny triangle-normal or planet-curvature differences -> 100% seamless across split quads!
        float flatBoost = 1.0 - smoothstep(0.14, 0.34, slopeGravity);
        float gravRun = smoothstep(0.20, 0.56, slopeGravity);

        // High-speed aerodynamic airflow (> 8 m/s = ~29 km/h) smoothly bends drops across flying canopies,
        // while parked/slow rovers, wheel suspension bumps, and gyro taps produce ZERO velocity twitch!
        float3 shipAir = -rwg_camVelMeta.xyz;
        float3 airOnPane = shipAir - faceN * dot(shipAir, faceN);
        float airMag = length(airOnPane);
        float airTilt = smoothstep(8.0, 32.0, airMag);
        float3 airDirW = airMag > 1e-3 ? (airOnPane / airMag) : float3(0.0, 0.0, 0.0);

        float3 flowForceW = tDownGrav * max(gravRun, 0.05) + airDirW * (1.25 * airTilt);
        float2 flowInMesh = float2(dot(flowForceW, uAxisW), dot(flowForceW, vAxisW));
        float fmLen = length(flowInMesh);
        float2 flowDown2D = fmLen > 1e-4 ? (flowInMesh / fmLen) : float2(0.0, 1.0);
        float2 flowRight2D = float2(flowDown2D.y, -flowDown2D.x);

        // Disable directional rivulet sliding on stationary flat horizontal panes so two-triangle quads never show a seam
        float rivEnable = saturate(smoothstep(0.15, 0.32, slopeGravity) + airTilt);

        // Close-up / Cockpit physical millimeter scale (~5x smaller than before: 2..4 mm drops at 0.45 m viewing distance!)
        //   - Layer C1 (48/m): Furmidge coalescing & mass-dependent sliding drops + occasional delicate rivulets
        //   - Layer C2 (76/m): Finer secondary Furmidge sliding beads (smaller -> creep slower!)
        //   - Layer B  (96/m): 2x2 smooth-min coalescing organic millimeter beads
        //   - Layer A  (175/m & 265/m): Ultra-fine crisp micro-condensation
        // Plus a far-window architectural octave (18/m & 34/m) blended strictly by OPACITY beyond 2.0..4.2 m
        // when outside a closed cockpit (ZERO UV scaling -> ZERO zoom/swim!).
        float farWindowBlend = smoothstep(2.0, 4.2, dist) * (1.0 - inClosedCockpit);

        float mRiv1 = 0.0, szRiv1 = 0.0;
        float mRiv2 = 0.0, szRiv2 = 0.0;
        float mRivFar = 0.0, szRivFar = 0.0;
        float4 riv1 = float4(0.0, 0.0, 1.0, 0.0);
        float4 riv2 = float4(0.0, 0.0, 1.0, 0.0);
        float4 rivFar = float4(0.0, 0.0, 1.0, 0.0);

        if (rivEnable > 0.005)
        {
            riv1 = rwg_FurmidgeSlideLayer(rigidMetersUv, 48.0, flowDown2D, flowRight2D, timeSec, 0.0, slopeGravity, airTilt, rainAmt, pxSize, 0.52, mRiv1, szRiv1);
            riv2 = rwg_FurmidgeSlideLayer(rigidMetersUv + float2(0.31, 0.47), 76.0, flowDown2D, flowRight2D, timeSec, 19.7, slopeGravity, airTilt, rainAmt, pxSize, 0.28, mRiv2, szRiv2);
            mRiv1 *= rivEnable;
            mRiv2 *= rivEnable;

            if (farWindowBlend > 0.01)
            {
                rivFar = rwg_FurmidgeSlideLayer(rigidMetersUv + float2(0.19, 0.61), 18.0, flowDown2D, flowRight2D, timeSec, 37.3, slopeGravity, airTilt, rainAmt, pxSize, 0.55, mRivFar, szRivFar);
                mRivFar *= rivEnable * farWindowBlend;
            }
        }
        float wipe = saturate(max(max(riv1.w, riv2.w), rivFar.w * farWindowBlend) * rivEnable);

        // Layer B: 2x2 smooth-min coalescing organic millimeter beads (100% rigidly anchored in mesh UV!)
        float mBlob = 0.0;
        float4 blob = rwg_CoalescedBlobLayer(rigidMetersUv + float2(0.17, 0.31), 96.0, timeSec, 41.3, rainAmt, flatBoost, pxSize, mBlob);
        mBlob *= (1.0 - wipe * 0.90);

        float mBlobFar = 0.0;
        float4 blobFar = float4(0.0, 0.0, 1.0, 0.0);
        if (farWindowBlend > 0.01)
        {
            blobFar = rwg_CoalescedBlobLayer(rigidMetersUv + float2(0.53, 0.29), 34.0, timeSec, 59.1, rainAmt, flatBoost, pxSize, mBlobFar);
            mBlobFar *= (1.0 - wipe * 0.88) * farWindowBlend;
        }

        // Layer A: Dense 2-octave crisp millimeter micro-condensation (100% rigidly anchored in mesh UV!)
        float mMic1 = 0.0, mMic2 = 0.0;
        float4 mic1 = rwg_MicroBeadOctave(rigidMetersUv + float2(0.11, 0.27), 175.0, timeSec, 73.1, rainAmt, pxSize, mMic1);
        float2 rotUv = float2(rigidMetersUv.x * 0.7986 - rigidMetersUv.y * 0.6018, rigidMetersUv.x * 0.6018 + rigidMetersUv.y * 0.7986);
        float4 mic2 = rwg_MicroBeadOctave(rotUv + float2(0.37, 0.19), 265.0, timeSec, 113.7, rainAmt, pxSize, mMic2);
        float2 mic2DirMesh = float2(mic2.x * 0.7986 + mic2.y * 0.6018, -mic2.x * 0.6018 + mic2.y * 0.7986);
        mMic1 *= (1.0 - wipe * 0.92);
        mMic2 *= (1.0 - wipe * 0.94);

        // Priority-composite crisp discrete liquid domes in unified 3D tangent space!
        float bestM = 0.0;
        float bestRho = 1.0;
        float3 bestDirW = float3(0.0, 0.0, 0.0);
        float bestSize = 0.0;

        if (mMic2 > 0.005)
        {
            bestM = mMic2;
            bestRho = mic2.z;
            bestDirW = uAxisW * mic2DirMesh.x + vAxisW * mic2DirMesh.y;
            bestSize = 0.24;
        }
        if (mMic1 > bestM * 0.85 && mMic1 > 0.005)
        {
            bestM = max(bestM, mMic1);
            bestRho = mic1.z;
            bestDirW = uAxisW * mic1.x + vAxisW * mic1.y;
            bestSize = 0.42;
        }
        if (mBlob > bestM * 0.75 && mBlob > 0.005)
        {
            bestM = max(bestM, mBlob);
            bestRho = blob.z;
            bestDirW = uAxisW * blob.x + vAxisW * blob.y;
            bestSize = 0.68;
        }
        if (mBlobFar > bestM * 0.72 && mBlobFar > 0.005)
        {
            bestM = max(bestM, mBlobFar);
            bestRho = blobFar.z;
            bestDirW = uAxisW * blobFar.x + vAxisW * blobFar.y;
            bestSize = 0.82;
        }
        if (mRiv2 > bestM * 0.65 && mRiv2 > 0.005)
        {
            bestM = max(bestM, mRiv2);
            bestRho = riv2.z;
            bestDirW = uAxisW * riv2.x + vAxisW * riv2.y;
            bestSize = lerp(0.62, 0.86, szRiv2);
        }
        if (mRiv1 > bestM * 0.65 && mRiv1 > 0.005)
        {
            bestM = max(bestM, mRiv1);
            bestRho = riv1.z;
            bestDirW = uAxisW * riv1.x + vAxisW * riv1.y;
            bestSize = lerp(0.75, 1.04, szRiv1);
        }
        if (mRivFar > bestM * 0.62 && mRivFar > 0.005)
        {
            bestM = max(bestM, mRivFar);
            bestRho = rivFar.z;
            bestDirW = uAxisW * rivFar.x + vAxisW * rivFar.y;
            bestSize = lerp(0.85, 1.12, szRivFar);
        }

        // True spherical-cap liquid dome normal (steep ~75 deg contact angle at meniscus rim)
        float domeZ = sqrt(saturate(1.0 - bestRho * bestRho * 0.90));
        float3 domeDeltaW = bestDirW * (bestM / max(domeZ, 0.26));
        float domeLen = length(domeDeltaW);
        if (domeLen > 2.2)
            domeDeltaW *= (2.2 / domeLen);

        // Flat horizontal skylight subtle landing impact ripples
        if (flatBoost > 0.05 && rwg_rain.z > 0.05)
        {
            float4 rLut = RwgRippleLut.SampleLevel(RwgWrapSampler, rigidMetersUv * 2.2, 0.0);
            float age = frac(timeSec * 0.95 + rLut.z);
            float diff = rLut.w - age * 0.86;
            float ring = sin(diff * 24.0) * exp(-(diff * diff) * 32.0) * pow(1.0 - age, 1.3) * saturate(age * 9.0);
            float2 rSlope = (rLut.xy * 2.0 - 1.0) * (ring * 0.24 * flatBoost * rwg_rain.z * (1.0 - bestM * 0.6));
            domeDeltaW += uAxisW * rSlope.x + vAxisW * rSlope.y;
        }

        float bumpScale = (0.55 + 0.20 * rwg_rain.w) * saturate(rainAmt * 1.25);
        perturbedN = normalize(faceN + domeDeltaW * bumpScale);

        glossAdd = saturate(glossAdd + (0.14 + 0.34 * bestM) * rainAmt);

        // Photographic water-bead optics: natural water refraction + crisp dark TIR meniscus +
        // lower focused caustic crescent + pinpoint sun/sky specular catchlight!
        float3 sunDir = normalize(rwg_sunFlash.xyz + float3(0.0, 1e-4, 0.0));
        float3 skyLightDir = normalize(lerp(pUp, sunDir, 0.50));
        float3 halfSun = normalize(sunDir + viewVector);
        float3 halfSky = normalize(skyLightDir + viewVector);

        float3 skyOnPane = skyLightDir - faceN * dot(skyLightDir, faceN);
        float skLen = length(skyOnPane);
        float3 lightDirW = skLen > 1e-3 ? (skyOnPane / skLen) : (-tDownGrav);
        float dirDotLight = dot(bestDirW, lightDirW);

        // 1. Crisp dark TIR contact meniscus rim (Ref Photos 1 & 3!)
        float tirRim = smoothstep(0.72, 0.94, bestRho) * (1.0 - smoothstep(0.97, 1.02, bestRho));
        float shadowSide = saturate(0.55 - dirDotLight * 0.45);
        float tirAtten = lerp(1.0, 0.16, tirRim * (0.72 + 0.28 * shadowSide));

        // 2. Convex-lens internal shading: upper darkening + luminous lower focused caustic crescent
        float upperDark = saturate(dirDotLight * 0.85) * smoothstep(0.15, 0.78, bestRho);
        float causticArc = saturate(-dirDotLight - 0.08) * smoothstep(0.34, 0.78, bestRho) * (1.0 - smoothstep(0.84, 0.97, bestRho));

        // 3. Pinpoint specular catchlight + grazing Fresnel rim (size-scaled -> zero tiny salt specks!)
        float sizeGlint = lerp(0.45, 1.0, saturate(bestSize));
        float specSun = pow(max(dot(perturbedN, halfSun), 0.0), 220.0) * (1.80 + rwg_sunFlash.w * 2.5) * sizeGlint;
        float specSky = pow(max(dot(perturbedN, halfSky), 0.0), 95.0) * 0.75 * sizeGlint;
        float fresnelRim = pow(saturate(bestRho), 4.4) * (0.14 + 0.34 * saturate(dirDotLight * 0.5 + 0.5)) * sizeGlint;
        float3 glintCol = float3(1.0, 0.99, 0.97) * specSun
                        + float3(0.84, 0.91, 1.0) * (specSky + fresnelRim * (0.40 + rwg_sunFlash.w * 0.8));

        // Sample live HDR scene behind the window if RwgSceneTex (t65) is bound
        uint rw = 0, rh = 0;
        RwgSceneTex.GetDimensions(rw, rh);
        if (rw > 1 && rh > 1 && bestM > 0.002)
        {
            float2 invRes = float2(1.0 / (float)rw, 1.0 / (float)rh);
            float2 screenUv = screenPos.xy * invRes;

            // Natural physical water refraction (Abbe-accurate low dispersion, proportional to millimeter bead size!)
            float2 refractScreenDir = float2(dot(domeDeltaW, sRight), dot(domeDeltaW, sDown));
            float refractMag = (0.0055 + 0.0115 * bestSize) * saturate(2.8 / max(dist, 0.65)) * saturate(rainAmt * 1.15);
            refractMag = min(refractMag, 0.022);
            float2 refractOff = refractScreenDir * refractMag;

            // Foreground depth anti-ghosting (reversed-Z: closer objects have LARGER depth!)
            uint dw = 0, dh = 0;
            RwgDepthTex.GetDimensions(dw, dh);
            float2 sampleUv = clamp(screenUv - refractOff, float2(0.002, 0.002), float2(0.998, 0.998));
            if (dw > 1 && dh > 1 && screenPos.z > 0.0)
            {
                float sampleHwZ = RwgDepthTex.SampleLevel(RwgClampSampler, sampleUv, 0.0);
                if (sampleHwZ > screenPos.z + 0.00015)
                {
                    refractOff *= 0.0;
                    sampleUv = clamp(screenUv, float2(0.002, 0.002), float2(0.998, 0.998));
                }
            }

            // Very subtle physical water chromatic dispersion (water Abbe #55.8 -> zero artificial rainbow!)
            float disp = (bestSize > 0.85) ? 0.022 : 0.0;
            float3 refracted;
            if (disp > 0.0)
            {
                float2 uvR = clamp(screenUv - refractOff * (1.0 + disp), float2(0.002, 0.002), float2(0.998, 0.998));
                float2 uvB = clamp(screenUv - refractOff * (1.0 - disp), float2(0.002, 0.002), float2(0.998, 0.998));
                refracted.r = RwgSceneTex.SampleLevel(RwgClampSampler, uvR, 0.0).r;
                refracted.g = RwgSceneTex.SampleLevel(RwgClampSampler, sampleUv, 0.0).g;
                refracted.b = RwgSceneTex.SampleLevel(RwgClampSampler, uvB, 0.0).b;
            }
            else
            {
                refracted = RwgSceneTex.SampleLevel(RwgClampSampler, sampleUv, 0.0).rgb;
            }

            float3 beadCol = refracted * tirAtten * (1.0 - upperDark * 0.25);
            beadCol += (refracted * 0.68 + float3(0.16, 0.21, 0.28) * sizeGlint) * (causticArc * 0.80);
            beadCol += glintCol;

            dropRgb = clamp(beadCol, 0.0, 24.0);
            dropMask = saturate(bestM * smoothstep(0.01, 0.14, rainAmt));
        }
        else if (bestM > 0.002)
        {
            float rimAlpha = saturate((tirRim * 0.30 + causticArc * 0.25 + saturate(specSun + specSky) * 0.35) * bestM * rainAmt);
            float3 rimCol = lerp(float3(0.06, 0.08, 0.11), float3(0.92, 0.96, 1.0), saturate(causticArc * 1.4 + specSun + specSky + fresnelRim));
            overlayRgb = rimCol;
            overlayA = rimAlpha;
        }
    }

    // --- 2. Snow / Blizzard: perimeter-focused multi-scale dendritic crystalline frost + live HDR frosted refraction ---
    // Renders ON TOP of AtmosphericFog/Precipitation (via PreGlassWeatherSplit) so frost pops cleanly against
    // BOTH dark grids/terrain AND bright uniform sky/blizzard fog, while keeping the 1P driver's central sightline
    // clear and unobtrusive (thick feathery ice creeping inward around the glass perimeter, delicate veins centrally)!
    if (snowAmt > 0.002)
    {
        // v0.5.16 anti-tiling: stochastic Kuhn-triangle tile sampler (Quilez 2017 Technique 3) at original v0.5.13
        // spatial frequencies — crisp dendritic crystals, ZERO domain coordinate warping, ZERO tile repetition.
        float fineNyquist = smoothstep(0.035, 0.006, pxSize);
        float4 macPatch = RwgSampleFrostNoTile(RwgMacroLut, RwgWrapSampler, rigidMetersUv, 1.35);
        float4 covMed   = RwgSampleFrostNoTileNormal(RwgCoverLut, RwgWrapSampler, rigidMetersUv, 4.80);
        float4 covFine  = float4(0.5, 0.5, 0.5, 0.5);
        if (fineNyquist > 0.001)
            covFine = RwgSampleFrostNoTileNormal(RwgCoverLut, RwgWrapSampler, rigidMetersUv, 14.50);

        uint rw = 0, rh = 0;
        RwgSceneTex.GetDimensions(rw, rh);
        float2 screenUv = (rw > 1 && rh > 1)
            ? (screenPos.xy / float2((float)rw, (float)rh))
            : float2(0.5, 0.5);

        // 1P Cockpit heated-cabin driver-vision clearance (100% LOCKED TO COCKPIT BLOCK 3D FRAME!):
        // Evaluates glass pixel angle relative to the cockpit's fixed neutral seat eye and fixed Forward/Right/Up
        // axes — ZERO dependence on screenUv or camera head rotation, so panning/looking down, left, or right
        // never shifts or swims the frost across the glass panes!
        float cockpitRadialMask = 1.0;
        if (inClosedCockpit > 0.5 && rwg_cockpitFwdValid.w > 0.5)
        {
            float3 fromSeat = posW - rwg_cockpitEyeRel.xyz;
            float seatDist = length(fromSeat);
            if (seatDist < 5.5 && seatDist > 1e-4)
            {
                float cockpitNear = smoothstep(5.5, 2.5, seatDist);
                float3 dirSeat = fromSeat / seatDist;

                float3 cFwd = normalize(rwg_cockpitFwdValid.xyz);
                float3 cUpRaw = rwg_cockpitUpPad.xyz - cFwd * dot(rwg_cockpitUpPad.xyz, cFwd);
                float3 cUp = dot(cUpRaw, cUpRaw) > 1e-6 ? normalize(cUpRaw) : pUp;
                float3 cRight = normalize(cross(cFwd, cUp));

                float f = dot(dirSeat, cFwd);
                float r = dot(dirSeat, cRight);
                float u = dot(dirSeat, cUp);

                float creepNoise = (macPatch.r - 0.5) * 0.18 + (covMed.r - 0.5) * 0.09;

                // Front windshield heated-defroster sightline (clear dead-ahead, thick feathery frost around A-pillars/header/dash)
                float frontMask = 1.0;
                if (f > 0.15)
                {
                    float invF = 1.0 / max(f, 0.25);
                    float2 pFront = float2((r * invF) * 0.44, ((u - 0.03) * invF) * 0.86);
                    float radFront = length(pFront);
                    float edgeFront = smoothstep(0.26, 0.58, radFront + creepNoise);
                    float frontBlend = smoothstep(0.15, 0.42, f);
                    frontMask = lerp(1.0, lerp(0.05, 1.0, edgeFront), frontBlend);
                }

                // Left & right side-window sightlines (readable center pane, thick frost framing A/B pillars & window bars)
                float sideMask = 1.0;
                float absR = abs(r);
                if (absR > 0.25)
                {
                    float invR = 1.0 / max(absR, 0.30);
                    float2 pSide = float2((f * invR) * 0.72, ((u - 0.02) * invR) * 0.94);
                    float radSide = length(pSide);
                    float edgeSide = smoothstep(0.20, 0.50, radSide + creepNoise);
                    float sideBlend = smoothstep(0.25, 0.55, absR);
                    sideMask = lerp(1.0, lerp(0.26, 1.0, edgeSide), sideBlend);
                }

                float paneMask = min(frontMask, sideMask);
                cockpitRadialMask = lerp(1.0, paneMask, cockpitNear);
            }
        }

        // Physical distance-fog attenuation for far windows (>2.5 m) now that 3D glass renders after AtmosphericFog
        float distFogFade = 1.0;
        if (rwg_camVelMeta.w > 0.5 && dist > 2.5)
        {
            float effFogD = max(rwg_fogSummary.w, 0.0) * saturate(rwg_fogParams0.w) * max(rwg_fogParams1.x, 0.0);
            distFogFade = exp(-effFogD * (dist - 2.5) * 0.85);
        }
        float localSnowAmt = snowAmt * distFogFade;

        float patchBase  = macPatch.r * 0.56 + macPatch.g * 0.16;
        float dendrite   = covMed.r * 0.55 + lerp(0.5, covFine.r, fineNyquist) * 0.25;
        float frostField = saturate(patchBase * 0.72 + dendrite * 0.62);

        // Two-tier frost morphology shaped by perimeter creep:
        //   - Outer windshield radius: dense creeping crystalline rime sheets & feathery fingers
        //   - Central driver sightline: subtle delicate translucent crystals (non-intrusive vision)
        float thinRime   = smoothstep(lerp(0.46, 0.20, cockpitRadialMask), lerp(0.84, 0.66, cockpitRadialMask), frostField) * localSnowAmt * lerp(0.10, 1.0, cockpitRadialMask);
        float thickCrust = smoothstep(lerp(0.68, 0.44, cockpitRadialMask), lerp(0.95, 0.80, cockpitRadialMask), frostField) * localSnowAmt * cockpitRadialMask;
        float frostMask  = saturate(thinRime * 0.55 + thickCrust * 0.65);

        float2 slopeMed     = covMed.gb * 2.0 - 1.0;
        float2 slopeFine    = (covFine.gb * 2.0 - 1.0) * fineNyquist;
        float2 crystalSlope = (slopeMed * 0.65 + slopeFine * 0.55) * (0.48 * frostMask);
        float3 frostN = normalize(perturbedN + uAxisW * crystalSlope.x + vAxisW * crystalSlope.y);
        perturbedN = normalize(lerp(perturbedN, frostN, saturate(frostMask * 0.85)));

        // Double-sided sun & backlit ice translucency so inward-facing 1P cockpit glass catches bright
        // sun-through-ice scattering and glittering ice facets from inside the cockpit!
        float3 sunDir = normalize(rwg_sunFlash.xyz + float3(0.0, 1e-4, 0.0));
        float sunElev = dot(pUp, sunDir);
        float dayFactor = smoothstep(-0.15, 0.25, sunElev);
        float sunSide = max(abs(dot(faceN, sunDir)), 0.22);
        float backlit = pow(saturate(dot(-viewVector, sunDir)), 3.5) * dayFactor;
        float3 halfFwdRaw  = sunDir + viewVector;
        float3 halfBackRaw = -sunDir + viewVector;
        float3 halfFwd  = dot(halfFwdRaw, halfFwdRaw) > 1e-6 ? normalize(halfFwdRaw) : viewVector;
        float3 halfBack = dot(halfBackRaw, halfBackRaw) > 1e-6 ? normalize(halfBackRaw) : viewVector;
        float specCrystal = max(
            pow(max(abs(dot(frostN, halfFwd)), 0.0), 64.0),
            pow(max(abs(dot(frostN, halfBack)), 0.0), 48.0) * 0.75);
        float sparkleGrain = smoothstep(0.56, 0.88, lerp(covMed.a, max(covMed.a, covFine.a), fineNyquist));
        float sparkle = specCrystal * sparkleGrain * (0.45 + 1.65 * dayFactor + rwg_sunFlash.w * 2.0);

        // Micro-crystal ridge/crevice relief so frost pattern stays visibly sculpted even against uniform grey blizzard sky!
        float crystalRelief = lerp(0.84, 1.22, saturate(covMed.r * 0.68 + lerp(0.5, covFine.r, fineNyquist) * 0.32));

        float hdrIceBright = lerp(0.09, 1.35, dayFactor);
        if (rw > 1 && rh > 1 && frostMask > 0.01)
        {
            uint dw = 0, dh = 0;
            RwgDepthTex.GetDimensions(dw, dh);
            bool hasDepth = (dw > 1 && dh > 1 && screenPos.z > 0.0);

            float distScale = saturate(2.4 / max(dist, 0.65));
            float blurRad = min((0.0045 + 0.0125 * thickCrust) * distScale, 0.020);
            float2 crystalDir = float2(
                dot(uAxisW * crystalSlope.x + vAxisW * crystalSlope.y, sRight),
                dot(uAxisW * crystalSlope.x + vAxisW * crystalSlope.y, sDown));
            float2 baseOff = crystalDir * (0.014 * distScale);

            static const float2 kFrostTaps[4] = {
                float2( 1.0,  0.4),
                float2(-0.4,  1.0),
                float2(-1.0, -0.4),
                float2( 0.4, -1.0)
            };
            float3 blurAccum = float3(0.0, 0.0, 0.0);
            [unroll]
            for (int ft = 0; ft < 4; ft++)
            {
                float2 tapUv = clamp(screenUv + baseOff + kFrostTaps[ft] * blurRad, float2(0.002, 0.002), float2(0.998, 0.998));
                if (hasDepth)
                {
                    float tapHwZ = RwgDepthTex.SampleLevel(RwgClampSampler, tapUv, 0.0);
                    if (tapHwZ > screenPos.z + 0.00015)
                        tapUv = clamp(screenUv, float2(0.002, 0.002), float2(0.998, 0.998));
                }
                blurAccum += RwgSceneTex.SampleLevel(RwgClampSampler, tapUv, 0.0).rgb;
            }
            float3 frostedScene = blurAccum * 0.25;
            float sceneLuma = dot(frostedScene, float3(0.2126, 0.7152, 0.0722));
            // Lift icy rime slightly brighter & cooler-white than flat blizzard sky so crystals read cleanly over sky too
            hdrIceBright = clamp(max(sceneLuma * 1.28, lerp(0.08, 1.35, dayFactor)), 0.06, 6.5);

            float3 rimeScatter = float3(0.86, 0.93, 1.02) * (hdrIceBright * crystalRelief * (0.76 + 0.30 * sunSide + 0.50 * backlit));
            float3 sparkleHdr  = float3(0.95, 0.98, 1.00) * (sparkle * max(hdrIceBright * 0.85, 0.35));

            float rimeMix = saturate(0.32 * thinRime + 0.58 * thickCrust);
            float3 icePixel = lerp(frostedScene * float3(0.92, 0.96, 1.02), rimeScatter, rimeMix) + sparkleHdr;

            float iceMask = saturate(thinRime * 0.44 + thickCrust * 0.62);
            if (dropMask > 1e-4)
            {
                float combinedM = saturate(dropMask + iceMask * (1.0 - dropMask));
                dropRgb = clamp(lerp(dropRgb, icePixel, iceMask / max(combinedM, 1e-4)), 0.0, 24.0);
                dropMask = combinedM;
            }
            else
            {
                dropRgb = clamp(icePixel, 0.0, 24.0);
                dropMask = iceMask;
            }
        }

        // Cool crystalline frost glaze in overlay channel (HDR-matched so it never darkens bright daylight ice)
        float frostAlpha = saturate(frostMask * 0.28);
        float3 frostCol = float3(0.82, 0.91, 1.00) * (hdrIceBright * crystalRelief * (0.72 + 0.30 * sunSide + 0.35 * backlit))
                        + float3(0.95, 0.98, 1.00) * (sparkle * max(hdrIceBright * 0.65, 0.30));
        glossAdd = saturate(glossAdd + frostMask * 0.22);

        overlayRgb = lerp(overlayRgb, frostCol, frostAlpha > 1e-4 ? saturate(frostAlpha / max(overlayA + frostAlpha, 1e-4)) : 0.0);
        overlayA = saturate(overlayA + frostAlpha * (1.0 - overlayA));
    }

    // --- 3. Dust / Sandstorm / Volcanic Ash: crisp mesh-scale matte exterior film (anchored to rigid mesh UV!) ---
    float gritAmt = max(dustAmt, ashAmt);
    if (gritAmt > 0.002)
    {
        float4 mac = RwgMacroLut.SampleLevel(RwgWrapSampler, rigidMetersUv * 1.60, 0.0);
        float4 cov = RwgCoverLut.SampleLevel(RwgWrapSampler, rigidMetersUv * 5.20, 0.0);
        float gritMask = smoothstep(0.18, 0.84, mac.g * 0.55 + cov.r * 0.55) * gritAmt;
        float gritAlpha = saturate(gritMask * 0.26);

        float ashBlend = ashAmt / max(dustAmt + ashAmt, 1e-4);
        float3 dustCol = float3(0.68, 0.44, 0.24);
        float3 ashCol  = float3(0.18, 0.17, 0.16);
        float3 gritCol = lerp(dustCol, ashCol, ashBlend);

        overlayRgb = lerp(overlayRgb, gritCol, gritAlpha > 1e-4 ? saturate(gritAlpha / max(overlayA + gritAlpha, 1e-4)) : 0.0);
        overlayA = saturate(overlayA + gritAlpha * (1.0 - overlayA));
    }

    float outLenSq = dot(perturbedN, perturbedN);
    glassNormal = outLenSq > 1e-6 ? perturbedN * rsqrt(outLenSq) : faceN;
    dropRgb = clamp(dropRgb, 0.0, 24.0);
    dropMask = saturate(dropMask);
    overlayRgb = clamp(overlayRgb, 0.0, 16.0);
    overlayA = saturate(overlayA);
    glossAdd = saturate(glossAdd);
}

#endif
