using System;
using System.Collections.Generic;

namespace Revale.Weather
{
    /// <summary>
    /// Pure, thread-safe tracker for vanilla trail decals (footprints, tire tracks, landing gear marks)
    /// that integrates with weather: snowfall buries, dust storms bury, rain washes, snow-only decals
    /// melt when snow clears. Compiles under <c>WEATHER_NO_GAME</c> (VRage.Math only).
    /// </summary>
    public sealed class TrailWeatherTracker
    {
        public struct TrailWeatherState
        {
            public float Burial01;
            public float AgeSec;
            public bool IsFootprint;
            public bool IsSnowOnly;
            public bool RemovalIssued;
        }

        // --- Public constants ---
        public const float ClearTireLifeSec = 1080f;
        public const float ClearFootLifeSec = 720f;
        public const float SnowOnlyMeltLifeSec = 15f;
        public const int MaxTrackedTrails = 20000;

        readonly object _lock = new object();
        readonly Dictionary<uint, TrailWeatherState> _map = new Dictionary<uint, TrailWeatherState>();
        readonly List<uint> _keyScratch = new List<uint>();

        public int TrackedCount
        {
            get { lock (_lock) { return _map.Count; } }
        }

        /// <summary>
        /// Register a trail decal ID for weather tracking.
        /// Thread-safe; overwrites if reused ID; drops oldest or caps if over <see cref="MaxTrackedTrails"/>.
        /// </summary>
        public void RegisterTrail(uint id, bool isFootprint, bool isSnowOnly)
        {
            lock (_lock)
            {
                if (_map.Count >= MaxTrackedTrails && !_map.ContainsKey(id))
                {
                    // Cap reached: silently drop (no eviction search to avoid O(n))
                    return;
                }
                _map[id] = new TrailWeatherState
                {
                    Burial01 = 0f,
                    AgeSec = 0f,
                    IsFootprint = isFootprint,
                    IsSnowOnly = isSnowOnly,
                    RemovalIssued = false,
                };
            }
        }

        public void UnregisterTrail(uint id)
        {
            lock (_lock)
            {
                _map.Remove(id);
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _map.Clear();
            }
        }

        /// <summary>
        /// Advance weather burial for all tracked trails. Expired decals (Burial01 >= 1) are added
        /// to <paramref name="expiredIdsOut"/> and removed from the map. Zero-alloc iteration via
        /// preallocated scratch list.
        /// </summary>
        public void AdvanceWeather(float dt, float snowRate01, float snowLevel, float rainRate01, float dustRate01, List<uint> expiredIdsOut)
        {
            if (dt < 0f) dt = 0f;
            if (dt > 1.0f) dt = 1.0f;

            // Precompute weather rates (outside lock for clarity, these are pure math)
            float snowBuryRate = 0f;
            if (snowRate01 >= 0.15f)
                snowBuryRate = Lerp(1f / 300f, 1f / 90f, Clamp01((snowRate01 - 0.15f) / 0.85f));

            float dustBuryRate = 0f;
            if (dustRate01 >= 0.15f)
                dustBuryRate = Lerp(1f / 320f, 1f / 120f, Clamp01((dustRate01 - 0.15f) / 0.85f));

            float rainWashRate = 0f;
            if (rainRate01 >= 0.15f)
                rainWashRate = Lerp(1f / 480f, 1f / 220f, Clamp01((rainRate01 - 0.15f) / 0.85f));

            bool snowMeltActive = snowLevel < 0.10f;
            float meltRateConst = 1f / SnowOnlyMeltLifeSec;

            lock (_lock)
            {
                // Snapshot keys into scratch list (zero-alloc: reuse)
                _keyScratch.Clear();
                foreach (KeyValuePair<uint, TrailWeatherState> kvp in _map)
                    _keyScratch.Add(kvp.Key);

                for (int i = 0; i < _keyScratch.Count; i++)
                {
                    uint id = _keyScratch[i];
                    TrailWeatherState s = _map[id];

                    float baseRate = 1f / (s.IsFootprint ? ClearFootLifeSec : ClearTireLifeSec);
                    float meltRate = (s.IsSnowOnly && snowMeltActive) ? meltRateConst : 0f;
                    float totalRate = Max5(baseRate, snowBuryRate, dustBuryRate, rainWashRate, meltRate);

                    s.Burial01 += dt * totalRate;
                    s.AgeSec += dt;

                    if (s.Burial01 >= 1f)
                    {
                        s.Burial01 = 1f;
                        if (!s.RemovalIssued)
                        {
                            s.RemovalIssued = true;
                            expiredIdsOut.Add(id);
                        }
                        // Keep entry in _map at Burial01=1 (alpha=0) during Keen's mandatory 6-second
                        // trail removal fade so the buried decal NEVER pops back to 100% opacity;
                        // PruneDeadIds() reclaims it once MyScreenDecals deletes the node.
                        _map[id] = s;
                    }
                    else
                    {
                        _map[id] = s;
                    }
                }
            }
        }

