// RevaleWeather v0.5.3 - trail depression depth baker (standalone SM 5.0 compute, no Keen headers; identical in live SE and WARP).
// Integrates Keen's sculpted tangent-space NormalmapTexture (DirectX green-down) into a height field with a periodic 256x256
// FFT Poisson solve, then writes normalized depression (R) + displaced-rim (G) into a 256x256 R8G8B8A8_UNorm texture.
//   gx = -nx/nz, gy = +ny/nz ; laplacian(z) = div(g) ; Z(k) = D(k) / -(4 pi^2 (fx^2 + fy^2)), Z(0,0) = 0.
// Only NormalTex.rgb is sampled (Keen trail alpha is ~0 and must never premultiply).
// Dispatch order (all N = 256):
//   CsExtractGrad (1,256,1) -> CsDivAndFftRow (1,256,1) -> CsFftColPoissonIfftCol (256,1,1) -> CsIfftRowAndBorder (1,256,1)
//   -> CsMeasureScale (1,256,1) -> CsFinalizeStats (1,1,1) -> CsNormalizeWrite (16,16,1)
// RowStats (516 float4): [0..255] pass-1 row sums/borders, [256..511] pass-2 row maxes (zero race), [512] = (borderMean, scale, globalMaxNeg, 0).

#define TB_N 256
#define TB_PI 3.14159265358979323846

Texture2D<float4> NormalTex : register(t0);
SamplerState LinearWrap : register(s0);

RWStructuredBuffer<float2> GradBuf : register(u0);
RWStructuredBuffer<float2> FftBufA : register(u1);
RWStructuredBuffer<float2> FftBufB : register(u2);
RWStructuredBuffer<float4> RowStats : register(u3);
RWTexture2D<float4> OutDepthTex : register(u4);

groupshared float2 s_fft[TB_N];
groupshared float2 s_red[TB_N];

uint BitRev8(uint i)
{
    return reversebits(i) >> 24;
}

float2 CMul(float2 a, float2 b)
{
    return float2(a.x * b.x - a.y * b.y, a.x * b.y + a.y * b.x);
}

// In-place forward radix-2 DIT FFT on s_fft. Input MUST already be stored bit-reversed and a barrier issued by the caller
// is NOT required (the first barrier is inside). On return s_fft holds X[k] = sum x[n] exp(-i 2 pi k n / N) in natural order
// and a barrier has been issued.
void FftShared(uint tid)
{
    [unroll]
    for (uint s = 1u; s <= 8u; s++)
    {
        GroupMemoryBarrierWithGroupSync();
        if (tid < 128u)
        {
            uint m = 1u << s;
            uint half_ = m >> 1;
            uint j = tid & (half_ - 1u);
            uint i0 = ((tid >> (s - 1u)) << s) + j;
            uint i1 = i0 + half_;
            float ang = -2.0 * TB_PI * (float)j / (float)m;
            float sn, cs;
            sincos(ang, sn, cs);
            float2 t = CMul(float2(cs, sn), s_fft[i1]);
            float2 a = s_fft[i0];
            s_fft[i1] = a - t;
            s_fft[i0] = a + t;
        }
    }
    GroupMemoryBarrierWithGroupSync();
}

float2 ReduceSum2(uint tid, float2 v)
{
    s_red[tid] = v;
    [unroll]
    for (uint st = 128u; st > 0u; st >>= 1)
    {
        GroupMemoryBarrierWithGroupSync();
        if (tid < st)
            s_red[tid] += s_red[tid + st];
    }
    GroupMemoryBarrierWithGroupSync();
    float2 r = s_red[0];
    GroupMemoryBarrierWithGroupSync();
    return r;
}

float ReduceMax1(uint tid, float v)
{
    s_red[tid] = float2(v, 0.0);
    [unroll]
    for (uint st = 128u; st > 0u; st >>= 1)
    {
        GroupMemoryBarrierWithGroupSync();
        if (tid < st)
            s_red[tid].x = max(s_red[tid].x, s_red[tid + st].x);
    }
    GroupMemoryBarrierWithGroupSync();
    float r = s_red[0].x;
    GroupMemoryBarrierWithGroupSync();
    return r;
}

float2 ZeroMeanGrad(int x, int y, float2 mean)
{
    uint ux = (uint)x & 255u;
    uint uy = (uint)y & 255u;
    return GradBuf[uy * TB_N + ux] - mean;
}

// ---------------------------------------------------------------------------------------------------------------------
[numthreads(256, 1, 1)]
void CsExtractGrad(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    uint x = gtid.x;
    uint y = gid.y;
    float3 rgb = NormalTex.SampleLevel(LinearWrap, (float2((float)x, (float)y) + 0.5) / 256.0, 0.0).rgb;
    float nx = (rgb.r - 128.0 / 255.0) * 2.0;
    float ny = (rgb.g - 128.0 / 255.0) * 2.0;
    float nz = max((rgb.b - 128.0 / 255.0) * 2.0, 0.15);
    float2 g = float2(-nx / nz, ny / nz);
    float mask = saturate((length(g) - 0.025) / 0.035); // BC3 quantization deadband
    g *= mask;
    GradBuf[y * TB_N + x] = g;

    float2 sum = ReduceSum2(x, g);
    if (x == 0u)
        RowStats[y] = float4(sum.x, sum.y, 0.0, 0.0);
}

