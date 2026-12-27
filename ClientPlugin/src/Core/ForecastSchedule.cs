using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using System.Xml.Linq;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Scheduling clock domain for Admin-authored weather events.
    /// Utc survives server restarts aligned to wall-clock time; SimTime pauses when the world pauses.
    /// </summary>
    public enum ForecastClockMode
    {
        Utc = 0,
        SimTime = 1,
    }

    /// <summary>
    /// Persistent Admin-authored weather event stored in ForecastSchedule.xml.
    /// Pure C# + VRageMath (WEATHER_NO_GAME).
    /// </summary>
    public sealed class ScheduledWeatherEvent
    {
        public const int DefaultDurationSec = 1500;
        public const int MinDurationSec = 120;
        public const int MaxDurationSec = 14400;
        public const double MaxAllowedStartSimSec = 1e10;

        public int Id;
        public string WorldId = string.Empty;
        public string PlanetName = string.Empty;
        public string WeatherSubtype = string.Empty;
        public ForecastClockMode ClockMode = ForecastClockMode.Utc;
        public DateTime StartUtc;
        public double StartSimSec;
        public int DurationSec = DefaultDurationSec;
        public float HeadingDeg = float.NaN;
        public float RadiusMeters;
        public bool HasTargetPosition;
        public Vector3D TargetPosition;
        public string Notes = string.Empty;
        public bool Dispatched;
        public bool Completed;

        public double GetSecondsUntilStart(DateTime utcNow, double simSec)
        {
            if (ClockMode == ForecastClockMode.SimTime)
            {
                double safeSim = CloudField.IsFiniteDouble(simSec) ? simSec : 0.0;
                double safeStart = CloudField.IsFiniteDouble(StartSimSec) ? StartSimSec : 0.0;
                return safeStart - safeSim;
            }

            DateTime nowU = EnsureUtc(utcNow);
            DateTime startU = EnsureUtc(StartUtc);
            return (startU - nowU).TotalSeconds;
        }

        public DateTime ResolveArrivalUtc(DateTime utcNow, double simSec)
        {
            if (ClockMode == ForecastClockMode.Utc)
                return EnsureUtc(StartUtc);

            DateTime nowU = EnsureUtc(utcNow);
            double delta = GetSecondsUntilStart(nowU, simSec);
            return SafeAddSecondsUtc(nowU, delta);
        }

        public bool IsExpired(DateTime utcNow, double simSec)
        {
            if (Completed)
                return true;
            int dur = ForecastScheduleParser.ClampDurationSec(DurationSec);
            if (ClockMode == ForecastClockMode.Utc)
            {
                DateTime nowU = EnsureUtc(utcNow);
                DateTime startU = EnsureUtc(StartUtc);
                // Overflow-safe check: DateTime subtraction never overflows [MinValue..MaxValue]
                return (nowU - startU).TotalSeconds >= dur;
            }

            double safeSim = CloudField.IsFiniteDouble(simSec) ? simSec : 0.0;
            double safeStart = CloudField.IsFiniteDouble(StartSimSec) ? StartSimSec : 0.0;
            return (safeSim - safeStart) >= dur;
        }

        public ScheduledWeatherEvent Clone()
        {
            return new ScheduledWeatherEvent
            {
                Id = Id,
                WorldId = WorldId ?? string.Empty,
                PlanetName = PlanetName ?? string.Empty,
                WeatherSubtype = WeatherSubtype ?? string.Empty,
                ClockMode = ClockMode,
                StartUtc = EnsureUtc(StartUtc),
                StartSimSec = StartSimSec,
                DurationSec = ForecastScheduleParser.ClampDurationSec(DurationSec),
                HeadingDeg = HeadingDeg,
                RadiusMeters = RadiusMeters,
                HasTargetPosition = HasTargetPosition,
                TargetPosition = TargetPosition,
                Notes = Notes ?? string.Empty,
                Dispatched = Dispatched,
                Completed = Completed,
            };
        }

        internal static DateTime EnsureUtc(DateTime dt)
        {
            if (dt.Kind == DateTimeKind.Utc)
                return dt;
            if (dt.Kind == DateTimeKind.Unspecified)
                return DateTime.SpecifyKind(dt, DateTimeKind.Utc);
            return dt.ToUniversalTime();
        }

        internal static DateTime SafeAddSecondsUtc(DateTime utcBase, double seconds)
        {
            DateTime baseU = EnsureUtc(utcBase);
            if (!CloudField.IsFiniteDouble(seconds))
                return baseU;

            double maxSec = (DateTime.MaxValue - baseU).TotalSeconds - 1.0;
            double minSec = (DateTime.MinValue - baseU).TotalSeconds + 1.0;
            double clamped = seconds > maxSec ? maxSec : (seconds < minSec ? minSec : seconds);
            return DateTime.SpecifyKind(baseU.AddSeconds(clamped), DateTimeKind.Utc);
        }
    }

    /// <summary>
    /// Parses dual-clock schedule timestamps (+90m, +6h, +2d, in90m, ISO UTC, sim+45m/sim+3h/sim+120s)
    /// and compass/numeric headings cleanly without throwing.
    /// </summary>
    public static class ForecastScheduleParser
    {
        static readonly string[] IsoUtcFormats =
        {
            "yyyy-MM-dd'T'HH:mm'Z'",
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
            "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'",
            "yyyy-MM-dd HH:mm'Z'",
            "yyyy-MM-dd HH:mm:ss'Z'",
            "yyyy-MM-dd'T'HH:mmK",
            "yyyy-MM-dd'T'HH:mm:ssK",
            "yyyy-MM-dd'T'HH:mm:ss.fffK",
            "yyyy-MM-dd'T'HH:mm:ss.fffffffK",
        };

        public static int ClampDurationSec(int durationSec)
        {
            if (durationSec <= 0)
                return ScheduledWeatherEvent.DefaultDurationSec;
            if (durationSec < ScheduledWeatherEvent.MinDurationSec)
                return ScheduledWeatherEvent.MinDurationSec;
            if (durationSec > ScheduledWeatherEvent.MaxDurationSec)
                return ScheduledWeatherEvent.MaxDurationSec;
            return durationSec;
        }

        public static bool TryParseWhen(
            string token,
            DateTime utcNow,
            double simSec,
            out ForecastClockMode mode,
            out DateTime startUtc,
            out double startSimSec,
            out string error)
        {
            mode = ForecastClockMode.Utc;
            startUtc = DateTime.MinValue;
            startSimSec = 0.0;
            error = null;

            if (string.IsNullOrWhiteSpace(token))
            {
                error = "Schedule time token cannot be empty (use +90m, +6h, +2d, in90m, 2026-12-01T20:00Z, or sim+45m).";
                return false;
            }

            string raw = token.Trim();
            string lower = raw.ToLowerInvariant();
            DateTime nowU = ScheduledWeatherEvent.EnsureUtc(utcNow);
            double safeSim = CloudField.IsFiniteDouble(simSec) ? simSec : 0.0;

            // 1. Simulation-time relative offset: sim+45m, sim+3h, sim+120s, sim+2d
            if (lower.StartsWith("sim+", StringComparison.Ordinal))
            {
                double offsetSec;
                if (!TryParsePositiveDuration(lower.Substring(4), out offsetSec, out error))
                    return false;

                mode = ForecastClockMode.SimTime;
                startSimSec = safeSim + offsetSec;
                startUtc = ScheduledWeatherEvent.SafeAddSecondsUtc(nowU, offsetSec);
                return true;
            }

            if (lower.StartsWith("sim", StringComparison.Ordinal))
            {
                error = "Invalid sim-time offset '" + raw + "' (expected positive sim+<N><s|m|h|d>, e.g. sim+45m).";
                return false;
            }

            // 2. Real-world UTC relative offset: +90m, +6h, +2d, +120s, in90m, in6h
            if (lower.StartsWith("+", StringComparison.Ordinal))
            {
                double offsetSec;
                if (!TryParsePositiveDuration(lower.Substring(1), out offsetSec, out error))
                    return false;

                mode = ForecastClockMode.Utc;
                startUtc = ScheduledWeatherEvent.SafeAddSecondsUtc(nowU, offsetSec);
                return true;
            }

            if (lower.StartsWith("in", StringComparison.Ordinal) && lower.Length > 2)
            {
                double offsetSec;
                if (!TryParsePositiveDuration(lower.Substring(2), out offsetSec, out error))
                    return false;

                mode = ForecastClockMode.Utc;
                startUtc = ScheduledWeatherEvent.SafeAddSecondsUtc(nowU, offsetSec);
                return true;
            }

            if (lower.StartsWith("-", StringComparison.Ordinal))
            {
                error = "Negative time offsets are not allowed ('" + raw + "').";
                return false;
            }

            // 3. Explicit ISO-8601 UTC timestamp
            DateTime parsed;
            if (DateTime.TryParseExact(
                raw,
                IsoUtcFormats,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out parsed))
            {
                mode = ForecastClockMode.Utc;
                startUtc = DateTime.SpecifyKind(parsed.ToUniversalTime(), DateTimeKind.Utc);
                return true;
            }

            error = "Could not parse schedule time '" + raw + "' (expected +90m, +6h, +2d, in90m, 2026-12-01T20:00Z, or sim+45m).";
            return false;
        }

        public static bool TryParseHeadingDeg(string token, out float headingDeg)
        {
            headingDeg = float.NaN;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            string s = token.Trim().ToLowerInvariant();
            switch (s)
            {
                case "auto":
                    headingDeg = float.NaN;
                    return true;
                case "n":
                    headingDeg = 0f;
                    return true;
                case "ne":
                    headingDeg = 45f;
                    return true;
                case "e":
                    headingDeg = 90f;
                    return true;
                case "se":
                    headingDeg = 135f;
                    return true;
                case "s":
                    headingDeg = 180f;
                    return true;
                case "sw":
                    headingDeg = 225f;
                    return true;
                case "w":
                    headingDeg = 270f;
                    return true;
                case "nw":
                    headingDeg = 315f;
                    return true;
            }

            float deg;
            if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out deg)
                && CloudField.IsFiniteFloat(deg)
                && deg >= 0f
                && deg <= 360f)
            {
                headingDeg = deg >= 360f ? 0f : deg;
                return true;
            }

            return false;
        }

        static bool TryParsePositiveDuration(string body, out double seconds, out string error)
        {
            seconds = 0.0;
            error = null;
            if (string.IsNullOrEmpty(body) || body.Length < 2)
            {
                error = "Invalid duration '" + body + "' (expected <number><s|m|h|d>, e.g. 90m).";
                return false;
            }

            char unit = body[body.Length - 1];
            string numPart = body.Substring(0, body.Length - 1);
            if (numPart.Length == 0 || numPart[0] == '+' || numPart[0] == '-')
            {
                error = "Invalid duration magnitude '" + body + "' (must be positive).";
                return false;
            }

            double val;
            if (!double.TryParse(numPart, NumberStyles.Float, CultureInfo.InvariantCulture, out val)
                || !CloudField.IsFiniteDouble(val)
                || val <= 0.0)
            {
                error = "Duration must be a positive finite number ('" + body + "').";
                return false;
            }

            double mult;
            switch (unit)
            {
                case 's': mult = 1.0; break;
                case 'm': mult = 60.0; break;
                case 'h': mult = 3600.0; break;
                case 'd': mult = 86400.0; break;
                default:
                    error = "Unsupported time unit '" + unit + "' (use s, m, h, or d).";
                    return false;
            }

            seconds = val * mult;
            if (!CloudField.IsFiniteDouble(seconds) || seconds <= 0.0 || seconds > 365.0 * 86400.0)
            {
                error = "Duration out of supported range ('" + body + "').";
                return false;
            }

            return true;
        }
    }

    /// <summary>
    /// Thread-safe persistent store for <see cref="ScheduledWeatherEvent"/> entries backed by
    /// ForecastSchedule.xml with defensive per-element XML salvage recovery and offline UTC pruning (RF-1).
    /// </summary>
    public sealed class ForecastScheduleStore
    {
        readonly object _lock = new object();
        readonly object _ioLock = new object();
        readonly List<ScheduledWeatherEvent> _events = new List<ScheduledWeatherEvent>();
        int _nextId = 1;

        public void Load(string path, Action<string> log)
        {
            int unusedPruned;
            Load(path, DateTime.UtcNow, 0.0, log, out unusedPruned);
        }

        public void Load(string path, DateTime utcNow, double simSec, Action<string> log)
        {
            int unusedPruned;
            Load(path, utcNow, simSec, log, out unusedPruned);
        }

        public void Load(string path, DateTime utcNow, double simSec, Action<string> log, out int prunedCount, string worldId = null)
        {
            DateTime nowU = ScheduledWeatherEvent.EnsureUtc(utcNow);
            bool hasLiveSimSec = CloudField.IsFiniteDouble(simSec) && simSec > 0.0;
            bool filterWorld = !string.IsNullOrEmpty(worldId);
            var loaded = new List<ScheduledWeatherEvent>();
            int maxId = 0;
            int prunedUtc = 0;
            int prunedSim = 0;
            int prunedCompleted = 0;
            int skippedBad = 0;

            string rawText = null;
            if (!string.IsNullOrEmpty(path))
            {
                lock (_ioLock)
                {
                    if (File.Exists(path))
                    {
                        try
                        {
                            rawText = File.ReadAllText(path);
                        }
                        catch (Exception ex)
                        {
                            SafeLog(log, "ForecastScheduleStore: failed reading '" + path + "': " + ex.Message);
                        }
                    }
                }
            }

            if (!string.IsNullOrWhiteSpace(rawText))
            {
                var candidateElements = new List<XElement>();
                try
                {
                    XDocument doc = XDocument.Parse(rawText);
                    if (doc.Root != null)
                    {
                        foreach (XElement el in doc.Root.Elements("Event"))
                            candidateElements.Add(el);
                    }
                }
                catch (Exception ex)
                {
                    SafeLog(log, "ForecastScheduleStore: XML malformed/truncated in '" + path + "' (" + ex.Message + "); running per-element recovery.");
                    ExtractSalvagedEventElements(rawText, candidateElements, ref skippedBad, log);
                }

                for (int i = 0; i < candidateElements.Count; i++)
                {
                    ScheduledWeatherEvent parsed;
                    string parseErr;
                    if (!TryParseEventElement(candidateElements[i], out parsed, out parseErr))
                    {
                        skippedBad++;
                        SafeLog(log, "ForecastScheduleStore: skipped malformed <Event> #" + (i + 1) + ": " + parseErr);
                        continue;
                    }

                    if (parsed.Id > maxId)
                        maxId = parsed.Id;

                    // RF-1: Overflow-safe pruning of expired offline UTC events (and SimTime events when simSec > 0)
                    if (parsed.ClockMode == ForecastClockMode.Utc)
                    {
                        if (parsed.Completed || (nowU - parsed.StartUtc).TotalSeconds >= parsed.DurationSec)
                        {
                            prunedUtc++;
                            continue;
                        }
                    }
                    else
                    {
                        if (parsed.Completed)
                        {
                            prunedCompleted++;
                            continue;
                        }
                        bool belongsToCurrentWorld = !filterWorld
                            || string.IsNullOrEmpty(parsed.WorldId)
                            || string.Equals(parsed.WorldId, worldId, StringComparison.OrdinalIgnoreCase);
                        if (hasLiveSimSec && belongsToCurrentWorld && (simSec - parsed.StartSimSec) >= parsed.DurationSec)
                        {
                            prunedSim++;
                            continue;
                        }
                    }

                    loaded.Add(parsed);
                }
            }

            // Assign IDs to any legacy entries lacking positive IDs
            int nextId = maxId + 1;
            var usedIds = new HashSet<int>();
            for (int i = 0; i < loaded.Count; i++)
            {
                if (loaded[i].Id <= 0 || !usedIds.Add(loaded[i].Id))
                {
                    loaded[i].Id = nextId++;
                    usedIds.Add(loaded[i].Id);
                }
                else if (loaded[i].Id >= nextId)
                {
                    nextId = loaded[i].Id + 1;
                }
            }

            if (prunedUtc > 0)
                SafeLog(log, "ForecastScheduleStore: pruned " + prunedUtc + " expired offline UTC event(s).");
            if (prunedSim > 0)
                SafeLog(log, "ForecastScheduleStore: pruned " + prunedSim + " expired SimTime event(s).");
            if (skippedBad > 0)
                SafeLog(log, "ForecastScheduleStore: recovered " + loaded.Count + " valid event(s), skipped " + skippedBad + " malformed/truncated entry(s).");

            prunedCount = prunedUtc + prunedSim + prunedCompleted;

            lock (_lock)
            {
                _events.Clear();
                _events.AddRange(loaded);
                _nextId = Math.Max(1, nextId);
            }
        }

        public void Save(string path, Action<string> log = null)
        {
            if (string.IsNullOrEmpty(path))
                return;

            lock (_ioLock)
            {
                List<ScheduledWeatherEvent> snapshot = GetSnapshot();
                string tmpPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    string dir = Path.GetDirectoryName(path);
                    if (!string.IsNullOrEmpty(dir))
                        Directory.CreateDirectory(dir);

                    var ci = CultureInfo.InvariantCulture;
                    var root = new XElement("ForecastSchedule", new XAttribute("Version", "1"));
                    for (int i = 0; i < snapshot.Count; i++)
                    {
                        ScheduledWeatherEvent ev = snapshot[i];
                        DateTime utcStart = ScheduledWeatherEvent.EnsureUtc(ev.StartUtc);
                        var el = new XElement("Event",
                            new XElement("Id", ev.Id.ToString(ci)),
                            new XElement("WorldId", ev.WorldId ?? string.Empty),
                            new XElement("PlanetName", ev.PlanetName ?? string.Empty),
                            new XElement("WeatherSubtype", ev.WeatherSubtype ?? string.Empty),
                            new XElement("ClockMode", ev.ClockMode.ToString()),
                            new XElement("StartUtc", utcStart.ToString("O", ci)),
                            new XElement("StartSimSec", ev.StartSimSec.ToString("R", ci)),
                            new XElement("DurationSec", ForecastScheduleParser.ClampDurationSec(ev.DurationSec).ToString(ci)),
                            new XElement("HeadingDeg", CloudField.IsFiniteFloat(ev.HeadingDeg) ? ev.HeadingDeg.ToString("R", ci) : "auto"),
                            new XElement("RadiusMeters", CloudField.IsFiniteFloat(ev.RadiusMeters) && ev.RadiusMeters > 0f ? ev.RadiusMeters.ToString("R", ci) : "0"),
                            new XElement("HasTargetPosition", ev.HasTargetPosition ? "true" : "false"),
                            new XElement("TargetX", ev.TargetPosition.X.ToString("R", ci)),
                            new XElement("TargetY", ev.TargetPosition.Y.ToString("R", ci)),
                            new XElement("TargetZ", ev.TargetPosition.Z.ToString("R", ci)),
                            new XElement("Notes", ev.Notes ?? string.Empty),
                            new XElement("Dispatched", ev.Dispatched ? "true" : "false"),
                            new XElement("Completed", ev.Completed ? "true" : "false"));
                        root.Add(el);
                    }

                    var doc = new XDocument(new XDeclaration("1.0", "utf-8", null), root);
                    doc.Save(tmpPath);

                    if (File.Exists(path))
                    {
                        try
                        {
                            File.Replace(tmpPath, path, null);
                        }
                        catch
                        {
                            File.Copy(tmpPath, path, true);
                            try { File.Delete(tmpPath); } catch { }
                        }
                    }
                    else
                    {
                        File.Move(tmpPath, path);
                    }
                }
                catch (Exception ex)
                {
                    try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                    SafeLog(log, "ForecastScheduleStore: failed saving '" + path + "': " + ex.Message);
                }
            }
        }

        public ScheduledWeatherEvent Add(ScheduledWeatherEvent ev)
        {
            if (ev == null)
                throw new ArgumentNullException("ev");

            ScheduledWeatherEvent copy = ev.Clone();
            if (string.IsNullOrWhiteSpace(copy.PlanetName))
                throw new ArgumentException("PlanetName must not be empty", "ev");
            if (string.IsNullOrWhiteSpace(copy.WeatherSubtype))
                throw new ArgumentException("WeatherSubtype must not be empty", "ev");

            copy.PlanetName = copy.PlanetName.Trim();
            copy.WeatherSubtype = copy.WeatherSubtype.Trim();
            copy.DurationSec = ForecastScheduleParser.ClampDurationSec(copy.DurationSec);
            if (!CloudField.IsFiniteDouble(copy.StartSimSec))
                copy.StartSimSec = 0.0;
            else if (copy.StartSimSec > ScheduledWeatherEvent.MaxAllowedStartSimSec)
                copy.StartSimSec = ScheduledWeatherEvent.MaxAllowedStartSimSec;
            else if (copy.StartSimSec < -ScheduledWeatherEvent.MaxAllowedStartSimSec)
                copy.StartSimSec = -ScheduledWeatherEvent.MaxAllowedStartSimSec;

            if (!CloudField.IsFiniteFloat(copy.RadiusMeters) || copy.RadiusMeters < 0f)
                copy.RadiusMeters = 0f;
            if (!CloudField.IsFiniteVec3D(copy.TargetPosition))
            {
                copy.HasTargetPosition = false;
                copy.TargetPosition = Vector3D.Zero;
            }

            lock (_lock)
            {
                copy.Id = _nextId++;
                _events.Add(copy);
                return copy.Clone();
            }
        }

        public ScheduledWeatherEvent Add(
            string planetName,
            string weatherSubtype,
            ForecastClockMode clockMode,
            DateTime startUtc,
            double startSimSec,
            int durationSec = ScheduledWeatherEvent.DefaultDurationSec,
            float headingDeg = float.NaN,
            float radiusMeters = 0f,
            bool hasTargetPosition = false,
            Vector3D targetPosition = default(Vector3D),
            string notes = null,
            string worldId = null)
        {
            return Add(new ScheduledWeatherEvent
            {
                WorldId = worldId ?? string.Empty,
                PlanetName = planetName,
                WeatherSubtype = weatherSubtype,
                ClockMode = clockMode,
                StartUtc = startUtc,
                StartSimSec = startSimSec,
                DurationSec = durationSec,
                HeadingDeg = headingDeg,
                RadiusMeters = radiusMeters,
                HasTargetPosition = hasTargetPosition,
                TargetPosition = targetPosition,
                Notes = notes ?? string.Empty,
            });
        }

        public bool Remove(int id)
        {
            lock (_lock)
            {
                for (int i = 0; i < _events.Count; i++)
                {
                    if (_events[i].Id == id)
                    {
                        _events.RemoveAt(i);
                        return true;
                    }
                }
                return false;
            }
        }

        public int Clear(string planetFilter = null, string worldId = null)
        {
            lock (_lock)
            {
                string filter = string.IsNullOrWhiteSpace(planetFilter) ? null : planetFilter.Trim();
                bool filterWorld = !string.IsNullOrEmpty(worldId);
                int removed = 0;
                for (int i = _events.Count - 1; i >= 0; i--)
                {
                    ScheduledWeatherEvent ev = _events[i];
                    if (filterWorld
                        && !string.IsNullOrEmpty(ev.WorldId)
                        && !string.Equals(ev.WorldId, worldId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (filter != null
                        && !SynopticWeatherPlanner.MatchesPlanetIdentifierSymmetric(ev.PlanetName ?? string.Empty, filter))
                    {
                        continue;
                    }

                    _events.RemoveAt(i);
                    removed++;
                }
                return removed;
            }
        }

        public List<ScheduledWeatherEvent> GetSnapshot()
        {
            lock (_lock)
            {
                var list = new List<ScheduledWeatherEvent>(_events.Count);
                for (int i = 0; i < _events.Count; i++)
                    list.Add(_events[i].Clone());
                return list;
            }
        }

        public bool MarkDispatched(int id)
        {
            lock (_lock)
            {
                for (int i = 0; i < _events.Count; i++)
                {
                    if (_events[i].Id == id)
                    {
                        _events[i].Dispatched = true;
                        return true;
                    }
                }
                return false;
            }
        }

        public bool MarkCompleted(int id)
        {
            lock (_lock)
            {
                for (int i = 0; i < _events.Count; i++)
                {
                    if (_events[i].Id == id)
                    {
                        _events[i].Completed = true;
                        return true;
                    }
                }
                return false;
            }
        }

        public List<ScheduledWeatherEvent> GetSnapshotForWorld(string worldId)
        {
            var all = GetSnapshot();
            if (string.IsNullOrEmpty(worldId))
                return all;
            var filtered = new List<ScheduledWeatherEvent>(all.Count);
            for (int i = 0; i < all.Count; i++)
            {
                var ev = all[i];
                if (ev != null && (string.IsNullOrEmpty(ev.WorldId)
                    || string.Equals(ev.WorldId, worldId, StringComparison.OrdinalIgnoreCase)))
                {
                    filtered.Add(ev);
                }
            }
            return filtered;
        }

        public int PruneExpired(DateTime utcNow, double simSec, string worldId = null)
        {
            int removed = 0;
            bool filterWorld = !string.IsNullOrEmpty(worldId);
            lock (_lock)
            {
                for (int i = _events.Count - 1; i >= 0; i--)
                {
                    var ev = _events[i];
                    if (ev.ClockMode == ForecastClockMode.SimTime && filterWorld
                        && !string.IsNullOrEmpty(ev.WorldId)
                        && !string.Equals(ev.WorldId, worldId, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (ev.IsExpired(utcNow, simSec))
                    {
                        _events.RemoveAt(i);
                        removed++;
                    }
                }
            }
            return removed;
        }

        static void ExtractSalvagedEventElements(
            string rawText,
            List<XElement> results,
            ref int skippedBad,
            Action<string> log)
        {
            const string openTag = "<Event";
            const string closeTag = "</Event>";
            int pos = 0;
            while (pos < rawText.Length)
            {
                int start = rawText.IndexOf(openTag, pos, StringComparison.Ordinal);
                if (start < 0)
                    break;

                // Ensure '<Event' is followed by '>' or whitespace
                int afterOpen = start + openTag.Length;
                if (afterOpen >= rawText.Length || (rawText[afterOpen] != '>' && !char.IsWhiteSpace(rawText[afterOpen])))
                {
                    pos = afterOpen;
                    continue;
                }

                int end = rawText.IndexOf(closeTag, afterOpen, StringComparison.Ordinal);
                if (end < 0)
                {
                    skippedBad++;
                    SafeLog(log, "ForecastScheduleStore: skipped truncated trailing <Event> block at char " + start + ".");
                    break;
                }

                // If another <Event opens before </Event>, the outer <Event> was unclosed/corrupt — skip outer and salvage inner!
                int nestedOpen = rawText.IndexOf(openTag, afterOpen, StringComparison.Ordinal);
                if (nestedOpen >= 0 && nestedOpen < end)
                {
                    skippedBad++;
                    SafeLog(log, "ForecastScheduleStore: skipped unclosed <Event> block at char " + start + " before nested <Event> at char " + nestedOpen + ".");
                    pos = nestedOpen;
                    continue;
                }

                int chunkEnd = end + closeTag.Length;
                string chunk = rawText.Substring(start, chunkEnd - start);
                try
                {
                    XElement el = XElement.Parse(chunk);
                    results.Add(el);
                }
                catch (Exception ex)
                {
                    skippedBad++;
                    SafeLog(log, "ForecastScheduleStore: skipped corrupt <Event> block: " + ex.Message);
                }

                pos = chunkEnd;
            }
        }

        static bool TryParseEventElement(XElement el, out ScheduledWeatherEvent ev, out string error)
        {
            ev = null;
            error = null;
            if (el == null)
            {
                error = "null element";
                return false;
            }

            string planet = GetTrimmedElement(el, "PlanetName");
            string weather = GetTrimmedElement(el, "WeatherSubtype");
            if (string.IsNullOrEmpty(planet))
            {
                error = "missing PlanetName";
                return false;
            }
            if (string.IsNullOrEmpty(weather))
            {
                error = "missing WeatherSubtype";
                return false;
            }

            var ci = CultureInfo.InvariantCulture;
            int id = 0;
            int.TryParse(GetTrimmedElement(el, "Id"), NumberStyles.Integer, ci, out id);

            ForecastClockMode clockMode = ForecastClockMode.Utc;
            string modeStr = GetTrimmedElement(el, "ClockMode");
            if (string.Equals(modeStr, "SimTime", StringComparison.OrdinalIgnoreCase) || modeStr == "1")
                clockMode = ForecastClockMode.SimTime;

            DateTime startUtc = DateTime.MinValue;
            string startUtcStr = GetTrimmedElement(el, "StartUtc");
            bool hasUtc = false;
            if (!string.IsNullOrEmpty(startUtcStr))
            {
                DateTime parsedUtc;
                if (DateTime.TryParse(startUtcStr, ci, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out parsedUtc))
                {
                    startUtc = ScheduledWeatherEvent.EnsureUtc(parsedUtc);
                    hasUtc = true;
                }
            }

            double startSimSec = 0.0;
            string startSimStr = GetTrimmedElement(el, "StartSimSec");
            bool hasSim = !string.IsNullOrEmpty(startSimStr)
                && double.TryParse(startSimStr, NumberStyles.Float, ci, out startSimSec)
                && CloudField.IsFiniteDouble(startSimSec)
                && Math.Abs(startSimSec) <= ScheduledWeatherEvent.MaxAllowedStartSimSec;

            if (clockMode == ForecastClockMode.Utc && !hasUtc)
            {
                error = "invalid or missing StartUtc";
                return false;
            }
            if (clockMode == ForecastClockMode.SimTime && !hasSim)
            {
                error = "invalid, missing, or out-of-range StartSimSec";
                return false;
            }
            if (!hasSim)
                startSimSec = 0.0;

            int durationSec = ScheduledWeatherEvent.DefaultDurationSec;
            int parsedDur;
            if (int.TryParse(GetTrimmedElement(el, "DurationSec"), NumberStyles.Integer, ci, out parsedDur))
                durationSec = ForecastScheduleParser.ClampDurationSec(parsedDur);

            float headingDeg = float.NaN;
            string headingStr = GetTrimmedElement(el, "HeadingDeg");
            if (!string.IsNullOrEmpty(headingStr))
            {
                float parsedHeading;
                if (ForecastScheduleParser.TryParseHeadingDeg(headingStr, out parsedHeading))
                    headingDeg = parsedHeading;
            }

            float radiusMeters = 0f;
            float parsedRadius;
            if (float.TryParse(GetTrimmedElement(el, "RadiusMeters"), NumberStyles.Float, ci, out parsedRadius)
                && CloudField.IsFiniteFloat(parsedRadius)
                && parsedRadius > 0f)
            {
                radiusMeters = parsedRadius;
            }

            bool hasTarget = ParseBoolOrDefault(GetTrimmedElement(el, "HasTargetPosition"), false);
            double tx = 0.0, ty = 0.0, tz = 0.0;
            bool okX = double.TryParse(GetTrimmedElement(el, "TargetX"), NumberStyles.Float, ci, out tx) && CloudField.IsFiniteDouble(tx);
            bool okY = double.TryParse(GetTrimmedElement(el, "TargetY"), NumberStyles.Float, ci, out ty) && CloudField.IsFiniteDouble(ty);
            bool okZ = double.TryParse(GetTrimmedElement(el, "TargetZ"), NumberStyles.Float, ci, out tz) && CloudField.IsFiniteDouble(tz);
            if (!okX || !okY || !okZ)
            {
                hasTarget = false;
                tx = ty = tz = 0.0;
            }

            XElement notesEl = el.Element("Notes");
            string notes = notesEl != null ? (notesEl.Value ?? string.Empty) : string.Empty;

            ev = new ScheduledWeatherEvent
            {
                Id = id,
                WorldId = GetTrimmedElement(el, "WorldId"),
                PlanetName = planet,
                WeatherSubtype = weather,
                ClockMode = clockMode,
                StartUtc = startUtc,
                StartSimSec = startSimSec,
                DurationSec = durationSec,
                HeadingDeg = headingDeg,
                RadiusMeters = radiusMeters,
                HasTargetPosition = hasTarget,
                TargetPosition = new Vector3D(tx, ty, tz),
                Notes = notes,
                Dispatched = ParseBoolOrDefault(GetTrimmedElement(el, "Dispatched"), false),
                Completed = ParseBoolOrDefault(GetTrimmedElement(el, "Completed"), false),
            };
            return true;
        }

        static string GetTrimmedElement(XElement parent, string name)
        {
            XElement child = parent.Element(name);
            return child != null && child.Value != null ? child.Value.Trim() : string.Empty;
        }

        static bool ParseBoolOrDefault(string s, bool fallback)
        {
            if (string.IsNullOrEmpty(s))
                return fallback;
            bool b;
            if (bool.TryParse(s, out b))
                return b;
            if (s == "1") return true;
            if (s == "0") return false;
            return fallback;
        }

        static void SafeLog(Action<string> log, string msg)
        {
            if (log != null)
            {
                try { log(msg); } catch { }
            }
        }
    }
}
