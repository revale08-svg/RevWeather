using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Single chronological weather forecast item produced by <see cref="ForecastEngine.BuildForecast"/>.
    /// </summary>
    public struct ForecastEntry
    {
        public bool IsScheduled;
        public int ScheduledId;
        public DateTime ArrivalUtc;
        public double EtaSeconds;
        public string WeatherName;
        public int DurationSec;
        public string CompassBearing;
        public float WindSpeedMps;
        public string RegimeSummary;
        public string Notes;
    }

    /// <summary>
    /// Complete multi-hour planetary meteorological report combining deterministic [SYNOPTIC]
    /// fronts and Admin-authored [SCHEDULED] events. Pure C# + VRageMath (WEATHER_NO_GAME).
    /// </summary>
    public sealed class PlanetForecastReport
    {
        public string PlanetName = string.Empty;
        public string GeneratorSubtype = string.Empty;
        public DateTime GeneratedUtc;
        public double GeneratedSimSec;
        public double HorizonHours;
        public bool HasWeatherSupport;
        public string StatusNote = string.Empty;
        public string CurrentRegime = string.Empty;
        public string CurrentWindCompass = "E";
        public float CurrentWindMps;
        public List<ForecastEntry> Entries = new List<ForecastEntry>();
    }

    /// <summary>
    /// Fast deterministic lookahead engine (&lt; 1 ms for 24 h) and Discoverse News Network (DNN)
    /// chat / RP TXT / RFC-8259 JSON bulletin formatter.
    /// </summary>
    public static class ForecastEngine
    {
        const double MinHorizonHours = 0.25;
        const double MaxHorizonHours = 168.0;

        public static PlanetForecastReport BuildForecast(
            SynopticPlanetDescriptor planet,
            DateTime utcNow,
            double simSec,
            double horizonHours,
            IReadOnlyList<ScheduledWeatherEvent> scheduled = null,
            IReadOnlyList<StormSphereData> activeSpheres = null)
        {
            DateTime nowU = ScheduledWeatherEvent.EnsureUtc(utcNow);
            double safeSim = CloudField.IsFiniteDouble(simSec) ? simSec : 0.0;
            double safeHours = ClampDouble(CloudField.IsFiniteDouble(horizonHours) ? horizonHours : 6.0, MinHorizonHours, MaxHorizonHours);
            double horizonSec = safeHours * 3600.0;

            var report = new PlanetForecastReport
            {
                PlanetName = planet != null ? (planet.Name ?? string.Empty) : "Unknown",
                GeneratorSubtype = planet != null ? (planet.GeneratorSubtype ?? string.Empty) : string.Empty,
                GeneratedUtc = nowU,
                GeneratedSimSec = safeSim,
                HorizonHours = safeHours,
                HasWeatherSupport = false,
                StatusNote = string.Empty,
                CurrentRegime = "N/A",
                CurrentWindCompass = "CALM",
                CurrentWindMps = 0f,
                Entries = new List<ForecastEntry>(),
            };

            if (planet == null)
            {
                report.StatusNote = "Planet descriptor unavailable.";
                return report;
            }
            if (!planet.HasAtmosphere)
            {
                report.StatusNote = "Airless body — no atmospheric weather.";
                return report;
            }
            if (!string.IsNullOrEmpty(planet.PersistentWeather))
            {
                report.StatusNote = "Persistent weather (" + planet.PersistentWeather + ") — synoptic scheduler inactive.";
                return report;
            }
            bool hasBiomePools = planet.BiomePools != null && planet.BiomePools.Count > 0;
            bool hasScheduledForPlanet = false;
            if (!hasBiomePools && scheduled != null && scheduled.Count > 0)
            {
                for (int i = 0; i < scheduled.Count; i++)
                {
                    ScheduledWeatherEvent ev = scheduled[i];
                    if (ev == null || ev.Completed)
                        continue;
                    if (!SynopticWeatherPlanner.MatchesPlanetName(planet, ev.PlanetName))
                        continue;
                    int dur = ForecastScheduleParser.ClampDurationSec(ev.DurationSec);
                    double etaSec = ev.GetSecondsUntilStart(nowU, safeSim);
                    if (etaSec + dur > 0.0 && etaSec <= horizonSec)
                    {
                        hasScheduledForPlanet = true;
                        break;
                    }
                }
            }

            if (!hasBiomePools && !hasScheduledForPlanet)
            {
                report.StatusNote = "No weather generators configured for this planet.";
                return report;
            }

            report.HasWeatherSupport = true;
            if (!hasBiomePools)
                report.StatusNote = "No natural biome weather; scheduled events only";
            double surfaceR = SynopticWeatherPlanner.ResolveSurfaceRadius(planet);
            Vector3D targetPos;
            string targetMat;
            SynopticWeatherPlanner.ResolveReferenceTarget(planet, surfaceR, out targetPos, out targetMat);

            IReadOnlyList<StormSphereData> effectiveSpheres = activeSpheres ?? planet.ActiveSpheres;

            // Current surface atmospheric regime & wind conditions
            float baseCov = (CloudField.IsFiniteFloat(planet.BaseCloudCoverage) && planet.BaseCloudCoverage > 0f)
                ? planet.BaseCloudCoverage
                : 0.42f;
            float curCov = CloudField.SampleWeatherCoverage(targetPos, planet.Center, safeSim, baseCov, 0f, effectiveSpheres);
            report.CurrentRegime = DescribeRegime(targetPos, planet.Center, curCov, planet.GlobalWeather);

            Vector3D curWind = SynopticWindField.EvaluateWind(new SynopticWindQuery
            {
                PlanetCenter = planet.Center,
                WorldPos = targetPos,
                PlanetAvgRadius = surfaceR,
                SyncedSimSec = safeSim,
                SimulateWindEnabled = true,
                GlobalWindSpeedMultiplier = 1.0f,
                BasePlanetWindSpeed = SynopticWindField.DefaultBasePlanetWindSpeed,
                HasActiveWeather = false,
                HeadingOverrideDeg = float.NaN,
            });
            report.CurrentWindMps = (float)curWind.Length();
            report.CurrentWindCompass = planet.GlobalWeather
                ? "ALL"
                : SynopticWindField.FormatCompassBearing(planet.Center, targetPos, curWind);

            // 1. Collect matching [SCHEDULED] events for this planet:
            //    - Emit entries arriving inside [-dur, horizonSec] using exact launch-time advection
            //    - Pass cloned events (Dispatched=true) into EvaluatePlanet so natural suppression is
            //      100% identical to live SynopticWeatherPlanner execution.
            List<ScheduledWeatherEvent> simScheduled = null;
            if (scheduled != null && scheduled.Count > 0)
            {
                for (int i = 0; i < scheduled.Count; i++)
                {
                    ScheduledWeatherEvent ev = scheduled[i];
                    if (ev == null || ev.Completed)
                        continue;
                    if (!SynopticWeatherPlanner.MatchesPlanetName(planet, ev.PlanetName))
                        continue;

                    int dur = ForecastScheduleParser.ClampDurationSec(ev.DurationSec);
                    double etaSec = ev.GetSecondsUntilStart(nowU, safeSim);
                    if (etaSec + dur + SynopticWeatherPlanner.ScheduledPostSuppressionMarginSec <= 0.0)
                        continue;

                    if (simScheduled == null)
                        simScheduled = new List<ScheduledWeatherEvent>(scheduled.Count);
                    ScheduledWeatherEvent simClone = ev.Clone();
                    simClone.Dispatched = true; // EvaluatePlanet enforces exact suppression without re-dispatching
                    simScheduled.Add(simClone);

                    if (etaSec + dur <= 0.0 || etaSec > horizonSec)
                        continue;

                    Vector3D evTarget = SynopticWeatherPlanner.ResolveEventTargetOnSphere(planet, surfaceR, ev, targetPos);
                    float radius;
                    float speed;
                    string compass;
                    double leadDist;
                    double leadSec;
                    Vector3D moveDir;
                    SynopticWeatherPlanner.ComputeScheduledAdvectionAtLaunch(
                        planet, surfaceR, evTarget, ev, nowU, safeSim,
                        out radius, out speed, out compass, out leadDist, out leadSec, out moveDir);

                    DateTime arrivalUtc = ev.ResolveArrivalUtc(nowU, safeSim);
                    string regime = planet.GlobalWeather
                        ? "Scheduled Global Event"
                        : "Scheduled Front (" + compass + " track, " + ((int)Math.Round(leadSec / 60.0)).ToString(CultureInfo.InvariantCulture) + "m horizon lead)";

                    report.Entries.Add(new ForecastEntry
                    {
                        IsScheduled = true,
                        ScheduledId = ev.Id,
                        ArrivalUtc = arrivalUtc,
                        EtaSeconds = etaSec,
                        WeatherName = ev.WeatherSubtype ?? string.Empty,
                        DurationSec = dur,
                        CompassBearing = compass,
                        WindSpeedMps = speed,
                        RegimeSummary = regime,
                        Notes = ev.Notes ?? string.Empty,
                    });
                }
            }

            // 2. Step deterministic synoptic evaluation forward at 60 s stride (exact parity with SynopticWeatherPlanner)
            if (hasBiomePools)
            {
                var simPlanet = new SynopticPlanetDescriptor
                {
                    PlanetId = planet.PlanetId,
                    Name = planet.Name,
                    GeneratorSubtype = planet.GeneratorSubtype,
                    Center = planet.Center,
                    AverageRadius = planet.AverageRadius,
                    AtmosphereRadius = planet.AtmosphereRadius,
                    AtmosphereAltitude = planet.AtmosphereAltitude,
                    HasAtmosphere = planet.HasAtmosphere,
                    GlobalWeather = planet.GlobalWeather,
                    PersistentWeather = planet.PersistentWeather,
                    WeatherFrequencyMinSec = planet.WeatherFrequencyMinSec,
                    WeatherFrequencyMaxSec = planet.WeatherFrequencyMaxSec,
                    BaseCloudCoverage = planet.BaseCloudCoverage,
                    BiomePools = planet.BiomePools,
                    PlayerSurfacePositions = new List<Vector3D> { targetPos },
                    PlayerSurfaceMaterials = new List<string> { targetMat ?? string.Empty },
                    ActiveSpheres = new List<StormSphereData>(),
                };

                if (effectiveSpheres != null && effectiveSpheres.Count > 0)
                {
                    for (int i = 0; i < effectiveSpheres.Count; i++)
                        simPlanet.ActiveSpheres.Add(effectiveSpheres[i]);
                }

                double lastNaturalSpawnSim = double.NegativeInfinity;
                double simNaturalActiveUntil = double.NegativeInfinity;
                double liveSpheresExpireAtSim = safeSim + 900.0;
                bool clearedInitialLiveSpheres = simPlanet.ActiveSpheres.Count == 0;

                double stride = SynopticWeatherPlanner.SynopticSlotSeconds;
                for (double elapsed = 0.0; elapsed <= horizonSec; elapsed += stride)
                {
                    double stepSim = safeSim + elapsed;
                    if (!clearedInitialLiveSpheres && stepSim >= liveSpheresExpireAtSim)
                    {
                        simPlanet.ActiveSpheres.Clear();
                        clearedInitialLiveSpheres = true;
                    }

                    if (stepSim < simNaturalActiveUntil)
                        continue;

                    DateTime stepUtc = ScheduledWeatherEvent.SafeAddSecondsUtc(nowU, elapsed);
                    SynopticSpawnDecision dec = SynopticWeatherPlanner.EvaluatePlanet(
                        simPlanet, stepUtc, stepSim, lastNaturalSpawnSim, simScheduled);

                    if (!dec.ShouldSpawn || dec.IsScheduled)
                        continue;

                    lastNaturalSpawnSim = stepSim;
                    simNaturalActiveUntil = stepSim + dec.DurationSec;

                    double arrivalEta = elapsed + dec.LeadTimeSec;
                    if (arrivalEta > horizonSec)
                        continue;

                    float sampleCov = CloudField.SampleWeatherCoverage(
                        planet.GlobalWeather ? targetPos : dec.SpawnCenter,
                        planet.Center,
                        stepSim,
                        baseCov,
                        0f,
                        null);

                    report.Entries.Add(new ForecastEntry
                    {
                        IsScheduled = false,
                        ScheduledId = 0,
                        ArrivalUtc = ScheduledWeatherEvent.SafeAddSecondsUtc(nowU, arrivalEta),
                        EtaSeconds = arrivalEta,
                        WeatherName = dec.WeatherName,
                        DurationSec = dec.OnTargetDurationSec,
                        CompassBearing = dec.CompassBearing,
                        WindSpeedMps = dec.SpeedMps,
                        RegimeSummary = DescribeRegime(planet.GlobalWeather ? targetPos : dec.SpawnCenter, planet.Center, sampleCov, planet.GlobalWeather),
                        Notes = string.Empty,
                    });
                }
            }

            // 3. Sort chronologically (ties: scheduled first, then by ScheduledId)
            report.Entries.Sort((a, b) =>
            {
                int cmp = a.EtaSeconds.CompareTo(b.EtaSeconds);
                if (cmp != 0) return cmp;
                if (a.IsScheduled != b.IsScheduled) return a.IsScheduled ? -1 : 1;
                return a.ScheduledId.CompareTo(b.ScheduledId);
            });

            return report;
        }

        public static string FormatChatSummary(PlanetForecastReport report, int maxEntries = 8)
        {
            if (report == null)
                return "RevaleWeather: No forecast data available.";

            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(512);
            sb.AppendFormat(ci, "[Forecast] {0} ({1:0.#}h, issued {2:HH:mm}Z)",
                report.PlanetName,
                report.HorizonHours,
                report.GeneratedUtc);

            if (!report.HasWeatherSupport)
            {
                sb.Append(" — ").Append(report.StatusNote);
                return sb.ToString();
            }

            if (!string.IsNullOrEmpty(report.StatusNote))
                sb.Append("\nNote: ").Append(report.StatusNote);

            sb.AppendFormat(ci, "\nNow: {0} | Wind {1} {2:0.0} m/s",
                report.CurrentRegime,
                report.CurrentWindCompass,
                report.CurrentWindMps);

            if (report.Entries == null || report.Entries.Count == 0)
            {
                sb.Append("\nOutlook: Clear / fair skies expected across the forecast window.");
                return sb.ToString();
            }

            int cap = maxEntries > 0 ? Math.Min(maxEntries, report.Entries.Count) : report.Entries.Count;
            for (int i = 0; i < cap; i++)
            {
                ForecastEntry e = report.Entries[i];
                string tag = e.IsScheduled ? ("[SCHEDULED #" + e.ScheduledId.ToString(ci) + "]") : "[SYNOPTIC]";
                int durMin = Math.Max(1, (int)Math.Round(e.DurationSec / 60.0));
                sb.AppendFormat(ci, "\n  {0} ({1:HH:mm}Z) {2} {3} ({4}m) | {5} {6:0.0} m/s",
                    FormatEtaShort(e.EtaSeconds),
                    e.ArrivalUtc,
                    tag,
                    e.WeatherName,
                    durMin,
                    e.CompassBearing,
                    e.WindSpeedMps);
                if (!string.IsNullOrWhiteSpace(e.Notes))
                    sb.Append(" — ").Append(SanitizeSingleLine(e.Notes));
            }

            if (report.Entries.Count > cap)
            {
                sb.AppendFormat(ci, "\n  ... (+{0} more; use forecast export for full bulletin)",
                    report.Entries.Count - cap);
            }

            return sb.ToString();
        }

        public static string FormatRpBulletinTxt(PlanetForecastReport report)
        {
            if (report == null)
                return string.Empty;

            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(1024);
            sb.AppendLine("======================================================================");
            sb.AppendLine("  REV WEATHER — METEOROLOGICAL FORECAST BULLETIN");
            sb.AppendLine("======================================================================");
            sb.AppendFormat(ci, "Planet    : {0}", report.PlanetName);
            if (!string.IsNullOrEmpty(report.GeneratorSubtype)
                && !string.Equals(report.GeneratorSubtype, report.PlanetName, StringComparison.OrdinalIgnoreCase))
            {
                sb.AppendFormat(ci, " [{0}]", report.GeneratorSubtype);
            }
            sb.AppendLine();
            sb.AppendFormat(ci, "Issued    : {0:yyyy-MM-dd HH:mm:ss} UTC (Sim T+{1:0}s)", report.GeneratedUtc, report.GeneratedSimSec).AppendLine();
            sb.AppendFormat(ci, "Horizon   : {0:0.#} hours", report.HorizonHours).AppendLine();

            if (!report.HasWeatherSupport)
            {
                sb.AppendLine("Status    : " + report.StatusNote);
                sb.AppendLine("======================================================================");
                return sb.ToString();
            }

            if (!string.IsNullOrEmpty(report.StatusNote))
                sb.AppendLine("Status    : " + report.StatusNote);

            sb.AppendFormat(ci, "Current   : {0} | Surface Wind {1} {2:0.0} m/s",
                report.CurrentRegime,
                report.CurrentWindCompass,
                report.CurrentWindMps).AppendLine();
            sb.AppendLine("----------------------------------------------------------------------");

            if (report.Entries == null || report.Entries.Count == 0)
            {
                sb.AppendLine("No significant frontal systems or scheduled storms projected.");
            }
            else
            {
                sb.AppendLine("UTC TIME          | ETA      | TAG         | WEATHER                 | DUR  | WIND         | REGIME / NOTES");
                sb.AppendLine("------------------+----------+-------------+-------------------------+------+--------------+------------------------------");
                for (int i = 0; i < report.Entries.Count; i++)
                {
                    ForecastEntry e = report.Entries[i];
                    string tag = e.IsScheduled ? "[SCHEDULED]" : "[SYNOPTIC] ";
                    int durMin = Math.Max(1, (int)Math.Round(e.DurationSec / 60.0));
                    string windCol = string.Format(ci, "{0,-3} {1,4:0.0}m/s", e.CompassBearing ?? "-", e.WindSpeedMps);
                    string detail = string.IsNullOrWhiteSpace(e.Notes)
                        ? (e.RegimeSummary ?? string.Empty)
                        : ((e.RegimeSummary ?? string.Empty) + " | NOTE: " + SanitizeSingleLine(e.Notes));

                    sb.AppendFormat(ci, "{0:yyyy-MM-dd HH:mm}Z | {1,-8} | {2,-11} | {3,-23} | {4,3}m | {5,-12} | {6}",
                        e.ArrivalUtc,
                        FormatEtaShort(e.EtaSeconds),
                        tag,
                        e.WeatherName ?? string.Empty,
                        durMin,
                        windCol,
                        detail).AppendLine();
                }
            }

            sb.AppendLine("======================================================================");
            return sb.ToString();
        }

        public static string FormatBulletinJson(PlanetForecastReport report)
        {
            if (report == null)
                return "{}";

            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(1024);
            sb.AppendLine("{");
            AppendJsonPropString(sb, "  ", "planetName", report.PlanetName, true);
            AppendJsonPropString(sb, "  ", "generatorSubtype", report.GeneratorSubtype, true);
            AppendJsonPropString(sb, "  ", "generatedUtc", report.GeneratedUtc.ToUniversalTime().ToString("O", ci), true);
            AppendJsonPropNumber(sb, "  ", "generatedSimSec", report.GeneratedSimSec, true);
            AppendJsonPropNumber(sb, "  ", "horizonHours", report.HorizonHours, true);
            AppendJsonPropBool(sb, "  ", "hasWeatherSupport", report.HasWeatherSupport, true);
            AppendJsonPropString(sb, "  ", "statusNote", report.StatusNote, true);
            AppendJsonPropString(sb, "  ", "currentRegime", report.CurrentRegime, true);
            AppendJsonPropString(sb, "  ", "currentWindCompass", report.CurrentWindCompass, true);
            AppendJsonPropNumber(sb, "  ", "currentWindMps", report.CurrentWindMps, true);

            sb.Append("  \"entries\": [");
            int count = report.Entries != null ? report.Entries.Count : 0;
            if (count > 0)
            {
                sb.AppendLine();
                for (int i = 0; i < count; i++)
                {
                    ForecastEntry e = report.Entries[i];
                    sb.AppendLine("    {");
                    AppendJsonPropBool(sb, "      ", "isScheduled", e.IsScheduled, true);
                    AppendJsonPropInt(sb, "      ", "scheduledId", e.ScheduledId, true);
                    AppendJsonPropString(sb, "      ", "arrivalUtc", e.ArrivalUtc.ToUniversalTime().ToString("O", ci), true);
                    AppendJsonPropNumber(sb, "      ", "etaSeconds", e.EtaSeconds, true);
                    AppendJsonPropString(sb, "      ", "weatherName", e.WeatherName, true);
                    AppendJsonPropInt(sb, "      ", "durationSec", e.DurationSec, true);
                    AppendJsonPropString(sb, "      ", "compassBearing", e.CompassBearing, true);
                    AppendJsonPropNumber(sb, "      ", "windSpeedMps", e.WindSpeedMps, true);
                    AppendJsonPropString(sb, "      ", "regimeSummary", e.RegimeSummary, true);
                    AppendJsonPropString(sb, "      ", "notes", e.Notes, false);
                    sb.Append("    }");
                    sb.AppendLine(i + 1 < count ? "," : string.Empty);
                }
                sb.AppendLine("  ]");
            }
            else
            {
                sb.AppendLine("]");
            }

            sb.Append("}");
            return sb.ToString();
        }

        static string DescribeRegime(Vector3D pos, Vector3D planetCenter, float coverage, bool globalWeather)
        {
            if (globalWeather)
                return coverage > SynopticWeatherPlanner.DeepTroughCoverageThreshold
                    ? "Global Deep Trough (Severe)"
                    : (coverage >= SynopticWeatherPlanner.NaturalNucleationCoverageThreshold ? "Global Storm Front" : "Global Fair Deck");

            Vector3D rel = pos - planetCenter;
            double len = rel.Length();
            double absLat = len > 1e-3 ? Math.Abs(rel.Y / len) : 0.0;

            if (absLat < 0.22)
                return coverage >= SynopticWeatherPlanner.NaturalNucleationCoverageThreshold
                    ? "Equatorial ITCZ Convective Trough"
                    : "Equatorial Trade Cumulus";
            if (absLat < 0.52)
                return coverage >= SynopticWeatherPlanner.NaturalNucleationCoverageThreshold
                    ? "Subtropical Edge Disturbance"
                    : "Subtropical Dry Subsidence Ridge";
            if (absLat < 0.80)
                return coverage > SynopticWeatherPlanner.DeepTroughCoverageThreshold
                    ? "Deep Mid-Latitude Rossby Cyclone"
                    : (coverage >= SynopticWeatherPlanner.NaturalNucleationCoverageThreshold
                        ? "Mid-Latitude Rossby Frontal Track"
                        : "Mid-Latitude Fair Pressure Ridge");
            return coverage >= SynopticWeatherPlanner.NaturalNucleationCoverageThreshold
                ? "Polar Frontal Trough"
                : "Polar Stratus Deck";
        }

        static string FormatEtaShort(double etaSec)
        {
            if (!CloudField.IsFiniteDouble(etaSec))
                return "T+0m";
            if (etaSec <= 0.0)
                return "NOW";

            int totalMin = (int)Math.Round(etaSec / 60.0);
            if (totalMin < 60)
                return "T+" + totalMin.ToString(CultureInfo.InvariantCulture) + "m";
            int hrs = totalMin / 60;
            int rem = totalMin % 60;
            return string.Format(CultureInfo.InvariantCulture, "T+{0}h{1:00}m", hrs, rem);
        }

        static string SanitizeSingleLine(string s)
        {
            if (string.IsNullOrEmpty(s))
                return string.Empty;
            return s.Replace("\r\n", " / ").Replace('\n', ' ').Replace('\r', ' ').Replace('\t', ' ').Trim();
        }

        static void AppendJsonPropString(StringBuilder sb, string indent, string key, string value, bool trailingComma)
        {
            sb.Append(indent).Append('"').Append(key).Append("\": ");
            AppendJsonEscapedString(sb, value ?? string.Empty);
            sb.AppendLine(trailingComma ? "," : string.Empty);
        }

        static void AppendJsonPropNumber(StringBuilder sb, string indent, string key, double value, bool trailingComma)
        {
            double safe = CloudField.IsFiniteDouble(value) ? value : 0.0;
            sb.Append(indent).Append('"').Append(key).Append("\": ")
                .Append(safe.ToString("0.###", CultureInfo.InvariantCulture))
                .AppendLine(trailingComma ? "," : string.Empty);
        }

        static void AppendJsonPropInt(StringBuilder sb, string indent, string key, int value, bool trailingComma)
        {
            sb.Append(indent).Append('"').Append(key).Append("\": ")
                .Append(value.ToString(CultureInfo.InvariantCulture))
                .AppendLine(trailingComma ? "," : string.Empty);
        }

        static void AppendJsonPropBool(StringBuilder sb, string indent, string key, bool value, bool trailingComma)
        {
            sb.Append(indent).Append('"').Append(key).Append("\": ")
                .Append(value ? "true" : "false")
                .AppendLine(trailingComma ? "," : string.Empty);
        }

        static void AppendJsonEscapedString(StringBuilder sb, string s)
        {
            sb.Append('"');
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 0x20)
                            sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else
                            sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
        }

        static double ClampDouble(double v, double lo, double hi)
        {
            if (double.IsNaN(v) || v < lo) return lo;
            return v > hi ? hi : v;
        }
    }
}
