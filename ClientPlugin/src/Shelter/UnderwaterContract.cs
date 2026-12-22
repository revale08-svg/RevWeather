using System;
using System.Diagnostics;

namespace Revale.Weather
{
    /// <summary>
    /// Consumer of the wave-aware shared underwater contract "HopelessWorlds.Underwater/1"
    /// (BCL-only double[&gt;=12] set on the AppDomain by HopelessWater):
    /// [0] monotonic timestamp (Stopwatch seconds), [1] signed wave-aware eye depth (+ submerged, - above),
    /// [2] wave amplitude (m), [3] immersion 0..1, [4] local surface radius (m; ocean OR inland lake - never used as the global sea radius),
    /// [5] planet entity id (must match; a valid water hit needs [4] &gt; 1).
    /// Stale (&gt; 1 s) or malformed rows are ignored so standalone RevaleWeather keeps its legacy path.
    /// </summary>
    public static class HopelessUnderwaterContract
    {
        public const string AppDomainKey = "HopelessWorlds.Underwater/1";
        public const int MinLength = 12;
        public const double MaxAgeSec = 1.0;

        /// <summary>Half-width (m) of the smooth ramp used when only a signed eye depth is known.</summary>
        public const float DepthRampHalfWidthM = 0.25f;

        public static double MonoSeconds()
        {
            return Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        }

        // Row copy target: reads happen under the interned AppDomain lock so a publisher mutating the row in place
        // can never be observed half-written. Game thread only for this consumer, so one static scratch is enough.
        static readonly double[] _scratch = new double[MinLength];
        static readonly object _lock = string.Intern(AppDomainKey);

        /// <summary>
        /// Reads the contract for <paramref name="expectedPlanetEntityId"/>. Rejects stale/future rows, non-finite
        /// values, a different planet ([5]) and rows without a valid water hit (surfaceRadiusM &lt;= 1).
        /// </summary>
        public static bool TryRead(double nowSec, long expectedPlanetEntityId, out float eyeDepthM, out float waveAmplitudeM, out float immersion, out float surfaceRadiusM)
        {
            bool unusedDry;
            return TryReadEx(nowSec, expectedPlanetEntityId, out eyeDepthM, out waveAmplitudeM, out immersion, out surfaceRadiusM, out unusedDry);
        }

        /// <summary>
        /// Extended reader that distinguishes "contract absent/stale" from "contract fresh and authoritatively
        /// reporting that the camera is dry (no water body at camera position: surfaceRadiusM &lt;= 1, depth &lt; -10 m)".
        /// When <paramref name="contractConfirmedDry"/> is true, callers must NOT fall back to the character-body
        /// swim bridge (which belongs to a potentially submerged character while the user is in spectator camera).
        /// </summary>
        public static bool TryReadEx(
            double nowSec,
            long expectedPlanetEntityId,
            out float eyeDepthM,
            out float waveAmplitudeM,
            out float immersion,
            out float surfaceRadiusM,
            out bool contractConfirmedDry)
        {
            eyeDepthM = 0f;
            waveAmplitudeM = 0f;
            immersion = 0f;
            surfaceRadiusM = 0f;
            contractConfirmedDry = false;
            double[] row = AppDomain.CurrentDomain.GetData(AppDomainKey) as double[];
            if (row == null || row.Length < MinLength)
                return false;
            lock (_lock)
            {
                Array.Copy(row, _scratch, MinLength);
                return TryParseEx(_scratch, nowSec, expectedPlanetEntityId, out eyeDepthM, out waveAmplitudeM, out immersion, out surfaceRadiusM, out contractConfirmedDry);
            }
        }

        public static bool TryParse(double[] row, double nowSec, long expectedPlanetEntityId, out float eyeDepthM, out float waveAmplitudeM, out float immersion, out float surfaceRadiusM)
        {
            bool unusedDry;
            return TryParseEx(row, nowSec, expectedPlanetEntityId, out eyeDepthM, out waveAmplitudeM, out immersion, out surfaceRadiusM, out unusedDry);
        }

