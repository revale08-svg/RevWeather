using System;
using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.Weather
{
    // Ported from viktor-ferenczi/se-aurora (MIT License), AuroraRenderer.AuroraConstants.
    [StructLayout(LayoutKind.Sequential)]
    public struct AuroraPassCbData
    {
        public const int CbByteSize = 208;
        public CbFloat4 CenterInner;
        public CbFloat4 PoleOuter;
        public CbFloat4 Tangent1;
        public CbFloat4 Tangent2;
        public CbFloat4 BandParams;
        public CbFloat4 NoiseParams;
        public CbFloat4 ScrollOffsets;
        public CbFloat4 ColumnScroll;
        public CbFloat4 ColorIntensity;
        public CbFloat4 StepParams;
        public CbFloat4 PatchScroll;
        public CbFloat4 PatchParams;
        public CbFloat4 GroundParams;
    }

    /// <summary>Server-safe Viktor aurora geometry and constants; no render or game dependencies.</summary>
    public static class AuroraCore
    {
        public const float DrawThreshold = 1e-3f;
        const float FadeStartFactor = 12f;
        const float FadeEndFactor = 16f;
        const float Intensity = 0.5f;

        public static float ComputeNightVisibility(Vector3 sunDir, Vector3 planetUp, bool isManualOverride, float auroraOverride = -1f)
        {
            if (isManualOverride) return 1f;
            float sl = sunDir.Length();
            float ul = planetUp.Length();
            if (!Finite(sl) || !Finite(ul) || sl < 1e-5f || ul < 1e-5f) return 0f;
            // MySector.SunProperties.SunDirectionNormalized (snap.SunDirection) already points TOWARD the sun.
            float elevation = Vector3.Dot(sunDir, planetUp) / (sl * ul);
            if (!Finite(elevation)) return 0f;
            return Clamp01((0.05f - elevation) / 0.20f);
        }

        public static float ComputeDistanceFade(double cameraDistance, double atmoRadius)
        {
            if (!Finite(cameraDistance) || !Finite(atmoRadius) || atmoRadius <= 0) return 0f;
            double start = atmoRadius * FadeStartFactor;
            double end = atmoRadius * FadeEndFactor;
            if (cameraDistance <= start) return 1f;
            return Clamp01((float)((end - cameraDistance) / Math.Max(end - start, 1.0)));
        }

        /// <summary>
        /// Locks the geomagnetic axis strictly to the planet's own pole (WorldMatrix.Up) instead of
        /// tilting away from sunDirection, so scrubbing Time of Day or sun rotation never swings the
        /// polar aurora ovals across the sky like clouds.
        /// </summary>
        public static Vector3 ComputeMagneticAxis(Vector3 pole, Vector3 sunDirection)
        {
            float lenSq = pole.LengthSquared();
            if (!Finite(lenSq) || lenSq <= 1e-6f) return Vector3.Up;
            return pole / (float)Math.Sqrt(lenSq);
        }

        public static float ComputeAuroraActivity(WeatherFrameSnapshot snap, bool enableAurora, float auroraOverride,
            out float nightVis, out float magLatAbs, out float kpActivity, bool auroraLocalPreview = false, bool allowSubmerged = false)
        {
            nightVis = magLatAbs = kpActivity = 0f;
            float dryFactor = allowSubmerged ? 1f : Clamp01(snap != null ? snap.DryFade : 0f);
            if (snap == null || !enableAurora || (!allowSubmerged && snap.SkipWhenSubmerged) || auroraOverride == 0f
                || dryFactor <= 1e-4f) return 0f;
            Vector3D center;
            double avgR, atmoR;
            Vector3 pole;
            float density;
            if (!TryResolvePlanet(snap, out center, out avgR, out atmoR, out pole, out density)) return 0f;
            double distance = (snap.CameraPos - center).Length();
            float fade = ComputeDistanceFade(distance, atmoR);
            if (fade <= 0f) return 0f;
            bool manual = Finite(auroraOverride) && auroraOverride > 0f;
            Vector3 up = distance > 1.0 ? (Vector3)((snap.CameraPos - center) / distance) : pole;
            nightVis = ComputeNightVisibility(snap.SunDirection, up, manual);
            magLatAbs = (float)Math.Asin(Clamp01(Math.Abs(Vector3.Dot(up, ComputeMagneticAxis(pole, snap.SunDirection)))));
            kpActivity = 1f; // Viktor's intensity and coverage are constant, not a Kp wave.
            return (manual ? Clamp01(auroraOverride) : Intensity) * density * dryFactor * nightVis * fade;
        }

        public static bool ShouldDraw(WeatherFrameSnapshot snap, bool enableAurora, float auroraOverride, bool auroraLocalPreview = false, bool allowSubmerged = false)
        {
            float night, latitude, activity;
            return ComputeAuroraActivity(snap, enableAurora, auroraOverride, out night, out latitude, out activity, auroraLocalPreview, allowSubmerged) > DrawThreshold;
        }

        /// <summary>
        /// True only when aurora ground-bounce light can actually affect the local planet's surface:
        /// skips daytime, deep space/orbit (HasPlanet == false), airless moons viewing another planet's
        /// sky aurora, and equatorial/mid-latitude clear nights well outside the polar aurora oval
        /// (unless local preview is active).
        /// </summary>
        public static bool NeedsGroundShelter(WeatherFrameSnapshot snap, bool enableAurora, float auroraOverride, bool auroraLocalPreview = false)
        {
            if (snap == null || !snap.HasPlanet)
                return false;
            if (snap.PlanetEntityId != 0L && snap.AuroraPlanetEntityId != 0L && snap.PlanetEntityId != snap.AuroraPlanetEntityId)
                return false;
            float night, magLatAbs, activity;
            if (ComputeAuroraActivity(snap, enableAurora, auroraOverride, out night, out magLatAbs, out activity, auroraLocalPreview) <= DrawThreshold)
                return false;
            bool localPreview = auroraLocalPreview && Finite(auroraOverride) && auroraOverride > 0f;
            if (localPreview)
                return true;
            // BandMask(sinLat) is zero below sin(52 deg) - feather (~0.7424); keep a generous 0.04 margin (~44.4 deg).
            return Math.Sin(magLatAbs) >= 0.70;
        }

        public static AuroraPassCbData PackCb(WeatherFrameSnapshot snap, bool enableAurora, float auroraOverride,
            int fullW, int fullH, Vector3D? renderCamPos = null, bool auroraLocalPreview = false, bool allowSubmerged = false)
        {
            var cb = new AuroraPassCbData();
            if (snap == null) return cb;
            float night, latitude, activity;
            if (ComputeAuroraActivity(snap, enableAurora, auroraOverride, out night, out latitude, out activity, auroraLocalPreview, allowSubmerged) <= DrawThreshold)
                return cb;
            Vector3D center;
            double avgR, atmoR;
            Vector3 pole;
            float density;
            if (!TryResolvePlanet(snap, out center, out avgR, out atmoR, out pole, out density)) return cb;
            Vector3D cam = renderCamPos ?? snap.CameraPos;
            Vector3D rel = center - cam;
            double distance = (cam - center).Length();
            if (auroraLocalPreview && Finite(auroraOverride) && auroraOverride > 0f && distance > 1.0)
            {
                Vector3 up = (Vector3)((cam - center) / distance);
                Vector3 reference = Math.Abs(up.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
                Vector3 perp = Vector3.Normalize(Vector3.Cross(up, reference));
                float tilt = MathHelper.ToRadians(26f);
                pole = Vector3.Normalize(up * (float)Math.Cos(tilt) + perp * (float)Math.Sin(tilt));
            }
            else pole = ComputeMagneticAxis(pole, snap.SunDirection);
            Vector3 basis = Math.Abs(pole.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY;
            Vector3 tangent1 = Vector3.Normalize(Vector3.Cross(pole, basis));
            Vector3 tangent2 = Vector3.Cross(pole, tangent1);
            float inner = (float)(avgR + (atmoR - avgR) * 0.15);
            float outer = (float)(avgR + (atmoR - avgR) * 0.30);
            if (outer < inner + 100f) outer = inner + 100f;
            float sinLo = (float)Math.Sin(MathHelper.ToRadians(52f));
            float sinHi = (float)Math.Sin(MathHelper.ToRadians(76f));
            float feather = Math.Max((sinHi - sinLo) * 0.25f, 1e-4f);
            const float densityPattern = 1.8f;
            const float columnScale = 0.37f;
            float tiling1 = 9f * densityPattern;
            float tiling2 = 10.5f * densityPattern;
            double t = snap.SyncedWorldTimeSec;
            if (!Finite(t) || t <= 0) t = Finite(snap.TimeSeconds) ? snap.TimeSeconds : 0.0;
            t *= 4.0;
            double rate1X = 0.005 * densityPattern, rate1Y = 0.002 * densityPattern;
            double rate2X = -0.0035 * densityPattern, rate2Y = 0.0025 * densityPattern;
            cb.CenterInner = new CbFloat4((float)rel.X, (float)rel.Y, (float)rel.Z, inner);
            cb.PoleOuter = new CbFloat4(pole.X, pole.Y, pole.Z, outer);
            cb.Tangent1 = new CbFloat4(tangent1.X, tangent1.Y, tangent1.Z, 0f);
            cb.Tangent2 = new CbFloat4(tangent2.X, tangent2.Y, tangent2.Z, 0f);
            cb.BandParams = new CbFloat4(sinLo, sinHi, feather, 0f);
            cb.NoiseParams = new CbFloat4(tiling1, tiling2, 0.25f, 4f);
            cb.ScrollOffsets = new CbFloat4(Frac(t * rate1X), Frac(t * rate1Y), Frac(t * rate2X), Frac(t * rate2Y));
            cb.ColumnScroll = new CbFloat4(Frac(t * rate1X * columnScale), Frac(t * rate1Y * columnScale), tiling1 * columnScale, 0f);
            float baseInt = (auroraOverride > 0f && Finite(auroraOverride) ? Clamp01(auroraOverride) : Intensity) * density;
            cb.ColorIntensity = new CbFloat4(1f, 1f, 1f, baseInt * Clamp01(snap.DryFade));
            cb.StepParams = new CbFloat4(snap.Quality == QualityPreset.Low ? 24f : (snap.Quality == QualityPreset.High ? 96f : 48f),
                1f, night * ComputeDistanceFade(distance, atmoR), 0.6f);
            cb.PatchScroll = new CbFloat4(Frac(t * 0.0016), Frac(t * -0.0007), Frac(t * -0.0011), Frac(t * 0.0009));
            cb.PatchParams = new CbFloat4(1.1f, 0.9f, 0.66f, 0.12f);
            // GroundParams.z carries dry-unattenuated aurora intensity for SkyCloudOcta (t100) so underwater Snell's window
            // stays seamless with zero waterline dip while Aurora.hlsl fades cleanly via ColorIntensity.w.
            cb.GroundParams = new CbFloat4(0.1f, 3f, baseInt, 0f);
            return cb;
        }

        static bool TryResolvePlanet(WeatherFrameSnapshot snap, out Vector3D center, out double avgR, out double atmoR,
            out Vector3 pole, out float density)
        {
            center = Vector3D.Zero; avgR = atmoR = 0; pole = Vector3.Up; density = 0f;
            if (!snap.HasAuroraPlanet)
                return false;

            center = snap.AuroraPlanetCenter;
            avgR = snap.AuroraPlanetAvgRadius;
            atmoR = snap.AuroraPlanetAtmoRadius;
            pole = snap.AuroraPlanetPoleAxis;
            density = snap.AuroraPlanetDensityFactor;

            if (!Finite(center.X) || !Finite(center.Y) || !Finite(center.Z)
                || !Finite(avgR) || !Finite(atmoR) || avgR <= 100 || atmoR <= avgR
                || !Finite(density) || density <= 0f
                || !Finite(pole.X) || !Finite(pole.Y) || !Finite(pole.Z))
                return false;

            float poleLenSq = pole.LengthSquared();
            if (!Finite(poleLenSq) || poleLenSq <= 1e-6f)
                return false;
            pole /= (float)Math.Sqrt(poleLenSq);
            return true;
        }

        /// <summary>True iff a shared OpaqueDepthPyramid bag matches this frame's device and depth-buffer resolution (rejects DRS/resize skew).</summary>
        public static bool IsOpaqueDepthBagCompatible(IntPtr bagDevicePtr, IntPtr expectedDevicePtr, IntPtr srvPtr,
            int bagW, int bagH, int expectedW, int expectedH)
        {
            return bagDevicePtr != IntPtr.Zero && bagDevicePtr == expectedDevicePtr
                && srvPtr != IntPtr.Zero
                && bagW > 0 && bagH > 0 && bagW == expectedW && bagH == expectedH;
        }

        static float Frac(double x) { return (float)(x - Math.Floor(x)); }
        static float Clamp01(float x) { return x < 0f ? 0f : x > 1f ? 1f : x; }
        static bool Finite(double x) { return !double.IsNaN(x) && !double.IsInfinity(x); }
        static bool Finite(float x) { return !float.IsNaN(x) && !float.IsInfinity(x); }
    }
}
