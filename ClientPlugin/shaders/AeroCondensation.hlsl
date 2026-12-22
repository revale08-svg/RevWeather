#include "WeatherCommon.hlsli"

struct AeroCollarGpu
{
    float3 Center;
    float CoreRadiusM;
    float3 Fwd;
    float ConeLengthM;
    float Opacity;
    float MachNumber;
    float ConeTanHalfAngle;
    float Seed;
    float3 Tint;
    float TimePhase;
};
StructuredBuffer<AeroCollarGpu> AeroCollars : register(t78);

struct AeroVsOut
{
    float4 pos : SV_Position;
    float2 uv : TEXCOORD0;
    nointerpolation float4 centerRadius : TEXCOORD1;
    nointerpolation float4 fwdLength : TEXCOORD2;
    nointerpolation float4 opacityMachTanSeed : TEXCOORD3;
    nointerpolation float4 tintTime : TEXCOORD4;
};

AeroVsOut __vertex_shader(uint vid : SV_VertexID, uint iid : SV_InstanceID)
{
    AeroVsOut o = (AeroVsOut)0;
    AeroCollarGpu c = AeroCollars[iid];
    // Positive Opacity = transonic vapor collar; NEGATIVE Opacity = reentry plasma sheath (same 64-byte ABI).
    bool plasmaMode = c.Opacity < -1e-4;
    if ((!plasmaMode && c.Opacity <= 1e-4) || c.CoreRadiusM <= 0.1) return o;
    float boundR = plasmaMode ? max(c.CoreRadiusM * 2.4, c.ConeLengthM * 1.10)
                              : max(c.CoreRadiusM * 3.6, c.ConeLengthM * 1.55);
    float3 camFwd = WeatherViewNormalToWorld(float3(0, 0, -1));
    float depth = dot(c.Center, camFwd);
    if (depth < -boundR) return o;
    float2 lo = float2(-1, -1);
    float2 hi = float2(1, 1);
    if (length(c.Center) > boundR * 1.25 && depth > boundR + 0.1)
    {
#ifndef SHADER_WARP_TEST
        float4 projected = mul(float4(c.Center, 1), frame_.Environment.view_projection_matrix);
        float2 tanFov = float2(1.0 / max(abs(frame_.Environment.projection_matrix._11), 0.01),
                                1.0 / max(abs(frame_.Environment.projection_matrix._22), 0.01));
#else
        float4 projected = float4(c.Center.x / max(WarpFovTanX, 0.01), c.Center.y / max(WarpFovTanY, 0.01), 0, depth);
        float2 tanFov = float2(WarpFovTanX, WarpFovTanY);
#endif
        float2 ndcCenter = projected.xy / max(projected.w, 0.1);
        float2 extent = boundR / max(depth - boundR, 0.1) / max(tanFov, float2(0.01, 0.01));
        lo = max(float2(-1, -1), ndcCenter - extent);
        hi = min(float2(1, 1), ndcCenter + extent);
        if (any(lo >= hi)) return o;
    }
    uint corner = vid % 6u;
    float2 selectCorner = float2((corner == 2u || corner == 4u || corner == 5u) ? 1 : 0,
                                  (corner == 1u || corner == 2u || corner == 4u) ? 1 : 0);
    float2 ndc = lerp(lo, hi, selectCorner);
    o.pos = float4(ndc, 0, 1);
    o.uv = ndc * float2(0.5, -0.5) + 0.5;
    o.centerRadius = float4(c.Center, c.CoreRadiusM);
    o.fwdLength = float4(c.Fwd, c.ConeLengthM);
    o.opacityMachTanSeed = float4(c.Opacity, c.MachNumber, c.ConeTanHalfAngle, c.Seed);
    o.tintTime = float4(c.Tint, c.TimePhase);
    return o;
}