        public static bool TryParseEx(
            double[] row,
            double nowSec,
            long expectedPlanetEntityId,
            out float eyeDepthM,
            out float waveAmplitudeM,
            out float immersion,
            out float surfaceRadiusM,
            out bool contractConfirmedDry)
        {
            eyeDepthM = 0f;
            waveAmplitudeM = 0f;
            immersion = 0f;
            surfaceRadiusM = 0f;
            contractConfirmedDry = false;
            if (row == null || row.Length < MinLength || expectedPlanetEntityId == 0L)
                return false;

            double ts = row[0];
            double depth = row[1];
            double amp = row[2];
            double imm = row[3];
            double surf = row[4];
            double planet = row[5];
            if (IsBad(ts) || IsBad(depth) || IsBad(amp) || IsBad(imm) || IsBad(surf) || IsBad(planet) || IsBad(nowSec))
                return false;
            double age = nowSec - ts;
            if (age < 0.0 || age > MaxAgeSec)
                return false;
            if (!(surf > 1.0))
            {
                // RevaleTidewright / HopelessWater publishes (depth = -1000, surf = 0, planet = 0) when
                // WaterBody.At(cam.Position) finds no water at the camera. Treat this fresh row as an
                // authoritative dry-camera confirmation rather than a missing publisher.
                if ((planet == 0.0 || planet == (double)expectedPlanetEntityId) && depth < -10.0)
                    contractConfirmedDry = true;
                return false;
            }
            if (planet != (double)expectedPlanetEntityId)
                return false;

            eyeDepthM = (float)depth;
            waveAmplitudeM = (float)(amp < 0.0 ? 0.0 : amp);
            immersion = (float)(imm < 0.0 ? 0.0 : (imm > 1.0 ? 1.0 : imm));
            surfaceRadiusM = (float)surf;
            return true;
        }

        /// <summary>
        /// Smooth 0..1 underwater factor: smoothstepped immersion when the contract supplies it
        /// (pass immersion &lt; 0 when absent), else a smoothstep of the signed eye depth over +-0.25 m.
        /// </summary>
        public static float ComputeFactor(float eyeDepthM, float immersion)
        {
            if (!(immersion < 0f) && !float.IsNaN(immersion))
                return Smooth(immersion);
            if (float.IsNaN(eyeDepthM))
                return 0f;
            return Smooth((eyeDepthM + DepthRampHalfWidthM) / (2f * DepthRampHalfWidthM));
        }

        static float Smooth(float t)
        {
            if (float.IsNaN(t) || t <= 0f) return 0f;
            if (t >= 1f) return 1f;
            return t * t * (3f - 2f * t);
        }

        static bool IsBad(double v)
        {
            return double.IsNaN(v) || double.IsInfinity(v);
        }
    }

    /// <summary>
    /// CPU hysteresis for the surface-coating pass: skip all three fullscreen G-buffer copies + the MRT draw
    /// once the eye is deeply submerged (enter &gt; 2.0 m, exit &lt; 1.5 m). Within 2 m of the surface the pass keeps
    /// running so dry docks and shores seen while surfacing never pop.
    /// </summary>
    public sealed class SubmergedCoatingGate
    {
        public const float EnterDepthM = 2.0f;
        public const float ExitDepthM = 1.5f;

        bool _skipping;

        public bool Skipping { get { return _skipping; } }

        public void Reset() { _skipping = false; }

        /// <summary>Returns true while the pass should be skipped.</summary>
        public bool Update(bool onOceanPlanet, float eyeDepthM)
        {
            if (!onOceanPlanet || float.IsNaN(eyeDepthM))
            {
                _skipping = false;
                return false;
            }
            if (_skipping)
            {
                if (eyeDepthM < ExitDepthM)
                    _skipping = false;
            }
            else if (eyeDepthM > EnterDepthM)
            {
                _skipping = true;
            }
            return _skipping;
        }
    }

    /// <summary>
    /// Decision for SurfaceCoatingPass (pure, unit-tested): never runs on clear dry weather (HasActiveCoating gate keeps
    /// the zero clear-day GPU rule), skips when the eye is deeply submerged in the GLOBAL ocean (hysteresis), and always
    /// runs for coating debug overlays so debug views render.
    /// </summary>
    public static class CoatingPassPolicy
    {
        public static bool ShouldRun(bool enableCoating, WeatherFrameSnapshot snap, SubmergedCoatingGate gate)
        {
            if (!enableCoating || snap == null || !snap.HasActiveCoating)
                return false;
            if (snap.DebugMode != DebugOverlayMode.Off)
            {
                gate.Reset();
                return true;
            }
            return !gate.Update(snap.HasPlanet && snap.PlanetSeaRadius > 1.0f, snap.OceanEyeDepthM);
        }

