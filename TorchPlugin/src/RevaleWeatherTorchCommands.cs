using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Threading;
using Sandbox;
using Torch.API;
using Torch.Commands;
using Torch.Commands.Permissions;
using VRage.Game.ModAPI;
using VRageMath;

namespace Revale.Weather.Torch
{
    /// <summary>
    /// Torch server chat &amp; console commands under !rw for synoptic weather status,
    /// long-term forecasts, DNN/RP bulletin exports, persistent dual-clock RP schedules,
    /// and live synoptic / Aerodynamic Physics (571920453) wind-bridge toggles.
    /// </summary>
    [Category("rw")]
    public sealed class RevaleWeatherTorchCommands : CommandModule
    {
        const int GameThreadTimeoutMs = 10000;

        [Command("status", "Shows RevaleWeather synoptic scheduler, active weather spheres, scheduled queue, and Aero Wind Bridge status.")]
        [Permission(MyPromoteLevel.Moderator)]
        public void Status()
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                Respond("RevaleWeather: " + scheduler.GetStatusSummary()
                    + " | Optics=" + (plugin.Config.EnableLightOptics ? "ON" : "OFF")
                    + " (coneBase=" + plugin.Config.MaxSpotlightConeBaseRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m"
                    + ", maxDist=" + plugin.Config.MaxSpotlightDistanceMeters.ToString("0.#", CultureInfo.InvariantCulture) + "m"
                    + ", largeInterior=" + plugin.Config.MaxLargeInteriorLightRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m)");
            });
        }

        // Declared BEFORE ForecastExport so Torch's CommandTree adds the parent node [rw, forecast]
        // before attaching the child node [rw, forecast, export].
        [Command("forecast", "Shows combined [SCHEDULED] + [SYNOPTIC] weather forecast. Usage: !rw forecast [planet] [hours]")]
        [Permission(MyPromoteLevel.None)]
        public void Forecast()
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                if (!IsCallerModeratorOrConsole() && !plugin.Config.AllowPublicForecastCommand)
                {
                    Respond("RevaleWeather: public !rw forecast queries are disabled in server configuration.");
                    return;
                }

                Vector3D? callerPos = TryGetCallerPosition();
                string[] args = CopyArgs(Context != null ? Context.Args : null);
                string reply;
                scheduler.HandleForecastCommand(args, callerPos, allowExport: false, out reply);
                Respond(reply);
            });
        }

        [Command("forecast export", "Exports RP bulletin (.txt) and JSON (.json) forecast files. Usage: !rw forecast export [planet] [hours]")]
        [Permission(MyPromoteLevel.Admin)]
        public void ForecastExport()
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                Vector3D? callerPos = TryGetCallerPosition();
                string planetQuery;
                double hours;
                ParsePlanetAndHours(Context != null ? Context.Args : null, defaultHours: 24.0, out planetQuery, out hours);

                string txtPath;
                string jsonPath;
                string summaryOrError;
                bool ok = scheduler.ExportForecast(planetQuery, hours, callerPos, out txtPath, out jsonPath, out summaryOrError);
                if (ok)
                {
                    Respond("RevaleWeather: " + summaryOrError
                        + "\n  TXT: " + txtPath
                        + "\n  JSON: " + jsonPath);
                }
                else
                {
                    Respond("RevaleWeather: " + summaryOrError);
                }
            });
        }

        [Command("schedule add", "Queues a persistent UTC or sim-time RP weather event. Usage: !rw schedule add <planet> <weather> <when> [durationMin] [heading] [radiusKm] [notes...]")]
        [Permission(MyPromoteLevel.Admin)]
        public void ScheduleAdd()
        {
            ForwardScheduleSubcommand("add");
        }

        [Command("schedule list", "Lists queued scheduled weather events. Usage: !rw schedule list [planet]")]
        [Permission(MyPromoteLevel.Admin)]
        public void ScheduleList()
        {
            ForwardScheduleSubcommand("list");
        }

        [Command("schedule remove", "Removes a queued scheduled weather event by ID. Usage: !rw schedule remove <id>")]
        [Permission(MyPromoteLevel.Admin)]
        public void ScheduleRemove()
        {
            ForwardScheduleSubcommand("remove");
        }

        [Command("schedule clear", "Clears queued scheduled weather events (optionally for one planet). Usage: !rw schedule clear [planet]")]
        [Permission(MyPromoteLevel.Admin)]
        public void ScheduleClear()
        {
            ForwardScheduleSubcommand("clear");
        }

        [Command("schedule reload", "Reloads ForecastSchedule.xml from Torch storage.")]
        [Permission(MyPromoteLevel.Admin)]
        public void ScheduleReload()
        {
            ForwardScheduleSubcommand("reload");
        }

        [Command("toggle synoptic", "Toggles the synoptic weather scheduler on or off. Usage: !rw toggle synoptic [on|off]")]
        [Permission(MyPromoteLevel.Admin)]
        public void ToggleSynoptic()
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                bool? explicitVal;
                if (!TryParseOptionalBoolArg(Context != null ? Context.Args : null, out explicitVal))
                {
                    Respond("Usage: !rw toggle synoptic [on|off]");
                    return;
                }

                plugin.Config.EnableSynopticScheduler = explicitVal.HasValue
                    ? explicitVal.Value
                    : !plugin.Config.EnableSynopticScheduler;
                plugin.SaveConfig();
                scheduler.SyncConfigFlags(isServer: true);

                Respond("RevaleWeather: synoptic=" + (plugin.Config.EnableSynopticScheduler ? "ON" : "OFF")
                    + " | " + scheduler.GetStatusSummary());
            });
        }

        [Command("toggle aerobridge", "Toggles the Aerodynamic Physics (571920453) wind bridge on or off. Usage: !rw toggle aerobridge [on|off]")]
        [Permission(MyPromoteLevel.Admin)]
        public void ToggleAeroBridge()
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                bool? explicitVal;
                if (!TryParseOptionalBoolArg(Context != null ? Context.Args : null, out explicitVal))
                {
                    Respond("Usage: !rw toggle aerobridge [on|off]");
                    return;
                }

                plugin.Config.EnableAeroWindBridge = explicitVal.HasValue
                    ? explicitVal.Value
                    : !plugin.Config.EnableAeroWindBridge;
                plugin.SaveConfig();
                scheduler.SyncConfigFlags(isServer: true);

                Respond("RevaleWeather: aerobridge=" + (plugin.Config.EnableAeroWindBridge ? "ON" : "OFF")
                    + " | " + scheduler.GetStatusSummary());
            });
        }

        [Command("toggle optics", "Toggles physically based light optics on or off. Usage: !rw toggle optics [on|off]")]
        [Permission(MyPromoteLevel.Admin)]
        public void ToggleOptics()
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                bool? explicitVal;
                if (!TryParseOptionalBoolArg(Context != null ? Context.Args : null, out explicitVal))
                {
                    Respond("Usage: !rw toggle optics [on|off]");
                    return;
                }

                plugin.Config.EnableLightOptics = explicitVal.HasValue
                    ? explicitVal.Value
                    : !plugin.Config.EnableLightOptics;
                plugin.SaveConfig();
                LightOpticsHooks.UpdateConfig(plugin.Config);
                LightOpticsSync.BroadcastServerLimits(plugin.Config, reclampExistingBlocks: false);
                LightOpticsHooks.RefreshAllLoadedLights();

                Respond("RevaleWeather: optics=" + (plugin.Config.EnableLightOptics ? "ON" : "OFF")
                    + " | limits: coneBase=" + plugin.Config.MaxSpotlightConeBaseRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m"
                    + ", maxDist=" + plugin.Config.MaxSpotlightDistanceMeters.ToString("0.#", CultureInfo.InvariantCulture) + "m"
                    + ", largeInterior=" + plugin.Config.MaxLargeInteriorLightRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m");
            });
        }

        [Command("optics limits", "Views or updates server light optics range limits. Usage: !rw optics limits <maxBaseRadius> <maxDist> [maxLargeInteriorRadius]")]
        [Permission(MyPromoteLevel.Admin)]
        public void OpticsLimits()
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                List<string> args = Context != null ? Context.Args : null;
                if (args == null || args.Count == 0)
                {
                    Respond("RevaleWeather: optics=" + (plugin.Config.EnableLightOptics ? "ON" : "OFF")
                        + " | limits: coneBase=" + plugin.Config.MaxSpotlightConeBaseRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m [60..220]"
                        + ", maxDist=" + plugin.Config.MaxSpotlightDistanceMeters.ToString("0.#", CultureInfo.InvariantCulture) + "m [120..400]"
                        + ", largeInterior=" + plugin.Config.MaxLargeInteriorLightRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m [20..60]");
                    return;
                }

                if (args.Count < 2 || args.Count > 3)
                {
                    Respond("Usage: !rw optics limits <maxBaseRadius 60..220> <maxDist 120..400> [maxLargeInteriorRadius 20..60]");
                    return;
                }

                float maxBaseRadius;
                float maxDist;
                if (!TryParseFiniteFloat(args[0], out maxBaseRadius)
                    || !TryParseFiniteFloat(args[1], out maxDist))
                {
                    Respond("Usage: !rw optics limits <maxBaseRadius 60..220> <maxDist 120..400> [maxLargeInteriorRadius 20..60]");
                    return;
                }

                float maxLargeInterior = plugin.Config.MaxLargeInteriorLightRadius;
                if (args.Count == 3 && !TryParseFiniteFloat(args[2], out maxLargeInterior))
                {
                    Respond("Usage: !rw optics limits <maxBaseRadius 60..220> <maxDist 120..400> [maxLargeInteriorRadius 20..60]");
                    return;
                }

                plugin.Config.MaxSpotlightConeBaseRadius = ClampFloat(maxBaseRadius, 60f, 220f);
                plugin.Config.MaxSpotlightDistanceMeters = ClampFloat(maxDist, 120f, 400f);
                plugin.Config.MaxLargeInteriorLightRadius = ClampFloat(maxLargeInterior, 20f, 60f);
                plugin.SaveConfig();
                LightOpticsHooks.UpdateConfig(plugin.Config);
                LightOpticsSync.BroadcastServerLimits(plugin.Config, reclampExistingBlocks: true);
                LightOpticsHooks.RefreshAllLoadedLights();

                Respond("RevaleWeather: optics limits updated -> coneBase="
                    + plugin.Config.MaxSpotlightConeBaseRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m"
                    + ", maxDist=" + plugin.Config.MaxSpotlightDistanceMeters.ToString("0.#", CultureInfo.InvariantCulture) + "m"
                    + ", largeInterior=" + plugin.Config.MaxLargeInteriorLightRadius.ToString("0.#", CultureInfo.InvariantCulture) + "m");
            });
        }

        [Command("help", "Shows RevaleWeather Torch command usage.")]
        [Permission(MyPromoteLevel.None)]
        public void Help()
        {
            Respond(
                "RevaleWeather-Torch v" + RevaleWeatherTorchPlugin.PluginVersion + " commands:\n"
                + "  !rw status (Moderator) — synoptic scheduler, active spheres, schedule queue, AeroBridge & Optics status\n"
                + "  !rw forecast [planet] [hours=6] — combined [SCHEDULED] + [SYNOPTIC] forecast\n"
                + "  !rw forecast export [planet] [hours=24] (Admin) — export .txt RP bulletin & .json\n"
                + "  !rw schedule add <planet> <weather> <when> [durMin] [heading] [radiusKm] [notes...] (Admin)\n"
                + "  !rw schedule list [planet] | remove <id> | clear [planet] | reload (Admin)\n"
                + "  !rw toggle synoptic|aerobridge|optics [on|off] (Admin)\n"
                + "  !rw optics limits <maxBaseRadius> <maxDist> [maxLargeInteriorRadius] (Admin)\n"
                + "  !rw help — show this guide");
        }

        void ForwardScheduleSubcommand(string subcommand)
        {
            RevaleWeatherTorchPlugin plugin;
            SynopticWeatherScheduler scheduler;
            if (!TryGetPlugin(out plugin, out scheduler))
                return;

            ExecuteOnGameThread(() =>
            {
                Vector3D? callerPos = TryGetCallerPosition();
                string[] args = BuildSubArgs(subcommand, Context != null ? Context.Args : null);
                string reply;
                scheduler.HandleScheduleCommand(args, callerPos, out reply);
                Respond(reply);
            });
        }

        void ExecuteOnGameThread(Action action)
        {
            if (action == null)
                return;

            ITorchBase torch = Context != null ? Context.Torch : null;
            MySandboxGame game = MySandboxGame.Static;
            if (torch != null
                && torch.GameState == TorchGameState.Loaded
                && game != null
                && game.UpdateThread != null
                && Thread.CurrentThread != game.UpdateThread)
            {
                try
                {
                    torch.InvokeBlocking(action, GameThreadTimeoutMs);
                }
                catch (TimeoutException)
                {
                    Respond("RevaleWeather: timed out waiting for the server game thread.");
                }
                return;
            }

            action();
        }

        bool TryGetPlugin(out RevaleWeatherTorchPlugin plugin, out SynopticWeatherScheduler scheduler)
        {
            plugin = RevaleWeatherTorchPlugin.Instance
                ?? (Context != null ? Context.Plugin as RevaleWeatherTorchPlugin : null);
            scheduler = plugin != null ? plugin.Scheduler : null;
            if (plugin == null || scheduler == null)
            {
                Respond("RevaleWeather-Torch is not initialized.");
                return false;
            }
            return true;
        }

        bool IsCallerModeratorOrConsole()
        {
            if (Context == null || Context.SentBySelf || Context is ConsoleCommandContext)
                return true;

            IMyPlayer player = TryGetCallerPlayer();
            return player != null && player.PromoteLevel >= MyPromoteLevel.Moderator;
        }

        IMyPlayer TryGetCallerPlayer()
        {
            if (Context == null || Context.SentBySelf || Context is ConsoleCommandContext)
                return null;

            try
            {
                if (Context.Torch == null
                    || Context.Torch.CurrentSession == null
                    || Context.Torch.CurrentSession.KeenSession == null)
                {
                    return null;
                }
                return Context.Player;
            }
            catch
            {
                return null;
            }
        }

        Vector3D? TryGetCallerPosition()
        {
            IMyPlayer player = TryGetCallerPlayer();
            if (player == null)
                return null;

            try
            {
                Vector3D pos = player.GetPosition();
                if (IsFinite(pos) && pos != Vector3D.Zero)
                    return pos;
            }
            catch
            {
            }
            return null;
        }

        void Respond(string message)
        {
            if (Context == null || string.IsNullOrEmpty(message))
                return;
            Context.Respond(message, "RevaleWeather");
        }

        static string[] CopyArgs(List<string> args)
        {
            if (args == null || args.Count == 0)
                return new string[0];
            return args.ToArray();
        }

        static string[] BuildSubArgs(string subcommand, List<string> args)
        {
            int count = args != null ? args.Count : 0;
            var result = new string[count + 1];
            result[0] = subcommand;
            for (int i = 0; i < count; i++)
                result[i + 1] = args[i];
            return result;
        }

        static void ParsePlanetAndHours(List<string> args, double defaultHours, out string planetQuery, out double hours)
        {
            planetQuery = null;
            hours = defaultHours;

            if (args == null || args.Count == 0)
                return;

            double maybeHours;
            if (args.Count == 1 && TryParseHoursToken(args[0], out maybeHours))
            {
                hours = maybeHours;
                return;
            }

            int endPlanet = args.Count;
            if (args.Count >= 2 && TryParseHoursToken(args[args.Count - 1], out maybeHours))
            {
                hours = maybeHours;
                endPlanet = args.Count - 1;
            }

            var sb = new StringBuilder();
            for (int i = 0; i < endPlanet; i++)
            {
                if (i > 0) sb.Append(' ');
                sb.Append(args[i]);
            }
            string candidate = sb.ToString().Trim();
            if (candidate.Length > 0)
                planetQuery = candidate;
        }

        static bool TryParseHoursToken(string token, out double hours)
        {
            hours = 0.0;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            string s = token.Trim().ToLowerInvariant();
            if (s.EndsWith("h", StringComparison.Ordinal))
                s = s.Substring(0, s.Length - 1);

            return double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out hours)
                && IsFinite(hours)
                && hours > 0.0;
        }

        static bool IsFinite(double v)
        {
            return !double.IsNaN(v) && !double.IsInfinity(v);
        }

        static bool IsFinite(Vector3D v)
        {
            return IsFinite(v.X) && IsFinite(v.Y) && IsFinite(v.Z);
        }

        static bool TryParseOptionalBoolArg(List<string> args, out bool? parsed)
        {
            parsed = null;
            if (args == null || args.Count == 0)
                return true;

            string token = (args[0] ?? string.Empty).Trim().ToLowerInvariant();
            if (token == "on" || token == "1" || token == "true")
            {
                parsed = true;
                return true;
            }
            if (token == "off" || token == "0" || token == "false")
            {
                parsed = false;
                return true;
            }
            return false;
        }

        static bool TryParseFiniteFloat(string token, out float value)
        {
            value = 0f;
            if (string.IsNullOrWhiteSpace(token))
                return false;

            return float.TryParse(token.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out value)
                && !float.IsNaN(value)
                && !float.IsInfinity(value);
        }

        static float ClampFloat(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
