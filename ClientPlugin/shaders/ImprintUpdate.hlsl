// RevaleWeather BT-3 - toroidal surface-imprint atlas update (cs_5_0, FL11_0 single-component UAVs only)
// Binds: CS b0 ImprintUpdateCB (96 B, never b1), t0 StampQueue, u0 R32_UINT data, u1 R32_FLOAT altitude.
// CB / stamp layouts match ImprintTypes.cs (ImprintUpdateCbData 96 B, ImprintStampGpu 64 B) byte-for-byte.
// Atlas texel = (cell & AtlasMask); cell = floor(worldMeters * InvTexelSizeM). Active window = [Center - N/2, Center + N/2 - 1].
// Dispatches:
//   CsFullClear   : (ceil(N/8), ceil(N/8), 1)
//   CsStripClear  : (ceil(N/8), ceil(max(|dU|,|dV|)/8), 1)   (CPU skips when dU == 0 && dV == 0; full clear when |d| >= N/2)
//   CsApplyStamps : (ceil(DirtySpanU/8), ceil(DirtySpanV/8), 1)  one thread per texel in the dirty window (race-free)
//   CsDecaySlice  : (ceil(N/8), ceil(DecaySliceRowCount/8), 1)
// Stamp kinds (Shape.z): 0 TireRut, 1 Footprint, 2 ThrusterScorch, 3 BlastScorch, 4 SnowMeltOnly.
// Strengths.w flag bits: bit0 isTerrain, bit1 hasTread, bit2 isLeftFoot.

// Self-contained (no engine includes), so SHADER_WARP_TEST needs no special path.

cbuffer ImprintUpdateCB : register(b0)
{
    int   AtlasSize;
    int   AtlasMask;
    int   StampCount;
    int   Mode;

    int   OldCenterU;
    int   OldCenterV;
    int   NewCenterU;
    int   NewCenterV;

    float TexelSizeM;
    float InvTexelSizeM;
    float DecaySliceStartRow;
    float DecaySliceRowCount;

    float RutDecayDelta;           // per visit, 0..1 units
    float ScorchDecayDelta;
    float MeltDecayDelta;
    float WeatherSnowHealFactor;   // per visit, 0..1 units (snow/dust burying)

    float CenterWorldU;
    float CenterWorldV;
    float HalfSpanM;
    float TimeSeconds;

    int   DirtyMinU;
    int   DirtyMinV;
    int   DirtySpanU;
    int   DirtySpanV;
};

struct ImprintStampGpu
{
    float4 SegA;       // StartU, StartV, EndU, EndV (radial kinds use xy as centre)
    float4 Shape;      // HalfWidthM, AltRelM, Kind, Softness01
    float4 Strengths;  // RutStrength, ScorchStrength, MeltStrength, Flags (bit0 isTerrain, bit1 hasTread, bit2 isLeftFoot)
    float4 Extra;      // TreadPhaseStart, TreadFreq, MaterialClass, HeatBoost
};

StructuredBuffer<ImprintStampGpu> StampQueue : register(t0);
RWTexture2D<uint>  AtlasDataUav : register(u0);
RWTexture2D<float> AtlasAltUav  : register(u1);

static const float kEmptyAlt = -1e9;

uint ImpHash(uint x)
{
    x += 0x9E3779B9u;
    x = (x ^ (x >> 16)) * 0x85EBCA6Bu;
    x = (x ^ (x >> 13)) * 0xC2B2AE35u;
    return x ^ (x >> 16);
}

float ImpCellRand(int2 c)
{
    uint h = ImpHash(asuint(c.x) * 0x9E3779B1u + ImpHash(asuint(c.y) + 0x68E31DA4u));
    return (float)(h & 0x00FFFFFFu) * (1.0 / 16777216.0);
}

// World-fixed value noise (4-cell feature size): identical every frame a stamp is re-applied, so edges never shimmer.
float ImpCellNoise(int2 c)
{
    float2 p = (float2)c * 0.25;
    int2 i = (int2)floor(p);
    float2 f = p - (float2)i;
    f = f * f * (3.0 - 2.0 * f);
    float a = ImpCellRand(i);
    float b = ImpCellRand(i + int2(1, 0));
    float cc = ImpCellRand(i + int2(0, 1));
    float d = ImpCellRand(i + int2(1, 1));
    return lerp(lerp(a, b, f.x), lerp(cc, d, f.x), f.y);
}