        /// <summary>
        /// Wave 4E pure predicate, independent of (never inside) HasActiveCoating: a sunny coast needs the lean shore-only
        /// pass. Requires coating enabled, a LIVE stencil tagger (fail-closed otherwise), a valid global ocean radius,
        /// an eye that is not submerged and sits within ShoreDrawRange + MaxWetBand of the sea sphere. Touches no scanner.
        /// </summary>
        public static bool HasVisibleShoreCoating(bool enableCoating, WeatherFrameSnapshot snap, bool stencilTagActive, bool hasWaterSurfaceMap = false)
        {
            if (!enableCoating || snap == null || !stencilTagActive)
                return false;
            if (!snap.HasPlanet || snap.CameraUnderwater)
                return false;
            bool hasOcean = snap.PlanetSeaRadius > OceanShoreState.MinSeaRadiusM;
            if (hasOcean)
            {
                float d = snap.OceanEyeDepthM;
                if (float.IsNaN(d) || float.IsInfinity(d))
                    return false;
                return Math.Abs(d) <= OceanShoreState.ShoreDrawRangeM + OceanShoreState.MaxWetBandM;
            }
            if (!hasWaterSurfaceMap)
                return false;
            // Non-ocean planet with live WaterSurfaceMap (manifest/inland lakes like Silona):
            // when over a lake, check distance to surface; when standing on dry beach/cliff next to the lake
            // (UnderwaterEyeDepthM <= -900 dry sentinel), allow below 4000 m altitude so clear-day shorelines stay
            // wet while high-orbit/space frames stay zero-cost.
            float lakeD = snap.UnderwaterEyeDepthM;
            if (!float.IsNaN(lakeD) && !float.IsInfinity(lakeD) && lakeD > -900f)
                return Math.Abs(lakeD) <= OceanShoreState.ShoreDrawRangeM + OceanShoreState.MaxWetBandM;
            float alt = snap.CamAltRel;
            return !float.IsNaN(alt) && !float.IsInfinity(alt) && alt <= 4000f;
        }

        /// <summary>
        /// Clear-day shore-only decision: HasVisibleShoreCoating AND the (independently updated) submerged hysteresis
        /// is not skipping. Callers use it only when HasActiveCoating is false (the full-weather path owns the other case).
        /// </summary>
        public static bool ShouldRunShoreOnly(bool enableCoating, WeatherFrameSnapshot snap, bool stencilTagActive, SubmergedCoatingGate gate, bool hasWaterSurfaceMap = false)
        {
            if (!enableCoating || snap == null || !stencilTagActive)
                return false;
            bool onOcean = snap.HasPlanet && snap.PlanetSeaRadius > OceanShoreState.MinSeaRadiusM;
            bool skipping = gate.Update(onOcean, snap.OceanEyeDepthM);
            return !skipping && HasVisibleShoreCoating(enableCoating, snap, stencilTagActive, hasWaterSurfaceMap);
        }
    }

    /// <summary>
    /// Publishes "RevaleWeather.SkyState/1" (preallocated double[4], 0 B/frame):
    /// [0] monotonic seconds, [1] cloud coverage 0..1, [2] fog density 0..1, [3] sun visible factor 0..1.
    /// </summary>
    public static class WeatherSkyStatePublisher
    {
        public const string AppDomainKey = "RevaleWeather.SkyState/1";

        static readonly object _skyLock = string.Intern(AppDomainKey);
        static bool _registered;

        /// <summary>Optical path (m) used to normalize raw fog density into a 0..1 extinction fraction.</summary>
        public const float FogReferencePathM = 400f;

        static readonly double[] _state = new double[4];

        public static double[] Current { get { return _state; } }

        public static float NormalizeFog(float fogDensity, float fogMultiplier, float fogDensityScale)
        {
            float k = fogDensity * fogMultiplier * fogDensityScale;
            if (float.IsNaN(k) || float.IsInfinity(k) || k <= 0f)
                return 0f;
            float f = 1f - (float)Math.Exp(-k * FogReferencePathM);
            return f > 1f ? 1f : f;
        }

        public static float ComputeSunVisible(float cloudCoverage, float fog01)
        {
            float cov = Clamp01(cloudCoverage);
            float t = Clamp01((cov - 0.30f) / 0.65f);
            float cloudTrans = 1f - 0.90f * (t * t * (3f - 2f * t));
            return Clamp01(cloudTrans * (1f - 0.60f * Clamp01(fog01)));
        }

        /// <summary>Plugin boundary: publishes the driver snapshot (in place, interned lock, 0 B).</summary>
        public static void PublishSnapshot(WeatherFrameSnapshot snap, WeatherConfig config, double monoSec)
        {
            if (snap == null)
                return;
            float cov = snap.HasCloudPlanet ? Clamp01(snap.CloudBaseCoverage) : 0f;
            float fogScale = config != null ? config.FogDensityScale : snap.FogDensityScale;
            float fog01 = snap.HasPlanet ? NormalizeFog(snap.FogDensity, snap.FogMultiplier, fogScale) : 0f;
            Publish(monoSec, cov, fog01, ComputeSunVisible(cov, fog01));
        }