// ---------------------------------------------------------------------------
// BT-11 Part 2: hypersonic reentry plasma sheath (negative Opacity instances).
// 20-step raymarch in the ship frame (+z = velocity): detached parabolic bow-shock cap (incandescent
// white-gold stagnation core, HDR > 3 so native bloom triggers), amber flank shear layer, and a
// turbulent dissociated N2/O2 wake that shifts to rose-violet. Emissive premultiplied output.
// ---------------------------------------------------------------------------
float4 AeroPlasmaSheath(AeroVsOut inp)
{
    float plasma = saturate(-inp.opacityMachTanSeed.x);
    float heat = max(inp.opacityMachTanSeed.y, 0.0);
    float tanHalf = clamp(inp.opacityMachTanSeed.z, 0.2, 0.7);
    float seed = inp.opacityMachTanSeed.w;
    float phase = inp.tintTime.w;
    float3 center = inp.centerRadius.xyz;
    float core = max(inp.centerRadius.w, 0.5);
    float coneLen = max(inp.fwdLength.w, 1.0);
    float3 fwd = normalize(inp.fwdLength.xyz);
    float3 right = normalize(cross(fwd, abs(fwd.y) < 0.92 ? float3(0, 1, 0) : float3(1, 0, 0)));
    float3 up = cross(right, fwd);

    float3 rayWorld = WeatherComputeScreenRayWorld(inp.uv);
    float rayScale = max(length(rayWorld), 1e-5);
    float3 rayDir = rayWorld / rayScale;

    // Ray in ship frame (origin = craft center) against a tight ellipsoid: z in [-coneLen, +1.45 core].
    float3 o = -center;
    float3 oS = float3(dot(o, right), dot(o, up), dot(o, fwd));
    float3 dS = float3(dot(rayDir, right), dot(rayDir, up), dot(rayDir, fwd));
    float zLo = -coneLen;
    float zHi = core * 1.45;
    float zMid = 0.5 * (zLo + zHi);
    float rAxis = core * 1.9 + coneLen * tanHalf * 0.14;
    float3 invAxes = float3(1.0 / rAxis, 1.0 / rAxis, 1.0 / (0.5 * (zHi - zLo)));
    float3 oE = float3(oS.x, oS.y, oS.z - zMid) * invAxes;
    float3 dE = dS * invAxes;
    float qa = dot(dE, dE);
    float qb = dot(oE, dE);
    float qc = dot(oE, oE) - 1.0;
    float disc = qb * qb - qa * qc;
    if (disc <= 0.0 || qa <= 1e-12) return 0;
    float sq = sqrt(disc);
    float t0 = max(0.0, (-qb - sq) / qa);
    float t1 = (-qb + sq) / qa;
    float fullHwDepth = DepthSrc.Load(int3((int2)inp.pos.xy, 0));
    float fullRayDist = fullHwDepth <= 1e-8 ? 1e6 : WeatherLinearizeDepth(fullHwDepth) * rayScale;
    t1 = min(t1, fullRayDist);
    if (t1 <= t0) return 0;

    const int STEPS = 20;
    float stepSize = (t1 - t0) / STEPS;
    float dsN = stepSize / core;
    float jitter = frac(52.9829189 * frac(dot(inp.pos.xy, float2(0.06711056, 0.00583715))));
    float softWidth = max(1.5, core * 0.12);

    float zN = core * 0.95;
    float standoff = core * (0.10 + 0.08 * plasma);
    float bowR = core * 1.25;
    float wCap = max(core * (0.10 + 0.05 * plasma), stepSize * 0.6);
    float rEnvBase = core * (1.0 + 0.10 * plasma);
    float wEnv = max(core * (0.16 + 0.12 * plasma), stepSize * 0.6);
    float3 amber = float3(1.0, 0.52, 0.14);
    float3 whiteGold = float3(1.0, 0.94, 0.78);
    float3 orange = float3(1.0, 0.45, 0.08);
    float3 violet = float3(0.68, 0.24, 1.0);
    float heatMix = saturate(heat / 1.6);

    float alpha = 0;
    float3 rgb = 0;
    [loop] for (int i = 0; i < STEPS; ++i)
    {
        float t = t0 + (i + jitter) * stepSize;
        float3 pS = oS + dS * t;
        float z = pS.z;
        float2 cs = pS.xy;
        float radial = length(cs);
        float ang = radial > 1e-5 ? atan2(cs.y, cs.x) : 0.0;
        float zn = z / core;
        float turb = 0.5 + 0.5 * sin(ang * 5.0 + phase * 7.0 + seed * 13.0 + zn * 2.1)
                         * sin(ang * 3.0 - phase * 4.0 + zn * 1.3);

        // Detached parabolic bow-shock cap ahead of the nose, wrapping around the leading flanks.
        float zs = zN + standoff - radial * radial / (2.0 * bowR);
        float slope = radial / bowR;
        float dn = (z - zs) / sqrt(1.0 + slope * slope);
        float capMask = smoothstep(-0.25 * core, 0.15 * core, z);
        float cap = exp2(-3.0 * dn * dn / (wCap * wCap)) * capMask * (0.86 + 0.14 * turb);
        float stag = exp2(-radial * radial / (0.30 * core * core));
        float3 capCol = lerp(amber, whiteGold, saturate(stag * 0.9 + 0.35 * heatMix))
                      * (2.2 + 5.5 * plasma) * (1.0 + 2.6 * stag);

        // Swept luminous shear layer hugging the hull flanks.
        float behind = max(0.0, -z);
        float rEnv = rEnvBase + behind * tanHalf * 0.35;
        float dEnv = (radial - rEnv) / wEnv;
        float envMask = smoothstep(-coneLen * 0.9, -core * 0.2, z) * (1.0 - smoothstep(core * 0.55, core * 1.05, z));
        float env = exp2(-2.5 * dEnv * dEnv) * envMask * exp(-behind / (coneLen * 0.55)) * (0.75 + 0.25 * turb);
        float3 envCol = orange * (2.2 + 4.2 * plasma);

        // Long billowing ionized wake behind the stern: orange-amber core -> glowing violet-magenta, streaming embers along -fwd.
        float u = saturate((-z - core * 0.35) / coneLen);
        float wakeMask = smoothstep(0.0, 0.05, u) * pow(max(1.0 - u, 0.0), 0.72);
        float rW = core * (0.85 + 0.55 * u) + u * coneLen * tanHalf * 0.12;
        float wr = radial / max(rW, 1e-3);
        float streak = 0.55 + 0.45 * sin(ang * 7.0 + seed * 17.0 + zn * 2.4 + phase * 9.0)
                                  * sin(ang * 3.0 - phase * 5.0 + zn * 0.9);
        // Fast ember filaments advected down the wake (phase increases -> pattern slides toward -fwd).
        float ember = pow(saturate(0.5 + 0.5 * sin(zn * 0.55 + phase * 38.0 + ang * 4.0 + seed * 23.0)), 6.0)
                    * pow(saturate(0.5 + 0.5 * sin(ang * 9.0 - zn * 0.21 + phase * 17.0)), 3.0);
        float wake = wakeMask * exp2(-1.5 * wr * wr) * (0.5 + 0.9 * streak + 1.8 * ember) * (0.7 + 0.9 * plasma);
        float upBias = 0.5 + 0.5 * clamp(cs.y / max(rW, 1e-3), -1.0, 1.0);
        float violetMix = saturate(smoothstep(0.06, 0.55, u) * (0.60 + 0.40 * upBias));
        float3 wakeCol = lerp(orange * (2.4 + 3.4 * plasma), violet * (2.0 + 3.2 * plasma), violetMix)
                       * (1.0 + 1.5 * ember);

        float soft = saturate((fullRayDist - t) / softWidth);
        float dens = (cap + env + wake) * soft;
        float3 emis = (cap * capCol + env * envCol + wake * wakeCol) * soft;
        float aStep = saturate(dens * dsN * 0.5);
        rgb += (1 - alpha) * emis * dsN * 1.5;
        alpha += (1 - alpha) * aStep;
    }

    float fade = smoothstep(0.03, 0.14, plasma);
    rgb *= fade;
    alpha = min(saturate(alpha) * fade, 0.88);
    if (any(rgb != rgb) || alpha != alpha) return 0;
    return float4(clamp(rgb, float3(0.0, 0.0, 0.0), float3(16.0, 16.0, 16.0)), alpha);
}