        /// <summary>
        /// Returns the weather-adjusted alpha multiplier for a tracked trail.
        /// Fresh tracks return 1.0; fully buried return 0.0; smooth hermite fade from 15%..100% burial.
        /// Untracked IDs return 1.0.
        /// </summary>
        public float GetWeatherAlphaMul(uint id)
        {
            TrailWeatherState s;
            lock (_lock)
            {
                if (!_map.TryGetValue(id, out s))
                    return 1f;
            }
            return 1f - Smoothstep(0.15f, 1.0f, s.Burial01);
        }

        /// <summary>
        /// Marks every tracked trail immediately invisible (Burial01=1, RemovalIssued=true) and collects
        /// all IDs into <paramref name="idsOut"/> so caller can issue <c>RemoveDecal</c> without a 6 s pop-back.
        /// </summary>
        public void MarkAllExpired(List<uint> idsOut)
        {
            if (idsOut == null)
                return;
            lock (_lock)
            {
                _keyScratch.Clear();
                foreach (KeyValuePair<uint, TrailWeatherState> kvp in _map)
                    _keyScratch.Add(kvp.Key);

                for (int i = 0; i < _keyScratch.Count; i++)
                {
                    uint id = _keyScratch[i];
                    TrailWeatherState s = _map[id];
                    s.Burial01 = 1f;
                    if (!s.RemovalIssued)
                    {
                        s.RemovalIssued = true;
                        idsOut.Add(id);
                    }
                    _map[id] = s;
                }
            }
        }

        /// <summary>
        /// Remove IDs that no longer exist in the render decal node map. Zero-alloc via scratch list.
        /// </summary>
        public int PruneDeadIds(Func<uint, bool> isAlive)
        {
            if (isAlive == null) return 0;
            int removed = 0;
            lock (_lock)
            {
                _keyScratch.Clear();
                foreach (KeyValuePair<uint, TrailWeatherState> kvp in _map)
                {
                    if (!isAlive(kvp.Key))
                        _keyScratch.Add(kvp.Key);
                }

                for (int i = 0; i < _keyScratch.Count; i++)
                {
                    _map.Remove(_keyScratch[i]);
                    removed++;
                }
            }
            return removed;
        }

        /// <summary>
        /// Allocation-free ordinal/case-insensitive check returning true for Footprint*, *Wheel*,
        /// *LandingGear*, *MagneticPlate* sources — NEVER bullet/explosion decals.
        /// </summary>
        public static bool IsTrailSourceName(string source)
        {
            if (string.IsNullOrEmpty(source))
                return false;

            if (IndexOfOrdinalIgnoreCase(source, "Footprint") >= 0)
                return true;
            if (IndexOfOrdinalIgnoreCase(source, "Wheel") >= 0)
                return true;
            if (IndexOfOrdinalIgnoreCase(source, "LandingGear") >= 0)
                return true;
            if (IndexOfOrdinalIgnoreCase(source, "MagneticPlate") >= 0)
                return true;

            return false;
        }

