using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Matches VolumetricSpotlights.hlsl StructuredBuffer&lt;VolSpotLightGpu&gt; : register(t81)
    /// byte-for-byte (128 bytes = 8 float4s, 16-byte aligned).
    /// M11..M44 store SE's GPU-ready SpotlightConstants.ShadowMatrix directly (already transposed by
    /// MyLightComponent.WriteSpotlightConstants for HLSL column-major mul(float4(p, 1.0), ShadowMatrix),
    /// matching GameContent/Shaders/Lighting/LightSpot.hlsl:64).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VolSpotLightGpu
    {
        public float PosX, PosY, PosZ, Range;
        public float DirX, DirY, DirZ, ApertureCos;
        public float ColorR, ColorG, ColorB, Falloff;
        public float ShadowSlot, ShadowRange, EmitterRadius, InnerApertureCos;
        public float M11, M12, M13, M14;
        public float M21, M22, M23, M24;
        public float M31, M32, M33, M34;
        public float M41, M42, M43, M44;
    }

    /// <summary>
    /// Matches VolumetricSpotlights.hlsl StructuredBuffer&lt;VolPointLightGpu&gt; : register(t82)
    /// byte-for-byte (32 bytes = 2 float4s, 16-byte aligned).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct VolPointLightGpu
    {
        public float PosX, PosY, PosZ, Range;
        public float ColorR, ColorG, ColorB, Falloff;
    }

    /// <summary>
    /// Matches VolumetricSpotlights.hlsl / VolumetricSpotlightsComposite.hlsl
    /// cbuffer SpotlightVolCB : register(b11) byte-for-byte (128 bytes = 8 float4s, 16-byte aligned).
    /// Safe same-owner reuse with CloudEnvCB (b11): Clouds run in AfterAtmosphere, Spotlights run in
    /// BeforeLighting / AfterTransparent, and both unbind b11 in finally (avoids HopelessWater b12/b13).
    /// </summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct SpotlightVolCbData
    {
        /// <summary>x=spotCount, y=pointCount, z=halfW, w=halfH.</summary>
        public CbFloat4 CountsAndSize;
        /// <summary>x=sigmaScatter, y=clearAirSigma, z=anisotropyG, w=maxVolDist.</summary>
        public CbFloat4 ScatterParams;
        /// <summary>rgb=mediumTint, w=pointHaloGain.</summary>
        public CbFloat4 ScatterTintAndGain;
        /// <summary>x=blueNoisePhase, y=marchSteps, z=debugLightsFlag, w=indoorClampRatio.</summary>
        public CbFloat4 FrameMeta;
        /// <summary>x=fullW, y=fullH, z=hdrKneeMax, w=nearApexClamp.</summary>
        public CbFloat4 FullSizeAndKnee;
        public CbFloat4 Reserved0;
        public CbFloat4 Reserved1;
        public CbFloat4 Reserved2;
    }

    /// <summary>
    /// Physically scaled atmospheric and weather scattering parameters for volumetric ship spotlights
    /// and point-light fog halos. Pure C# + VRageMath (WEATHER_NO_GAME).
    /// </summary>
    public struct VolumetricMediumParams
    {
        public bool IsActive;
        public float SigmaScatter;
        public float ClearAirSigma;
        public float AnisotropyG;
        public Vector3 MediumTint;
        public float PointHaloGain;
        public float MaxVolDistance;
        public float IndoorClampRatio;
    }

    /// <summary>
    /// CPU-side spotlight candidate extracted from SE's MyCullResults.SpotLights prior to filtering and GPU packing.
    /// </summary>
    public struct SpotLightCandidate
    {
        public Vector3 CamRelPos;
        public Vector3 Direction;
        public float Range;
        public float ApertureCos;
        public Vector3 LinearColor;
        public float Falloff;
        /// <summary>-1 for unshadowed, or 0..3 matching SpotShadow0..3 (t83..t86).</summary>
        public int ShadowSlot;
        public float ShadowRange;
        /// <summary>GPU-ready shadow projection matrix matching SE SpotlightConstants.ShadowMatrix.</summary>
        public Matrix ShadowMatrix;
        /// <summary>Physical emitter lens radius in meters [0, LightOpticsModel.MaxSpotEmitterRadius] (0 = legacy pinpoint).</summary>
        public float EmitterRadius;
        /// <summary>Frostbite inner-cone cosine [0, 0.9999] (0 = legacy smoothstep sentinel).</summary>
        public float InnerApertureCos;
    }

    /// <summary>
    /// CPU-side point-light candidate extracted from SE's MyCullResults.PointLights prior to filtering and GPU packing.
    /// </summary>
    public struct PointLightCandidate
    {
        public Vector3 CamRelPos;
        public float Range;
        public Vector3 LinearColor;
        public float Falloff;
    }

    /// <summary>
    /// Adaptive per-frame volumetric raymarch budget balancing scene light density, weather
    /// visibility (Clear air vs. active Fog/Blizzard/Rain), and closed-loop GPU frame-time pressure.
    /// </summary>
    public struct VolumetricAdaptiveBudget
    {
        public int MaxSpots;
        public int MaxPoints;
        public int MarchSteps;
    }

    /// <summary>
    /// Pure core scattering curves, spotlight priority/filtering (RF-5), point-light deduplication,
    /// adaptive dense-hangar GPU budgeting, and GPU constant/structured-buffer packers for Phase 5/6
    /// Volumetric Ship Spotlights.
    /// Compiles cleanly under WEATHER_NO_GAME with zero SharpDX/Render11/Sandbox dependencies.
    /// </summary>
    public static class VolumetricLightModel
    {
        public const int MaxVolumetricSpotLights = 32;
        public const int MaxVolumetricPointLights = 24;
        public const int MaxSpotShadowMaps = 16;

        public const float GpuThrottleRecoverMs = 0.55f;
        public const float GpuThrottleEngageMs = 0.80f;
        public const float GpuThrottleHardMs = 1.15f;

        public const float MinAirDensityThreshold = 0.01f;
        // Physically calibrated clear-air scattering sigma_s (m^-1) matched to true 1/(4*PI) RTE phase
        // and SE 1.211 LBuffer HDR + EyeAdaptation scale (Hillaire SIGGRAPH 2015 / Wronski SIGGRAPH 2014).
        // Clear night air stays delicately atmospheric (~18x subtler than v0.2.0), while heavy fog/rain/blizzard
        // surge cleanly 5x-11x without blowing out auto-exposure or bleaching colored lights.
        public const float BaseClearNightSigma = 0.0011f;
        public const float ClearAirAnisotropyG = 0.64f;

        public const float MinSpotRangeMeters = 0.1f;
        public const float MaxSpotApertureCos = 0.9995f;
        public const float MinSpotApertureCos = 0.01f;
        public const float MinPointLightRangeMeters = 2.5f;
        public const float SpotPointDedupeRadiusMeters = 1.5f;

        public const float DefaultMaxVolDistance = 260.0f;
        // Chroma-preserving soft HDR ceiling (shoulder starts at 1.25) so stacked fog beams never bleach
        // saturated block colors to white under SE's Hable filmic tonemapper.
        public const float DefaultHdrKneeMax = 2.5f;
        public const float DefaultNearApexClamp = 1.25f;

        static readonly Vector3 ClearAirTint = new Vector3(0.90f, 0.94f, 1.00f);

        /// <summary>
        /// Computes atmospheric and weather scattering parameters for the camera position.
        /// Returns IsActive=false (0.00 ms bypass) in vacuum or when airDensity &lt; 0.01.
        /// Preserves ClearAirSigma separately so the shader's RoomMask indoor clamp drops storm
        /// glare back to subtle clear-air baseline inside pressurized hangars (RF-5).
        /// </summary>
        public static VolumetricMediumParams ComputeMediumParams(
            bool hasPlanet,
            float airDensityAtCam,
            WeatherArchetype archetype,
            float weatherIntensity,
            float fogDensity,
            Vector3 fogTint,
            float sunElevation,
            float intensityScale)
        {
            if (!hasPlanet
                || !IsFinite(airDensityAtCam)
                || airDensityAtCam < MinAirDensityThreshold
                || !IsFinite(intensityScale)
                || intensityScale <= 1e-4f)
            {
                return new VolumetricMediumParams
                {
                    IsActive = false,
                    SigmaScatter = 0f,
                    ClearAirSigma = 0f,
                    AnisotropyG = ClearAirAnisotropyG,
                    MediumTint = Vector3.One,
                    PointHaloGain = 0f,
                    MaxVolDistance = 0f,
                    IndoorClampRatio = 0f,
                };
            }

            float airScale = Clamp(airDensityAtCam, 0f, 1.5f);
            float scale = Clamp(intensityScale, 0f, 4.0f);
            float wInt = IsFinite(weatherIntensity) ? Clamp01(weatherIntensity) : 0f;
            float fDens = IsFinite(fogDensity) ? Math.Max(0f, fogDensity) : 0f;
            float sunElev = IsFinite(sunElevation) ? Clamp(sunElevation, -1f, 1f) : 0f;

            // Clear-air night beams stay subtle and crisp, tapering down under bright noon sun (~0.42x),
            // while heavy weather fog/rain/snow remains clearly readable in daytime (~0.82x).
            float dayT = Smoothstep(0.10f, 0.85f, sunElev);
            float clearSunAtten = Lerp(1.0f, 0.42f, dayT);
            float stormSunAtten = Lerp(1.0f, 0.82f, dayT);

            float clearAirSigma = BaseClearNightSigma * airScale * scale * clearSunAtten;

            float targetG;
            float stormSurgeMult;
            Vector3 archetypeTint;
            GetArchetypeScatteringProfile(archetype, out targetG, out stormSurgeMult, out archetypeTint);

            bool hasActiveMedium = archetype != WeatherArchetype.Clear
                && archetype != WeatherArchetype.WindOnly
                && (wInt > 1e-4f || fDens > 1e-5f);

            float effectiveW = 0f;
            if (hasActiveMedium)
            {
                float fogImpliedW = Clamp01(fDens / 0.020f) * 0.85f;
                effectiveW = Clamp01(Math.Max(wInt, fogImpliedW));
            }

            float extraFogMult = hasActiveMedium
                ? Clamp(fDens / 0.020f, 0f, 1.5f) * 1.6f * effectiveW
                : 0f;
            float totalSurgeMult = hasActiveMedium
                ? Math.Min(10.0f, Lerp(1.0f, stormSurgeMult + extraFogMult, effectiveW))
                : 1.0f;

            float effSunAtten = Lerp(clearSunAtten, stormSunAtten, effectiveW);
            float sigmaScatter = BaseClearNightSigma * airScale * scale * totalSurgeMult * effSunAtten;
            if (sigmaScatter < clearAirSigma)
                sigmaScatter = clearAirSigma;

            float anisotropyG = Lerp(ClearAirAnisotropyG, targetG, effectiveW);

            Vector3 weatherTint = archetypeTint;
            if (hasActiveMedium && IsFiniteVec3(fogTint))
            {
                Vector3 clampedFogTint = new Vector3(
                    Clamp(fogTint.X, 0f, 1.25f),
                    Clamp(fogTint.Y, 0f, 1.25f),
                    Clamp(fogTint.Z, 0f, 1.25f));
                if (clampedFogTint.LengthSquared() > 1e-4f)
                {
                    // Preserve live weather hue while keeping dark ash/fog shafts readable
                    Vector3 liftedFog = new Vector3(
                        Math.Max(clampedFogTint.X, 0.25f * archetypeTint.X),
                        Math.Max(clampedFogTint.Y, 0.25f * archetypeTint.Y),
                        Math.Max(clampedFogTint.Z, 0.25f * archetypeTint.Z));
                    weatherTint = Vector3.Lerp(archetypeTint, liftedFog, 0.55f);
                }
            }
            Vector3 mediumTint = Vector3.Lerp(ClearAirTint, weatherTint, effectiveW);

            // Keep indoor/clear-air interior light halos whisper-subtle (0.14x), surging naturally in fog/storms (0.85x)
            float pointHaloGain = Lerp(0.14f, 0.85f, effectiveW) * airScale * scale * effSunAtten;
            float indoorClampRatio = sigmaScatter > 1e-6f
                ? Clamp01(clearAirSigma / sigmaScatter)
                : 1.0f;

            return new VolumetricMediumParams
            {
                IsActive = true,
                SigmaScatter = sigmaScatter,
                ClearAirSigma = clearAirSigma,
                AnisotropyG = anisotropyG,
                MediumTint = mediumTint,
                PointHaloGain = pointHaloGain,
                MaxVolDistance = DefaultMaxVolDistance,
                IndoorClampRatio = indoorClampRatio,
            };
        }

        public static int GetMarchStepsForQuality(QualityPreset quality)
        {
            switch (quality)
            {
                case QualityPreset.Low: return 12;
                case QualityPreset.High: return 20;
                default: return 16;
            }
        }

        /// <summary>
        /// Computes an adaptive volumetric spotlight/point-light count and raymarch step budget.
        /// Keeps small scenes (&lt;= 9 lights in active weather) at full preset march steps while
        /// preventing dense 32–128 spotlight hangars (and 4-in-1 modded floodlight walls) or Clear-air
        /// scenes from approaching the 1.5 ms GPU safety cutoff. Always keeps MaxSpots &gt;= 6 so all
        /// 4 shadowed volumetric beams remain protected even under heavy GPU throttling.
        /// </summary>
        public static VolumetricAdaptiveBudget ComputeAdaptiveVolumetricBudget(
            QualityPreset quality,
            VolumetricMediumParams medium,
            int activeSpotCandidates,
            float gpuThrottle)
        {
            float throttle = IsFinite(gpuThrottle) ? Clamp01(gpuThrottle) : 0f;
            float clearRef = Math.Max(SanitizeNonNegative(medium.ClearAirSigma), 1e-6f);
            bool isClearAir = !medium.IsActive || (SanitizeNonNegative(medium.SigmaScatter) <= clearRef * 1.15f);

            int maxSpotsCap;
            int maxPointsCap;
            int baseSteps;
            int stepWorkBudget;

            if (isClearAir)
            {
                switch (quality)
                {
                    case QualityPreset.Low:
                        maxSpotsCap = 8;
                        maxPointsCap = 8;
                        baseSteps = 8;
                        stepWorkBudget = 64;
                        break;
                    case QualityPreset.High:
                        maxSpotsCap = 12;
                        maxPointsCap = 12;
                        baseSteps = 12;
                        stepWorkBudget = 112;
                        break;
                    default:
                        maxSpotsCap = 10;
                        maxPointsCap = 10;
                        baseSteps = 10;
                        stepWorkBudget = 88;
                        break;
                }
            }
            else
            {
                // Cap volumetric beams <= 16 in active weather so 100% of packed beams fit inside
                // Phase 6's 16-slot cached spotlight shadow pool (zero unshadowed ceiling/wall bleed).
                switch (quality)
                {
                    case QualityPreset.Low:
                        maxSpotsCap = 10;
                        maxPointsCap = 12;
                        baseSteps = 12;
                        stepWorkBudget = 96;
                        break;
                    case QualityPreset.High:
                        maxSpotsCap = 16;
                        maxPointsCap = 20;
                        baseSteps = 20;
                        stepWorkBudget = 192;
                        break;
                    default:
                        maxSpotsCap = 12;
                        maxPointsCap = 16;
                        baseSteps = 16;
                        stepWorkBudget = 144;
                        break;
                }
            }

            if (throttle > 1e-4f)
            {
                int minThrottledSpots = Math.Min(maxSpotsCap, 6);
                int minThrottledPoints = Math.Min(maxPointsCap, 8);
                maxSpotsCap = ClampInt((int)Math.Round(Lerp(maxSpotsCap, minThrottledSpots, throttle)), 6, MaxVolumetricSpotLights);
                maxPointsCap = ClampInt((int)Math.Round(Lerp(maxPointsCap, minThrottledPoints, throttle)), 6, MaxVolumetricPointLights);
                stepWorkBudget = Math.Max(48, (int)Math.Round(Lerp(stepWorkBudget, 48f, throttle)));
            }

            int effectiveSpots = activeSpotCandidates > 0 ? Math.Min(activeSpotCandidates, maxSpotsCap) : 0;
            int steps = baseSteps;
            if (effectiveSpots > 0)
            {
                int budgetedSteps = stepWorkBudget / effectiveSpots;
                steps = ClampInt(Math.Min(baseSteps, budgetedSteps), 8, baseSteps);
            }

            return new VolumetricAdaptiveBudget
            {
                MaxSpots = maxSpotsCap,
                MaxPoints = maxPointsCap,
                MarchSteps = steps,
            };
        }

        /// <summary>
        /// Closed-loop hysteresis governor for volumetric spotlight GPU pressure in [0..1].
        /// Engages above 0.80 ms (well before the 1.50 ms safety cutoff), ramps rapidly above 1.15 ms,
        /// holds steady inside the [0.55..0.80 ms] deadband to avoid oscillation, and recovers smoothly
        /// below 0.55 ms.
        /// </summary>
        public static float UpdateGpuThrottle(float currentThrottle, float recentGpuMs, float dtSec)
        {
            float cur = IsFinite(currentThrottle) ? Clamp01(currentThrottle) : 0f;
            if (!IsFinite(recentGpuMs) || recentGpuMs < 0f || !IsFinite(dtSec) || dtSec <= 0f)
                return cur;

            float dt = Clamp(dtSec, 0f, 1.0f);
            if (recentGpuMs > GpuThrottleEngageMs)
            {
                float frac = Clamp01((recentGpuMs - GpuThrottleEngageMs) / Math.Max(GpuThrottleHardMs - GpuThrottleEngageMs, 0.05f));
                float rate = Lerp(0.45f, 1.20f, frac);
                return Clamp01(cur + rate * dt);
            }

            if (recentGpuMs < GpuThrottleRecoverMs)
                return Clamp01(cur - 0.18f * dt);

            return cur;
        }

        struct RankedSpot
        {
            public SpotLightCandidate Candidate;
            public Vector3 UnitDir;
            public Vector3 SanitizedColor;
            public int EffectiveShadowSlot;
            public float Score;
        }

        [ThreadStatic]
        static List<RankedSpot> _spotScratch;

        [ThreadStatic]
        static List<RankedPoint> _pointScratch;

        static readonly Comparison<RankedSpot> SpotSortComparison = CompareRankedSpots;
        static readonly Comparison<RankedPoint> PointSortComparison = CompareRankedPoints;

        static int CompareRankedSpots(RankedSpot a, RankedSpot b)
        {
            bool aShadow = a.EffectiveShadowSlot >= 0;
            bool bShadow = b.EffectiveShadowSlot >= 0;
            if (aShadow != bShadow)
                return aShadow ? -1 : 1;

            int cmp = b.Score.CompareTo(a.Score);
            if (cmp != 0)
                return cmp;

            return a.EffectiveShadowSlot.CompareTo(b.EffectiveShadowSlot);
        }

        static int CompareRankedPoints(RankedPoint a, RankedPoint b)
        {
            return b.Score.CompareTo(a.Score);
        }

        /// <summary>
        /// Filters degenerate spotlights (RF-5), prioritizes shadow-casting lights (ShadowSlot 0..3)
        /// first, sorts remaining spotlights by relevance, caps at maxSpots (default 32), and packs
        /// exact 128-byte VolSpotLightGpu records. Zero steady-state heap allocations via thread-local scratch.
        /// </summary>
        public static int SelectAndPackSpotlights(
            IReadOnlyList<SpotLightCandidate> candidates,
            VolSpotLightGpu[] dest,
            int maxSpots = MaxVolumetricSpotLights)
        {
            if (candidates == null || candidates.Count == 0 || dest == null || dest.Length == 0 || maxSpots <= 0)
                return 0;

            int limit = Math.Min(Math.Min(maxSpots, MaxVolumetricSpotLights), dest.Length);
            List<RankedSpot> valid = _spotScratch;
            if (valid == null)
            {
                valid = new List<RankedSpot>(Math.Max(64, candidates.Count));
                _spotScratch = valid;
            }
            else
            {
                valid.Clear();
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                SpotLightCandidate c = candidates[i];
                if (!IsFiniteVec3(c.CamRelPos) || !IsFiniteVec3(c.Direction) || !IsFiniteVec3(c.LinearColor))
                    continue;
                if (!IsFinite(c.Range) || c.Range <= MinSpotRangeMeters)
                    continue;
                if (!IsFinite(c.ApertureCos) || c.ApertureCos >= MaxSpotApertureCos || c.ApertureCos <= MinSpotApertureCos)
                    continue;

                float dirLenSq = c.Direction.LengthSquared();
                if (!IsFinite(dirLenSq) || dirLenSq < 1e-6f)
                    continue;

                float r = c.LinearColor.X > 0f ? c.LinearColor.X : 0f;
                float g = c.LinearColor.Y > 0f ? c.LinearColor.Y : 0f;
                float b = c.LinearColor.Z > 0f ? c.LinearColor.Z : 0f;
                float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                if (!IsFinite(luma) || luma <= 1e-5f)
                    continue;

                Vector3 unitDir = c.Direction / (float)Math.Sqrt(dirLenSq);
                if (!IsFiniteVec3(unitDir))
                    continue;

                int shadowSlot = (c.ShadowSlot >= 0 && c.ShadowSlot < MaxSpotShadowMaps && IsFiniteMatrix(c.ShadowMatrix))
                    ? c.ShadowSlot
                    : -1;

                float dist = (float)Math.Sqrt(c.CamRelPos.LengthSquared());
                float effectiveDist = Math.Max(1.0f, dist - c.Range * 0.5f);
                float score = (luma * c.Range) / (effectiveDist * effectiveDist);
                if (!IsFinite(score))
                    score = 0f;

                valid.Add(new RankedSpot
                {
                    Candidate = c,
                    UnitDir = unitDir,
                    SanitizedColor = new Vector3(r, g, b),
                    EffectiveShadowSlot = shadowSlot,
                    Score = score,
                });
            }

            if (valid.Count == 0)
                return 0;

            valid.Sort(SpotSortComparison);

            int outCount = Math.Min(valid.Count, limit);
            int shadowedPacked = 0;
            int usedShadowMask = 0;

            for (int i = 0; i < outCount; i++)
            {
                RankedSpot item = valid[i];
                SpotLightCandidate c = item.Candidate;

                int slot = item.EffectiveShadowSlot;
                if (slot >= 0)
                {
                    int bit = 1 << slot;
                    if (shadowedPacked < MaxSpotShadowMaps && (usedShadowMask & bit) == 0)
                    {
                        usedShadowMask |= bit;
                        shadowedPacked++;
                    }
                    else
                    {
                        slot = -1;
                    }
                }

                // SE 1.211 MyLightComponent.UpdateData transforms block Falloff into 1/(0.001+(Falloff/1.5)^3),
                // yielding values up to 1000 (e.g., 26.29 on ReflectorLight, 3.36 on Headlamp). Preserve up to 64.
                float falloff = (IsFinite(c.Falloff) && c.Falloff > 0.01f) ? Math.Min(c.Falloff, 64f) : 1.0f;
                float emitterRadius = (IsFinite(c.EmitterRadius) && c.EmitterRadius > 0f)
                    ? Clamp(c.EmitterRadius, 0f, LightOpticsModel.MaxSpotEmitterRadius)
                    : 0f;
                float innerApertureCos = 0f;
                if (IsFinite(c.InnerApertureCos) && c.InnerApertureCos > 0f)
                {
                    float minInnerCos = Math.Min(c.ApertureCos + 0.0005f, 0.9999f);
                    innerApertureCos = Clamp(c.InnerApertureCos, minInnerCos, 0.9999f);
                }
                float shadowRange = (slot >= 0)
                    ? ((IsFinite(c.ShadowRange) && c.ShadowRange > MinSpotRangeMeters) ? c.ShadowRange : c.Range)
                    : 0f;

                var gpu = new VolSpotLightGpu
                {
                    PosX = c.CamRelPos.X,
                    PosY = c.CamRelPos.Y,
                    PosZ = c.CamRelPos.Z,
                    Range = c.Range,

                    DirX = item.UnitDir.X,
                    DirY = item.UnitDir.Y,
                    DirZ = item.UnitDir.Z,
                    ApertureCos = c.ApertureCos,

                    ColorR = item.SanitizedColor.X,
                    ColorG = item.SanitizedColor.Y,
                    ColorB = item.SanitizedColor.Z,
                    Falloff = falloff,

                    ShadowSlot = slot >= 0 ? (float)slot : -1f,
                    ShadowRange = shadowRange,
                    EmitterRadius = emitterRadius,
                    InnerApertureCos = innerApertureCos,
                };

                if (slot >= 0)
                {
                    Matrix m = c.ShadowMatrix;
                    gpu.M11 = m.M11; gpu.M12 = m.M12; gpu.M13 = m.M13; gpu.M14 = m.M14;
                    gpu.M21 = m.M21; gpu.M22 = m.M22; gpu.M23 = m.M23; gpu.M24 = m.M24;
                    gpu.M31 = m.M31; gpu.M32 = m.M32; gpu.M33 = m.M33; gpu.M34 = m.M34;
                    gpu.M41 = m.M41; gpu.M42 = m.M42; gpu.M43 = m.M43; gpu.M44 = m.M44;
                }

                dest[i] = gpu;
            }

            return outCount;
        }

        struct RankedPoint
        {
            public PointLightCandidate Candidate;
            public Vector3 SanitizedColor;
            public float Score;
        }

        /// <summary>
        /// Filters point lights (Range &gt;= 2.5 m, finite, non-zero luminance), deduplicates any
        /// point light within 1.5 m of a packed spotlight emitter, sorts nearest/brightest first,
        /// caps at maxPoints (default 24), and packs exact 32-byte VolPointLightGpu records.
        /// Zero steady-state heap allocations via thread-local scratch.
        /// </summary>
        public static int SelectAndPackPointLights(
            IReadOnlyList<PointLightCandidate> candidates,
            VolSpotLightGpu[] packedSpots,
            int packedSpotCount,
            VolPointLightGpu[] dest,
            int maxPoints = MaxVolumetricPointLights)
        {
            if (candidates == null || candidates.Count == 0 || dest == null || dest.Length == 0 || maxPoints <= 0)
                return 0;

            int limit = Math.Min(Math.Min(maxPoints, MaxVolumetricPointLights), dest.Length);
            int spotCount = (packedSpots != null && packedSpotCount > 0)
                ? Math.Min(packedSpotCount, packedSpots.Length)
                : 0;
            const float dedupeDistSq = SpotPointDedupeRadiusMeters * SpotPointDedupeRadiusMeters;

            List<RankedPoint> valid = _pointScratch;
            if (valid == null)
            {
                valid = new List<RankedPoint>(Math.Max(64, candidates.Count));
                _pointScratch = valid;
            }
            else
            {
                valid.Clear();
            }

            for (int i = 0; i < candidates.Count; i++)
            {
                PointLightCandidate c = candidates[i];
                if (!IsFiniteVec3(c.CamRelPos) || !IsFiniteVec3(c.LinearColor))
                    continue;
                if (!IsFinite(c.Range) || c.Range < MinPointLightRangeMeters)
                    continue;

                float r = c.LinearColor.X > 0f ? c.LinearColor.X : 0f;
                float g = c.LinearColor.Y > 0f ? c.LinearColor.Y : 0f;
                float b = c.LinearColor.Z > 0f ? c.LinearColor.Z : 0f;
                float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
                if (!IsFinite(luma) || luma <= 1e-5f)
                    continue;

                bool collocatedWithSpot = false;
                for (int s = 0; s < spotCount; s++)
                {
                    float dx = c.CamRelPos.X - packedSpots[s].PosX;
                    float dy = c.CamRelPos.Y - packedSpots[s].PosY;
                    float dz = c.CamRelPos.Z - packedSpots[s].PosZ;
                    if (dx * dx + dy * dy + dz * dz <= dedupeDistSq)
                    {
                        collocatedWithSpot = true;
                        break;
                    }
                }
                if (collocatedWithSpot)
                    continue;

                float effectiveDist = Math.Max(1.0f, (float)Math.Sqrt(c.CamRelPos.LengthSquared()));
                float score = (luma * c.Range) / (effectiveDist * effectiveDist);
                if (!IsFinite(score))
                    score = 0f;

                valid.Add(new RankedPoint
                {
                    Candidate = c,
                    SanitizedColor = new Vector3(r, g, b),
                    Score = score,
                });
            }

            if (valid.Count == 0)
                return 0;

            valid.Sort(PointSortComparison);

            int outCount = Math.Min(valid.Count, limit);
            for (int i = 0; i < outCount; i++)
            {
                RankedPoint item = valid[i];
                PointLightCandidate c = item.Candidate;
                // SE 1.211 MyLightComponent.UpdateData transforms block Falloff into 1/(0.001+(Falloff/1.5)^3),
                // yielding values up to 1000 (e.g., 26.29 on ReflectorLight, 3.36 on Headlamp). Preserve up to 64.
                float falloff = (IsFinite(c.Falloff) && c.Falloff > 0.01f) ? Math.Min(c.Falloff, 64f) : 1.0f;

                dest[i] = new VolPointLightGpu
                {
                    PosX = c.CamRelPos.X,
                    PosY = c.CamRelPos.Y,
                    PosZ = c.CamRelPos.Z,
                    Range = c.Range,
                    ColorR = item.SanitizedColor.X,
                    ColorG = item.SanitizedColor.Y,
                    ColorB = item.SanitizedColor.Z,
                    Falloff = falloff,
                };
            }

            return outCount;
        }

        /// <summary>
        /// Packs the 128-byte SpotlightVolCB constant buffer (register b11) consumed by both
        /// VolumetricSpotlights.hlsl (Pass A) and VolumetricSpotlightsComposite.hlsl (Pass B).
        /// </summary>
        public static SpotlightVolCbData PackSpotlightCb(
            int spotCount,
            int pointCount,
            int fullW,
            int fullH,
            int halfW,
            int halfH,
            VolumetricMediumParams medium,
            QualityPreset quality,
            float blueNoisePhase,
            DebugOverlayMode debugMode,
            float hdrKneeMax = DefaultHdrKneeMax,
            float nearApexClamp = DefaultNearApexClamp,
            int marchStepsOverride = 0)
        {
            int safeSpots = ClampInt(spotCount, 0, MaxVolumetricSpotLights);
            int safePoints = ClampInt(pointCount, 0, MaxVolumetricPointLights);
            int safeFullW = fullW > 0 ? fullW : 1;
            int safeFullH = fullH > 0 ? fullH : 1;
            int safeHalfW = halfW > 0 ? halfW : 1;
            int safeHalfH = halfH > 0 ? halfH : 1;

            float sigma = medium.IsActive ? SanitizeNonNegative(medium.SigmaScatter) : 0f;
            float clearSigma = medium.IsActive ? SanitizeNonNegative(medium.ClearAirSigma) : 0f;
            float anisoG = IsFinite(medium.AnisotropyG) ? Clamp(medium.AnisotropyG, -0.95f, 0.95f) : ClearAirAnisotropyG;
            float maxDist = IsFinite(medium.MaxVolDistance) && medium.MaxVolDistance > 1f
                ? medium.MaxVolDistance
                : DefaultMaxVolDistance;

            Vector3 tint = IsFiniteVec3(medium.MediumTint)
                ? new Vector3(
                    SanitizeNonNegative(medium.MediumTint.X),
                    SanitizeNonNegative(medium.MediumTint.Y),
                    SanitizeNonNegative(medium.MediumTint.Z))
                : ClearAirTint;
            float haloGain = medium.IsActive ? SanitizeNonNegative(medium.PointHaloGain) : 0f;

            float phase = IsFinite(blueNoisePhase) ? blueNoisePhase : 0f;
            float steps = marchStepsOverride > 0
                ? (float)ClampInt(marchStepsOverride, 8, 24)
                : (float)GetMarchStepsForQuality(quality);
            float debugLights = debugMode == DebugOverlayMode.Lights ? 1f : 0f;
            float indoorRatio = IsFinite(medium.IndoorClampRatio) ? Clamp01(medium.IndoorClampRatio) : 1f;

            float safeKnee = IsFinite(hdrKneeMax) && hdrKneeMax > 0.1f ? hdrKneeMax : DefaultHdrKneeMax;
            float safeNear = IsFinite(nearApexClamp) && nearApexClamp > 0.05f ? nearApexClamp : DefaultNearApexClamp;

            return new SpotlightVolCbData
            {
                CountsAndSize = new CbFloat4(safeSpots, safePoints, safeHalfW, safeHalfH),
                ScatterParams = new CbFloat4(sigma, clearSigma, anisoG, maxDist),
                ScatterTintAndGain = new CbFloat4(tint.X, tint.Y, tint.Z, haloGain),
                FrameMeta = new CbFloat4(phase, steps, debugLights, indoorRatio),
                FullSizeAndKnee = new CbFloat4(safeFullW, safeFullH, safeKnee, safeNear),
                Reserved0 = default(CbFloat4),
                Reserved1 = default(CbFloat4),
                Reserved2 = default(CbFloat4),
            };
        }

        static void GetArchetypeScatteringProfile(
            WeatherArchetype archetype,
            out float anisotropyG,
            out float stormSurgeMult,
            out Vector3 tint)
        {
            switch (archetype)
            {
                case WeatherArchetype.Fog:
                    anisotropyG = 0.78f;
                    stormSurgeMult = 8.5f;
                    tint = new Vector3(0.84f, 0.86f, 0.90f);
                    break;

                case WeatherArchetype.Rain:
                    anisotropyG = 0.78f;
                    stormSurgeMult = 6.8f;
                    tint = new Vector3(0.78f, 0.83f, 0.90f);
                    break;

                case WeatherArchetype.Thunderstorm:
                    anisotropyG = 0.78f;
                    stormSurgeMult = 8.0f;
                    tint = new Vector3(0.75f, 0.80f, 0.88f);
                    break;

                case WeatherArchetype.Hail:
                    anisotropyG = 0.64f;
                    stormSurgeMult = 6.5f;
                    tint = new Vector3(0.82f, 0.86f, 0.92f);
                    break;

                case WeatherArchetype.Snow:
                    anisotropyG = 0.52f;
                    stormSurgeMult = 5.8f;
                    tint = new Vector3(0.88f, 0.91f, 0.96f);
                    break;

                case WeatherArchetype.Blizzard:
                    anisotropyG = 0.52f;
                    stormSurgeMult = 9.0f;
                    tint = new Vector3(0.88f, 0.91f, 0.96f);
                    break;

                case WeatherArchetype.Dust:
                    anisotropyG = 0.52f;
                    stormSurgeMult = 7.4f;
                    tint = new Vector3(0.84f, 0.64f, 0.48f);
                    break;

                case WeatherArchetype.Sandstorm:
                    anisotropyG = 0.52f;
                    stormSurgeMult = 9.0f;
                    tint = new Vector3(0.88f, 0.68f, 0.46f);
                    break;

                case WeatherArchetype.ElectricStorm:
                    anisotropyG = 0.52f;
                    stormSurgeMult = 8.6f;
                    tint = new Vector3(0.86f, 0.68f, 0.50f);
                    break;

                case WeatherArchetype.VolcanicAsh:
                    anisotropyG = 0.52f;
                    stormSurgeMult = 7.6f;
                    tint = new Vector3(0.62f, 0.56f, 0.54f);
                    break;

                case WeatherArchetype.AlienSpores:
                    anisotropyG = 0.65f;
                    stormSurgeMult = 7.2f;
                    tint = new Vector3(0.72f, 0.96f, 0.72f);
                    break;

                default:
                    anisotropyG = ClearAirAnisotropyG;
                    stormSurgeMult = 1.0f;
                    tint = ClearAirTint;
                    break;
            }
        }

        static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        static bool IsFiniteVec3(Vector3 v)
        {
            return IsFinite(v.X) && IsFinite(v.Y) && IsFinite(v.Z);
        }

        static bool IsFiniteMatrix(Matrix m)
        {
            return IsFinite(m.M11) && IsFinite(m.M12) && IsFinite(m.M13) && IsFinite(m.M14)
                && IsFinite(m.M21) && IsFinite(m.M22) && IsFinite(m.M23) && IsFinite(m.M24)
                && IsFinite(m.M31) && IsFinite(m.M32) && IsFinite(m.M33) && IsFinite(m.M34)
                && IsFinite(m.M41) && IsFinite(m.M42) && IsFinite(m.M43) && IsFinite(m.M44);
        }

        static float SanitizeNonNegative(float v)
        {
            return (IsFinite(v) && v > 0f) ? v : 0f;
        }

        static float Clamp(float v, float lo, float hi)
        {
            if (float.IsNaN(v) || v < lo) return lo;
            return v > hi ? hi : v;
        }

        static float Clamp01(float v)
        {
            return Clamp(v, 0f, 1f);
        }

        static int ClampInt(int v, int lo, int hi)
        {
            if (v < lo) return lo;
            return v > hi ? hi : v;
        }

        static float Lerp(float a, float b, float t)
        {
            return a + (b - a) * t;
        }

        static float Smoothstep(float edge0, float edge1, float x)
        {
            float t = Clamp01((x - edge0) / (edge1 - edge0));
            return t * t * (3f - 2f * t);
        }
    }
}