        public static void Publish(double monoSec, float cloudCoverage, float fogDensity01, float sunVisible)
        {
            lock (_skyLock)
            {
                double[] s = _state;
                s[1] = Clamp01(cloudCoverage);
                s[2] = Clamp01(fogDensity01);
                s[3] = Clamp01(sunVisible);
                s[0] = double.IsNaN(monoSec) || double.IsInfinity(monoSec) ? 0.0 : monoSec;
                if (!_registered)
                {
                    if (!ReferenceEquals(AppDomain.CurrentDomain.GetData(AppDomainKey), s))
                        AppDomain.CurrentDomain.SetData(AppDomainKey, s);
                    _registered = true;
                }
            }
        }

        /// <summary>Zeroes the timestamp and values in place (consumers treat a zero/stale timestamp as absent).</summary>
        public static void Clear()
        {
            lock (_skyLock)
            {
                for (int i = 0; i < _state.Length; i++)
                    _state[i] = 0.0;
            }
        }

        /// <summary>Clear + remove the key from the AppDomain (plugin Dispose).</summary>
        public static void Unregister()
        {
            lock (_skyLock)
            {
                for (int i = 0; i < _state.Length; i++)
                    _state[i] = 0.0;
                if (ReferenceEquals(AppDomain.CurrentDomain.GetData(AppDomainKey), _state))
                    AppDomain.CurrentDomain.SetData(AppDomainKey, null);
                _registered = false;
            }
        }

        static float Clamp01(float v)
        {
            if (float.IsNaN(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }
    }

    /// <summary>
    /// Publishes "RevaleWeather.SurfacePrecip/1" (preallocated double[4], 0 B/frame) for RevaleTidewright rain ripples:
    /// [0] monotonic seconds, [1] liquid rain intensity 0..1 (Rain/Thunderstorm/Hail on a planet, else 0),
    /// [2] wind gust 0..1, [3] 1.0 while liquid precipitation is active ([1] &gt; 0.001), else 0.0.
    /// Kept separate from "RevaleWeather.SkyState/1" so that contract stays double[4] of sky values.
    /// </summary>
    public static class WeatherSurfacePrecipPublisher
    {
        public const string AppDomainKey = "RevaleWeather.SurfacePrecip/1";

        static readonly object _precipLock = string.Intern(AppDomainKey);
        static bool _registered;

        static readonly double[] _state = new double[4];

        public static double[] Current { get { return _state; } }

        public static bool IsLiquidPrecip(WeatherArchetype archetype)
        {
            return archetype == WeatherArchetype.Rain
                || archetype == WeatherArchetype.Thunderstorm
                || archetype == WeatherArchetype.Hail;
        }

        /// <summary>Plugin boundary: publishes the driver snapshot (in place, interned lock, 0 B).</summary>
        public static void PublishSnapshot(WeatherFrameSnapshot snap, double monoSec)
        {
            if (snap == null)
                return;
            float rain = (snap.HasPlanet && IsLiquidPrecip(snap.EffectiveArchetype)) ? Clamp01(snap.SmoothedIntensity) : 0f;
            Publish(monoSec, rain, Clamp01(snap.WindGust));
        }

        public static void Publish(double monoSec, float rainIntensity, float windGust)
        {
            lock (_precipLock)
            {
                double[] s = _state;
                double rain = Clamp01(rainIntensity);
                s[1] = rain;
                s[2] = Clamp01(windGust);
                s[3] = rain > 0.001 ? 1.0 : 0.0;
                s[0] = double.IsNaN(monoSec) || double.IsInfinity(monoSec) ? 0.0 : monoSec;
                if (!_registered)
                {
                    if (!ReferenceEquals(AppDomain.CurrentDomain.GetData(AppDomainKey), s))
                        AppDomain.CurrentDomain.SetData(AppDomainKey, s);
                    _registered = true;
                }
            }
        }

        /// <summary>Zeroes the timestamp and values in place (consumers treat a zero/stale timestamp as absent).</summary>
        public static void Clear()
        {
            lock (_precipLock)
            {
                for (int i = 0; i < _state.Length; i++)
                    _state[i] = 0.0;
            }
        }

        /// <summary>Clear + remove the key from the AppDomain (plugin Dispose).</summary>
        public static void Unregister()
        {
            lock (_precipLock)
            {
                for (int i = 0; i < _state.Length; i++)
                    _state[i] = 0.0;
                if (ReferenceEquals(AppDomain.CurrentDomain.GetData(AppDomainKey), _state))
                    AppDomain.CurrentDomain.SetData(AppDomainKey, null);
                _registered = false;
            }
        }

        static float Clamp01(float v)
        {
            if (float.IsNaN(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }
    }
}