[numthreads(256, 1, 1)]
void CsDivAndFftRow(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    uint x = gtid.x;
    uint y = gid.y;

    float4 rs = RowStats[x];
    float2 mean = ReduceSum2(x, rs.xy) / 65536.0;

    int ix = (int)x;
    int iy = (int)y;
    float dgx = (ZeroMeanGrad(ix + 1, iy, mean).x - ZeroMeanGrad(ix - 1, iy, mean).x) * 0.5;
    float dgy = (ZeroMeanGrad(ix, iy + 1, mean).y - ZeroMeanGrad(ix, iy - 1, mean).y) * 0.5;
    float divg = dgx + dgy;

    s_fft[BitRev8(x)] = float2(divg, 0.0);
    FftShared(x);
    FftBufA[y * TB_N + x] = s_fft[x];
}

[numthreads(256, 1, 1)]
void CsFftColPoissonIfftCol(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    uint y = gtid.x; // row index along the column; becomes ky after the forward FFT
    uint x = gid.x;  // kx

    s_fft[BitRev8(y)] = FftBufA[y * TB_N + x];
    FftShared(y);

    float2 F = s_fft[y];
    float fx = (x < 128u ? (float)x : (float)x - 256.0) / 256.0;
    float fy = (y < 128u ? (float)y : (float)y - 256.0) / 256.0;
    float2 Z;
    if (x == 0u && y == 0u)
        Z = float2(0.0, 0.0);
    else
        Z = F / (-(4.0 * TB_PI * TB_PI * (fx * fx + fy * fy)));

    // Inverse along Y: IFFT(v) = conj(FFT(conj(v))) / N
    GroupMemoryBarrierWithGroupSync(); // all threads finished reading s_fft[y] before it is overwritten
    s_fft[BitRev8(y)] = float2(Z.x, -Z.y);
    FftShared(y);

    float2 r = s_fft[y];
    FftBufB[y * TB_N + x] = float2(r.x, -r.y) / 256.0;
}

[numthreads(256, 1, 1)]
void CsIfftRowAndBorder(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    uint x = gtid.x;
    uint y = gid.y;

    float2 v = FftBufB[y * TB_N + x];
    s_fft[BitRev8(x)] = float2(v.x, -v.y);
    FftShared(x);

    // Result is real: z = Re(conj(FFT(conj(v)))) / N = Re(FFT(conj(v))) / N
    float z = s_fft[x].x / 256.0;
    FftBufA[y * TB_N + x] = float2(z, 0.0);

    if (x == 0u)
    {
        float border = s_fft[0].x + s_fft[1].x + s_fft[254].x + s_fft[255].x;
        RowStats[y] = float4(border / 256.0, 0.0, 0.0, 0.0);
    }
}

[numthreads(256, 1, 1)]
void CsMeasureScale(uint3 gtid : SV_GroupThreadID, uint3 gid : SV_GroupID)
{
    uint x = gtid.x;
    uint y = gid.y;

    float borderMean = ReduceSum2(x, float2(RowStats[x].x, 0.0)).x / 1024.0;

    float neg = max(-(FftBufA[y * TB_N + x].x - borderMean), 0.0);
    float rowMax = ReduceMax1(x, neg);
    if (x == 0u)
    {
        // Write to disjoint [256..511] band so other threadgroups reading [0..255] never race.
        RowStats[256u + y] = float4(rowMax, 0.0, 0.0, 0.0);
        if (y == 0u)
            RowStats[512u] = float4(borderMean, 0.0, 0.0, 0.0);
    }
}

[numthreads(256, 1, 1)]
void CsFinalizeStats(uint3 gtid : SV_GroupThreadID)
{
    uint t = gtid.x;
    float globalMaxNeg = ReduceMax1(t, RowStats[256u + t].x);
    if (t == 0u)
    {
        float borderMean = RowStats[512u].x;
        RowStats[512u] = float4(borderMean, max(2.0, globalMaxNeg * 0.88), globalMaxNeg, 0.0);
    }
}

[numthreads(16, 16, 1)]
void CsNormalizeWrite(uint3 dtid : SV_DispatchThreadID)
{
    float4 stats = RowStats[512u];
    float borderMean = stats.x;
    float scale = stats.y;
    float z = FftBufA[dtid.y * TB_N + dtid.x].x - borderMean;

    float dep = saturate((saturate(max(-z, 0.0) / scale) - 0.06) / 0.94);
    float rim = saturate((saturate(max(z, 0.0) / (scale * 0.45)) - 0.10) / 0.90);
    OutDepthTex[dtid.xy] = float4(dep, rim, 0.0, 1.0);
}