uint Q8(float v)
{
    return (uint)(saturate(v) * 255.0 + 0.5);
}

[numthreads(8, 8, 1)]
void CsFullClear(uint3 dtid : SV_DispatchThreadID)
{
    uint atlasSize = (uint)AtlasSize;
    if (dtid.x >= atlasSize || dtid.y >= atlasSize)
        return;
    AtlasDataUav[dtid.xy] = 0u;
    AtlasAltUav[dtid.xy] = kEmptyAlt;
}

// Clears only the cells that newly entered the window. x = index along the strip (row for a column, column for a row),
// y = step index across the strip.
[numthreads(8, 8, 1)]
void CsStripClear(uint3 dtid : SV_DispatchThreadID)
{
    uint atlasSize = (uint)AtlasSize;
    uint atlasMask = (uint)AtlasMask;
    if (dtid.x >= atlasSize)
        return;

    int halfN = AtlasSize >> 1;
    int dU = NewCenterU - OldCenterU;
    int dV = NewCenterV - OldCenterV;
    int absU = min(abs(dU), AtlasSize);
    int absV = min(abs(dV), AtlasSize);
    int s = (int)dtid.y;

    if (s < absU)
    {
        int u = (dU > 0) ? (OldCenterU + halfN + s) : (NewCenterU - halfN + s);
        uint2 tx = uint2((uint)u & atlasMask, dtid.x);
        AtlasDataUav[tx] = 0u;
        AtlasAltUav[tx] = kEmptyAlt;
    }
    if (s < absV)
    {
        int v = (dV > 0) ? (OldCenterV + halfN + s) : (NewCenterV - halfN + s);
        uint2 tx = uint2(dtid.x, (uint)v & atlasMask);
        AtlasDataUav[tx] = 0u;
        AtlasAltUav[tx] = kEmptyAlt;
    }
}

void MergeStampCell(uint nR, uint nS, uint nM, uint metaBits, float stampAlt, inout uint curData, inout float curAlt)
{
    uint nE = max(nR, max(nS, nM));
    if (nE < 2u)
        return;

    uint oR = curData & 255u;
    uint oS = (curData >> 8) & 255u;
    uint oM = (curData >> 16) & 255u;
    uint oE = max(oR, max(oS, oM));
    bool oldEmpty = curAlt < -1e8;

    if (oldEmpty || abs(stampAlt - curAlt) < 1.5)
    {
        uint rr8 = max(oR, nR);
        uint ss8 = max(oS, nS);
        uint mm8 = max(oM, nM);
        bool newer = oldEmpty || nE >= oE;
        uint meta = newer ? metaBits : (curData & 0xFF000000u);
        curAlt = oldEmpty ? stampAlt : lerp(curAlt, stampAlt, (float)nE / (float)(nE + oE));
        curData = rr8 | (ss8 << 8) | (mm8 << 16) | meta;
    }
    else if (nE > oE)
    {
        curData = nR | (nS << 8) | (nM << 16) | metaBits;
        curAlt = stampAlt;
    }
}

