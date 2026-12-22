using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Weather-driven volumetric cloud formation archetypes mapped deterministically
    /// from WeatherArchetype for both local cloud decks and distant approaching fronts.
    /// </summary>
    public enum CloudFormationKind
    {
        CumulusFair = 0,
        LenticularWind = 1,
        StratusFog = 2,
        NimbostratusRain = 3,
        CumulonimbusThunder = 4,
        SnowOvercast = 5,
        DustPyrocumulus = 6,
        AlienStorm = 7,
    }

    /// <summary>
    /// Distant approaching weather front visible up to 45 km away on the cloud planet.
    /// Kept separate from local 12 km StormSphereData so AtmosphericFog stays strictly local.
    /// </summary>
    public struct CloudFrontData
    {
        public Vector3D Center;
        public float Radius;
        public float Intensity;
        public WeatherArchetype Archetype;
        public CloudFormationKind FormationKind;
        public Vector3 Tint;
    }

    /// <summary>
    /// Deterministic planet-seeded synoptic sky regime (E0). Drives the fair-weather
    /// base coverage band so Clear skies are truly clear instead of a fixed 40-48% deck.
    /// </summary>
    public enum SynopticRegime
    {
        Clear = 0,
        Partly = 1,
        Broken = 2,
        Overcast = 3,
    }

    /// <summary>
    /// Evaluated synoptic regime at a planet + synced time, including the 20-minute
    /// smoothstep crossfade between consecutive 3-hour regime slots.
    /// </summary>
    public struct SynopticRegimeState
    {
        public SynopticRegime Regime;   // dominant regime (switches to the next slot at crossfade >= 0.5)
        public SynopticRegime From;
        public SynopticRegime To;
        public float Crossfade;         // 0..1 smoothstep weight of To
        public float Blend;             // continuous regime index 0 (Clear) .. 3 (Overcast)
        public float ClearWeight;       // 0..1 weight of the Clear regime in the current mix
        public float Coverage;          // fair-weather base coverage in [0, 1]
        public bool IsOverride;
    }

    /// <summary>
    /// Spherical volumetric cloud shell bounds, fair-weather coverage, tint, and orbital
    /// visibility fade for a planet. Pure C# + VRageMath (server-compatible).
    /// </summary>
    public struct CloudPlanetProfile
    {
        public bool HasClouds;
        public float CloudBaseRadius;
        public float CloudTopRadius;
        public float AnvilTopRadius;
        public float BaseCoverage;
        public Vector3 CloudTint;
        public float OrbitFade;
        public SynopticRegime Regime;
        public float RegimeBlend;
        public float RegimeClearWeight;
    }

    /// <summary>
    /// Per-frame temporal reprojection, 2x2 temporal checkerboard &amp; golden-ratio dither phase.
    /// </summary>
    public struct CloudTemporalFrame
    {
        public int FrameIndex;
        public int JitterX;
        public int JitterY;
        public float FramePhase;
        public Matrix PrevViewProj;
        public Vector3 CameraDelta;
        public bool ResetHistory;
        /// <summary>Previous-frame synced time for the closed-form deltaTheta (valid only when HasPrevTime).</summary>
        public double PrevSyncedTimeSec;
        public bool HasPrevTime;
    }

    /// <summary>
    /// Pure deterministic planetary cloud shell math and synoptic/storm coverage evaluator.
    /// Zero GPU, audio, or Space Engineers runtime dependencies.
    /// </summary>
    public static class CloudField
    {
        public static readonly Vector3 DefaultCloudTint = new Vector3(0.96f, 0.97f, 0.99f);
        public const double OrbitFadeStartMultiplier = 4.50;
        public const double OrbitFadeEndMultiplier = 6.50;

        /// <summary>Calm / storm synoptic wind speed bounds (m/s) driving the cloud drift.</summary>
        public const double CalmWindSpeedMps = 14.0;
        public const double StormWindSpeedMps = 38.0;

        /// <summary>
        /// Drift angle wrap period: 10*PI = 5 full turns, so the 1.8x jet-stream cirrus angle and the
        /// integer-multiple shear/billow oscillators in the shaders are all seamless across the wrap.
        /// </summary>
        public const double DriftWrapRadians = 10.0 * Math.PI;

        /// <summary>Largest per-frame deltaTheta (rad) the GPU history un-rotation accepts; larger = time jump.</summary>
        public const double MaxFrameDeltaTheta = 0.5;

        const double WindW1 = 2.0 * Math.PI / 10800.0;   // 3 h synoptic wave
        const double WindW2 = 2.0 * Math.PI / 2820.0;    // 47 min mesoscale gust train
        const double WindP1 = 0.7;
        const double WindP2 = 2.1;

        /// <summary>Synoptic regime slot length (3 h) and smoothstep crossfade window (20 min).</summary>
        public const double RegimePeriodSec = 10800.0;
        public const double RegimeCrossfadeSec = 1200.0;

        // Coverage bands per regime: Clear [0.00, 0.15], Partly [0.25, 0.55], Broken [0.60, 0.85], Overcast [0.85, 1.00]
        static readonly float[] RegimeCoverageLo = { 0.00f, 0.25f, 0.60f, 0.85f };
        static readonly float[] RegimeCoverageHi = { 0.15f, 0.55f, 0.85f, 1.00f };

        public static float GetRegimeCoverageMin(SynopticRegime regime)
        {
            return RegimeCoverageLo[ClampRegimeIndex((int)regime)];
        }

        public static float GetRegimeCoverageMax(SynopticRegime regime)
        {
            return RegimeCoverageHi[ClampRegimeIndex((int)regime)];
        }

        /// <summary>
        /// Deterministic regime picked for a planet seed and 3 h slot index.
        /// Weights: 35% Clear, 35% Partly, 20% Broken, 10% Overcast.
        /// </summary>
        public static SynopticRegime GetSlotRegime(long planetSeed, long slotIndex, out float coverage)
        {
            ulong h = HashSlot(planetSeed, slotIndex);
            double u = (h & 0xFFFFFFUL) / 16777216.0;
            double c = ((h >> 24) & 0xFFFFFFUL) / 16777216.0;
            SynopticRegime regime;
            if (u < 0.35) regime = SynopticRegime.Clear;
            else if (u < 0.70) regime = SynopticRegime.Partly;
            else if (u < 0.90) regime = SynopticRegime.Broken;
            else regime = SynopticRegime.Overcast;
            int ri = (int)regime;
            coverage = (float)(RegimeCoverageLo[ri] + (RegimeCoverageHi[ri] - RegimeCoverageLo[ri]) * c);
            return regime;
        }

        /// <summary>
        /// Evaluates the deterministic planet-seeded synoptic regime at a synced simulation time
        /// (bit-identical across MP clients and the server). <paramref name="regimeOverride"/> in
        /// [0, 3] forces that regime at its band midpoint (live A/B testing); -1 = automatic.
        /// </summary>
        public static SynopticRegimeState EvaluateSynopticRegime(long planetSeed, double syncedTimeSec, int regimeOverride = -1)
        {
            if (regimeOverride >= 0 && regimeOverride <= 3)
            {
                var forced = (SynopticRegime)regimeOverride;
                return new SynopticRegimeState
                {
                    Regime = forced,
                    From = forced,
                    To = forced,
                    Crossfade = 0f,
                    Blend = regimeOverride,
                    ClearWeight = forced == SynopticRegime.Clear ? 1f : 0f,
                    Coverage = 0.5f * (RegimeCoverageLo[regimeOverride] + RegimeCoverageHi[regimeOverride]),
                    IsOverride = true,
                };
            }

            double t = IsFiniteDouble(syncedTimeSec) && syncedTimeSec > 0.0 ? syncedTimeSec : 0.0;
            // Per-planet phase offset so neighbouring planets do not switch regimes in lockstep
            double phase = (HashSlot(planetSeed, -1L) & 0xFFFFFFUL) / 16777216.0 * RegimePeriodSec;
            double shifted = t + phase;
            long slot = (long)Math.Floor(shifted / RegimePeriodSec);
            double inSlot = shifted - slot * RegimePeriodSec;

            float covA, covB;
            SynopticRegime a = GetSlotRegime(planetSeed, slot, out covA);
            SynopticRegime b = GetSlotRegime(planetSeed, slot + 1, out covB);

            double fadeStart = RegimePeriodSec - RegimeCrossfadeSec;
            float w = 0f;
            if (inSlot > fadeStart)
            {
                double x = ClampDouble((inSlot - fadeStart) / RegimeCrossfadeSec, 0.0, 1.0);
                w = (float)(x * x * (3.0 - 2.0 * x));
            }

            float blend = (int)a + ((int)b - (int)a) * w;
            return new SynopticRegimeState
            {
                Regime = w < 0.5f ? a : b,
                From = a,
                To = b,
                Crossfade = w,
                Blend = blend,
                // Same Clear damping weight the shader derives from CloudFormationParams.z (= saturate(1 - blend))
                ClearWeight = ClampFloat(1f - blend, 0f, 1f),
                Coverage = ClampFloat(covA + (covB - covA) * w, 0f, 1f),
                IsOverride = false,
            };
        }

        /// <summary>
        /// Conservative upper bound of the fair-weather effective coverage anywhere on the planet
        /// (mirrors CloudCommon.hlsli: baseCov + macro swing (+0.36) + regional Rossby swing
        /// (+0.36, damped to 25% under Clear)). Exactly 0 when the base coverage is &lt;= 0.005
        /// because the shader zeroes fair-weather density there.
        /// </summary>
        public static float ComputeCoverageUpperBound(float baseCoverage, float coverageBias, float regimeClearWeight)
        {
            float b = IsFiniteFloat(baseCoverage) ? baseCoverage : 0f;
            float bias = IsFiniteFloat(coverageBias) ? coverageBias : 0f;
            float baseCov = ClampFloat(b + bias, 0f, 1f);
            if (baseCov <= 0.005f)
                return 0f;
            float clearW = IsFiniteFloat(regimeClearWeight) ? ClampFloat(regimeClearWeight, 0f, 1f) : 0f;
            float regimeAmp = 1f - 0.75f * clearW;
            return ClampFloat(baseCov + 0.36f + 0.36f * regimeAmp, 0f, 1f);
        }

        static int ClampRegimeIndex(int i)
        {
            return i < 0 ? 0 : (i > 3 ? 3 : i);
        }

        static ulong HashSlot(long planetSeed, long slot)
        {
            ulong x = (ulong)planetSeed ^ 0x52575345454430UL;
            x = Mix64(x) ^ Mix64((ulong)slot + 0x9E3779B97F4A7C15UL);
            return Mix64(x);
        }

        static ulong Mix64(ulong x)
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }

        /// <summary>
        /// Deterministic synoptic wind speed (m/s, 14 calm .. 38 storm) as a pure function of synced world
        /// time: a 3 h wave plus a 47 min gust train. Identical on every MP client and the server.
        /// </summary>
        public static double GetSynopticWindSpeed(double syncedTimeSec)
        {
            double t = IsFiniteDouble(syncedTimeSec) ? syncedTimeSec : 0.0;
            double s = 0.5 + 0.30 * Math.Sin(WindW1 * t + WindP1) + 0.20 * Math.Sin(WindW2 * t + WindP2);
            return CalmWindSpeedMps + (StormWindSpeedMps - CalmWindSpeedMps) * ClampDouble(s, 0.0, 1.0);
        }

        /// <summary>Closed-form integral of <see cref="GetSynopticWindSpeed"/> from 0 to t (meters of equatorial arc).</summary>
        public static double GetSynopticDriftArc(double syncedTimeSec)
        {
            double t = IsFiniteDouble(syncedTimeSec) ? syncedTimeSec : 0.0;
            double dv = StormWindSpeedMps - CalmWindSpeedMps;
            double wave = 0.5 * t
                - (0.30 / WindW1) * (Math.Cos(WindW1 * t + WindP1) - Math.Cos(WindP1))
                - (0.20 / WindW2) * (Math.Cos(WindW2 * t + WindP2) - Math.Cos(WindP2));
            return CalmWindSpeedMps * t + dv * wave;
        }

        /// <summary>Unwrapped drift angle (rad) at the given orbit radius; exact, no accumulation.</summary>
        public static double ComputeDriftThetaUnwrapped(double syncedTimeSec, double radius)
        {
            double r = (!IsFiniteDouble(radius) || radius < 10000.0) ? 10000.0 : radius;
            return GetSynopticDriftArc(syncedTimeSec) / r;
        }

        /// <summary>Drift angle wrapped into [0, <see cref="DriftWrapRadians"/>) for CloudCameraDelta.w.</summary>
        public static double ComputeDriftTheta(double syncedTimeSec, double radius)
        {
            double th = ComputeDriftThetaUnwrapped(syncedTimeSec, radius) % DriftWrapRadians;
            if (th < 0.0) th += DriftWrapRadians;
            return th;
        }

        /// <summary>
        /// Per-frame angular drift between two synced times (rad, unwrapped difference so the wrap is
        /// invisible). Returns 0 for non-finite input or jumps beyond <see cref="MaxFrameDeltaTheta"/>.
        /// </summary>
        public static float ComputeDeltaTheta(double prevSyncedTimeSec, double curSyncedTimeSec, double radius)
        {
            float d;
            return TryComputeDeltaTheta(prevSyncedTimeSec, curSyncedTimeSec, radius, out d) ? d : 0f;
        }

        /// <summary>
        /// Like <see cref="ComputeDeltaTheta"/> but distinguishes a valid zero (paused clock) from a rejected
        /// clock jump / non-finite time: returns false (delta = 0) when history must not be reprojected.
        /// </summary>
        public static bool TryComputeDeltaTheta(double prevSyncedTimeSec, double curSyncedTimeSec, double radius, out float deltaTheta)
        {
            deltaTheta = 0f;
            if (!IsFiniteDouble(prevSyncedTimeSec) || !IsFiniteDouble(curSyncedTimeSec))
                return false;
            double d = ComputeDriftThetaUnwrapped(curSyncedTimeSec, radius) - ComputeDriftThetaUnwrapped(prevSyncedTimeSec, radius);
            if (!IsFiniteDouble(d) || Math.Abs(d) >= MaxFrameDeltaTheta)
                return false;
            deltaTheta = (float)d;
            return true;
        }

        /// <summary>Shortest signed angular distance on the drift wrap circle.</summary>
        public static double DriftThetaDistance(double a, double b)
        {
            double d = (a - b) % DriftWrapRadians;
            if (d > DriftWrapRadians * 0.5) d -= DriftWrapRadians;
            else if (d < -DriftWrapRadians * 0.5) d += DriftWrapRadians;
            return d;
        }

        public static CloudPlanetProfile ComputePlanetProfile(
            double avgRadius,
            double maxRadius,
            double atmoRadius,
            bool hasAtmosphere,
            int cloudLayerCount,
            Vector3 cloudLayerTint,
            double camDistFromCenter,
            double atmoAltitude = 0.0,
            long planetSeed = 0L,
            double syncedTimeSec = 0.0,
            int regimeOverride = -1)
        {
            var empty = new CloudPlanetProfile
            {
                HasClouds = false,
                CloudTint = DefaultCloudTint,
                OrbitFade = 0f,
            };

            if (!hasAtmosphere || cloudLayerCount <= 0)
                return empty;
            if (!IsFiniteDouble(avgRadius) || !IsFiniteDouble(atmoRadius) || !IsFiniteDouble(camDistFromCenter))
                return empty;
            if (avgRadius < 1000.0 || atmoRadius <= avgRadius + 200.0 || camDistFromCenter < 0.0)
                return empty;

            double fadeStart = atmoRadius * OrbitFadeStartMultiplier;
            double fadeEnd = atmoRadius * OrbitFadeEndMultiplier;
            float orbitFade;
            if (camDistFromCenter <= fadeStart)
            {
                orbitFade = 1.0f;
            }
            else if (camDistFromCenter >= fadeEnd)
            {
                orbitFade = 0.0f;
            }
            else
            {
                double t = (camDistFromCenter - fadeStart) / Math.Max(fadeEnd - fadeStart, 1.0);
                double smooth = t * t * (3.0 - 2.0 * t);
                orbitFade = (float)(1.0 - smooth);
            }

            if (orbitFade <= 1e-4f)
                return empty;

            double safeMaxR = (!IsFiniteDouble(maxRadius) || maxRadius < avgRadius) ? avgRadius : maxRadius;
            double atmoSpan = atmoRadius - avgRadius;
            double meanPeakLift = Math.Max(0.0, safeMaxR - avgRadius);

            // Physical troposphere depth H_trop derived from SE's real air-density ceiling
            // (MyPlanet.AtmosphereAltitude = MaxHillHeight * LimitAltitude, where atmospheric thrusters
            // cut out at ~70% H_trop) rather than the oversized 1.75*R Rayleigh bounding sphere.
            // Scales cleanly across 19km moons (Titan), 60km Pertam, 80km Triton, 120km EarthLike, and 240km modded worlds.
            double minTrop = Math.Min(atmoSpan * 0.88, avgRadius * 0.12);
            double maxTrop = Math.Min(atmoSpan * 0.88, avgRadius * 0.24);
            double tropDepth;
            if (IsFiniteDouble(atmoAltitude) && atmoAltitude > 200.0)
            {
                tropDepth = ClampDouble(atmoAltitude, minTrop, Math.Max(minTrop, maxTrop));
            }
            else
            {
                // Fallback when only visual/shell atmoRadius is supplied (e.g. tight custom atmospheres)
                tropDepth = Math.Min(atmoSpan, Math.Max(minTrop, avgRadius * 0.24));
            }
            tropDepth = Math.Max(tropDepth, Math.Min(atmoSpan, 200.0));

            // Meteorological 3-tier vertical structure tied to SE's atmospheric flight envelope:
            //   1. Cloud Base (Lifting Condensation Level, LCL): ~24% of H_trop (3.45 km on EarthLike) —
            //      high above valleys/bases, kissed by the tallest alpine peaks, plenty of sub-cloud airspace.
            //   2. Main Deck Top (Cumulus / Stratocumulus / Altocumulus): +20% H_trop (~44%, 6.33 km on EarthLike) —
            //      atmospheric ships cruise cleanly through and above the cloud deck (~45-65% thruster efficiency).
            //   3. Tropopause Ceiling (Cumulonimbus Anvils & High Ice Cirrus): +14% H_trop (~58%, 8.35 km on EarthLike) —
            //      strictly below SE's ~70% atmospheric thruster ceiling and strictly inside the blue limb from orbit.
            double minBase = Math.Min(avgRadius * 0.025, tropDepth * 0.22);
            double maxBase = Math.Min(avgRadius * 0.075, tropDepth * 0.36);
            double lclBase = tropDepth * 0.24;
            double terrainClearBase = Math.Min(meanPeakLift * 0.42 + avgRadius * 0.005, tropDepth * 0.34);
            double baseAlt = ClampDouble(Math.Max(lclBase, terrainClearBase), minBase, Math.Max(minBase, maxBase));

            double deckThick = ClampDouble(
                tropDepth * 0.20,
                Math.Min(tropDepth * 0.18, 450.0),
                Math.Max(avgRadius * 0.055, 450.0));
            double topAlt = Math.Min(tropDepth * 0.56, baseAlt + deckThick);
            double minSpanThick = Math.Min(120.0, tropDepth * 0.14);
            if (topAlt < baseAlt + minSpanThick)
                topAlt = Math.Min(tropDepth * 0.62, baseAlt + minSpanThick);

            double anvilRise = ClampDouble(
                tropDepth * 0.14,
                Math.Min(tropDepth * 0.12, 300.0),
                Math.Max(avgRadius * 0.040, 300.0));
            double anvilTopAlt = Math.Min(tropDepth * 0.68, topAlt + anvilRise);
            double minAnvilSpan = Math.Min(80.0, tropDepth * 0.08);
            if (anvilTopAlt < topAlt + minAnvilSpan)
                anvilTopAlt = Math.Min(tropDepth * 0.74, topAlt + minAnvilSpan);

            Vector3 tint = SanitizeCloudTint(cloudLayerTint);
            // E0: deterministic 4-regime synoptic coverage replaces the fixed 0.40..0.48 fair-weather deck
            SynopticRegimeState regime = EvaluateSynopticRegime(planetSeed, syncedTimeSec, regimeOverride);

            return new CloudPlanetProfile
            {
                HasClouds = true,
                CloudBaseRadius = (float)(avgRadius + baseAlt),
                CloudTopRadius = (float)(avgRadius + topAlt),
                AnvilTopRadius = (float)(avgRadius + anvilTopAlt),
                BaseCoverage = regime.Coverage,
                CloudTint = tint,
                OrbitFade = orbitFade,
                Regime = regime.Regime,
                RegimeBlend = regime.Blend,
                RegimeClearWeight = regime.ClearWeight,
            };
        }

        /// <summary>
        /// Evaluates deterministic smooth synoptic weather coverage + radial storm-sphere
        /// surge in [0, 1] for any world position around a planet. Reusable on both client
        /// and dedicated server companions.
        /// </summary>
        public static float SampleWeatherCoverage(
            Vector3D worldPos,
            Vector3D planetCenter,
            double syncedTimeSec,
            float baseCoverage,
            float coverageBias,
            IReadOnlyList<StormSphereData> spheres)
        {
            float safeBase = IsFiniteFloat(baseCoverage) ? ClampFloat(baseCoverage, 0f, 1f) : 0.36f;
            float safeBias = IsFiniteFloat(coverageBias) ? ClampFloat(coverageBias, -1f, 1f) : 0f;
            double safeTime = IsFiniteDouble(syncedTimeSec) ? syncedTimeSec : 0.0;

            Vector3D rel = (IsFiniteVec3D(worldPos) && IsFiniteVec3D(planetCenter))
                ? (worldPos - planetCenter)
                : Vector3D.Up;
            double dist = rel.Length();
            Vector3D dir = dist > 1e-3 ? (rel / dist) : Vector3D.Up;

            // Wind-coupled angular drift (14-38 m/s at this radius), closed form in synced time
            double driftAngle = ComputeDriftTheta(safeTime, dist);

            double cosA = Math.Cos(driftAngle);
            double sinA = Math.Sin(driftAngle);
            double rx = dir.X * cosA - dir.Z * sinA;
            double ry = dir.Y;
            double rz = dir.X * sinA + dir.Z * cosA;

            // Planetary circulation & baroclinic Rossby wave model (mirrors CloudCommon.hlsli SamplePlanetaryCloudRegime):
            // Equatorial ITCZ convective belt, subtropical dry subsidence clearings, mid-latitude Rossby frontal tracks, and polar stratus.
            double lat = ry;
            double absLat = Math.Abs(lat);
            double rossby3 = Math.Sin(rx * 3.1 + rz * 2.4 + lat * 4.2) * Math.Cos(rz * 2.9 - rx * 2.1 - lat * 3.1);
            double mesoWave = Math.Sin(rx * 6.8 - rz * 5.2 + lat * 5.7) * Math.Cos(rz * 6.1 + rx * 4.9 - lat * 4.3);

            double itczLat = lat - rossby3 * 0.14;
            double itczW = Math.Exp(-itczLat * itczLat * 24.0);
            double dryDist = Math.Abs(absLat - (0.42 + rossby3 * 0.07));
            double dryBeltW = Math.Exp(-dryDist * dryDist * 42.0);
            double midDist = Math.Abs(absLat - 0.66);
            double midLatW = Math.Exp(-midDist * midDist * 38.0);
            double polarT = ClampDouble((absLat - 0.80) / 0.14, 0.0, 1.0);
            double polarW = polarT * polarT * (3.0 - 2.0 * polarT);
            double fbT = ClampDouble((rossby3 * 0.65 + mesoWave * 0.35 + 0.15) / 0.70, 0.0, 1.0);
            double frontalBand = fbT * fbT * (3.0 - 2.0 * fbT);

            double polarDamp = 1.0 - polarW * 0.72;
            double synopticDelta =
                itczW * (0.16 + 0.14 * mesoWave)
                - dryBeltW * (0.24 - 0.10 * mesoWave)
                + midLatW * ((frontalBand - 0.42) * 0.48)
                - polarW * (0.12 - 0.08 * rossby3)
                + mesoWave * 0.14 * polarDamp;

            double coverage = ClampDouble((double)safeBase + safeBias + synopticDelta, 0.0, 1.0);

            if (spheres != null && spheres.Count > 0 && IsFiniteVec3D(worldPos))
            {
                double maxStormWeight = 0.0;
                for (int i = 0; i < spheres.Count; i++)
                {
                    StormSphereData sp = spheres[i];
                    if (!IsFiniteVec3D(sp.Center) || !IsFiniteFloat(sp.Radius) || !IsFiniteFloat(sp.Intensity))
                        continue;
                    if (sp.Radius <= 0f || sp.Intensity <= 0f)
                        continue;

                    double d = (worldPos - sp.Center).Length();
                    if (!IsFiniteDouble(d))
                        continue;

                    double innerR = sp.Radius * 0.85;
                    double outerSpan = Math.Max(sp.Radius * 0.60, 1.0);
                    double edgeT = ClampDouble((d - innerR) / outerSpan, 0.0, 1.0);
                    double falloff = 1.0 - edgeT * edgeT * (3.0 - 2.0 * edgeT);
                    double weight = falloff * ClampDouble(sp.Intensity, 0.0, 1.0);
                    if (weight > maxStormWeight)
                        maxStormWeight = weight;
                }

                if (maxStormWeight > 0.0)
                {
                    const double StormTargetCoverage = 0.96;
                    double boosted = coverage + (StormTargetCoverage - coverage) * maxStormWeight;
                    if (boosted > coverage)
                        coverage = boosted;
                }
            }

            return ClampFloat((float)coverage, 0f, 1f);
        }

        public static CloudFormationKind GetFormationKind(WeatherArchetype archetype)
        {
            switch (archetype)
            {
                case WeatherArchetype.WindOnly:
                    return CloudFormationKind.LenticularWind;
                case WeatherArchetype.Fog:
                    return CloudFormationKind.StratusFog;
                case WeatherArchetype.Rain:
                case WeatherArchetype.Hail:
                    return CloudFormationKind.NimbostratusRain;
                case WeatherArchetype.Thunderstorm:
                case WeatherArchetype.ElectricStorm:
                    return CloudFormationKind.CumulonimbusThunder;
                case WeatherArchetype.Snow:
                case WeatherArchetype.Blizzard:
                    return CloudFormationKind.SnowOvercast;
                case WeatherArchetype.Dust:
                case WeatherArchetype.Sandstorm:
                case WeatherArchetype.VolcanicAsh:
                    return CloudFormationKind.DustPyrocumulus;
                case WeatherArchetype.AlienSpores:
                    return CloudFormationKind.AlienStorm;
                default:
                    return CloudFormationKind.CumulusFair;
            }
        }

        public static void GetFormationProfile(
            CloudFormationKind kind,
            float intensity,
            out float anvilScale,
            out float shelfStrength,
            out float virgaStrength,
            out float windShear)
        {
            float t = ClampFloat(intensity, 0f, 1f);
            switch (kind)
            {
                case CloudFormationKind.LenticularWind:
                    anvilScale = 0.05f * t;
                    shelfStrength = 0f;
                    virgaStrength = 0f;
                    windShear = 0.60f + 1.80f * t;
                    break;
                case CloudFormationKind.StratusFog:
                    anvilScale = 0f;
                    shelfStrength = 0.35f * t;
                    virgaStrength = 0.15f * t;
                    windShear = 0.20f;
                    break;
                case CloudFormationKind.NimbostratusRain:
                    anvilScale = 0.35f * t;
                    shelfStrength = 0.65f * t;
                    virgaStrength = 0.85f * t;
                    windShear = 0.45f + 0.30f * t;
                    break;
                case CloudFormationKind.CumulonimbusThunder:
                    anvilScale = 1.00f * t;
                    shelfStrength = 0.95f * t;
                    virgaStrength = 1.00f * t;
                    windShear = 0.55f + 0.45f * t;
                    break;
                case CloudFormationKind.SnowOvercast:
                    anvilScale = 0.25f * t;
                    shelfStrength = 0.55f * t;
                    virgaStrength = 0.65f * t;
                    windShear = 0.45f + 0.35f * t;
                    break;
                case CloudFormationKind.DustPyrocumulus:
                    anvilScale = 0.70f * t;
                    shelfStrength = 0.85f * t;
                    virgaStrength = 0.75f * t;
                    windShear = 0.75f + 0.65f * t;
                    break;
                case CloudFormationKind.AlienStorm:
                    anvilScale = 0.80f * t;
                    shelfStrength = 0.75f * t;
                    virgaStrength = 0.60f * t;
                    windShear = 0.50f + 0.35f * t;
                    break;
                default:
                    anvilScale = 0f;
                    shelfStrength = 0f;
                    virgaStrength = 0f;
                    windShear = 0.35f;
                    break;
            }
        }

        public static Vector3 GetDefaultFrontTint(WeatherArchetype archetype, Vector3 fogColor)
        {
            bool hasFogTint = IsFiniteFloat(fogColor.X) && IsFiniteFloat(fogColor.Y) && IsFiniteFloat(fogColor.Z)
                && (0.2126f * fogColor.X + 0.7152f * fogColor.Y + 0.0722f * fogColor.Z) > 0.12f;

            switch (archetype)
            {
                case WeatherArchetype.Thunderstorm:
                case WeatherArchetype.ElectricStorm:
                    return new Vector3(0.44f, 0.48f, 0.58f);
                case WeatherArchetype.Rain:
                case WeatherArchetype.Hail:
                    return new Vector3(0.56f, 0.60f, 0.68f);
                case WeatherArchetype.Snow:
                case WeatherArchetype.Blizzard:
                    return new Vector3(0.84f, 0.90f, 0.98f);
                case WeatherArchetype.Dust:
                case WeatherArchetype.Sandstorm:
                    return hasFogTint ? SanitizeCloudTint(fogColor) : new Vector3(0.86f, 0.62f, 0.42f);
                case WeatherArchetype.VolcanicAsh:
                    return new Vector3(0.38f, 0.35f, 0.34f);
                case WeatherArchetype.AlienSpores:
                    return hasFogTint ? SanitizeCloudTint(fogColor) : new Vector3(0.62f, 0.92f, 0.66f);
                case WeatherArchetype.Fog:
                    return new Vector3(0.78f, 0.82f, 0.86f);
                case WeatherArchetype.WindOnly:
                    return new Vector3(0.92f, 0.95f, 0.99f);
                default:
                    return DefaultCloudTint;
            }
        }

        public static Vector3 SanitizeCloudTint(Vector3 tint)
        {
            if (!IsFiniteFloat(tint.X) || !IsFiniteFloat(tint.Y) || !IsFiniteFloat(tint.Z))
                return DefaultCloudTint;

            float r = Math.Max(0f, tint.X);
            float g = Math.Max(0f, tint.Y);
            float b = Math.Max(0f, tint.Z);
            float luma = 0.2126f * r + 0.7152f * g + 0.0722f * b;
            if (luma <= 0.05f)
                return DefaultCloudTint;

            return new Vector3(
                ClampFloat(r, 0.15f, 1.25f),
                ClampFloat(g, 0.15f, 1.25f),
                ClampFloat(b, 0.15f, 1.25f));
        }

        public static bool IsFiniteMatrix(Matrix m)
        {
            return IsFiniteFloat(m.M11) && IsFiniteFloat(m.M12) && IsFiniteFloat(m.M13) && IsFiniteFloat(m.M14)
                && IsFiniteFloat(m.M21) && IsFiniteFloat(m.M22) && IsFiniteFloat(m.M23) && IsFiniteFloat(m.M24)
                && IsFiniteFloat(m.M31) && IsFiniteFloat(m.M32) && IsFiniteFloat(m.M33) && IsFiniteFloat(m.M34)
                && IsFiniteFloat(m.M41) && IsFiniteFloat(m.M42) && IsFiniteFloat(m.M43) && IsFiniteFloat(m.M44);
        }

        internal static bool IsFiniteFloat(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        internal static bool IsFiniteDouble(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        internal static bool IsFiniteVec3D(Vector3D v)
        {
            return IsFiniteDouble(v.X) && IsFiniteDouble(v.Y) && IsFiniteDouble(v.Z);
        }

        static double ClampDouble(double v, double lo, double hi)
        {
            if (double.IsNaN(v) || v < lo) return lo;
            return v > hi ? hi : v;
        }

        static float ClampFloat(float v, float lo, float hi)
        {
            if (float.IsNaN(v) || v < lo) return lo;
            return v > hi ? hi : v;
        }
    }

    /// <summary>
    /// Tracks 2x2 temporal checkerboard sequence and double-precision camera motion for
    /// half-resolution volumetric cloud temporal reprojection at fixed screen coordinates
    /// (zero pixel shift), automatically resetting history on teleports, FOV changes,
    /// planet switches, resizes, or non-finite inputs.
    /// </summary>
    public sealed class CloudTemporalState
    {
        // 2x2 temporal checkerboard order: every 4 frames updates 100% of the half-res
        // (W/2 x H/2) cloud buffer at exact fixed screen coordinates with zero twitch.
        static readonly int[] CheckerX = { 0, 1, 1, 0 };
        static readonly int[] CheckerY = { 0, 1, 0, 1 };

        const double BaseTeleportResetDist = 50.0;
        const float FovResetThresholdRad = 0.008f;

        int _frameCounter;
        int _phaseSeq;
        bool _hasPrev;
        Vector3D _prevCamPos;
        Matrix _prevViewProj = Matrix.Identity;
        float _prevFovRad;
        long _prevPlanetId;
        int _prevWidth;
        int _prevHeight;
        double _prevSyncedTimeSec;

        public void Reset()
        {
            _prevSyncedTimeSec = double.NaN;
            _frameCounter = 0;
            _phaseSeq = 0;
            _hasPrev = false;
            _prevCamPos = Vector3D.Zero;
            _prevViewProj = Matrix.Identity;
            _prevFovRad = 0f;
            _prevPlanetId = 0L;
            _prevWidth = 0;
            _prevHeight = 0;
        }

        public CloudTemporalFrame Advance(
            Vector3D curCamPos,
            Matrix curViewProjAt0,
            float fovRad,
            long planetId,
            int width,
            int height,
            double syncedTimeSec = double.NaN,
            double driftRadius = 0.0,
            double cameraAltitudeAboveShell = 0.0)
        {
            int idx = _frameCounter & 3;
            _frameCounter = (_frameCounter + 1) & 3;
            int seq = _phaseSeq++;
            float framePhase = (float)((seq * 0.61803398875) % 1.0);

            bool validInputs = CloudField.IsFiniteVec3D(curCamPos)
                && CloudField.IsFiniteMatrix(curViewProjAt0)
                && CloudField.IsFiniteFloat(fovRad)
                && fovRad > 0f
                && width > 0
                && height > 0;

            bool resetHistory = !_hasPrev || !validInputs;
            if (!resetHistory)
            {
                double altScale = (CloudField.IsFiniteDouble(cameraAltitudeAboveShell) && cameraAltitudeAboveShell > 0.0)
                    ? Math.Min(8000.0, Math.Max(BaseTeleportResetDist, cameraAltitudeAboveShell * 0.08))
                    : BaseTeleportResetDist;
                double maxStepDistSq = altScale * altScale;
                double distSq = Vector3D.DistanceSquared(curCamPos, _prevCamPos);
                if (!CloudField.IsFiniteDouble(distSq)
                    || distSq > maxStepDistSq
                    || Math.Abs(fovRad - _prevFovRad) > FovResetThresholdRad
                    || planetId != _prevPlanetId
                    || width != _prevWidth
                    || height != _prevHeight)
                {
                    resetHistory = true;
                }
            }

            // A clock jump or invalid live timestamp puts the cloud pattern at a different phase than the
            // history buffer holds: reject it explicitly so the next frame is a fresh non-temporal march.
            // Callers that omit driftRadius (<= 0) keep legacy clockless behavior.
            if (!resetHistory && driftRadius > 0.0)
            {
                float unusedDelta;
                if (!CloudField.TryComputeDeltaTheta(_prevSyncedTimeSec, syncedTimeSec, driftRadius, out unusedDelta))
                    resetHistory = true;
            }

            Vector3 camDelta;
            Matrix prevVp;
            if (resetHistory)
            {
                camDelta = Vector3.Zero;
                prevVp = CloudField.IsFiniteMatrix(curViewProjAt0) ? curViewProjAt0 : Matrix.Identity;
            }
            else
            {
                Vector3D deltaD = curCamPos - _prevCamPos;
                camDelta = new Vector3((float)deltaD.X, (float)deltaD.Y, (float)deltaD.Z);
                prevVp = _prevViewProj;
            }

            bool hasPrevTime = !resetHistory && CloudField.IsFiniteDouble(_prevSyncedTimeSec) && CloudField.IsFiniteDouble(syncedTimeSec);
            double prevTime = _prevSyncedTimeSec;
            _prevSyncedTimeSec = syncedTimeSec;

            if (validInputs)
            {
                _hasPrev = true;
                _prevCamPos = curCamPos;
                _prevViewProj = curViewProjAt0;
                _prevFovRad = fovRad;
                _prevPlanetId = planetId;
                _prevWidth = width;
                _prevHeight = height;
            }
            else
            {
                _hasPrev = false;
            }

            return new CloudTemporalFrame
            {
                FrameIndex = idx,
                JitterX = CheckerX[idx],
                JitterY = CheckerY[idx],
                FramePhase = framePhase,
                PrevViewProj = prevVp,
                CameraDelta = camDelta,
                ResetHistory = resetHistory,
                PrevSyncedTimeSec = prevTime,
                HasPrevTime = hasPrevTime,
            };
        }
    }
}