        /// <summary>
        /// True when source contains "Footprint" (OrdinalIgnoreCase).
        /// </summary>
        public static bool IsFootprintSourceName(string source)
        {
            if (string.IsNullOrEmpty(source))
                return false;
            return IndexOfOrdinalIgnoreCase(source, "Footprint") >= 0;
        }

        // --- Helpers ---

        static int IndexOfOrdinalIgnoreCase(string haystack, string needle)
        {
            return haystack.IndexOf(needle, StringComparison.OrdinalIgnoreCase);
        }

        static float Clamp01(float x)
        {
            if (x < 0f) return 0f;
            if (x > 1f) return 1f;
            return x;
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

        static float Max5(float a, float b, float c, float d, float e)
        {
            float m = a;
            if (b > m) m = b;
            if (c > m) m = c;
            if (d > m) m = d;
            if (e > m) m = e;
            return m;
        }
    }

    /// <summary>
    /// Pure stepping/stride math for continuous native-stencil footprints and wheel tracks.
    /// Compiles under <c>WEATHER_NO_GAME</c> (VRage.Math + BCL only).
    /// </summary>
    public static class TrailStampingMath
    {
        /// <summary>Keen's intended linear wheel step (vanilla squares-vs-linear bug fixed).</summary>
        public static double ComputeWheelStepDistance(float minSize, float spacing)
        {
            float distSq = spacing > 0f ? (minSize * spacing) : (minSize * 1.95f);
            if (float.IsNaN(distSq) || float.IsInfinity(distSq) || distSq < 0.0225f)
                distSq = 0.0225f;
            return Math.Min(10.0, Math.Max(0.15, Math.Sqrt(distSq)));
        }

        /// <summary>Stamps to place over <paramref name="distanceM"/>; 0 = none yet, -1 = teleport (reset anchor).</summary>
        public static int ComputeWheelStampCount(double distanceM, double stepM, int maxStampsPerTick = 16)
        {
            if (double.IsNaN(distanceM) || double.IsInfinity(distanceM) || double.IsNaN(stepM) || double.IsInfinity(stepM)
                || stepM <= 1e-4 || maxStampsPerTick <= 0)
                return 0;
            if (distanceM < stepM) return 0;
            double maxBridgeM = Math.Max(stepM * 8.0, 8.0);
            if (distanceM > maxBridgeM) return -1;
            return Math.Min(maxStampsPerTick, (int)Math.Floor(distanceM / stepM));
        }

        public static bool ShouldTriggerFallbackFootstep(double distanceFromLastStampM, float horizontalSpeedMps, bool isCrouching)
        {
            if (double.IsNaN(distanceFromLastStampM) || double.IsInfinity(distanceFromLastStampM)
                || float.IsNaN(horizontalSpeedMps) || float.IsInfinity(horizontalSpeedMps))
                return false;
            if (horizontalSpeedMps <= 0.35f) return false;
            double strideM = isCrouching ? 0.65 : (horizontalSpeedMps > 7.0f ? 1.15 : 0.90);
            return distanceFromLastStampM >= strideM && distanceFromLastStampM < 6.0;
        }

        /// <summary>True when contact normal is closer to the wheel axis than the tread (flipped/hubcap slide). Inputs need not be normalized.</summary>
        public static bool IsWheelSidewallOnly(VRageMath.Vector3 contactNormal, VRageMath.Vector3 wheelDownAxis)
        {
            float lenSqA = contactNormal.LengthSquared();
            float lenSqB = wheelDownAxis.LengthSquared();
            if (lenSqA <= 1e-6f || lenSqB <= 1e-6f)
                return false;
            float cos = Math.Abs(VRageMath.Vector3.Dot(contactNormal, wheelDownAxis)) / (float)Math.Sqrt((double)lenSqA * lenSqB);
            return cos > 0.70f;
        }

        /// <summary>True when the native IK footstep fired too recently for the fallback poller to stamp.</summary>
        public static bool ShouldSkipFallbackFootstepForCooldown(double elapsedSec, double minCooldownSec = 0.35)
        {
            return double.IsNaN(elapsedSec) || double.IsInfinity(elapsedSec) || elapsedSec < minCooldownSec;
        }
    }
}