bool EvalStampStrengths(ImprintStampGpu st, float2 p, int cx, int cy,
    out uint nR, out uint nS, out uint nM, out uint metaBits, out float stampAlt)
{
    nR = 0u;
    nS = 0u;
    nM = 0u;
    metaBits = 0u;
    stampAlt = st.Shape.y;

    int kind = (int)(st.Shape.z + 0.5);
    float R = max(st.Shape.x, 1e-3);
    float feather = max(TexelSizeM * 1.35, R * 0.28);
    float ext = R + feather;
    float2 a = st.SegA.xy;
    float2 b = (kind <= 1) ? st.SegA.zw : st.SegA.xy;

    float2 bbMin = min(a, b) - ext;
    float2 bbMax = max(a, b) + ext;
    if (p.x < bbMin.x || p.y < bbMin.y || p.x > bbMax.x || p.y > bbMax.y)
        return false;

    float2 ba = b - a;
    float len2 = dot(ba, ba);
    float invLen = len2 > 1e-8 ? rsqrt(len2) : 0.0;

    uint flags = (uint)(st.Strengths.w + 0.5);
    bool isTerrain = (flags & 1u) != 0u;
    bool hasTread = (flags & 2u) != 0u;
    bool isLeftFoot = (flags & 4u) != 0u;
    float treadPhaseStart = st.Extra.x;
    float treadFreq = st.Extra.y;
    float heatBoost = saturate(st.Extra.w);
    metaBits = ((uint)(saturate(st.Shape.w) * 15.0 + 0.5) << 24)
              | (((uint)(st.Extra.z + 0.5) & 7u) << 28)
              | (isTerrain ? 0x80000000u : 0u);

    float pRut = 0.0;
    float pScorch = 0.0;
    float pMelt = 0.0;

    if (kind <= 1)
    {
        float2 pa = p - a;
        float t = len2 > 1e-8 ? saturate(dot(pa, ba) / len2) : 0.0;
        float d = length(pa - ba * t);
        float projLen = t * (len2 * invLen);
        float side = (pa.x * ba.y - pa.y * ba.x) * invLen;

        float core;
        if (kind == 0)
        {
            core = 1.0 - smoothstep(0.25 * R, R, d);
            if (hasTread)
            {
                float phase = treadPhaseStart + projLen * treadFreq + (abs(side) / R) * 0.45;
                float bar = smoothstep(0.35, 0.85, 0.5 + 0.5 * cos(6.2831853 * phase));
                core *= (1.0 - 0.30 * bar);
            }
        }
        else
        {
            float w = R * lerp(0.74, 1.0, smoothstep(0.0, 0.55, t)) * lerp(1.0, 0.80, smoothstep(0.78, 1.0, t));
            core = 1.0 - smoothstep(0.30 * w, w, d);
            float heel = 1.0 - smoothstep(0.05, 0.28, t);
            float ball = smoothstep(0.42, 0.62, t) * (1.0 - smoothstep(0.82, 1.0, t));
            core *= 0.72 + 0.28 * max(heel, ball);
            float arch = isLeftFoot ? side : -side;
            float midFoot = smoothstep(0.18, 0.35, t) * (1.0 - smoothstep(0.50, 0.68, t));
            core *= 1.0 - 0.22 * midFoot * smoothstep(0.0, w, arch);
            if (hasTread)
            {
                float bars = smoothstep(0.4, 0.8, 0.5 + 0.5 * cos(projLen * 58.0));
                core *= (1.0 - 0.16 * bars);
            }
        }
        pRut = core;
        pScorch = core;
        pMelt = core;
    }
    else
    {
        float rr = length(p - a) / R;
        float n = ImpCellNoise(int2(cx, cy));
        rr *= 1.0 + (n - 0.5) * 0.30 + (ImpCellRand(int2(cx, cy)) - 0.5) * 0.08;
        float g = 1.0 - smoothstep(0.1, 1.0, rr);
        float gHot = g * g * g;
        if (kind == 2)
        {
            pRut = g * 0.35;
            pScorch = g;
            pMelt = g * g;
        }
        else if (kind == 3)
        {
            pRut = gHot;
            pScorch = g;
            pMelt = gHot;
        }
        else
        {
            pMelt = g;
        }
    }

    float meltF = st.Strengths.z * pMelt;
    if (heatBoost > 0.0)
    {
        float cover = smoothstep(0.15, 0.60, max(pRut, max(pScorch, pMelt)));
        meltF = max(meltF, (0.62 + 0.38 * heatBoost) * cover);
    }

    nR = Q8(st.Strengths.x * pRut);
    nS = Q8(st.Strengths.y * pScorch);
    nM = Q8(meltF);
    return max(nR, max(nS, nM)) >= 2u;
}

