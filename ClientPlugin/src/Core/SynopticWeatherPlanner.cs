using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Single weather option inside a planet biome generator pool (mirrors SE PlanetGeneratorDefinition WeatherGenerators).
    /// Pure C# + VRageMath (WEATHER_NO_GAME).
    /// </summary>
    public struct SynopticWeatherOption
    {
        public string Name;
        public int Weight;
        public int MinLengthSec;
        public int MaxLengthSec;
        public int SpawnOffsetMeters;
    }

    /// <summary>
    /// Biome-specific weather pool keyed by surface voxel material (e.g. Snow, Desert, Grass).
    /// </summary>
    public sealed class SynopticBiomePool
    {
        public string VoxelMaterial = string.Empty;
        public List<SynopticWeatherOption> Options = new List<SynopticWeatherOption>();
    }

    /// <summary>
    /// Render-free, game-free snapshot of a live planet's atmosphere, biome pools, surface players,
    /// and currently active weather spheres consumed by both <see cref="SynopticWeatherPlanner"/>
    /// and <see cref="ForecastEngine"/>.
    /// </summary>
    public sealed class SynopticPlanetDescriptor
    {
        public long PlanetId;
        public string Name = string.Empty;
        public string GeneratorSubtype = string.Empty;
        public Vector3D Center;
        public double AverageRadius;
        public double AtmosphereRadius;
        public double AtmosphereAltitude;
        public bool HasAtmosphere;
        public bool GlobalWeather;
        public string PersistentWeather;
        public float WeatherFrequencyMinSec;
        public float WeatherFrequencyMaxSec;
        public float BaseCloudCoverage = 0.42f;
        public List<SynopticBiomePool> BiomePools = new List<SynopticBiomePool>();
        public List<Vector3D> PlayerSurfacePositions = new List<Vector3D>();
        public List<string> PlayerSurfaceMaterials = new List<string>();
        public List<StormSphereData> ActiveSpheres = new List<StormSphereData>();
    }

    /// <summary>
    /// Deterministic weather spawn instruction produced by <see cref="SynopticWeatherPlanner.EvaluatePlanet"/>
    /// and executed by the live server scheduler through SE's native MySectorWeatherComponent.
    /// </summary>
    public struct SynopticSpawnDecision
    {
        public bool ShouldSpawn;
        public bool IsScheduled;
        public int ScheduledEventId;
        public long PlanetId;
        public string PlanetName;
        public string WeatherName;
        public Vector3D SpawnCenter;
        public Vector3D Velocity;
        public float RadiusMeters;
        /// <summary>
        /// Total SE weather sphere lifetime (MaxLife in seconds): equals OnTargetDurationSec + ceil(LeadTimeSec)
        /// for upwind launches so the sphere stays alive across the entire approach AND its full on-target passage.
        /// </summary>
        public int DurationSec;
        /// <summary>
        /// Advertised on-target weather duration (seconds) after the front arrives overhead.
        /// </summary>
        public int OnTargetDurationSec;
        /// <summary>
        /// Upwind transit time (seconds) from SpawnCenter to target (0 for GlobalWeather or immediate target spawns).
        /// </summary>
        public double LeadTimeSec;
        public float InitialIntensity;
        public string CompassBearing;
        public float SpeedMps;
        public string Notes;
    }

    /// <summary>
    /// Pure deterministic meteorological planner coupling <see cref="CloudField"/>'s planetary
    /// circulation &amp; Rossby frontal waves with Admin-authored <see cref="ScheduledWeatherEvent"/>
    /// priority, biome fidelity, Admin /weather overlap protection, and upwind horizon lead launches.
    /// </summary>
    public static class SynopticWeatherPlanner
    {
        public const float NaturalNucleationCoverageThreshold = 0.56f;
        public const float DeepTroughCoverageThreshold = 0.72f;
        public const double AdminSphereGuardBufferMeters = 4000.0;
        public const double ScheduledSuppressionMarginSec = 600.0;
        public const double ScheduledPostSuppressionMarginSec = 300.0;
        public const double MinLeadDistanceMeters = 4000.0;
        public const double MaxLeadDistanceMeters = 32000.0;
        public const double SynopticSlotSeconds = 60.0;

        /// <summary>
        /// Resolves a planet from a roster (e.g. Discoverse Kega II's 34 bodies) by exact HUD name,
        /// generator subtype, unambiguous prefix, or unambiguous substring (RF-2).
        /// </summary>
        public static bool ResolvePlanetByName(
            IReadOnlyList<SynopticPlanetDescriptor> planets,
            string query,
            out SynopticPlanetDescriptor match,
            out string error)
        {
            match = null;
            error = null;

            if (planets == null || planets.Count == 0)
            {
                error = "No planets are loaded in the current session.";
                return false;
            }

            string q = NormalizePlanetQuery(query);
            if (q.Length == 0)
            {
                error = "Planet name query cannot be empty.";
                return false;
            }

            // Pass 1: Exact case-insensitive match on Name or GeneratorSubtype
            var matches = new List<SynopticPlanetDescriptor>(4);
            for (int i = 0; i < planets.Count; i++)
            {
                SynopticPlanetDescriptor p = planets[i];
                if (p == null) continue;
                if (string.Equals(p.Name, q, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(p.GeneratorSubtype, q, StringComparison.OrdinalIgnoreCase))
                {
                    matches.Add(p);
                }
            }
            if (matches.Count == 1)
            {
                match = matches[0];
                return true;
            }
            if (matches.Count > 1)
            {
                error = FormatAmbiguityError(q, matches);
                return false;
            }

            // Pass 2: Unambiguous case-insensitive prefix match on Name or GeneratorSubtype
            for (int i = 0; i < planets.Count; i++)
            {
                SynopticPlanetDescriptor p = planets[i];
                if (p == null) continue;
                if ((!string.IsNullOrEmpty(p.Name) && p.Name.StartsWith(q, StringComparison.OrdinalIgnoreCase))
                    || (!string.IsNullOrEmpty(p.GeneratorSubtype) && p.GeneratorSubtype.StartsWith(q, StringComparison.OrdinalIgnoreCase)))
                {
                    matches.Add(p);
                }
            }
            if (matches.Count == 1)
            {
                match = matches[0];
                return true;
            }
            if (matches.Count > 1)
            {
                error = FormatAmbiguityError(q, matches);
                return false;
            }

            // Pass 3: Unambiguous case-insensitive substring match on Name or GeneratorSubtype
            for (int i = 0; i < planets.Count; i++)
            {
                SynopticPlanetDescriptor p = planets[i];
                if (p == null) continue;
                if ((!string.IsNullOrEmpty(p.Name) && p.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
                    || (!string.IsNullOrEmpty(p.GeneratorSubtype) && p.GeneratorSubtype.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0))
                {
                    matches.Add(p);
                }
            }
            if (matches.Count == 1)
            {
                match = matches[0];
                return true;
            }
            if (matches.Count > 1)
            {
                error = FormatAmbiguityError(q, matches);
                return false;
            }

            error = "Planet '" + q + "' not found.";
            return false;
        }

        public static bool MatchesPlanetName(SynopticPlanetDescriptor planet, string scheduledPlanetName)
        {
            if (planet == null)
                return false;
            string q = NormalizePlanetQuery(scheduledPlanetName);
            if (q.Length == 0)
                return false;

            return MatchesPlanetIdentifierSymmetric(planet.Name, q)
                || MatchesPlanetIdentifierSymmetric(planet.GeneratorSubtype, q);
        }

        /// <summary>
        /// Symmetric delimiter-boundary planet identifier matcher: exact match or prefix followed
        /// by a non-alphanumeric boundary in either direction (so "Vera" matches "Vera (Kega II)"
        /// symmetrically, while "Vera" never matches "Veranda").
        /// </summary>
        public static bool MatchesPlanetIdentifierSymmetric(string a, string b)
        {
            string na = NormalizePlanetQuery(a);
            string nb = NormalizePlanetQuery(b);
            if (na.Length == 0 || nb.Length == 0)
                return false;

            if (string.Equals(na, nb, StringComparison.OrdinalIgnoreCase))
                return true;

            if (nb.Length >= 2 && StartsWithBoundary(na, nb))
                return true;

            if (na.Length >= 2 && StartsWithBoundary(nb, na))
                return true;

            return false;
        }

        static bool StartsWithBoundary(string candidate, string prefix)
        {
            if (string.IsNullOrEmpty(candidate) || !candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return false;
            if (candidate.Length == prefix.Length)
                return true;
            char next = candidate[prefix.Length];
            return !char.IsLetterOrDigit(next);
        }

        public static float ComputeDefaultSphereRadius(double atmosphereRadius)
        {
            if (!CloudField.IsFiniteDouble(atmosphereRadius) || atmosphereRadius <= 0.0)
                return 5000f;

            double r = (75.0 / 668.0) * atmosphereRadius;
            return (float)ClampDouble(r, 5000.0, 14000.0);
        }

        /// <summary>
        /// Computes upwind launch distance in [4000 m, 32000 m] — always strictly inside
        /// VolumetricClouds's 45 km approaching front horizon so players see storm walls roll in.
        /// </summary>
        public static double ComputeUpwindLeadDistance(double atmosphereRadius, float sphereRadius, int spawnOffsetMeters)
        {
            double safeRadius = (CloudField.IsFiniteFloat(sphereRadius) && sphereRadius > 0f) ? sphereRadius : 6000.0;
            double requested = Math.Max(safeRadius * 1.15, spawnOffsetMeters > 0 ? (double)spawnOffsetMeters : 0.0);
            double planetCap = (CloudField.IsFiniteDouble(atmosphereRadius) && atmosphereRadius > 0.0)
                ? Math.Max(MinLeadDistanceMeters, atmosphereRadius * 0.45)
                : MaxLeadDistanceMeters;
            double upper = Math.Min(MaxLeadDistanceMeters, planetCap);
            return ClampDouble(requested, MinLeadDistanceMeters, upper);
        }

        public static double ComputeUpwindLeadTimeSec(
            SynopticPlanetDescriptor planet,
            float sphereRadius,
            int spawnOffsetMeters,
            float advectionSpeedMps)
        {
            if (planet != null && planet.GlobalWeather)
                return 0.0;

            double atmoR = planet != null ? planet.AtmosphereRadius : 66800.0;
            double leadDist = ComputeUpwindLeadDistance(atmoR, sphereRadius, spawnOffsetMeters);
            double speed = (CloudField.IsFiniteFloat(advectionSpeedMps) && advectionSpeedMps > 4.0f)
                ? advectionSpeedMps
                : 12.0;
            return leadDist / speed;
        }

        public static double ResolveCooldownSec(SynopticPlanetDescriptor planet)
        {
            if (planet != null && CloudField.IsFiniteFloat(planet.WeatherFrequencyMinSec) && planet.WeatherFrequencyMinSec > 0f)
                return ClampDouble(planet.WeatherFrequencyMinSec, 300.0, 1800.0);
            return 900.0;
        }

        /// <summary>
        /// Evaluates whether a planet should spawn a [SCHEDULED] (Priority 1) or natural [SYNOPTIC]
        /// (Priority 2) weather sphere at <paramref name="utcNow"/> / <paramref name="simSec"/>.
        /// </summary>
        public static SynopticSpawnDecision EvaluatePlanet(
            SynopticPlanetDescriptor planet,
            DateTime utcNow,
            double simSec,
            double lastNaturalSpawnSimSec,
            IReadOnlyList<ScheduledWeatherEvent> scheduledEvents)
        {
            var none = default(SynopticSpawnDecision);
            if (!IsPlanetEligibleForScheduledWeather(planet))
                return none;

            DateTime nowU = ScheduledWeatherEvent.EnsureUtc(utcNow);
            double safeSim = CloudField.IsFiniteDouble(simSec) ? simSec : 0.0;
            double surfaceR = ResolveSurfaceRadius(planet);

            Vector3D targetPos;
            string targetMat;
            ResolveReferenceTarget(planet, surfaceR, out targetPos, out targetMat);

            // ------------------------------------------------------------------
            // Priority 1: Admin-authored [SCHEDULED] events for this planet
            // ------------------------------------------------------------------
            bool suppressNaturalForSchedule = false;
            List<ScheduledWindowInfo> activeScheduledWindows = null;
            if (scheduledEvents != null && scheduledEvents.Count > 0)
            {
                ScheduledWeatherEvent bestDue = null;
                double bestDueLaunchOffset = double.PositiveInfinity;
                float bestRadius = 0f;
                float bestSpeed = 0f;
                string bestCompass = "E";
                Vector3D bestTargetPos = targetPos;
                Vector3D bestMoveDir = Vector3D.Right;

                for (int i = 0; i < scheduledEvents.Count; i++)
                {
                    ScheduledWeatherEvent ev = scheduledEvents[i];
                    if (ev == null || ev.Completed)
                        continue;
                    if (!MatchesPlanetName(planet, ev.PlanetName))
                        continue;

                    int dur = ForecastScheduleParser.ClampDurationSec(ev.DurationSec);
                    double secUntilStart = ev.GetSecondsUntilStart(nowU, safeSim);
                    if (secUntilStart + dur + ScheduledPostSuppressionMarginSec <= 0.0)
                        continue; // Fully expired including post-storm quiet buffer

                    Vector3D evTarget = ResolveEventTargetOnSphere(planet, surfaceR, ev, targetPos);
                    float radius;
                    float speed;
                    string compass;
                    double leadDist;
                    double leadSec;
                    Vector3D moveDir;
                    ComputeScheduledAdvectionAtLaunch(planet, surfaceR, evTarget, ev, nowU, safeSim,
                        out radius, out speed, out compass, out leadDist, out leadSec, out moveDir);

                    if (activeScheduledWindows == null)
                        activeScheduledWindows = new List<ScheduledWindowInfo>(4);
                    activeScheduledWindows.Add(new ScheduledWindowInfo
                    {
                        SecUntilStart = secUntilStart,
                        LeadSec = leadSec,
                        DurationSec = dur,
                    });

                    // Suppress natural spawns whenever a scheduled event is approaching (within lead + 600s),
                    // active, or within the 300s post-storm clearing margin
                    if (IsCurrentTimeSuppressedByScheduled(secUntilStart, leadSec, dur))
                        suppressNaturalForSchedule = true;

                    // Only dispatch events whose own duration hasn't already ended
                    if (ev.Dispatched || secUntilStart + dur <= 0.0)
                        continue;

                    double launchOffset = secUntilStart - leadSec;
                    if (launchOffset <= 0.0 && launchOffset < bestDueLaunchOffset)
                    {
                        bestDue = ev;
                        bestDueLaunchOffset = launchOffset;
                        bestRadius = radius;
                        bestSpeed = speed;
                        bestCompass = compass;
                        bestTargetPos = evTarget;
                        bestMoveDir = moveDir;
                    }
                }

                if (bestDue != null)
                {
                    double secUntilStart = bestDue.GetSecondsUntilStart(nowU, safeSim);
                    int fullDur = ForecastScheduleParser.ClampDurationSec(bestDue.DurationSec);
                    int onTargetDur;
                    double actualLeadSec;
                    int totalSphereDur;

                    Vector3D spawnCenter;
                    Vector3D velocity;
                    if (planet.GlobalWeather)
                    {
                        spawnCenter = planet.Center;
                        velocity = Vector3D.Zero;
                        onTargetDur = secUntilStart < 0.0
                            ? Math.Max(ScheduledWeatherEvent.MinDurationSec, (int)Math.Round(fullDur + secUntilStart))
                            : fullDur;
                        actualLeadSec = 0.0;
                        totalSphereDur = onTargetDur;
                    }
                    else if (secUntilStart <= 1.0)
                    {
                        // Arrival time already reached: spawn directly at target moving along heading
                        spawnCenter = bestTargetPos;
                        velocity = bestMoveDir * bestSpeed;
                        onTargetDur = secUntilStart < 0.0
                            ? Math.Max(ScheduledWeatherEvent.MinDurationSec, (int)Math.Round(fullDur + secUntilStart))
                            : fullDur;
                        actualLeadSec = 0.0;
                        totalSphereDur = onTargetDur;
                    }
                    else
                    {
                        double desiredDist = Math.Min(
                            ComputeUpwindLeadDistance(planet.AtmosphereRadius, bestRadius, 0),
                            Math.Max(1000.0, secUntilStart * bestSpeed));
                        spawnCenter = ComputeUpwindPointOnSphere(planet.Center, bestTargetPos, surfaceR, bestMoveDir, desiredDist);
                        Vector3D chord = bestTargetPos - spawnCenter;
                        double chordLen = chord.Length();
                        velocity = (chordLen > 1.0 ? (chord / chordLen) : bestMoveDir) * bestSpeed;
                        bestCompass = SynopticWindField.FormatCompassBearing(planet.Center, bestTargetPos, velocity);

                        onTargetDur = fullDur;
                        double travelSec = chordLen / Math.Max(bestSpeed, 1.0);
                        actualLeadSec = Math.Max(travelSec, secUntilStart);
                        totalSphereDur = onTargetDur + (int)Math.Ceiling(actualLeadSec);
                    }

                    // Avoid duplicating an identical scheduled sphere at the launch position (does not let
                    // a lingering natural sphere at targetPos block a scheduled storm launching upwind!)
                    if (!HasIdenticalActiveSphere(planet.ActiveSpheres, bestDue.WeatherSubtype, spawnCenter, bestRadius))
                    {
                        return new SynopticSpawnDecision
                        {
                            ShouldSpawn = true,
                            IsScheduled = true,
                            ScheduledEventId = bestDue.Id,
                            PlanetId = planet.PlanetId,
                            PlanetName = planet.Name ?? string.Empty,
                            WeatherName = bestDue.WeatherSubtype,
                            SpawnCenter = spawnCenter,
                            Velocity = velocity,
                            RadiusMeters = bestRadius,
                            DurationSec = totalSphereDur,
                            OnTargetDurationSec = onTargetDur,
                            LeadTimeSec = actualLeadSec,
                            InitialIntensity = 0.85f,
                            CompassBearing = bestCompass,
                            SpeedMps = bestSpeed,
                            Notes = bestDue.Notes ?? string.Empty,
                        };
                    }
                }
            }

            if (suppressNaturalForSchedule)
                return none;

            // ------------------------------------------------------------------
            // Priority 2: Natural deterministic [SYNOPTIC] Rossby/ITCZ nucleation
            // ------------------------------------------------------------------
            double cooldownSec = ResolveCooldownSec(planet);
            if (CloudField.IsFiniteDouble(lastNaturalSpawnSimSec)
                && !double.IsNegativeInfinity(lastNaturalSpawnSimSec)
                && (safeSim - lastNaturalSpawnSimSec) < cooldownSec)
            {
                return none;
            }

            SynopticBiomePool pool = SelectBiomePool(planet, targetMat);
            if (pool == null || pool.Options == null || pool.Options.Count == 0)
                return none;

            // E0: natural storms never nucleate while the deterministic planet-seeded synoptic sky
            // regime is Clear (matches the client cloud deck: Clear = 0..15% fair-weather coverage).
            SynopticRegimeState skyRegime = CloudField.EvaluateSynopticRegime(planet.PlanetId, safeSim);
            if (skyRegime.Regime == SynopticRegime.Clear)
                return none;

            float sphereRadius;
            float speedMps;
            Vector3D moveDirNat;
            Vector3D samplePos;
            Vector3D natSpawnCenter;
            Vector3D natVelocity;
            string natCompass;

            if (planet.GlobalWeather)
            {
                if (planet.ActiveSpheres != null && planet.ActiveSpheres.Count > 0)
                {
                    for (int i = 0; i < planet.ActiveSpheres.Count; i++)
                    {
                        if (planet.ActiveSpheres[i].Radius > 0f && planet.ActiveSpheres[i].Intensity > 0f)
                            return none;
                    }
                }

                sphereRadius = (float)Math.Max(planet.AtmosphereRadius, surfaceR + 1000.0);
                speedMps = 0f;
                moveDirNat = Vector3D.Zero;
                samplePos = targetPos;
                natSpawnCenter = planet.Center;
                natVelocity = Vector3D.Zero;
                natCompass = "ALL";
            }
            else
            {
                sphereRadius = ComputeDefaultSphereRadius(planet.AtmosphereRadius);
                Vector3D windVec = SynopticWindField.EvaluateWind(new SynopticWindQuery
                {
                    PlanetCenter = planet.Center,
                    WorldPos = targetPos,
                    PlanetAvgRadius = surfaceR,
                    SyncedSimSec = safeSim,
                    SimulateWindEnabled = true,
                    GlobalWindSpeedMultiplier = 1.0f,
                    BasePlanetWindSpeed = SynopticWindField.DefaultBasePlanetWindSpeed,
                    HasActiveWeather = true,
                    ActiveWeatherWindOutputModifier = 0.65f,
                    ActiveWeatherIntensity = 0.75f,
                    HeadingOverrideDeg = float.NaN,
                });

                double windLen = windVec.Length();
                speedMps = (float)ClampDouble(windLen, 8.0, 20.0);
                moveDirNat = windLen > 1e-6
                    ? (windVec / windLen)
                    : SynopticWindField.ComputePlanetaryTangent(planet.Center, targetPos, float.NaN);

                int repOffset = GetRepresentativeSpawnOffset(pool);
                double leadDist = ComputeUpwindLeadDistance(planet.AtmosphereRadius, sphereRadius, repOffset);
                natSpawnCenter = ComputeUpwindPointOnSphere(planet.Center, targetPos, surfaceR, moveDirNat, leadDist);
                samplePos = natSpawnCenter;

                // Protect Admin /weather spheres & active storms before nucleating
                if (HasOverlappingActiveSphere(planet.ActiveSpheres, targetPos, natSpawnCenter, sphereRadius))
                    return none;

                Vector3D chord = targetPos - natSpawnCenter;
                double chordLen = chord.Length();
                natVelocity = (chordLen > 1.0 ? (chord / chordLen) : moveDirNat) * speedMps;
                natCompass = SynopticWindField.FormatCompassBearing(planet.Center, targetPos, natVelocity);
            }

            float baseCov = (CloudField.IsFiniteFloat(planet.BaseCloudCoverage) && planet.BaseCloudCoverage > 0f)
                ? planet.BaseCloudCoverage
                : 0.42f;
            float coverage = CloudField.SampleWeatherCoverage(samplePos, planet.Center, safeSim, baseCov, 0f, null);
            if (coverage < NaturalNucleationCoverageThreshold)
                return none;

            long timeSlot = (long)Math.Floor(Math.Max(0.0, safeSim) / SynopticSlotSeconds);
            ulong h = HashPlanetSlot(planet.PlanetId, timeSlot);
            bool deepTrough = coverage > DeepTroughCoverageThreshold;

            SynopticWeatherOption chosen = PickWeatherOption(pool.Options, h, deepTrough);
            if (string.IsNullOrWhiteSpace(chosen.Name))
                return none;

            // Refine upwind spawn distance if chosen option specifies a distinct SpawnOffsetMeters
            if (!planet.GlobalWeather && chosen.SpawnOffsetMeters > 0)
            {
                double optLeadDist = ComputeUpwindLeadDistance(planet.AtmosphereRadius, sphereRadius, chosen.SpawnOffsetMeters);
                natSpawnCenter = ComputeUpwindPointOnSphere(planet.Center, targetPos, surfaceR, moveDirNat, optLeadDist);
                if (HasOverlappingActiveSphere(planet.ActiveSpheres, targetPos, natSpawnCenter, sphereRadius))
                    return none;

                Vector3D chord = targetPos - natSpawnCenter;
                double chordLen = chord.Length();
                natVelocity = (chordLen > 1.0 ? (chord / chordLen) : moveDirNat) * speedMps;
                natCompass = SynopticWindField.FormatCompassBearing(planet.Center, targetPos, natVelocity);
            }

            int natOnTargetDur = ResolveDeterministicDuration(chosen, h >> 32);
            double natLeadTimeSec = (planet.GlobalWeather || speedMps <= 0.1f)
                ? 0.0
                : (Vector3D.Distance(natSpawnCenter, targetPos) / speedMps);
            int natTotalDur = planet.GlobalWeather
                ? natOnTargetDur
                : (natOnTargetDur + (int)Math.Ceiling(natLeadTimeSec));

            // Unified scheduled-collision guard: suppress natural storm if its approach or on-target window
            // would overlap any upcoming/active scheduled storm's [arrival - lead, arrival + duration + 300s] window.
            if (activeScheduledWindows != null
                && IsCandidateSuppressedByAnyScheduled(natLeadTimeSec, natOnTargetDur, activeScheduledWindows))
            {
                return none;
            }

            float initialIntensity = ClampFloat(0.45f + (coverage - NaturalNucleationCoverageThreshold) * 1.4f, 0.45f, 1.0f);

            return new SynopticSpawnDecision
            {
                ShouldSpawn = true,
                IsScheduled = false,
                ScheduledEventId = 0,
                PlanetId = planet.PlanetId,
                PlanetName = planet.Name ?? string.Empty,
                WeatherName = chosen.Name,
                SpawnCenter = natSpawnCenter,
                Velocity = natVelocity,
                RadiusMeters = sphereRadius,
                DurationSec = natTotalDur,
                OnTargetDurationSec = natOnTargetDur,
                LeadTimeSec = natLeadTimeSec,
                InitialIntensity = initialIntensity,
                CompassBearing = natCompass,
                SpeedMps = speedMps,
                Notes = string.Empty,
            };
        }

        struct ScheduledWindowInfo
        {
            public double SecUntilStart;
            public double LeadSec;
            public int DurationSec;
        }

        internal static bool IsCurrentTimeSuppressedByScheduled(double secUntilSchedStart, double schedLeadSec, int schedDurSec)
        {
            return secUntilSchedStart <= schedLeadSec + ScheduledSuppressionMarginSec
                && secUntilSchedStart + schedDurSec + ScheduledPostSuppressionMarginSec >= 0.0;
        }

        static bool IsCandidateSuppressedByAnyScheduled(
            double candidateTravelSec,
            int candidateOnTargetDurSec,
            List<ScheduledWindowInfo> windows)
        {
            double candidateEnd = candidateTravelSec + candidateOnTargetDurSec;
            for (int i = 0; i < windows.Count; i++)
            {
                ScheduledWindowInfo w = windows[i];
                double schedWindowStart = w.SecUntilStart - w.LeadSec;
                double schedWindowEnd = w.SecUntilStart + w.DurationSec + ScheduledPostSuppressionMarginSec;
                if (schedWindowEnd >= 0.0 && candidateEnd >= schedWindowStart)
                    return true;
            }
            return false;
        }

        internal static bool IsPlanetEligibleForScheduledWeather(SynopticPlanetDescriptor planet)
        {
            if (planet == null)
                return false;
            if (!planet.HasAtmosphere)
                return false;
            if (!string.IsNullOrEmpty(planet.PersistentWeather))
                return false;
            return true;
        }

        internal static bool IsPlanetEligibleForSynopticWeather(SynopticPlanetDescriptor planet)
        {
            if (!IsPlanetEligibleForScheduledWeather(planet))
                return false;
            if (planet.BiomePools == null || planet.BiomePools.Count == 0)
                return false;
            return true;
        }

        internal static double ResolveSurfaceRadius(SynopticPlanetDescriptor planet)
        {
            if (planet != null && CloudField.IsFiniteDouble(planet.AverageRadius) && planet.AverageRadius >= 500.0)
                return planet.AverageRadius;
            if (planet != null && CloudField.IsFiniteDouble(planet.AtmosphereRadius) && planet.AtmosphereRadius >= 1000.0)
                return planet.AtmosphereRadius * 0.90;
            return 60000.0;
        }

        internal static void ResolveReferenceTarget(
            SynopticPlanetDescriptor planet,
            double surfaceR,
            out Vector3D targetPos,
            out string targetMat)
        {
            targetMat = null;
            if (planet.PlayerSurfacePositions != null)
            {
                for (int i = 0; i < planet.PlayerSurfacePositions.Count; i++)
                {
                    Vector3D p = planet.PlayerSurfacePositions[i];
                    if (CloudField.IsFiniteVec3D(p) && (p - planet.Center).LengthSquared() > 100.0)
                    {
                        targetPos = p;
                        if (planet.PlayerSurfaceMaterials != null && i < planet.PlayerSurfaceMaterials.Count)
                            targetMat = planet.PlayerSurfaceMaterials[i];
                        return;
                    }
                }
            }

            // Deterministic mid-latitude default surface point when no players are currently on the planet
            double latRad = Math.Asin(0.66);
            ulong h = HashPlanetSlot(planet.PlanetId, 0L);
            double lonRad = ((h & 0xFFFFu) / 65536.0) * (2.0 * Math.PI);
            double cosLat = Math.Cos(latRad);
            Vector3D dir = new Vector3D(cosLat * Math.Cos(lonRad), Math.Sin(latRad), cosLat * Math.Sin(lonRad));
            targetPos = planet.Center + dir * surfaceR;
            if (planet.BiomePools != null && planet.BiomePools.Count > 0 && planet.BiomePools[0] != null)
                targetMat = planet.BiomePools[0].VoxelMaterial;
        }

        internal static Vector3D ResolveEventTargetOnSphere(
            SynopticPlanetDescriptor planet,
            double surfaceR,
            ScheduledWeatherEvent ev,
            Vector3D fallbackTarget)
        {
            if (ev != null && ev.HasTargetPosition && CloudField.IsFiniteVec3D(ev.TargetPosition))
            {
                Vector3D rel = ev.TargetPosition - planet.Center;
                if (rel.LengthSquared() > 100.0)
                    return ev.TargetPosition;
            }
            return fallbackTarget;
        }

        /// <summary>
        /// Evaluates scheduled storm advection at the event's projected upwind launch simulation time
        /// (2-pass fixed point) so live <see cref="EvaluatePlanet"/> and <see cref="ForecastEngine"/>
        /// always compute identical launch speed, bearing, and horizon lead time.
        /// </summary>
        internal static void ComputeScheduledAdvectionAtLaunch(
            SynopticPlanetDescriptor planet,
            double surfaceR,
            Vector3D targetPos,
            ScheduledWeatherEvent ev,
            DateTime utcNow,
            double currentSimSec,
            out float radius,
            out float speedMps,
            out string compass,
            out double leadDist,
            out double leadSec,
            out Vector3D moveDir)
        {
            double safeSim = CloudField.IsFiniteDouble(currentSimSec) ? currentSimSec : 0.0;
            double etaSec = ev != null ? ev.GetSecondsUntilStart(utcNow, safeSim) : 0.0;
            if (!CloudField.IsFiniteDouble(etaSec))
                etaSec = 0.0;

            double arrivalSim = safeSim + etaSec;
            // Pass 1: estimate leadSec near arrivalSim
            ComputeScheduledAdvection(planet, surfaceR, targetPos, ev, Math.Max(safeSim, arrivalSim),
                out radius, out speedMps, out compass, out leadDist, out leadSec, out moveDir);

            // Pass 2: refine at projected launch simulation time
            double projectedLaunchSim = Math.Max(safeSim, arrivalSim - leadSec);
            ComputeScheduledAdvection(planet, surfaceR, targetPos, ev, projectedLaunchSim,
                out radius, out speedMps, out compass, out leadDist, out leadSec, out moveDir);
        }

        internal static void ComputeScheduledAdvection(
            SynopticPlanetDescriptor planet,
            double surfaceR,
            Vector3D targetPos,
            ScheduledWeatherEvent ev,
            double simSec,
            out float radius,
            out float speedMps,
            out string compass,
            out double leadDist,
            out double leadSec,
            out Vector3D moveDir)
        {
            if (planet.GlobalWeather)
            {
                radius = (float)Math.Max(planet.AtmosphereRadius, surfaceR + 1000.0);
                speedMps = 0f;
                compass = "ALL";
                leadDist = 0.0;
                leadSec = 0.0;
                moveDir = Vector3D.Zero;
                return;
            }

            radius = (ev != null && CloudField.IsFiniteFloat(ev.RadiusMeters) && ev.RadiusMeters > 0f)
                ? ClampFloat(ev.RadiusMeters, 1500f, (float)Math.Max(planet.AtmosphereRadius, 14000.0))
                : ComputeDefaultSphereRadius(planet.AtmosphereRadius);

            float hdg = ev != null ? ev.HeadingDeg : float.NaN;
            Vector3D windVec = SynopticWindField.EvaluateWind(new SynopticWindQuery
            {
                PlanetCenter = planet.Center,
                WorldPos = targetPos,
                PlanetAvgRadius = surfaceR,
                SyncedSimSec = simSec,
                SimulateWindEnabled = true,
                GlobalWindSpeedMultiplier = 1.0f,
                BasePlanetWindSpeed = SynopticWindField.DefaultBasePlanetWindSpeed,
                HasActiveWeather = true,
                ActiveWeatherWindOutputModifier = 0.75f,
                ActiveWeatherIntensity = 0.85f,
                HeadingOverrideDeg = hdg,
            });

            double windLen = windVec.Length();
            speedMps = (float)ClampDouble(windLen, 8.0, 22.0);
            moveDir = CloudField.IsFiniteFloat(hdg)
                ? SynopticWindField.ComputePlanetaryTangent(planet.Center, targetPos, hdg)
                : (windLen > 1e-6 ? (windVec / windLen) : SynopticWindField.ComputePlanetaryTangent(planet.Center, targetPos, float.NaN));

            compass = SynopticWindField.FormatCompassBearing(planet.Center, targetPos, moveDir);
            leadDist = ComputeUpwindLeadDistance(planet.AtmosphereRadius, radius, 0);
            leadSec = leadDist / Math.Max(speedMps, 4.0);
        }

        /// <summary>
        /// Places a spawn point upwind of <paramref name="targetPos"/> on the sphere of radius
        /// <paramref name="surfaceR"/> whose exact Euclidean chord distance to <paramref name="targetPos"/>
        /// equals <paramref name="leadDist"/> so SE's linear sphere advection arrives squarely on target.
        /// </summary>
        internal static Vector3D ComputeUpwindPointOnSphere(
            Vector3D planetCenter,
            Vector3D targetPos,
            double surfaceR,
            Vector3D moveDir,
            double leadDist)
        {
            Vector3D rel = targetPos - planetCenter;
            double targetR = rel.Length();
            if (targetR < 100.0)
                return targetPos;

            double r = targetR > 100.0 ? targetR : surfaceR;
            Vector3D up = rel / targetR;
            Vector3D tan = moveDir - up * Vector3D.Dot(moveDir, up);
            double tanLen = tan.Length();
            if (tanLen < 1e-6)
                tan = SynopticWindField.ComputePlanetaryTangent(planetCenter, targetPos, 90f);
            else
                tan /= tanLen;

            // Exact chord-length central angle: chord = 2*r*sin(theta/2) => theta = 2*asin(chord/(2*r))
            double halfRatio = ClampDouble(leadDist / (2.0 * Math.Max(r, 1000.0)), 0.0, 0.65);
            double theta = 2.0 * Math.Asin(halfRatio);

            Vector3D upwindDir = up * Math.Cos(theta) - tan * Math.Sin(theta);
            double len = upwindDir.Length();
            if (len > 1e-9)
                upwindDir /= len;
            return planetCenter + upwindDir * r;
        }

        static bool HasOverlappingActiveSphere(
            IReadOnlyList<StormSphereData> activeSpheres,
            Vector3D targetPos,
            Vector3D spawnCenter,
            float spawnRadius)
        {
            if (activeSpheres == null || activeSpheres.Count == 0)
                return false;

            for (int i = 0; i < activeSpheres.Count; i++)
            {
                StormSphereData existing = activeSpheres[i];
                if (!CloudField.IsFiniteVec3D(existing.Center) || !CloudField.IsFiniteFloat(existing.Radius) || existing.Radius <= 0f)
                    continue;

                double guardDist = (double)spawnRadius + existing.Radius + AdminSphereGuardBufferMeters;
                double guardDistSq = guardDist * guardDist;
                if (Vector3D.DistanceSquared(existing.Center, targetPos) < guardDistSq
                    || Vector3D.DistanceSquared(existing.Center, spawnCenter) < guardDistSq)
                {
                    return true;
                }
            }

            return false;
        }

        static bool HasIdenticalActiveSphere(
            IReadOnlyList<StormSphereData> activeSpheres,
            string weatherSubtype,
            Vector3D spawnCenter,
            float radius)
        {
            if (activeSpheres == null || activeSpheres.Count == 0)
                return false;

            WeatherArchetype targetArch = WeatherArchetypes.Classify(weatherSubtype);
            double dupThresh = Math.Max(radius * 0.5, 2500.0);
            double dupThreshSq = dupThresh * dupThresh;
            for (int i = 0; i < activeSpheres.Count; i++)
            {
                StormSphereData existing = activeSpheres[i];
                if (existing.Radius <= 0f || existing.Intensity <= 0f)
                    continue;
                if (existing.Archetype != targetArch)
                    continue;

                if (Vector3D.DistanceSquared(existing.Center, spawnCenter) < dupThreshSq)
                {
                    return true;
                }
            }
            return false;
        }

        static SynopticBiomePool SelectBiomePool(SynopticPlanetDescriptor planet, string material)
        {
            if (planet.BiomePools == null || planet.BiomePools.Count == 0)
                return null;

            if (!planet.GlobalWeather && !string.IsNullOrWhiteSpace(material))
            {
                string mat = material.Trim();
                // Pass 1: exact case-insensitive match
                for (int i = 0; i < planet.BiomePools.Count; i++)
                {
                    SynopticBiomePool p = planet.BiomePools[i];
                    if (p != null && p.Options != null && p.Options.Count > 0
                        && string.Equals(p.VoxelMaterial, mat, StringComparison.OrdinalIgnoreCase))
                    {
                        return p;
                    }
                }
                // Pass 2: prefix/substring match (e.g. "Snow_01" -> "Snow")
                for (int i = 0; i < planet.BiomePools.Count; i++)
                {
                    SynopticBiomePool p = planet.BiomePools[i];
                    if (p == null || p.Options == null || p.Options.Count == 0 || string.IsNullOrWhiteSpace(p.VoxelMaterial))
                        continue;
                    if (mat.IndexOf(p.VoxelMaterial, StringComparison.OrdinalIgnoreCase) >= 0
                        || p.VoxelMaterial.IndexOf(mat, StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        return p;
                    }
                }
            }

            // Fallback to first populated pool (always used for GlobalWeather planets)
            for (int i = 0; i < planet.BiomePools.Count; i++)
            {
                SynopticBiomePool p = planet.BiomePools[i];
                if (p != null && p.Options != null && p.Options.Count > 0)
                    return p;
            }
            return null;
        }

        static int GetRepresentativeSpawnOffset(SynopticBiomePool pool)
        {
            if (pool == null || pool.Options == null || pool.Options.Count == 0)
                return 0;

            long sum = 0;
            int count = 0;
            for (int i = 0; i < pool.Options.Count; i++)
            {
                if (pool.Options[i].SpawnOffsetMeters > 0)
                {
                    sum += pool.Options[i].SpawnOffsetMeters;
                    count++;
                }
            }
            return count > 0 ? (int)(sum / count) : 0;
        }

        static SynopticWeatherOption PickWeatherOption(IReadOnlyList<SynopticWeatherOption> options, ulong hash, bool deepTrough)
        {
            long totalWeight = 0;
            for (int i = 0; i < options.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(options[i].Name))
                    continue;
                int w = Math.Max(1, options[i].Weight);
                if (deepTrough && IsHeavyWeatherOption(options[i].Name))
                    w *= 3;
                totalWeight += w;
            }

            if (totalWeight <= 0)
                return default(SynopticWeatherOption);

            long pick = (long)((hash & 0xFFFFFFFFu) % (ulong)totalWeight);
            long accum = 0;
            SynopticWeatherOption lastValid = default(SynopticWeatherOption);
            for (int i = 0; i < options.Count; i++)
            {
                if (string.IsNullOrWhiteSpace(options[i].Name))
                    continue;
                lastValid = options[i];
                int w = Math.Max(1, options[i].Weight);
                if (deepTrough && IsHeavyWeatherOption(options[i].Name))
                    w *= 3;
                accum += w;
                if (pick < accum)
                    return options[i];
            }

            return lastValid;
        }

        static bool IsHeavyWeatherOption(string weatherName)
        {
            if (string.IsNullOrWhiteSpace(weatherName))
                return false;

            string s = weatherName.Trim().ToLowerInvariant();
            if (s.Contains("light") || s.Contains("mild") || s.Contains("drizzle"))
                return false;

            if (s.Contains("heavy")
                || s.Contains("thunder")
                || s.Contains("blizzard")
                || s.Contains("electric")
                || s.Contains("extreme")
                || s.Contains("hail"))
            {
                return true;
            }

            WeatherArchetype arch = WeatherArchetypes.Classify(weatherName);
            return arch == WeatherArchetype.Thunderstorm
                || arch == WeatherArchetype.Blizzard
                || arch == WeatherArchetype.Sandstorm
                || arch == WeatherArchetype.ElectricStorm
                || arch == WeatherArchetype.Hail;
        }

        static int ResolveDeterministicDuration(SynopticWeatherOption opt, ulong hashHi)
        {
            int minS = opt.MinLengthSec > 0 ? opt.MinLengthSec : ScheduledWeatherEvent.DefaultDurationSec;
            int maxS = opt.MaxLengthSec >= minS ? opt.MaxLengthSec : minS;
            if (maxS <= minS)
                return ForecastScheduleParser.ClampDurationSec(minS);

            double frac = (hashHi & 0xFFFFu) / 65535.0;
            int raw = minS + (int)Math.Round((maxS - minS) * frac);
            return ForecastScheduleParser.ClampDurationSec(raw);
        }

        static ulong HashPlanetSlot(long planetId, long timeSlot)
        {
            unchecked
            {
                ulong x = (ulong)planetId ^ 0x9E3779B97F4A7C15UL;
                x ^= ((ulong)timeSlot + 0xBF58476D1CE4E5B9UL) * 0x94D049BB133111EBUL;
                x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
                x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
                return x ^ (x >> 31);
            }
        }

        static string NormalizePlanetQuery(string query)
        {
            if (string.IsNullOrWhiteSpace(query))
                return string.Empty;
            string s = query.Trim();
            if (s.Length >= 2 && ((s[0] == '"' && s[s.Length - 1] == '"') || (s[0] == '\'' && s[s.Length - 1] == '\'')))
                s = s.Substring(1, s.Length - 2).Trim();
            return s;
        }

        static string FormatAmbiguityError(string query, List<SynopticPlanetDescriptor> matches)
        {
            var names = new string[matches.Count];
            for (int i = 0; i < matches.Count; i++)
                names[i] = string.IsNullOrEmpty(matches[i].Name) ? matches[i].GeneratorSubtype : matches[i].Name;
            return "Ambiguous planet '" + query + "' matched " + matches.Count + " bodies: " + string.Join(", ", names) + ".";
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