float4 __pixel_shader(AeroVsOut inp) : SV_Target0
{
    float opacity = inp.opacityMachTanSeed.x;
    if (opacity < -1e-4) return AeroPlasmaSheath(inp);
    if (opacity <= 1e-4) return 0;
    float3 center = inp.centerRadius.xyz;
    float core = inp.centerRadius.w;
    float coneLen = inp.fwdLength.w;
    float boundR = max(core * 3.6, coneLen * 1.55);
    float3 rayWorld = WeatherComputeScreenRayWorld(inp.uv);
    float rayScale = max(length(rayWorld), 1e-5);
    float3 rayDir = rayWorld / rayScale;
    float along = dot(center, rayDir);
    float discriminant = boundR * boundR - dot(center, center) + along * along;
    if (discriminant <= 0) return 0;
    float halfChord = sqrt(discriminant);
    float t0 = max(0, along - halfChord);
    float t1 = along + halfChord;
    float fullHwDepth = DepthSrc.Load(int3((int2)inp.pos.xy, 0));
    float fullRayDist = fullHwDepth <= 1e-8 ? 1e6 : WeatherLinearizeDepth(fullHwDepth) * rayScale;
    t1 = min(t1, fullRayDist);
    if (t1 <= t0) return 0;

    float3 fwd = normalize(inp.fwdLength.xyz);
    float3 right = normalize(cross(fwd, abs(fwd.y) < 0.92 ? float3(0, 1, 0) : float3(1, 0, 0)));
    float3 up = cross(right, fwd);
    float phase = inp.tintTime.w;
    float seed = inp.opacityMachTanSeed.w;
    float tanHalf = inp.opacityMachTanSeed.z;
    float3 sunDir = normalize(ws_sunFlash.xyz + float3(1e-4, 1e-4, 1e-4));
    float sun = saturate(dot(sunDir, -rayDir));
    float hg = (1.0 - 0.36) / max(pow(1.36 - 1.2 * sun, 1.5), 0.2);
    float3 light = 0.32 * float3(0.57, 0.7, 0.9) + max(FogParams0.rgb, float3(0.08, 0.08, 0.1)) * (0.38 + 0.22 * hg);
    float stepSize = (t1 - t0) * 0.1;
    float alpha = 0;
    float3 rgb = 0;
    [unroll] for (int i = 0; i < 10; ++i)
    {
        float t = t0 + (i + 0.5) * stepSize;
        float3 p = rayDir * t - center;
        float z = dot(p, fwd);
        float2 crossSection = float2(dot(p, right), dot(p, up));
        float radial = length(crossSection);
        float axialMask = smoothstep(-coneLen, -coneLen * 0.73, z) * (1 - smoothstep(coneLen * 0.03, coneLen * 0.22, z));
        float rCone = core * 0.65 + max(0, coneLen * 0.22 - z) * tanHalf;
        float width = max(1.2, core * 0.22);
        float dShell = (radial - rCone) / width;
        float shell = exp2(-2.0 * dShell * dShell);
        float dLip = (z - coneLen * 0.04) / max(core * 0.42, 1.0);
        float lip = exp2(-4.0 * dLip * dLip);
        float wisp = 0.76 + 0.24 * sin(dot(crossSection, float2(0.7, 1.3)) + z * 1.8 + phase * 2.6 + seed * 11)
                                  * sin(dot(crossSection, float2(1.9, -0.8)) - z * 0.8 + phase * 1.7);
        float softDepth = saturate((fullRayDist - t) / 2.5);
        float a = saturate(opacity * axialMask * (shell + lip * shell * 0.65) * wisp * softDepth * stepSize * 0.085);
        rgb += (1 - alpha) * a * light * max(inp.tintTime.rgb, float3(0, 0, 0));
        alpha += (1 - alpha) * a;
    }
    float alphaClamped = saturate(alpha);
    float alphaOut = min(alphaClamped, 0.88);
    float3 safeRgb = clamp(rgb, float3(0.0, 0.0, 0.0), float3(8.0, 8.0, 8.0));
    float scale = alphaClamped > 1e-5 ? (alphaOut / alphaClamped) : 0.0;
    return float4(safeRgb * scale, alphaOut);
}
