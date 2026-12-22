using System;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Clean pure-core wind evaluation seam shared by Phase 4 AeroWindBridge (571920453)
    /// and the planned Phase 6 native RevaleAero replacement.
    /// </summary>
    public interface IWindFieldProvider
    {
        Vector3D EvaluateWind(SynopticWindQuery query);
    }

    /// <summary>
    /// Pure value-type query evaluated by <see cref="SynopticWindField"/> without any game,
    /// Harmony, Torch, or SharpDX dependencies (WEATHER_NO_GAME).
    /// </summary>
    public struct SynopticWindQuery
    {
        public Vector3D PlanetCenter;
        public Vector3D WorldPos;
        public double PlanetAvgRadius;
        public double SyncedSimSec;
        public bool SimulateWindEnabled;
        public float GlobalWindSpeedMultiplier;
        public float BasePlanetWindSpeed;
        public bool HasActiveWeather;
        public Vector3D ActiveStormVelocity;
        public float ActiveWeatherWindOutputModifier;
        public float ActiveWeatherIntensity;
        public float HeadingOverrideDeg;
    }

    /// <summary>
    /// Deterministic planetary synoptic wind model aligned with <see cref="CloudField"/>'s
    /// equatorial rotation around +Y (0, 1, 0), gentle Coriolis latitude deflection, and
    /// active storm-front tangent velocity blending with aero-safe speed clamping (RF-4).
    ///
    /// Planet-local ENU tangent basis convention:
    ///   - Up    = Normalize(worldPos - planetCenter)
    ///   - North = Normalize(ProjectToTangent((0, 1, 0), Up))  [0 deg]
    ///   - East  = Normalize(Cross(North, Up))                 [90 deg, East x North = Up]
    /// Heading azimuths follow standard compass bearing clockwise from North:
    ///   0=N, 45=NE, 90=E, 135=SE, 180=S, 225=SW, 270=W, 315=NW.
    /// <see cref="FormatCompassBearing"/> is the exact inverse of <see cref="ComputePlanetaryTangent"/>.
    /// </summary>
    public sealed class SynopticWindField : IWindFieldProvider
    {
        public static readonly SynopticWindField Default = new SynopticWindField();

        public const float DefaultBasePlanetWindSpeed = 8.0f;
        public const float MaxBasePlanetWindSpeed = 25.0f;
        public const float MaxGlobalWindSpeedMultiplier = 3.0f;

        /// <summary>
        /// Kega II aero-safe WindOutputModifier cap (matches vanilla ThunderstormHeavy).
        /// Guarantees total storm wind multiplier 1 + Clamp(mod, 0, 1.75) * Clamp01(intensity) &lt;= 2.75
        /// so third-party weather packs with extreme modifiers (e.g. 50f) never launch rovers (RF-4).
        /// </summary>
        public const float MaxAeroSafeWindOutputModifier = 1.75f;

        /// <summary>
        /// Absolute safety velocity ceiling (m/s) after global multiplier scaling.
        /// </summary>
        public const float MaxAbsoluteWindSpeedMps = 75.0f;

        static readonly string[] CompassPoints8 = { "N", "NE", "E", "SE", "S", "SW", "W", "NW" };

        Vector3D IWindFieldProvider.EvaluateWind(SynopticWindQuery query)
        {
            return EvaluateWind(query);
        }

        public static Vector3D EvaluateWind(SynopticWindQuery query)
        {
            if (!query.SimulateWindEnabled)
                return Vector3D.Zero;

            if (!CloudField.IsFiniteVec3D(query.PlanetCenter) || !CloudField.IsFiniteVec3D(query.WorldPos))
                return Vector3D.Zero;

            if (!CloudField.IsFiniteFloat(query.GlobalWindSpeedMultiplier) || query.GlobalWindSpeedMultiplier <= 0f)
                return Vector3D.Zero;

            Vector3D east, north, up;
            if (!TryBuildLocalTangentBasis(query.PlanetCenter, query.WorldPos, out east, out north, out up))
                return Vector3D.Zero;

            double safeSimSec = CloudField.IsFiniteDouble(query.SyncedSimSec) ? query.SyncedSimSec : 0.0;
            double safeRadius = (CloudField.IsFiniteDouble(query.PlanetAvgRadius) && query.PlanetAvgRadius >= 1000.0)
                ? query.PlanetAvgRadius
                : Math.Max((query.WorldPos - query.PlanetCenter).Length(), 10000.0);

            float baseSpeed = (CloudField.IsFiniteFloat(query.BasePlanetWindSpeed) && query.BasePlanetWindSpeed > 0f)
                ? ClampFloat(query.BasePlanetWindSpeed, 0.5f, MaxBasePlanetWindSpeed)
                : DefaultBasePlanetWindSpeed;

            float globalMult = ClampFloat(query.GlobalWindSpeedMultiplier, 0f, MaxGlobalWindSpeedMultiplier);

            float weatherMult = 1.0f;
            float clampedIntensity = 0f;
            if (query.HasActiveWeather)
            {
                float clampedMod = CloudField.IsFiniteFloat(query.ActiveWeatherWindOutputModifier)
                    ? ClampFloat(query.ActiveWeatherWindOutputModifier, 0f, MaxAeroSafeWindOutputModifier)
                    : 0f;
                clampedIntensity = CloudField.IsFiniteFloat(query.ActiveWeatherIntensity)
                    ? ClampFloat(query.ActiveWeatherIntensity, 0f, 1f)
                    : 0f;
                weatherMult = 1.0f + clampedMod * clampedIntensity;
            }

            // Compute base planetary tangent direction (explicit heading or CloudField-aligned planetary flow)
            Vector3D tangentDir;
            double driftAngle = CloudField.ComputeDriftTheta(safeSimSec, safeRadius);

            double lat = ClampDouble(up.Y, -1.0, 1.0);
            double lon = Math.Atan2(up.Z, up.X);

            if (CloudField.IsFiniteFloat(query.HeadingOverrideDeg))
            {
                tangentDir = ComputeTangentFromHeading(east, north, query.HeadingOverrideDeg);
            }
            else
            {
                // Aligned with CloudField's prograde eastward rotation around +Y plus gentle Coriolis
                // deflection & slow Rossby meander (kept within ~25 deg so wind stays coherent with clouds).
                double coriolisDeflect = -0.26 * lat;
                double rossbyMeander = 0.14 * Math.Sin(lat * 4.2 + lon * 3.0 + driftAngle);
                double deflect = coriolisDeflect + rossbyMeander;
                tangentDir = east * Math.Cos(deflect) + north * Math.Sin(deflect);
                double len = tangentDir.Length();
                tangentDir = len > 1e-9 ? (tangentDir / len) : east;
            }

            // Smoothly blend with active storm sphere velocity tangent when moving faster than 1 m/s
            if (query.HasActiveWeather
                && CloudField.IsFiniteVec3D(query.ActiveStormVelocity)
                && query.ActiveStormVelocity.LengthSquared() > 1.0)
            {
                Vector3D stormTan = query.ActiveStormVelocity - up * Vector3D.Dot(query.ActiveStormVelocity, up);
                double stormTanLenSq = stormTan.LengthSquared();
                if (stormTanLenSq > 1e-4)
                {
                    Vector3D stormDir = stormTan / Math.Sqrt(stormTanLenSq);
                    double blend = 0.35 + 0.55 * clampedIntensity;
                    Vector3D mixed = tangentDir * (1.0 - blend) + stormDir * blend;
                    double mixedLenSq = mixed.LengthSquared();
                    tangentDir = mixedLenSq > 1e-6 ? (mixed / Math.Sqrt(mixedLenSq)) : stormDir;
                }
            }

            // Gentle synoptic speed wave strictly in [0.85, 1.00] so storm speeds never exceed
            // baseSpeed * (1 + MaxAeroSafeWindOutputModifier) * globalMult (RF-4).
            double synopticWave = 0.925 + 0.075 * Math.Cos(lat * 2.4 + lon * 2.0 + driftAngle);
            double maxSafeEnvelope = baseSpeed * (1.0 + MaxAeroSafeWindOutputModifier) * globalMult;
            double speed = baseSpeed * synopticWave * weatherMult * globalMult;
            if (speed > maxSafeEnvelope)
                speed = maxSafeEnvelope;
            if (speed > MaxAbsoluteWindSpeedMps)
                speed = MaxAbsoluteWindSpeedMps;
            if (!CloudField.IsFiniteDouble(speed) || speed <= 0.0)
                return Vector3D.Zero;

            return tangentDir * speed;
        }

        /// <summary>
        /// Returns a unit tangent vector on the planet sphere at <paramref name="worldPos"/>.
        /// When <paramref name="headingOverrideDeg"/> is finite: 0 deg = North (+Y pole projection),
        /// 90 deg = East (Cross(North, Up)), 180 deg = South, 270 deg = West.
        /// When <paramref name="headingOverrideDeg"/> is NaN: returns the planetary drift tangent
        /// aligned with CloudField's eastward rotation plus gentle Coriolis deflection.
        /// </summary>
        public static Vector3D ComputePlanetaryTangent(
            Vector3D planetCenter,
            Vector3D worldPos,
            float headingOverrideDeg = float.NaN)
        {
            Vector3D east, north, up;
            if (!TryBuildLocalTangentBasis(planetCenter, worldPos, out east, out north, out up))
                return Vector3D.Right;

            if (CloudField.IsFiniteFloat(headingOverrideDeg))
                return ComputeTangentFromHeading(east, north, headingOverrideDeg);

            double lat = ClampDouble(up.Y, -1.0, 1.0);
            double coriolisDeflect = -0.26 * lat;
            Vector3D autoDir = east * Math.Cos(coriolisDeflect) + north * Math.Sin(coriolisDeflect);
            double len = autoDir.Length();
            return len > 1e-9 ? (autoDir / len) : east;
        }

        /// <summary>
        /// Exact inverse of <see cref="ComputePlanetaryTangent"/>: projects <paramref name="tangentDir"/>
        /// onto the planet-local (North, East) tangent plane and returns the nearest 8-point compass bearing
        /// ("N", "NE", "E", "SE", "S", "SW", "W", "NW").
        /// </summary>
        public static string FormatCompassBearing(Vector3D planetCenter, Vector3D worldPos, Vector3D tangentDir)
        {
            double deg = ComputeCompassHeadingDeg(planetCenter, worldPos, tangentDir);
            if (!CloudField.IsFiniteDouble(deg))
                return "E";

            int idx = ((int)Math.Floor((deg + 22.5) / 45.0)) & 7;
            return CompassPoints8[idx];
        }

        /// <summary>
        /// Computes clockwise azimuth in degrees [0, 360) from planet-local North toward East.
        /// </summary>
        public static double ComputeCompassHeadingDeg(Vector3D planetCenter, Vector3D worldPos, Vector3D tangentDir)
        {
            if (!CloudField.IsFiniteVec3D(tangentDir))
                return 90.0;

            Vector3D east, north, up;
            if (!TryBuildLocalTangentBasis(planetCenter, worldPos, out east, out north, out up))
                return 90.0;

            double n = Vector3D.Dot(tangentDir, north);
            double e = Vector3D.Dot(tangentDir, east);
            if (n * n + e * e < 1e-12)
                return 90.0;

            double deg = Math.Atan2(e, n) * (180.0 / Math.PI);
            deg %= 360.0;
            if (deg < 0.0) deg += 360.0;
            return deg;
        }

        internal static bool TryBuildLocalTangentBasis(
            Vector3D planetCenter,
            Vector3D worldPos,
            out Vector3D east,
            out Vector3D north,
            out Vector3D up)
        {
            east = Vector3D.Right;
            north = Vector3D.Forward;
            up = Vector3D.Up;

            if (!CloudField.IsFiniteVec3D(planetCenter) || !CloudField.IsFiniteVec3D(worldPos))
                return false;

            Vector3D rel = worldPos - planetCenter;
            double distSq = rel.LengthSquared();
            if (!CloudField.IsFiniteDouble(distSq) || distSq < 1e-6)
                return false;

            up = rel / Math.Sqrt(distSq);

            // Geographic North = projection of +Y pole axis onto local tangent plane.
            Vector3D northRaw = Vector3D.Up - up * Vector3D.Dot(Vector3D.Up, up);
            double northLenSq = northRaw.LengthSquared();
            if (northLenSq < 1e-10)
            {
                // Exact North/South pole fallback: project -Z (or +X) onto tangent plane so basis stays finite & orthonormal.
                northRaw = Vector3D.Forward - up * Vector3D.Dot(Vector3D.Forward, up);
                northLenSq = northRaw.LengthSquared();
                if (northLenSq < 1e-10)
                {
                    northRaw = Vector3D.Right - up * Vector3D.Dot(Vector3D.Right, up);
                    northLenSq = northRaw.LengthSquared();
                }
            }
            north = northRaw / Math.Sqrt(northLenSq);

            // Right-handed ENU: Cross(North, Up) = East, so Cross(East, North) = Up.
            Vector3D eastRaw = Vector3D.Cross(north, up);
            double eastLenSq = eastRaw.LengthSquared();
            if (eastLenSq < 1e-10)
                return false;
            east = eastRaw / Math.Sqrt(eastLenSq);
            return true;
        }

        static Vector3D ComputeTangentFromHeading(Vector3D east, Vector3D north, float headingDeg)
        {
            double rad = (double)headingDeg * (Math.PI / 180.0);
            Vector3D dir = north * Math.Cos(rad) + east * Math.Sin(rad);
            double len = dir.Length();
            return len > 1e-9 ? (dir / len) : north;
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
}
