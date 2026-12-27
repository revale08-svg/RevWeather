using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Reflection;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Game;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Live server-side Synoptic Weather Scheduler, Discoverse News Network (DNN) forecast/export
    /// controller, Admin RP schedule manager, and <see cref="AeroWindBridge"/> lifecycle owner.
    /// Shared identically by Pulsar (SP / Co-op / Listen Host / DS) and RevaleWeather-Torch with
    /// ZERO SharpDX, RevRenderBus, or audio dependencies.
    /// </summary>
    public sealed class SynopticWeatherScheduler : IDisposable
    {
        public const double EvaluationIntervalSec = 10.0;
        const int MaxSafeDurationSec = int.MaxValue / 60;

        /// <summary>
        /// Converts a weather sphere lifetime in seconds to Space Engineers 60 Hz MaxLife ticks,
        /// matching MySectorWeatherComponent.cs:955 ((int)((float)length / (1f / 60f))).
        /// Clamps safely to [1..int.MaxValue/60] seconds to prevent zero/negative or overflow ticks.
        /// </summary>
        public static int ComputeMaxLifeTicks(int durationSec)
        {
            if (durationSec <= 1)
                return 60;
            if (durationSec >= MaxSafeDurationSec)
                return MaxSafeDurationSec * 60;
            return durationSec * 60;
        }

        /// <summary>
        /// Produces a lowercase, filesystem-safe ASCII slug for forecast export filenames
        /// (e.g. "Za'ha'Don't" -> "za-ha-don-t", "Vera (Kega II)" -> "vera-kega-ii").
        /// </summary>
        public static string SanitizeForecastFileSlug(string planetName)
        {
            if (string.IsNullOrWhiteSpace(planetName))
                return "planet";

            var sb = new StringBuilder(Math.Min(planetName.Length, 48));
            bool lastWasDash = true;
            for (int i = 0; i < planetName.Length && sb.Length < 48; i++)
            {
                char c = planetName[i];
                if (c >= 'A' && c <= 'Z')
                {
                    sb.Append((char)(c + ('a' - 'A')));
                    lastWasDash = false;
                }
                else if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                {
                    sb.Append(c);
                    lastWasDash = false;
                }
                else if (!lastWasDash)
                {
                    sb.Append('-');
                    lastWasDash = true;
                }
            }

            while (sb.Length > 0 && sb[sb.Length - 1] == '-')
                sb.Length--;

            return sb.Length > 0 ? sb.ToString() : "planet";
        }

        /// <summary>
        /// Computes baseline planet cloud coverage matching CloudField.cs:186
        /// (Clamp(0.40 + min(cloudLayerCount, 4) * 0.02, 0.32, 0.48)).
        /// </summary>
        public static float ComputeBaseCloudCoverage(int cloudLayerCount)
        {
            int clampedLayers = cloudLayerCount < 0 ? 0 : (cloudLayerCount > 4 ? 4 : cloudLayerCount);
            float cov = 0.40f + clampedLayers * 0.02f;
            if (cov < 0.32f) return 0.32f;
            return cov > 0.48f ? 0.48f : cov;
        }

        /// <summary>
        /// Resolves a clean human-readable planet name: prefers entity Name when set, else
        /// strips Space Engineers' auto-generated "-&lt;seed&gt;d&lt;diameter&gt;" StorageName suffix,
        /// else falls back to GeneratorSubtype.
        /// </summary>
        public static string CleanPlanetDisplayName(string entityName, string storageName, string generatorSubtype)
        {
            if (!string.IsNullOrWhiteSpace(entityName))
                return entityName.Trim();

            if (!string.IsNullOrWhiteSpace(storageName))
            {
                string trimmed = storageName.Trim();
                int dashIdx = trimmed.LastIndexOf('-');
                if (dashIdx > 0 && dashIdx + 2 < trimmed.Length && IsSeStorageSuffix(trimmed, dashIdx + 1))
                    return trimmed.Substring(0, dashIdx).Trim();
                return trimmed;
            }

            if (!string.IsNullOrWhiteSpace(generatorSubtype))
                return generatorSubtype.Trim();

            return "Planet";
        }

        static bool IsSeStorageSuffix(string s, int startIdx)
        {
            int len = s.Length - startIdx;
            if (len < 3)
                return false;

            int dCount = 0;
            int digitsBeforeD = 0;
            int digitsAfterD = 0;
            for (int i = startIdx; i < s.Length; i++)
            {
                char c = s[i];
                if (c >= '0' && c <= '9')
                {
                    if (dCount == 0)
                        digitsBeforeD++;
                    else
                        digitsAfterD++;
                }
                else if ((c == 'd' || c == 'D') && dCount == 0)
                {
                    dCount = 1;
                }
                else
                {
                    return false;
                }
            }

            // Standard SE format: -<seed>d<diameter> (e.g. -1234567d120000) or long >=6-digit numeric seed
            if (dCount == 1)
                return digitsBeforeD >= 1 && digitsAfterD >= 1;
            return digitsBeforeD >= 6;
        }

#if !WEATHER_NO_GAME
        static readonly UTF8Encoding Utf8NoBom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
        static FieldInfo _weatherDirtyField;
        static bool _weatherDirtyFieldSearched;

        readonly WeatherConfig _config;
        readonly string _storageRoot;
        readonly string _schedulePath;
        readonly string _forecastsDir;
        readonly Action<string> _log;

        readonly ForecastScheduleStore _scheduleStore = new ForecastScheduleStore();
        readonly AeroWindBridge _aeroBridge = new AeroWindBridge();
        readonly Dictionary<long, double> _lastNaturalSpawnSimSec = new Dictionary<long, double>();

        double _evalAccumSec;
        double _sessionAgeSec;
        bool _sessionLoaded;
        bool _aeroLateRetryDone;
        bool _isSynopticRunning;
        bool _disposed;

        public SynopticWeatherScheduler(WeatherConfig config, string storageRoot, Action<string> log = null)
        {
            _config = config ?? WeatherConfig.CreateDefault();
            _storageRoot = storageRoot ?? string.Empty;
            _schedulePath = !string.IsNullOrEmpty(_storageRoot)
                ? Path.Combine(_storageRoot, "ForecastSchedule.xml")
                : string.Empty;
            _forecastsDir = !string.IsNullOrEmpty(_storageRoot)
                ? Path.Combine(_storageRoot, "Forecasts")
                : string.Empty;
            _log = log;

            EnsureWeatherDirtyField();
            ReloadSchedule();
        }

        public WeatherConfig Config { get { return _config; } }
        public string StorageRoot { get { return _storageRoot; } }
        public string SchedulePath { get { return _schedulePath; } }
        public bool IsSynopticRunning { get { return _isSynopticRunning; } }
        public bool IsAeroBridgeActive { get { return _aeroBridge.IsActive; } }
        public bool IsSeDragDetected { get { return _aeroBridge.IsSeDragDetected; } }
        public int ScheduledCount { get { return _scheduleStore.GetSnapshot().Count; } }

        public void OnSessionLoaded()
        {
            if (_disposed)
                return;

            _lastNaturalSpawnSimSec.Clear();
            _evalAccumSec = EvaluationIntervalSec - 2.0;
            _sessionAgeSec = 0.0;
            _aeroLateRetryDone = false;
            _sessionLoaded = true;

            double simSec = ResolveCurrentSimSec();
            string worldId = ResolveCurrentWorldId();
            int prunedOnLoad;
            _scheduleStore.Load(_schedulePath, DateTime.UtcNow, simSec, _log, out prunedOnLoad, worldId);
            int prunedAfter = _scheduleStore.PruneExpired(DateTime.UtcNow, simSec, worldId);
            if ((prunedOnLoad + prunedAfter) > 0 && !string.IsNullOrEmpty(_schedulePath))
                _scheduleStore.Save(_schedulePath, _log);

            // On MP clients without a RevWeather server companion, do NOT override 571920453 Aerodynamic Physics
            // wind so client and server do not diverge/rubber-band.
            if (CanInstallAeroWindBridge())
                _aeroBridge.InstallForCurrentSession(_config, _log);
        }

        public Func<bool> IsServerConfirmed { get; set; }

        bool CanInstallAeroWindBridge()
        {
#if !WEATHER_NO_GAME
            try
            {
                if (Sync.IsServer)
                    return true;
                var check = IsServerConfirmed;
                return check != null && check();
            }
            catch { return true; }
#else
            return true;
#endif
        }

        static string ResolveCurrentWorldId()
        {
#if !WEATHER_NO_GAME
            try
            {
                MySession s = MySession.Static;
                if (s == null) return string.Empty;
                string key = !string.IsNullOrEmpty(s.CurrentPath) ? s.CurrentPath : (s.Name ?? string.Empty);
                if (string.IsNullOrEmpty(key)) return string.Empty;
                uint h = 2166136261u;
                string norm = key.Trim().ToLowerInvariant();
                for (int i = 0; i < norm.Length; i++)
                {
                    h ^= norm[i];
                    h *= 16777619u;
                }
                return h.ToString("x8", CultureInfo.InvariantCulture);
            }
            catch { return string.Empty; }
#else
            return string.Empty;
#endif
        }

        public void OnSessionUnloading()
        {
            _sessionLoaded = false;
            _isSynopticRunning = false;
            _evalAccumSec = 0.0;
            _sessionAgeSec = 0.0;
            _aeroLateRetryDone = false;
            _lastNaturalSpawnSimSec.Clear();

            VanillaWeatherSuppression.SuppressRandomWeather = false;
            _aeroBridge.Uninstall();
        }

        public void ReloadSchedule()
        {
            double simSec = ResolveCurrentSimSec();
            int unused;
            _scheduleStore.Load(_schedulePath, DateTime.UtcNow, simSec, _log, out unused, ResolveCurrentWorldId());
        }

        /// <summary>
        /// Immediately synchronizes runtime suppression &amp; AeroWindBridge flags with the current
        /// <see cref="WeatherConfig"/> (call right after /rw toggle or !rw toggle).
        /// </summary>
        public void SyncConfigFlags(bool isServer)
        {
            if (_disposed)
                return;
            VanillaWeatherSuppression.SuppressRandomWeather = _config.EnableSynopticScheduler && isServer;
            _aeroBridge.SetEnabled(_config.EnableAeroWindBridge);
            _isSynopticRunning = isServer && _config.EnableSynopticScheduler;
        }

        public void Tick(double dt, bool isServer, bool isDedicated)
        {
            if (_disposed)
                return;

            double safeDt = (double.IsNaN(dt) || double.IsInfinity(dt) || dt < 0.0)
                ? 0.0
                : Math.Min(dt, 10.0);

            SyncConfigFlags(isServer);

            if (_sessionLoaded)
            {
                _sessionAgeSec += safeDt;
                if (!_aeroBridge.IsSeDragDetected && !_aeroLateRetryDone && _sessionAgeSec >= 2.0 && CanInstallAeroWindBridge())
                {
                    _aeroLateRetryDone = true;
                    _aeroBridge.InstallForCurrentSession(_config, _log);
                }
            }

            if (!_isSynopticRunning)
                return;

            MySession session = MySession.Static;
            if (session == null || session.Settings == null || !session.Settings.WeatherSystem)
                return;

            _evalAccumSec += safeDt;
            if (_evalAccumSec < EvaluationIntervalSec)
                return;

            _evalAccumSec = 0.0;
            EvaluateLivePlanets(session, isDedicated);
        }

        void EvaluateLivePlanets(MySession session, bool isDedicated)
        {
            MySectorWeatherComponent comp = session.GetComponent<MySectorWeatherComponent>();
            if (comp == null)
                return;

            double syncedSimSec = WeatherDriver.ResolveSyncedSimSeconds(session.GameplayFrameCounter, 0.0);
            DateTime utcNow = DateTime.UtcNow;

            string worldId = ResolveCurrentWorldId();
            int pruned = _scheduleStore.PruneExpired(utcNow, syncedSimSec, worldId);
            if (pruned > 0 && !string.IsNullOrEmpty(_schedulePath))
                _scheduleStore.Save(_schedulePath, _log);

            List<ScheduledWeatherEvent> scheduled = _scheduleStore.GetSnapshotForWorld(worldId);
            List<SynopticPlanetDescriptor> planets = CapturePlanetDescriptors(session, comp, includePlayerMaterials: true, extraCallerPos: null);
            if (planets.Count == 0)
                return;

            var ci = CultureInfo.InvariantCulture;
            for (int i = 0; i < planets.Count; i++)
            {
                SynopticPlanetDescriptor planet = planets[i];
                if (!planet.HasAtmosphere || !string.IsNullOrEmpty(planet.PersistentWeather))
                    continue;

                bool hasPlayers = planet.PlayerSurfacePositions != null && planet.PlayerSurfacePositions.Count > 0;
                bool hasPendingScheduled = HasPendingScheduledEventForPlanet(planet, scheduled);
                if (!hasPlayers && !hasPendingScheduled)
                    continue;

                double lastNatural;
                if (!_lastNaturalSpawnSimSec.TryGetValue(planet.PlanetId, out lastNatural))
                    lastNatural = double.NegativeInfinity;

                SynopticSpawnDecision decision = SynopticWeatherPlanner.EvaluatePlanet(
                    planet,
                    utcNow,
                    syncedSimSec,
                    lastNatural,
                    scheduled);

                if (!decision.ShouldSpawn)
                    continue;

                if (!ExecuteSpawnDecision(comp, decision, isDedicated))
                    continue;

                if (decision.IsScheduled)
                {
                    _scheduleStore.MarkDispatched(decision.ScheduledEventId);
                    if (!string.IsNullOrEmpty(_schedulePath))
                        _scheduleStore.Save(_schedulePath, _log);

                    Log(string.Format(ci,
                        "[Synoptic] Dispatched [SCHEDULED #{0}] {1} on {2} (dur={3}s, lead={4}s, track={5} {6:0.0} m/s, radius={7:0}m).",
                        decision.ScheduledEventId,
                        decision.WeatherName,
                        decision.PlanetName,
                        decision.OnTargetDurationSec,
                        (int)Math.Round(decision.LeadTimeSec),
                        decision.CompassBearing,
                        decision.SpeedMps,
                        decision.RadiusMeters));
                }
                else
                {
                    _lastNaturalSpawnSimSec[decision.PlanetId] = syncedSimSec;
                    Log(string.Format(ci,
                        "[Synoptic] Nucleated [SYNOPTIC] {0} on {1} (dur={2}s, lead={3}s, track={4} {5:0.0} m/s, radius={6:0}m).",
                        decision.WeatherName,
                        decision.PlanetName,
                        decision.OnTargetDurationSec,
                        (int)Math.Round(decision.LeadTimeSec),
                        decision.CompassBearing,
                        decision.SpeedMps,
                        decision.RadiusMeters));
                }
            }
        }

        static bool HasPendingScheduledEventForPlanet(SynopticPlanetDescriptor planet, List<ScheduledWeatherEvent> scheduled)
        {
            if (scheduled == null || scheduled.Count == 0)
                return false;

            for (int i = 0; i < scheduled.Count; i++)
            {
                ScheduledWeatherEvent ev = scheduled[i];
                if (ev != null && !ev.Dispatched && !ev.Completed && SynopticWeatherPlanner.MatchesPlanetName(planet, ev.PlanetName))
                    return true;
            }
            return false;
        }

        /// <summary>
        /// Spawns a planned weather sphere into SE's native MySectorWeatherComponent.
        /// RF-3 headless safety: ensures MyObjectBuilder_WeatherPlanetData exists for PlanetId
        /// and bypasses SetWeather()'s MySector.MainCamera dereference when MainCamera == null,
        /// appending MyObjectBuilder_WeatherEffect directly and flipping m_weatherDirty = true.
        /// </summary>
        bool ExecuteSpawnDecision(MySectorWeatherComponent comp, SynopticSpawnDecision decision, bool isDedicated)
        {
            if (comp == null || string.IsNullOrWhiteSpace(decision.WeatherName))
                return false;

            string canonicalName;
            if (!TryResolveWeatherSubtype(decision.WeatherName, out canonicalName))
            {
                Log("[Synoptic] Weather definition '" + decision.WeatherName + "' not found in MyDefinitionManager; skipping spawn on " + decision.PlanetName + ".");
                return false;
            }

            List<MyObjectBuilder_WeatherPlanetData> planetDataList = comp.GetWeatherPlanetData();
            if (planetDataList == null)
            {
                Log("[Synoptic] MySectorWeatherComponent.GetWeatherPlanetData() returned null; skipping spawn.");
                return false;
            }

            // RF-3: Ensure planet entry exists even when UpdateAfterSimulationDelay returned early on headless DS
            MyObjectBuilder_WeatherPlanetData planetData = EnsurePlanetWeatherEntry(planetDataList, decision.PlanetId);
            if (planetData == null)
                return false;

            bool useHeadlessDirectPath = isDedicated || MySector.MainCamera == null;
            if (!useHeadlessDirectPath)
            {
                try
                {
                    if (comp.SetWeather(
                        canonicalName,
                        decision.RadiusMeters,
                        decision.SpawnCenter,
                        (Action<string>)null,
                        decision.Velocity,
                        decision.DurationSec,
                        decision.InitialIntensity))
                    {
                        return true;
                    }
                    Log("[Synoptic] SetWeather returned false for '" + canonicalName + "' on " + decision.PlanetName + "; falling back to direct WeatherPlanetData append.");
                }
                catch (Exception ex)
                {
                    Log("[Synoptic] SetWeather failed (" + ex.Message + "); falling back to direct WeatherPlanetData append.");
                }
            }

            // Headless Dedicated Server / Torch path (zero MySector.MainCamera access!)
            try
            {
                if (decision.IsScheduled)
                {
                    var newSphere = new BoundingSphereD(decision.SpawnCenter, decision.RadiusMeters);
                    for (int i = planetData.Weathers.Count - 1; i >= 0; i--)
                    {
                        MyObjectBuilder_WeatherEffect existing = planetData.Weathers[i];
                        if (existing == null)
                            continue;
                        var existingSphere = new BoundingSphereD(existing.Position, existing.Radius);
                        if (newSphere.Intersects(existingSphere))
                            planetData.Weathers.RemoveAt(i);
                    }
                }

                var effect = new MyObjectBuilder_WeatherEffect
                {
                    Position = decision.SpawnCenter,
                    StartPoint = decision.SpawnCenter,
                    Velocity = decision.Velocity,
                    Weather = canonicalName,
                    Radius = decision.RadiusMeters,
                    MaxLife = ComputeMaxLifeTicks(decision.DurationSec),
                    Intensity = decision.InitialIntensity,
                };
                planetData.Weathers.Add(effect);

                if (_weatherDirtyField != null)
                {
                    _weatherDirtyField.SetValue(comp, true);
                }
                else
                {
                    Log("[Synoptic] Warning: MySectorWeatherComponent.m_weatherDirty field not cached; client sync may be delayed.");
                }
                return true;
            }
            catch (Exception ex)
            {
                Log("[Synoptic] Headless weather spawn failed on " + decision.PlanetName + ": " + ex.Message);
                return false;
            }
        }

        static MyObjectBuilder_WeatherPlanetData EnsurePlanetWeatherEntry(
            List<MyObjectBuilder_WeatherPlanetData> list,
            long planetId)
        {
            for (int i = 0; i < list.Count; i++)
            {
                MyObjectBuilder_WeatherPlanetData entry = list[i];
                if (entry != null && entry.PlanetId == planetId)
                {
                    if (entry.Weathers == null)
                        entry.Weathers = new List<MyObjectBuilder_WeatherEffect>();
                    return entry;
                }
            }

            var created = new MyObjectBuilder_WeatherPlanetData
            {
                PlanetId = planetId,
                Weathers = new List<MyObjectBuilder_WeatherEffect>(),
            };
            list.Add(created);
            return created;
        }

        public string BuildForecastText(string planetQuery, double hours = 6.0, Vector3D? callerPos = null)
        {
            PlanetForecastReport report;
            string error;
            if (!TryBuildForecastReport(planetQuery, hours, callerPos, out report, out error))
                return "RevaleWeather: " + error;

            return ForecastEngine.FormatChatSummary(report);
        }

        public bool ExportForecast(
            string planetQuery,
            double hours,
            Vector3D? callerPos,
            out string txtPath,
            out string jsonPath,
            out string summaryOrError)
        {
            txtPath = null;
            jsonPath = null;
            summaryOrError = null;

            if (string.IsNullOrEmpty(_forecastsDir))
            {
                summaryOrError = "Forecast export directory is not configured.";
                return false;
            }

            PlanetForecastReport report;
            string error;
            if (!TryBuildForecastReport(planetQuery, hours, callerPos, out report, out error))
            {
                summaryOrError = error;
                return false;
            }

            try
            {
                Directory.CreateDirectory(_forecastsDir);
                string slug = SanitizeForecastFileSlug(report.PlanetName);
                string stamp = report.GeneratedUtc.ToUniversalTime().ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture) + "Z";
                string baseName = "forecast-" + slug + "-" + stamp;

                txtPath = Path.Combine(_forecastsDir, baseName + ".txt");
                jsonPath = Path.Combine(_forecastsDir, baseName + ".json");

                File.WriteAllText(txtPath, ForecastEngine.FormatRpBulletinTxt(report), Utf8NoBom);
                File.WriteAllText(jsonPath, ForecastEngine.FormatBulletinJson(report), Utf8NoBom);

                int count = report.Entries != null ? report.Entries.Count : 0;
                summaryOrError = string.Format(
                    CultureInfo.InvariantCulture,
                    "Exported {0:0.#}h forecast for {1} ({2} events) -> {3}.txt & .json",
                    report.HorizonHours,
                    report.PlanetName,
                    count,
                    baseName);
                Log("[Forecast] " + summaryOrError + " (dir=" + _forecastsDir + ")");
                return true;
            }
            catch (Exception ex)
            {
                txtPath = null;
                jsonPath = null;
                summaryOrError = "Failed exporting forecast files: " + ex.Message;
                return false;
            }
        }

        public bool HandleForecastCommand(string[] args, Vector3D? callerPos, bool allowExport, out string reply)
        {
            bool isExport = false;
            int idx = 0;
            if (args != null && args.Length > 0 && string.Equals(args[0], "export", StringComparison.OrdinalIgnoreCase))
            {
                if (!allowExport)
                {
                    reply = "RevaleWeather: forecast export requires admin/host permissions.";
                    return false;
                }
                isExport = true;
                idx = 1;
            }

            string planetQuery = null;
            double hours = isExport ? 24.0 : 6.0;

            if (args != null && idx < args.Length)
            {
                int rem = args.Length - idx;
                double maybeHours;
                if (rem == 1 && TryParseHoursArg(args[idx], out maybeHours))
                {
                    hours = maybeHours;
                }
                else
                {
                    int endPlanet = args.Length;
                    if (rem >= 2 && TryParseHoursArg(args[args.Length - 1], out maybeHours))
                    {
                        hours = maybeHours;
                        endPlanet = args.Length - 1;
                    }

                    var sbPlanet = new StringBuilder();
                    for (int i = idx; i < endPlanet; i++)
                    {
                        if (i > idx) sbPlanet.Append(' ');
                        sbPlanet.Append(args[i]);
                    }
                    planetQuery = sbPlanet.ToString().Trim();
                }
            }

            if (isExport)
            {
                string txtPath, jsonPath, summaryOrErr;
                bool ok = ExportForecast(planetQuery, hours, callerPos, out txtPath, out jsonPath, out summaryOrErr);
                reply = ok ? ("RevaleWeather: " + summaryOrErr) : ("RevaleWeather: " + summaryOrErr);
                return ok;
            }

            reply = BuildForecastText(planetQuery, hours, callerPos);
            return true;
        }

        static bool TryParseHoursArg(string token, out double hours)
        {
            hours = 0.0;
            if (string.IsNullOrWhiteSpace(token))
                return false;
            string s = token.Trim().ToLowerInvariant();
            if (s.EndsWith("h", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 1);
            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out hours)
                && CloudField.IsFiniteDouble(hours)
                && hours > 0.0;
        }

        public bool HandleScheduleCommand(string[] args, Vector3D? callerPos, out string reply)
        {
            reply = null;
            if (args == null || args.Length == 0)
            {
                reply = ScheduleUsage();
                return false;
            }

            string sub = (args[0] ?? string.Empty).Trim().ToLowerInvariant();
            switch (sub)
            {
                case "add":
                    return HandleScheduleAdd(args, callerPos, out reply);
                case "list":
                    return HandleScheduleList(args, out reply);
                case "remove":
                case "rm":
                case "del":
                case "delete":
                    return HandleScheduleRemove(args, out reply);
                case "clear":
                    return HandleScheduleClear(args, out reply);
                case "reload":
                    ReloadSchedule();
                    reply = "RevaleWeather: reloaded ForecastSchedule.xml (" + ScheduledCount + " queued event(s)).";
                    return true;
                default:
                    reply = ScheduleUsage();
                    return false;
            }
        }

        public string GetStatusSummary()
        {
            MySession session = MySession.Static;
            int totalPlanets = 0;
            int atmoPlanets = 0;
            int activeSpheres = 0;

            if (session != null)
            {
                try
                {
                    foreach (MyVoxelBase voxel in session.VoxelMaps.Instances)
                    {
                        MyPlanet planet = voxel as MyPlanet;
                        if (planet == null || planet.Closed || planet.MarkedForClose)
                            continue;
                        totalPlanets++;
                        if (planet.HasAtmosphere)
                            atmoPlanets++;
                    }
                }
                catch
                {
                }

                try
                {
                    MySectorWeatherComponent comp = session.GetComponent<MySectorWeatherComponent>();
                    List<MyObjectBuilder_WeatherPlanetData> list = comp != null ? comp.GetWeatherPlanetData() : null;
                    if (list != null)
                    {
                        for (int i = 0; i < list.Count; i++)
                        {
                            MyObjectBuilder_WeatherPlanetData pData = list[i];
                            if (pData == null || pData.Weathers == null)
                                continue;
                            for (int w = 0; w < pData.Weathers.Count; w++)
                            {
                                MyObjectBuilder_WeatherEffect ef = pData.Weathers[w];
                                if (ef != null && ef.Radius > 0f && !string.Equals(ef.Weather, "Clear", StringComparison.OrdinalIgnoreCase))
                                    activeSpheres++;
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            string aeroState;
            if (!_config.EnableAeroWindBridge)
                aeroState = "OFF";
            else if (_aeroBridge.IsActive)
                aeroState = "ON (571920453 bridged)";
            else
                aeroState = "standby (571920453 not loaded)";

            string synState = _config.EnableSynopticScheduler
                ? (Sync.IsServer ? "ON" : "ON (client standby)")
                : "OFF";

            return string.Format(
                CultureInfo.InvariantCulture,
                "Synoptic={0} | Planets={1}/{2} atmo | ActiveSpheres={3} | Scheduled={4} | AeroBridge={5}",
                synState,
                atmoPlanets,
                totalPlanets,
                activeSpheres,
                ScheduledCount,
                aeroState);
        }

        bool TryBuildForecastReport(
            string planetQuery,
            double hours,
            Vector3D? callerPos,
            out PlanetForecastReport report,
            out string error)
        {
            report = null;
            error = null;

            MySession session = MySession.Static;
            if (session == null)
            {
                error = "No active world session.";
                return false;
            }

            MySectorWeatherComponent comp = session.GetComponent<MySectorWeatherComponent>();
            List<SynopticPlanetDescriptor> planets = CapturePlanetDescriptors(session, comp, includePlayerMaterials: true, extraCallerPos: callerPos);
            if (planets.Count == 0)
            {
                error = "No planets are loaded in the current session.";
                return false;
            }

            SynopticPlanetDescriptor targetPlanet;
            if (!ResolveTargetPlanet(planets, planetQuery, callerPos, out targetPlanet, out error))
                return false;

            DateTime utcNow = DateTime.UtcNow;
            double simSec = WeatherDriver.ResolveSyncedSimSeconds(session.GameplayFrameCounter, 0.0);
            List<ScheduledWeatherEvent> scheduled = _scheduleStore.GetSnapshot();

            report = ForecastEngine.BuildForecast(
                targetPlanet,
                utcNow,
                simSec,
                hours,
                scheduled,
                targetPlanet.ActiveSpheres);
            return true;
        }

        bool ResolveTargetPlanet(
            List<SynopticPlanetDescriptor> planets,
            string planetQuery,
            Vector3D? callerPos,
            out SynopticPlanetDescriptor match,
            out string error)
        {
            match = null;
            error = null;

            if (!string.IsNullOrWhiteSpace(planetQuery))
                return SynopticWeatherPlanner.ResolvePlanetByName(planets, planetQuery, out match, out error);

            if (callerPos.HasValue && CloudField.IsFiniteVec3D(callerPos.Value))
            {
                try
                {
                    MyPlanet closest = MyGamePruningStructure.GetClosestPlanet(callerPos.Value);
                    if (closest != null)
                    {
                        for (int i = 0; i < planets.Count; i++)
                        {
                            if (planets[i].PlanetId == closest.EntityId)
                            {
                                match = planets[i];
                                return true;
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            if (planets.Count == 1)
            {
                match = planets[0];
                return true;
            }

            var atmoNames = new List<string>(planets.Count);
            for (int i = 0; i < planets.Count; i++)
            {
                if (planets[i].HasAtmosphere && !string.IsNullOrEmpty(planets[i].Name))
                    atmoNames.Add(planets[i].Name);
            }
            if (atmoNames.Count == 1)
            {
                return SynopticWeatherPlanner.ResolvePlanetByName(planets, atmoNames[0], out match, out error);
            }

            int shown = Math.Min(atmoNames.Count, 8);
            var sb = new StringBuilder("Specify a planet name (e.g. forecast Vera 12).");
            if (shown > 0)
            {
                sb.Append(" Atmospheric bodies: ");
                for (int i = 0; i < shown; i++)
                {
                    if (i > 0) sb.Append(", ");
                    sb.Append(atmoNames[i]);
                }
                if (atmoNames.Count > shown)
                    sb.Append(" (+").Append(atmoNames.Count - shown).Append(" more)");
            }
            error = sb.ToString();
            return false;
        }

        bool HandleScheduleAdd(string[] args, Vector3D? callerPos, out string reply)
        {
            reply = null;
            if (args.Length < 4)
            {
                reply = "Usage: schedule add <planet> <weather> <when> [durationMin=25] [heading=auto] [radiusKm=auto] [notes...]";
                return false;
            }

            MySession session = MySession.Static;
            if (session == null)
            {
                reply = "RevaleWeather: no active session.";
                return false;
            }

            MySectorWeatherComponent comp = session.GetComponent<MySectorWeatherComponent>();
            List<SynopticPlanetDescriptor> planets = CapturePlanetDescriptors(session, comp, includePlayerMaterials: false, extraCallerPos: callerPos);

            SynopticPlanetDescriptor planet;
            string planetErr;
            if (!SynopticWeatherPlanner.ResolvePlanetByName(planets, args[1], out planet, out planetErr))
            {
                reply = "RevaleWeather: " + planetErr;
                return false;
            }

            if (!planet.HasAtmosphere)
            {
                reply = "RevaleWeather: '" + planet.Name + "' is airless and cannot host weather.";
                return false;
            }
            if (!string.IsNullOrEmpty(planet.PersistentWeather))
            {
                reply = "RevaleWeather: '" + planet.Name + "' uses PersistentWeather (" + planet.PersistentWeather + ").";
                return false;
            }

            string canonicalWeather;
            if (!TryResolveWeatherSubtype(args[2], out canonicalWeather))
            {
                reply = "RevaleWeather: unknown weather definition '" + args[2] + "'.";
                return false;
            }

            DateTime utcNow = DateTime.UtcNow;
            double simSec = WeatherDriver.ResolveSyncedSimSeconds(session.GameplayFrameCounter, 0.0);

            ForecastClockMode clockMode;
            DateTime startUtc;
            double startSimSec;
            string whenErr;
            if (!ForecastScheduleParser.TryParseWhen(args[3], utcNow, simSec, out clockMode, out startUtc, out startSimSec, out whenErr))
            {
                reply = "RevaleWeather: " + whenErr;
                return false;
            }

            int durationSec = ScheduledWeatherEvent.DefaultDurationSec;
            float headingDeg = float.NaN;
            float radiusMeters = 0f;
            int idx = 4;

            if (idx < args.Length)
            {
                int parsedDur;
                if (TryParseDurationMinutesToken(args[idx], out parsedDur))
                {
                    durationSec = parsedDur;
                    idx++;
                }
            }

            if (idx < args.Length)
            {
                float parsedHeading;
                if (ForecastScheduleParser.TryParseHeadingDeg(args[idx], out parsedHeading))
                {
                    headingDeg = parsedHeading;
                    idx++;
                }
            }

            if (idx < args.Length)
            {
                float parsedRadiusM;
                if (TryParseRadiusKmToken(args[idx], out parsedRadiusM))
                {
                    radiusMeters = parsedRadiusM;
                    idx++;
                }
            }

            string notes = string.Empty;
            if (idx < args.Length)
            {
                var sbNotes = new StringBuilder();
                for (int i = idx; i < args.Length; i++)
                {
                    if (i > idx) sbNotes.Append(' ');
                    sbNotes.Append(args[i]);
                }
                notes = sbNotes.ToString().Trim();
            }

            ScheduledWeatherEvent added = _scheduleStore.Add(
                planet.Name,
                canonicalWeather,
                clockMode,
                startUtc,
                startSimSec,
                durationSec,
                headingDeg,
                radiusMeters,
                hasTargetPosition: false,
                targetPosition: Vector3D.Zero,
                notes: notes,
                worldId: ResolveCurrentWorldId());

            if (!string.IsNullOrEmpty(_schedulePath))
                _scheduleStore.Save(_schedulePath, _log);

            var ci = CultureInfo.InvariantCulture;
            DateTime arrUtc = added.ResolveArrivalUtc(utcNow, simSec);
            int durMin = Math.Max(1, (int)Math.Round(added.DurationSec / 60.0));
            string hdgText = CloudField.IsFiniteFloat(added.HeadingDeg)
                ? (added.HeadingDeg.ToString("0.#", ci) + "deg")
                : "auto";
            string radText = added.RadiusMeters > 0f
                ? ((added.RadiusMeters / 1000.0f).ToString("0.#", ci) + "km")
                : "auto";

            reply = string.Format(
                ci,
                "Scheduled #{0} [{1}] {2} on {3} at {4:yyyy-MM-dd HH:mm}Z ({5}m, heading={6}, radius={7}){8}",
                added.Id,
                added.ClockMode,
                added.WeatherSubtype,
                added.PlanetName,
                arrUtc,
                durMin,
                hdgText,
                radText,
                string.IsNullOrEmpty(added.Notes) ? string.Empty : (" — " + added.Notes));
            return true;
        }

        bool HandleScheduleList(string[] args, out string reply)
        {
            string filter = args.Length >= 2 ? args[1] : null;
            List<ScheduledWeatherEvent> events = _scheduleStore.GetSnapshotForWorld(ResolveCurrentWorldId());
            DateTime utcNow = DateTime.UtcNow;
            double simSec = ResolveCurrentSimSec();

            var filtered = new List<ScheduledWeatherEvent>(events.Count);
            for (int i = 0; i < events.Count; i++)
            {
                ScheduledWeatherEvent ev = events[i];
                if (ev == null || ev.Completed)
                    continue;
                if (!string.IsNullOrWhiteSpace(filter) && !SynopticWeatherPlanner.MatchesPlanetIdentifierSymmetric(ev.PlanetName, filter))
                    continue;
                filtered.Add(ev);
            }

            if (filtered.Count == 0)
            {
                reply = string.IsNullOrWhiteSpace(filter)
                    ? "RevaleWeather: no scheduled weather events queued."
                    : ("RevaleWeather: no scheduled weather events matching '" + filter + "'.");
                return true;
            }

            filtered.Sort((a, b) => a.GetSecondsUntilStart(utcNow, simSec).CompareTo(b.GetSecondsUntilStart(utcNow, simSec)));

            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(256);
            sb.AppendFormat(ci, "Scheduled weather ({0}):", filtered.Count);
            for (int i = 0; i < filtered.Count; i++)
            {
                ScheduledWeatherEvent ev = filtered[i];
                double etaMin = ev.GetSecondsUntilStart(utcNow, simSec) / 60.0;
                DateTime arrUtc = ev.ResolveArrivalUtc(utcNow, simSec);
                int durMin = Math.Max(1, (int)Math.Round(ev.DurationSec / 60.0));
                sb.AppendFormat(
                    ci,
                    "\n  #{0} [{1}{2}] {3} -> {4} at {5:MM-dd HH:mm}Z (T{6:+0;-0;+0}m, {7}m)",
                    ev.Id,
                    ev.ClockMode,
                    ev.Dispatched ? "/ACTIVE" : string.Empty,
                    ev.PlanetName,
                    ev.WeatherSubtype,
                    arrUtc,
                    (int)Math.Round(etaMin),
                    durMin);
                if (!string.IsNullOrEmpty(ev.Notes))
                    sb.Append(" — ").Append(ev.Notes);
            }

            reply = sb.ToString();
            return true;
        }

        bool HandleScheduleRemove(string[] args, out string reply)
        {
            int id;
            if (args.Length < 2 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out id))
            {
                reply = "Usage: schedule remove <id>";
                return false;
            }

            if (!_scheduleStore.Remove(id))
            {
                reply = "RevaleWeather: scheduled event #" + id + " not found.";
                return false;
            }

            if (!string.IsNullOrEmpty(_schedulePath))
                _scheduleStore.Save(_schedulePath, _log);
            reply = "RevaleWeather: removed scheduled event #" + id + ".";
            return true;
        }

        bool HandleScheduleClear(string[] args, out string reply)
        {
            string filter = args.Length >= 2 ? args[1] : null;
            int removed = _scheduleStore.Clear(filter, ResolveCurrentWorldId());
            if (removed > 0 && !string.IsNullOrEmpty(_schedulePath))
                _scheduleStore.Save(_schedulePath, _log);

            reply = string.IsNullOrWhiteSpace(filter)
                ? ("RevaleWeather: cleared " + removed + " scheduled event(s).")
                : ("RevaleWeather: cleared " + removed + " scheduled event(s) for '" + filter + "'.");
            return true;
        }

        static bool TryParseDurationMinutesToken(string token, out int durationSec)
        {
            durationSec = ScheduledWeatherEvent.DefaultDurationSec;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            string s = token.Trim().ToLowerInvariant();
            if (s == "auto")
                return true;

            double mult = 60.0;
            if (s.EndsWith("min", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 3);
            else if (s.EndsWith("m", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 1);
            else if (s.EndsWith("h", StringComparison.Ordinal))
            {
                mult = 3600.0;
                s = s.Substring(0, s.Length - 1);
            }

            double val;
            if (!double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val)
                || !CloudField.IsFiniteDouble(val)
                || val <= 0.0)
            {
                return false;
            }

            durationSec = ForecastScheduleParser.ClampDurationSec((int)Math.Round(val * mult));
            return true;
        }

        static bool TryParseRadiusKmToken(string token, out float radiusMeters)
        {
            radiusMeters = 0f;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            string s = token.Trim().ToLowerInvariant();
            if (s == "auto")
                return true;

            float mult = 1000f;
            if (s.EndsWith("km", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 2);
            else if (s.EndsWith("m", StringComparison.Ordinal))
            {
                mult = 1f;
                s = s.Substring(0, s.Length - 1);
            }

            float val;
            if (!float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val)
                || !CloudField.IsFiniteFloat(val)
                || val <= 0f)
            {
                return false;
            }

            radiusMeters = val * mult;
            return true;
        }

        static string ScheduleUsage()
        {
            return "Usage: schedule <add <planet> <weather> <when> [durMin=25] [heading=auto] [radiusKm=auto] [notes...] | list [planet] | remove <id> | clear [planet] | reload>";
        }

        static bool TryResolveWeatherSubtype(string rawName, out string canonicalName)
        {
            canonicalName = null;
            if (string.IsNullOrWhiteSpace(rawName) || MyDefinitionManager.Static == null)
                return false;

            string needle = rawName.Trim();
            string nonPublicFallback = null;
            try
            {
                foreach (MyWeatherEffectDefinition def in MyDefinitionManager.Static.GetWeatherDefinitions())
                {
                    if (def == null)
                        continue;
                    string sub = def.Id.SubtypeName;
                    if (!string.Equals(sub, needle, StringComparison.OrdinalIgnoreCase))
                        continue;

                    if (def.Public)
                    {
                        canonicalName = sub;
                        return true;
                    }
                    if (nonPublicFallback == null)
                        nonPublicFallback = sub;
                }
            }
            catch
            {
            }

            if (nonPublicFallback != null)
            {
                canonicalName = nonPublicFallback;
                return true;
            }

            try
            {
                MyWeatherEffectDefinition direct = MyDefinitionManager.Static.GetWeatherEffect(needle);
                if (direct != null)
                {
                    canonicalName = direct.Id.SubtypeName;
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        List<SynopticPlanetDescriptor> CapturePlanetDescriptors(
            MySession session,
            MySectorWeatherComponent comp,
            bool includePlayerMaterials,
            Vector3D? extraCallerPos)
        {
            var result = new List<SynopticPlanetDescriptor>(16);
            var byId = new Dictionary<long, SynopticPlanetDescriptor>(16);

            try
            {
                foreach (MyVoxelBase voxel in session.VoxelMaps.Instances)
                {
                    MyPlanet planet = voxel as MyPlanet;
                    if (planet == null || planet.Closed || planet.MarkedForClose || planet.PositionComp == null)
                        continue;

                    MyPlanetGeneratorDefinition gen = planet.Generator;
                    string genSub = gen != null ? (gen.Id.SubtypeName ?? string.Empty) : string.Empty;
                    double avgR = planet.AverageRadius;
                    double atmoAlt = planet.AtmosphereAltitude;
                    double atmoR = planet.HasAtmosphere
                        ? Math.Max(planet.AtmosphereRadius, avgR + atmoAlt)
                        : avgR;

                    int cloudLayerCount = (gen != null && gen.CloudLayers != null) ? gen.CloudLayers.Count : 0;

                    var desc = new SynopticPlanetDescriptor
                    {
                        PlanetId = planet.EntityId,
                        Name = CleanPlanetDisplayName(planet.Name, planet.StorageName, genSub),
                        GeneratorSubtype = genSub,
                        Center = planet.PositionComp.GetPosition(),
                        AverageRadius = avgR,
                        AtmosphereRadius = atmoR,
                        AtmosphereAltitude = atmoAlt,
                        HasAtmosphere = planet.HasAtmosphere,
                        GlobalWeather = gen != null && gen.GlobalWeather,
                        PersistentWeather = gen != null ? gen.PersistentWeather : null,
                        WeatherFrequencyMinSec = gen != null ? gen.WeatherFrequencyMin : 0f,
                        WeatherFrequencyMaxSec = gen != null ? gen.WeatherFrequencyMax : 0f,
                        BaseCloudCoverage = ComputeBaseCloudCoverage(cloudLayerCount),
                    };

                    if (gen != null && gen.WeatherGenerators != null)
                    {
                        for (int g = 0; g < gen.WeatherGenerators.Count; g++)
                        {
                            MyWeatherGeneratorSettings wg = gen.WeatherGenerators[g];
                            if (wg == null || wg.Weathers == null || wg.Weathers.Count == 0)
                                continue;

                            var pool = new SynopticBiomePool
                            {
                                VoxelMaterial = wg.Voxel ?? string.Empty,
                            };
                            for (int w = 0; w < wg.Weathers.Count; w++)
                            {
                                MyWeatherGeneratorVoxelSettings opt = wg.Weathers[w];
                                if (opt == null || string.IsNullOrWhiteSpace(opt.Name))
                                    continue;
                                pool.Options.Add(new SynopticWeatherOption
                                {
                                    Name = opt.Name,
                                    Weight = opt.Weight,
                                    MinLengthSec = opt.MinLength,
                                    MaxLengthSec = opt.MaxLength,
                                    SpawnOffsetMeters = opt.SpawnOffset,
                                });
                            }
                            if (pool.Options.Count > 0)
                                desc.BiomePools.Add(pool);
                        }
                    }

                    result.Add(desc);
                    byId[desc.PlanetId] = desc;
                }
            }
            catch (Exception ex)
            {
                Log("[Synoptic] Error scanning planets: " + ex.Message);
            }

            if (result.Count == 0)
                return result;

            // Populate caller surface sample first (when provided for forecast/schedule query)
            if (extraCallerPos.HasValue && CloudField.IsFiniteVec3D(extraCallerPos.Value))
            {
                try
                {
                    MyPlanet closest = MyGamePruningStructure.GetClosestPlanet(extraCallerPos.Value);
                    SynopticPlanetDescriptor desc;
                    if (closest != null && byId.TryGetValue(closest.EntityId, out desc))
                    {
                        double dist = Vector3D.Distance(extraCallerPos.Value, desc.Center);
                        if (dist <= Math.Max(desc.AtmosphereRadius, desc.AverageRadius) * 1.5)
                            AddSurfaceSample(closest, desc, extraCallerPos.Value, includePlayerMaterials);
                    }
                }
                catch
                {
                }
            }

            // Populate online player surface positions & biome voxel materials
            try
            {
                if (Sync.Players != null)
                {
                    ICollection<MyPlayer> players = Sync.Players.GetOnlinePlayers();
                    if (players != null)
                    {
                        foreach (MyPlayer player in players)
                        {
                            if (player == null)
                                continue;
                            Vector3D pos = player.GetPosition();
                            if (!CloudField.IsFiniteVec3D(pos) || pos == Vector3D.Zero)
                                continue;

                            MyPlanet closest = MyGamePruningStructure.GetClosestPlanet(pos);
                            SynopticPlanetDescriptor desc;
                            if (closest == null || !byId.TryGetValue(closest.EntityId, out desc))
                                continue;

                            double dist = Vector3D.Distance(pos, desc.Center);
                            if (dist > Math.Max(desc.AtmosphereRadius, desc.AverageRadius) * 1.5)
                                continue;

                            AddSurfaceSample(closest, desc, pos, includePlayerMaterials);
                        }
                    }
                }
            }
            catch
            {
            }

            // Populate active weather spheres per planet
            if (comp != null)
            {
                try
                {
                    List<MyObjectBuilder_WeatherPlanetData> planetDataList = comp.GetWeatherPlanetData();
                    if (planetDataList != null)
                    {
                        for (int p = 0; p < planetDataList.Count; p++)
                        {
                            MyObjectBuilder_WeatherPlanetData pData = planetDataList[p];
                            SynopticPlanetDescriptor desc;
                            if (pData == null || pData.Weathers == null || !byId.TryGetValue(pData.PlanetId, out desc))
                                continue;

                            for (int w = 0; w < pData.Weathers.Count; w++)
                            {
                                MyObjectBuilder_WeatherEffect ef = pData.Weathers[w];
                                if (ef == null || ef.Radius <= 0f || string.Equals(ef.Weather, "Clear", StringComparison.OrdinalIgnoreCase))
                                    continue;

                                MyWeatherEffectDefinition def = MyDefinitionManager.Static != null && !string.IsNullOrEmpty(ef.Weather)
                                    ? MyDefinitionManager.Static.GetWeatherEffect(ef.Weather)
                                    : null;
                                WeatherDefHints hints = def == null ? default(WeatherDefHints) : new WeatherDefHints
                                {
                                    FogColor = def.FogProperties.FogColor,
                                    FogDensity = def.FogProperties.FogDensity,
                                    FogMultiplier = def.FogProperties.FogMultiplier,
                                    EffectName = def.EffectName ?? string.Empty,
                                    HasLightning = def.Lightning != null,
                                };

                                desc.ActiveSpheres.Add(new StormSphereData
                                {
                                    Center = ef.Position,
                                    Radius = ef.Radius,
                                    Intensity = ef.Intensity > 0f ? ef.Intensity : 0.5f,
                                    Archetype = WeatherArchetypes.Classify(ef.Weather, hints),
                                    FogColor = hints.FogColor,
                                    FogDensity = hints.FogDensity,
                                });
                            }
                        }
                    }
                }
                catch
                {
                }
            }

            return result;
        }

        static void AddSurfaceSample(
            MyPlanet planet,
            SynopticPlanetDescriptor desc,
            Vector3D worldPos,
            bool readMaterial)
        {
            Vector3D surfPos = planet.GetClosestSurfacePointGlobal(worldPos);
            string matName = string.Empty;
            if (readMaterial)
            {
                try
                {
                    MyVoxelMaterialDefinition mat = planet.GetMaterialAt(ref surfPos);
                    if (mat != null && !string.IsNullOrEmpty(mat.MaterialTypeName))
                        matName = mat.MaterialTypeName;
                }
                catch
                {
                }
            }

            desc.PlayerSurfacePositions.Add(surfPos);
            desc.PlayerSurfaceMaterials.Add(matName);
        }

        static double ResolveCurrentSimSec()
        {
            MySession session = MySession.Static;
            return WeatherDriver.ResolveSyncedSimSeconds(session != null ? session.GameplayFrameCounter : 0, 0.0);
        }

        static void EnsureWeatherDirtyField()
        {
            if (_weatherDirtyFieldSearched)
                return;
            _weatherDirtyFieldSearched = true;
            try
            {
                _weatherDirtyField = typeof(MySectorWeatherComponent).GetField(
                    "m_weatherDirty",
                    BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
            }
            catch
            {
                _weatherDirtyField = null;
            }
        }

        void Log(string msg)
        {
            if (_log != null)
            {
                try { _log(msg); }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            OnSessionUnloading();
            _aeroBridge.Dispose();
        }
#else
        public void Dispose()
        {
        }
#endif
    }
}