[numthreads(8, 8, 1)]
void CsApplyStamps(uint3 dtid : SV_DispatchThreadID)
{
    int spanU = DirtySpanU;
    int spanV = DirtySpanV;
    int minU = DirtyMinU;
    int minV = DirtyMinV;
    if (spanU <= 0 || spanV <= 0)
    {
        spanU = AtlasSize;
        spanV = AtlasSize;
        int halfN = (int)((uint)AtlasSize >> 1);
        minU = NewCenterU - halfN;
        minV = NewCenterV - halfN;
    }

    if (dtid.x >= (uint)spanU || dtid.y >= (uint)spanV)
        return;

    int cx = minU + (int)dtid.x;
    int cy = minV + (int)dtid.y;
    float2 p = ((float2)int2(cx, cy) + 0.5) * TexelSizeM;

    uint atlasMask = (uint)AtlasMask;
    uint2 tx = uint2((uint)cx & atlasMask, (uint)cy & atlasMask);

    bool loaded = false;
    bool dirty = false;
    uint curData = 0u;
    float curAlt = kEmptyAlt;

    [loop]
    for (uint si = 0u; si < (uint)StampCount; si++)
    {
        ImprintStampGpu st = StampQueue[si];
        uint nR;
        uint nS;
        uint nM;
        uint metaBits;
        float stampAlt;
        if (!EvalStampStrengths(st, p, cx, cy, nR, nS, nM, metaBits, stampAlt))
            continue;

        if (!loaded)
        {
            curData = AtlasDataUav[tx];
            curAlt = AtlasAltUav[tx];
            loaded = true;
        }

        MergeStampCell(nR, nS, nM, metaBits, stampAlt, curData, curAlt);
        dirty = true;
    }

    if (dirty)
    {
        AtlasDataUav[tx] = curData;
        AtlasAltUav[tx] = curAlt;
    }
}

[numthreads(8, 8, 1)]
void CsDecaySlice(uint3 dtid : SV_DispatchThreadID)
{
    uint atlasSize = (uint)AtlasSize;
    uint atlasMask = (uint)AtlasMask;
    if (dtid.x >= atlasSize || dtid.y >= (uint)DecaySliceRowCount)
        return;

    uint2 xy = uint2(dtid.x, ((uint)DecaySliceStartRow + dtid.y) & atlasMask);
    uint d = AtlasDataUav[xy];
    if (d == 0u)
        return;

    float heal = WeatherSnowHealFactor;
    float rut = (float)(d & 255u) - (RutDecayDelta + heal) * 255.0;
    float scorch = (float)((d >> 8) & 255u) - (ScorchDecayDelta + heal * 0.35) * 255.0;
    float melt = (float)((d >> 16) & 255u);
    float meltKnee = 0.52 * 255.0;
    if (melt > meltKnee)
    {
        // Fast pad-glow cooldown toward the knee, then slow decay on later visits
        melt = max(meltKnee, melt - max(MeltDecayDelta * 6.0, 0.025) * 255.0);
    }
    else
    {
        melt -= (MeltDecayDelta + heal * 0.8) * 255.0;
    }

    // Stochastic rounding keeps sub-1/255 per-visit decay unbiased (no stalled ruts)
    uint hs = ImpHash(xy.x + (xy.y << 12) + asuint(TimeSeconds));
    float r1 = (float)(hs & 0xFFFFu) * (1.0 / 65536.0);
    float r2 = (float)((hs >> 16) & 0xFFFFu) * (1.0 / 65536.0);
    float r3 = (float)(ImpHash(hs) & 0xFFFFu) * (1.0 / 65536.0);
    uint R8 = (uint)floor(max(rut, 0.0) + r1);
    uint S8 = (uint)floor(max(scorch, 0.0) + r2);
    uint M8 = (uint)floor(max(melt, 0.0) + r3);

    if (R8 <= 1u && S8 <= 1u && M8 <= 1u)
    {
        AtlasDataUav[xy] = 0u;
        AtlasAltUav[xy] = kEmptyAlt;
        return;
    }
    AtlasDataUav[xy] = (d & 0xFF000000u) | min(R8, 255u) | (min(S8, 255u) << 8) | (min(M8, 255u) << 16);
}
