// RevaleWeather Phase 6 — Physically Based Light Optics (shared inline HLSL snippet)
// Injected cleanly into SE 1.211 Lighting/LightSpot.hlsl and Lighting/LightPoint.hlsl
// via RevRenderBus.RegisterShaderPatch (self-contained, zero external includes, zero new GPU buffers/slots).
// Relies strictly on DiffuseLight, SpecularLight, MaterialRadiance, and M_PI already in scope via Light.hlsli.

// Frostbite 2014 (Lagarde & de Rousiers) squared angular penumbra attenuation.
// Zero sentinel (innerCos <= 0) returns rawMask untouched for bit-exact vanilla parity (RF-5).
float3 RevaleEvalSpotPenumbraMask(float ldac, float apertureCos, float innerCos, float3 rawMask)
{
    float3 rlo_out = rawMask;
    if (innerCos > 0.0)
    {
        float rlo_safeInner = max(innerCos, apertureCos + 1e-4);
        float rlo_ang = saturate((ldac - apertureCos) / (rlo_safeInner - apertureCos));
        rlo_ang *= rlo_ang;
        rlo_out = lerp(float3(1.0, 1.0, 1.0), rawMask, 0.35) * rlo_ang;
    }
    return rlo_out;
}

// Jimenez (2014) Interleaved Gradient Noise 2x2 PCF rotation + emitter-scaled penumbra radius.
// Zero sentinel (emitterRadius <= 0) returns sampleXy untouched for bit-exact vanilla parity (RF-5).
float2 RevaleRotatePcfOffset(float2 sampleXy, float2 svPosXy, float emitterRadius, float dist)
{
    float2 rlo_out = sampleXy;
    if (emitterRadius > 0.0)
    {
        float rlo_phi = 6.2831853 * frac(52.9829189 * frac(dot(svPosXy, float2(0.06711056, 0.00583715))));
        float rlo_s = 0.0;
        float rlo_c = 1.0;
        sincos(rlo_phi, rlo_s, rlo_c);
        float2 rlo_rot = float2(sampleXy.x * rlo_c - sampleXy.y * rlo_s, sampleXy.x * rlo_s + sampleXy.y * rlo_c);
        float rlo_pcfScale = clamp(1.0 + emitterRadius * 3.8 * saturate(12.0 / max(dist, 2.0)), 1.0, 3.5);
        rlo_out = rlo_rot * rlo_pcfScale;
    }
    return rlo_out;
}

// Karis (2013) Sphere Representative Point + Energy-Conserving Roughness Widening into SE's SpecularPhong.
// Zero sentinel (emitterRadius <= 0) evaluates exact vanilla MaterialRadiance for bit-exact parity (RF-5).
float3 RevaleCalcAreaLightRadiance(
    float3 albedo,
    float3 f0,
    float gloss,
    float3 N,
    float3 V,
    float3 surfaceToLight,
    float dist,
    float3 lightColor,
    float gFactor,
    float dFactor,
    float emitterRadius)
{
    float rlo_safeDist = max(dist, 1e-4);
    float3 rlo_L = surfaceToLight / rlo_safeDist;
    float3 rlo_out = float3(0.0, 0.0, 0.0);

    if (emitterRadius <= 0.0)
    {
        float3 rlo_H = normalize(V + rlo_L);
        rlo_out = lightColor * MaterialRadiance(albedo, float3(1.0, 1.0, 1.0), f0, gloss * gFactor, N, rlo_L, V, rlo_H, dFactor);
    }
    else
    {
        float rlo_rEmit = clamp(emitterRadius, 0.0, 2.0);
        float3 rlo_R = reflect(-V, N);
        float3 rlo_centerToRay = dot(surfaceToLight, rlo_R) * rlo_R - surfaceToLight;
        float rlo_cLen = length(rlo_centerToRay);
        float3 rlo_closestPt = surfaceToLight + rlo_centerToRay * saturate(rlo_rEmit / max(rlo_cLen, 1e-4));
        float rlo_cpLenSq = dot(rlo_closestPt, rlo_closestPt);
        float3 rlo_Lspec = (rlo_cpLenSq > 1e-8) ? (rlo_closestPt * rsqrt(rlo_cpLenSq)) : rlo_L;

        float3 rlo_vhSum = V + rlo_Lspec;
        float rlo_vhLenSq = dot(rlo_vhSum, rlo_vhSum);
        float3 rlo_Hspec = (rlo_vhLenSq > 1e-8) ? (rlo_vhSum * rsqrt(rlo_vhLenSq)) : N;

        float rlo_baseGloss = saturate(gloss * gFactor);
        float rlo_baseRough = 1.0 - rlo_baseGloss;
        float rlo_alpha = rlo_baseRough * rlo_baseRough;
        float rlo_alphaPrime = clamp(rlo_alpha + rlo_rEmit / (2.0 * max(rlo_safeDist, 0.15)), 0.002, 0.99);
        float rlo_specGloss = 1.0 - sqrt(rlo_alphaPrime);

        float rlo_ndotl = dot(rlo_L, N);
        float rlo_ln = saturate(rlo_ndotl);
        float rlo_wrapRange = rlo_rEmit * 4.0;
        if (rlo_safeDist < rlo_wrapRange && rlo_rEmit > 1e-4)
        {
            float rlo_prox = saturate(1.0 - rlo_safeDist / rlo_wrapRange);
            float rlo_wrap = rlo_prox * 0.25;
            float rlo_lnWrap = saturate((rlo_ndotl + rlo_wrap) / (1.0 + rlo_wrap));
            rlo_ln = max(rlo_ln, lerp(rlo_ln, rlo_lnWrap, 0.5));
        }

        float rlo_vn = saturate(dot(V, N));
        float rlo_lv = saturate(dot(rlo_L, V));
        float rlo_lnSpec = saturate(dot(rlo_Lspec, N));
        float rlo_nhSpec = saturate(dot(N, rlo_Hspec));
        float rlo_vhSpec = saturate(dot(V, rlo_Hspec));

        float3 rlo_diffuse = DiffuseLight(rlo_ln, rlo_vn, rlo_lv, albedo, rlo_baseGloss) * dFactor * rlo_ln;
        float3 rlo_specular = SpecularLight(rlo_lnSpec, rlo_nhSpec, rlo_vn, rlo_vhSpec, f0, rlo_specGloss) * rlo_lnSpec;
        rlo_out = lightColor * (rlo_diffuse + rlo_specular);
    }

    return rlo_out;
}
