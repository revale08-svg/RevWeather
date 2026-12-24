using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Revale.Weather
{
    /// <summary>
    /// Snapshot of live runtime telemetry formatted by /rw status (and /wc status).
    /// Pure value type so ChatCommands compiles and tests cleanly under WEATHER_NO_GAME.
    /// </summary>
    public struct ChatStatusInfo
    {
        /// <summary>Wave 4E terrain stencil tagger + shore coat diagnostics (null/empty = not reported).</summary>
        public string StencilTagStatus;
        public WeatherArchetype ActiveArchetype;
        public string LiveWeatherName;
        public bool IsManualOverride;
        public bool DisallowManualWeatherPreview;
        public float Intensity;

        public CameraShelterState ShelterState;
        public bool HelmetEnabled;
        public bool IsFirstPerson;
        public bool InClosedCockpit;

        public bool SuppressParticles;
        public bool SuppressFog;
        public bool SuppressLightning;
        public bool SuppressAudio;
        public bool SuppressClouds;
        public bool SuppressSun;
        public bool GlassEnabled;
        public bool VisorEnabled;
        public bool SpotlightsEnabled;
        public bool LightOpticsEnabled;
        public int MaxVisibleSpotlights;
        public int MaxShadowedSpotlights;
        public bool SynopticActive;
        public bool AeroBridgeActive;
        /// <summary>0..1 reentry plasma level of the local cockpit (SonicBoomCore.LocalCockpitPlasma01); shown as Plasma=0.00 in /rw status.</summary>
        public float LocalCockpitPlasma01;

        public bool HasCloudRegime;
        public SynopticRegime CloudRegime;
        public float CloudBaseCoverage;

        public double CoatGpuMs;
        public double FogGpuMs;
        public double PrecipGpuMs;
        public double LightGpuMs;
        public double CloudGpuMs;
        public double VisorGpuMs;
        public double LightsGpuMs;
        public double AuroraGpuMs;
        public double AeroGpuMs;
        public double ImprintsGpuMs;
        public double KickGpuMs;
        public double TotalGpuMs;

        public bool CombinedTripped;
        public bool CoatTripped;
        public bool FogTripped;
        public bool PrecipTripped;
        public bool LightTripped;
        public bool CloudTripped;
        public bool VisorTripped;
        public bool LightsTripped;
        public bool AuroraTripped;
        public bool AeroTripped;
        public bool ImprintsTripped;
        public bool KickTripped;
        public bool SuppressVanillaTrails;
        public bool SuppressVanillaKickDust;
        public int ActiveBattleDecals;
        public int ActiveKickParticles;
        public bool HasAtlasContent;
        public string InitError;

        public QualityPreset Quality;
        public bool HasQuality;
        public long PreGlassSplits;
        public bool HasPreGlassSplitInfo;
    }

    /// <summary>
    /// Pure chat command parser &amp; dispatcher for /rw, /revaleweather, /wc, and /weathercoat.
    /// Preserves legacy /wc command compatibility while adding unified Milestone 1 controls.
    /// </summary>
    public static class ChatCommands
    {
        /// <summary>
        /// Optional server/host command callback for /rw forecast ... and /rw schedule ...
        /// Receives the subcommand ("forecast" or "schedule") and quote-aware argument tokens.
        /// </summary>
        public delegate string ServerCommandHandler(string command, string[] args);

        public static bool TryHandle(
            string messageText,
            WeatherConfig cfg,
            WeatherDriver driver,
            ChatStatusInfo status,
            out string reply,
            out bool configChanged,
            out bool resetCutoffs)
        {
            return TryHandle(messageText, cfg, driver, status, null, out reply, out configChanged, out resetCutoffs);
        }

        public static bool TryHandle(
            string messageText,
            WeatherConfig cfg,
            WeatherDriver driver,
            ChatStatusInfo status,
            ServerCommandHandler serverHandler,
            out string reply,
            out bool configChanged,
            out bool resetCutoffs)
        {
            reply = null;
            configChanged = false;
            resetCutoffs = false;

            if (string.IsNullOrWhiteSpace(messageText) || cfg == null || driver == null)
                return false;

            string trimmed = messageText.Trim();
            string rest;
            if (!TryExtractCommandBody(trimmed, out rest))
                return false;

            if (rest.Length == 0)
            {
                reply = HelpText();
                return true;
            }

            string[] parts = TokenizeCommandArgs(rest);
            if (parts.Length == 0)
            {
                reply = HelpText();
                return true;
            }
            string cmd = parts[0].ToLowerInvariant();
            float argVal = 1.0f;
            bool hasNum = parts.Length >= 2
                && float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out argVal)
                && !float.IsNaN(argVal)
                && !float.IsInfinity(argVal);

            switch (cmd)
            {
                case "status":
                    reply = FormatStatus(status, cfg);
                    return true;

                case "auto":
                    driver.ClearOverride();
                    driver.DebugMode = DebugOverlayMode.Off;
                    cfg.CloudRegimeOverride = -1;
                    cfg.AuroraOverride = -1.0f;
                    cfg.AuroraLocalPreview = false;
                    reply = "RevaleWeather: AUTO (following live SE weather, sky regime & polar aurora)";
                    return true;

                case "clear":
                case "dry":
                    driver.ClearOverride();
                    driver.ResetAccumulation();
                    driver.DebugMode = DebugOverlayMode.Off;
                    cfg.CloudRegimeOverride = (int)SynopticRegime.Clear;
                    reply = "RevaleWeather: CLEAR (override cleared, accumulation reset, sky regime forced CLEAR; /rw auto restores)";
                    return true;

                case "regime":
                case "sky":
                    return HandleRegime(parts, cfg, out reply);

                case "on":
                    configChanged = SetActiveLayers(cfg, true);
                    reply = "RevaleWeather: weather & cloud layers ENABLED";
                    return true;

                case "off":
                    configChanged = SetActiveLayers(cfg, false);
                    reply = "RevaleWeather: weather & cloud layers DISABLED (vanilla restored)";
                    return true;

                case "toggle":
                    return HandleToggle(parts, cfg, out reply, out configChanged, ref resetCutoffs);

                case "quality":
                    return HandleQuality(parts, cfg, out reply, out configChanged);

                case "debug":
                    return HandleDebug(parts, cfg, driver, out reply, out configChanged);

                case "forecast":
                case "schedule":
                {
                    if (serverHandler != null)
                    {
                        var args = new string[parts.Length - 1];
                        if (args.Length > 0)
                            Array.Copy(parts, 1, args, 0, args.Length);
                        string res = serverHandler(cmd, args);
                        reply = string.IsNullOrEmpty(res)
                            ? ("RevaleWeather: /rw " + cmd + " completed.")
                            : res;
                        return true;
                    }

                    reply = "RevaleWeather: /rw " + cmd + " requires a singleplayer/listen host session (or Torch !rw " + cmd + " on dedicated servers).";
                    return true;
                }

                case "meteorpreview":
                case "bolide":
                    if (!cfg.EnableMeteorFx) { cfg.EnableMeteorFx = true; configChanged = true; }
                    driver.RequestMeteorPreview();
                    reply = "RevaleWeather: meteor bolide preview launched ~1.4 km ahead (visual only: no MyMeteor entity, no damage, ~5 s)";
                    return true;

                case "aurora":
                    return HandleAurora(parts, cfg, out reply, out configChanged);

                case "mach":
                    return HandleMach(parts, cfg, out reply, out configChanged);

                case "cutoff":
                case "gpucutoff":
                    return HandleCutoff(parts, cfg, out reply, out configChanged, ref resetCutoffs);

                case "bloom":
                    return HandleBloom(parts, cfg, out reply, out configChanged);

                case "sonicpreview":
                case "boompreview":
                    if (!cfg.EnableSonicBooms) { cfg.EnableSonicBooms = true; configChanged = true; }
                    driver.RequestSonicPreview();
                    reply = "RevaleWeather: transonic flyby preview launched ~160 m ahead (visual vapor collar + retarded sonic boom, ~4 s)";
                    return true;

                case "plasmapreview":
                case "reentrypreview":
                    if (!cfg.EnableReentryPlasma) { cfg.EnableReentryPlasma = true; configChanged = true; }
                    driver.RequestPlasmaPreview();
                    reply = "RevaleWeather: reentry plasma flyby preview launched ~150 m ahead (bow-shock sheath + ionized wake + cockpit glow, ~4 s)";
                    return true;

                case "imprintpreview":
                case "trackpreview":
                    if (!cfg.EnableImprints) { cfg.EnableImprints = true; configChanged = true; }
                    if (!cfg.EnableBattleWear) { cfg.EnableBattleWear = true; configChanged = true; }
                    if (!cfg.EnableKickDust) { cfg.EnableKickDust = true; configChanged = true; }
                    driver.RequestImprintPreview();
                    reply = "RevaleWeather: BT-3 imprint preview (tire tracks, footprints, thruster scorch, hull crater + kick dust ahead of camera)";
                    return true;

                case "clearimprints":
                    driver.RequestImprintsClear();
                    reply = "RevaleWeather: toroidal imprint atlas, grid battle wear, and kick particles cleared";
                    return true;

                case "imprints":
                    if (parts.Length >= 2 && parts[1].Equals("clear", StringComparison.OrdinalIgnoreCase))
                    {
                        driver.RequestImprintsClear();
                        reply = "RevaleWeather: toroidal imprint atlas, grid battle wear, and kick particles cleared";
                        return true;
                    }
                    reply = "Usage: /rw imprints clear";
                    return true;

                case "reset":
                    resetCutoffs = true;
                    reply = "RevaleWeather: GPU safety cutoffs reset";
                    return true;

                case "help":
                case "?":
                    reply = HelpText();
                    return true;

                // Legacy /wc channel overrides for fine-tuning coating
                case "wet":
                    if (!hasNum) { reply = "Usage: /rw wet <0..1>"; return true; }
                    if (!cfg.EnableCoating) { cfg.EnableCoating = true; configChanged = true; }
                    driver.SetChannelOverrides(Clamp01(argVal), null, null);
                    reply = "RevaleWeather: Wet=" + Clamp01(argVal).ToString("0.00", CultureInfo.InvariantCulture);
                    return true;

                case "puddle":
                    if (!hasNum) { reply = "Usage: /rw puddle <0..1>"; return true; }
                    if (!cfg.EnableCoating) { cfg.EnableCoating = true; configChanged = true; }
                    driver.SetChannelOverrides(null, Clamp01(argVal), null);
                    reply = "RevaleWeather: Puddle=" + Clamp01(argVal).ToString("0.00", CultureInfo.InvariantCulture);
                    return true;

                case "ripple":
                    if (!hasNum) { reply = "Usage: /rw ripple <0..1>"; return true; }
                    if (!cfg.EnableCoating) { cfg.EnableCoating = true; configChanged = true; }
                    driver.SetChannelOverrides(null, null, Clamp01(argVal));
                    reply = "RevaleWeather: Ripple=" + Clamp01(argVal).ToString("0.00", CultureInfo.InvariantCulture);
                    return true;

                case "wall":
                    if (!hasNum) { reply = "Usage: /rw wall <0..1>"; return true; }
                    if (!cfg.EnableCoating) { cfg.EnableCoating = true; configChanged = true; }
                    driver.SetChannelOverrides(null, null, null, Clamp01(argVal));
                    reply = "RevaleWeather: Wall=" + Clamp01(argVal).ToString("0.00", CultureInfo.InvariantCulture);
                    return true;
                default:
                {
                    WeatherArchetype archetype;
                    if (TryParseArchetype(cmd, out archetype))
                    {
                        if (status.DisallowManualWeatherPreview)
                        {
                            reply = "RevaleWeather: manual weather previews are disabled for non-admin multiplayer clients.";
                            return true;
                        }
                        float intensity = Clamp01(hasNum ? argVal : 1.0f);
                        configChanged = EnsureRelevantLayersEnabled(cfg, archetype);
                        driver.SetManualOverride(archetype, intensity);
                        reply = "RevaleWeather: manual " + archetype + " (" + intensity.ToString("0.00", CultureInfo.InvariantCulture) + ")";
                        return true;
                    }

                    reply = HelpText();
                    return true;
                }
            }
        }

        static bool TryExtractCommandBody(string trimmed, out string rest)
        {
            rest = null;
            string lower = trimmed.ToLowerInvariant();
            string[] prefixes = { "/rw", "/revaleweather", "/wc", "/weathercoat" };
            for (int i = 0; i < prefixes.Length; i++)
            {
                string p = prefixes[i];
                if (lower == p)
                {
                    rest = string.Empty;
                    return true;
                }
                if (lower.Length > p.Length && lower.StartsWith(p, StringComparison.Ordinal))
                {
                    char next = lower[p.Length];
                    if (next == ' ' || next == '\t')
                    {
                        rest = trimmed.Substring(p.Length).Trim();
                        return true;
                    }
                }
            }
            return false;
        }

        static bool TryParseArchetype(string token, out WeatherArchetype archetype)
        {
            switch (token)
            {
                case "rain":
                    archetype = WeatherArchetype.Rain;
                    return true;
                case "thunder":
                case "thunderstorm":
                case "storm":
                    archetype = WeatherArchetype.Thunderstorm;
                    return true;
                case "snow":
                    archetype = WeatherArchetype.Snow;
                    return true;
                case "blizzard":
                    archetype = WeatherArchetype.Blizzard;
                    return true;
                case "hail":
                case "hailstorm":
                    archetype = WeatherArchetype.Hail;
                    return true;
                case "dust":
                    archetype = WeatherArchetype.Dust;
                    return true;
                case "sand":
                case "sandstorm":
                    archetype = WeatherArchetype.Sandstorm;
                    return true;
                case "ash":
                case "volcanicash":
                    archetype = WeatherArchetype.VolcanicAsh;
                    return true;
                case "fog":
                    archetype = WeatherArchetype.Fog;
                    return true;
                case "spores":
                case "spore":
                case "alienspores":
                    archetype = WeatherArchetype.AlienSpores;
                    return true;
                case "electric":
                case "electricstorm":
                    archetype = WeatherArchetype.ElectricStorm;
                    return true;
                default:
                    archetype = WeatherArchetype.Clear;
                    return false;
            }
        }

        static bool EnsureRelevantLayersEnabled(WeatherConfig cfg, WeatherArchetype archetype)
        {
            bool changed = false;

            if (WeatherArchetypes.ToCoatingKind(archetype) != CoatingKind.None && !cfg.EnableCoating)
            {
                cfg.EnableCoating = true;
                changed = true;
            }

            if (archetype != WeatherArchetype.Clear && archetype != WeatherArchetype.WindOnly)
            {
                if (!cfg.EnableFog)
                {
                    cfg.EnableFog = true;
                    changed = true;
                }
            }

            if (archetype != WeatherArchetype.Clear
                && archetype != WeatherArchetype.Fog
                && archetype != WeatherArchetype.WindOnly)
            {
                if (!cfg.EnablePrecipitation)
                {
                    cfg.EnablePrecipitation = true;
                    changed = true;
                }
                if (!cfg.EnableWorldGlass)
                {
                    cfg.EnableWorldGlass = true;
                    changed = true;
                }
                if (!cfg.EnableVisor)
                {
                    cfg.EnableVisor = true;
                    changed = true;
                }
            }

            if ((archetype == WeatherArchetype.Thunderstorm || archetype == WeatherArchetype.ElectricStorm)
                && !cfg.EnableLightning)
            {
                cfg.EnableLightning = true;
                changed = true;
            }

            return changed;
        }

        static bool SetActiveLayers(WeatherConfig cfg, bool enabled)
        {
            bool changed = cfg.EnableCoating != enabled
                || cfg.EnableFog != enabled
                || cfg.EnablePrecipitation != enabled
                || cfg.EnableLightning != enabled
                || cfg.EnableAudio != enabled
                || cfg.EnableClouds != enabled
                || cfg.EnableSun != enabled
                || cfg.EnableWorldGlass != enabled
                || cfg.EnableVisor != enabled
                || cfg.EnableSpotlights != enabled
                || cfg.EnableRealisticTemperature != enabled
                || cfg.EnableRainbow != enabled
                || cfg.EnableMeteorFx != enabled
                || cfg.EnableAurora != enabled
                || cfg.EnableSonicBooms != enabled
                || cfg.EnableReentryPlasma != enabled
                || cfg.EnableImprints != enabled
                || cfg.EnableBattleWear != enabled
                || cfg.EnableKickDust != enabled;

            cfg.EnableCoating = enabled;
            cfg.EnableFog = enabled;
            cfg.EnablePrecipitation = enabled;
            cfg.EnableLightning = enabled;
            cfg.EnableAudio = enabled;
            cfg.EnableClouds = enabled;
            cfg.EnableSun = enabled;
            cfg.EnableWorldGlass = enabled;
            cfg.EnableVisor = enabled;
            cfg.EnableSpotlights = enabled;
            cfg.EnableRealisticTemperature = enabled;
            cfg.EnableRainbow = enabled;
            cfg.EnableMeteorFx = enabled;
            cfg.EnableAurora = enabled;
            cfg.EnableSonicBooms = enabled;
            cfg.EnableReentryPlasma = enabled;
            cfg.EnableImprints = enabled;
            cfg.EnableBattleWear = enabled;
            cfg.EnableKickDust = enabled;
            return changed;
        }

        static bool HandleToggle(string[] parts, WeatherConfig cfg, out string reply, out bool configChanged, ref bool resetCutoffs)
        {
            configChanged = false;
            if (parts.Length < 2)
            {
                reply = "Usage: /rw toggle <coating|fog|precip|lightning|audio|clouds|sun|glass|visor|lights|optics|temp|rainbow|meteors|aurora|sonic|sonicsilence|synoptic|aerobridge|plasma|imprints|battlewear|kickdust|vanillatrails|vanilladust|lensdirt|cutoff|all> [on|off]";
                return true;
            }

            string target = parts[1].ToLowerInvariant();
            bool? explicitVal = null;
            if (parts.Length >= 3)
            {
                string v = parts[2].ToLowerInvariant();
                if (v == "on" || v == "1" || v == "true")
                    explicitVal = true;
                else if (v == "off" || v == "0" || v == "false")
                    explicitVal = false;
                else
                {
                    reply = "Usage: /rw toggle <layer|cutoff|all> [on|off]";
                    return true;
                }
            }

            switch (target)
            {
                case "temp":
                case "temperature":
                case "envtemp":
                    cfg.EnableRealisticTemperature = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableRealisticTemperature;
                    configChanged = true;
                    reply = "RevaleWeather: Temp=" + OnOff(cfg.EnableRealisticTemperature);
                    return true;

                case "coating":
                case "coat":
                    cfg.EnableCoating = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableCoating;
                    configChanged = true;
                    reply = "RevaleWeather: coating=" + OnOff(cfg.EnableCoating);
                    return true;

                case "fog":
                    cfg.EnableFog = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableFog;
                    configChanged = true;
                    reply = "RevaleWeather: fog=" + OnOff(cfg.EnableFog);
                    return true;

                case "precip":
                case "precipitation":
                    cfg.EnablePrecipitation = explicitVal.HasValue ? explicitVal.Value : !cfg.EnablePrecipitation;
                    configChanged = true;
                    reply = "RevaleWeather: precip=" + OnOff(cfg.EnablePrecipitation);
                    return true;

                case "lightning":
                case "light":
                    cfg.EnableLightning = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableLightning;
                    configChanged = true;
                    reply = "RevaleWeather: lightning=" + OnOff(cfg.EnableLightning);
                    return true;

                case "audio":
                case "sound":
                    cfg.EnableAudio = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableAudio;
                    configChanged = true;
                    reply = "RevaleWeather: audio=" + OnOff(cfg.EnableAudio);
                    return true;

                case "clouds":
                case "cloud":
                    cfg.EnableClouds = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableClouds;
                    configChanged = true;
                    reply = "RevaleWeather: clouds=" + OnOff(cfg.EnableClouds);
                    return true;

                case "sun":
                    cfg.EnableSun = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableSun;
                    configChanged = true;
                    reply = "RevaleWeather: sun=" + OnOff(cfg.EnableSun);
                    return true;

                case "glass":
                case "worldglass":
                    cfg.EnableWorldGlass = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableWorldGlass;
                    configChanged = true;
                    reply = "RevaleWeather: glass=" + OnOff(cfg.EnableWorldGlass);
                    return true;

                case "visor":
                    cfg.EnableVisor = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableVisor;
                    configChanged = true;
                    reply = "RevaleWeather: visor=" + OnOff(cfg.EnableVisor);
                    return true;

                case "lights":
                case "spotlights":
                case "spotlight":
                    cfg.EnableSpotlights = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableSpotlights;
                    configChanged = true;
                    reply = "RevaleWeather: lights=" + OnOff(cfg.EnableSpotlights);
                    return true;

                case "optics":
                case "lightoptics":
                    cfg.EnableLightOptics = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableLightOptics;
                    configChanged = true;
                    reply = "RevaleWeather: optics=" + OnOff(cfg.EnableLightOptics);
                    return true;

                case "synoptic":
                case "scheduler":
                    cfg.EnableSynopticScheduler = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableSynopticScheduler;
                    configChanged = true;
                    reply = "RevaleWeather: synoptic=" + OnOff(cfg.EnableSynopticScheduler);
                    return true;

                case "rainbow":
                case "rainbows":
                    cfg.EnableRainbow = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableRainbow;
                    configChanged = true;
                    reply = "RevaleWeather: rainbow=" + OnOff(cfg.EnableRainbow);
                    return true;

                case "meteors":
                case "meteor":
                case "meteorfx":
                    cfg.EnableMeteorFx = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableMeteorFx;
                    configChanged = true;
                    reply = "RevaleWeather: meteors=" + OnOff(cfg.EnableMeteorFx);
                    return true;

                case "aurora":
                case "auroras":
                    cfg.EnableAurora = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableAurora;
                    configChanged = true;
                    reply = "RevaleWeather: aurora=" + OnOff(cfg.EnableAurora);
                    return true;

                case "sonic":
                case "sonicbooms":
                case "sonicboom":
                case "boom":
                case "booms":
                case "mach":
                    cfg.EnableSonicBooms = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableSonicBooms;
                    configChanged = true;
                    reply = "RevaleWeather: sonic=" + OnOff(cfg.EnableSonicBooms)
                        + " (Mach1=" + cfg.SonicMach1Mps.ToString("0.#", CultureInfo.InvariantCulture) + " m/s)";
                    return true;

                case "plasma":
                case "reentry":
                case "reentryplasma":
                    cfg.EnableReentryPlasma = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableReentryPlasma;
                    configChanged = true;
                    reply = "RevaleWeather: plasma=" + OnOff(cfg.EnableReentryPlasma);
                    return true;

                case "sonicsilence":
                case "sonicapproachsilence":
                case "approachsilence":
                    cfg.EnableSonicApproachSilence = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableSonicApproachSilence;
                    configChanged = true;
                    reply = "RevaleWeather: sonicsilence=" + OnOff(cfg.EnableSonicApproachSilence)
                        + " (external supersonic approaches mute their thrusters until the boom arrives; sonic must be on)";
                    return true;

                case "aerobridge":
                case "aero":
                case "wind":
                    cfg.EnableAeroWindBridge = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableAeroWindBridge;
                    configChanged = true;
                    reply = "RevaleWeather: aerobridge=" + OnOff(cfg.EnableAeroWindBridge);
                    return true;

                case "imprints":
                case "imprint":
                case "tracks":
                    cfg.EnableImprints = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableImprints;
                    configChanged = true;
                    reply = "RevaleWeather: imprints=" + OnOff(cfg.EnableImprints);
                    return true;

                case "battlewear":
                case "wear":
                case "scorch":
                    cfg.EnableBattleWear = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableBattleWear;
                    configChanged = true;
                    reply = "RevaleWeather: battlewear=" + OnOff(cfg.EnableBattleWear);
                    return true;

                case "kickdust":
                case "kick":
                case "dust":
                    cfg.EnableKickDust = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableKickDust;
                    configChanged = true;
                    reply = "RevaleWeather: kickdust=" + OnOff(cfg.EnableKickDust);
                    return true;

                case "vanillatrails":
                case "vanillatrail":
                    cfg.SuppressVanillaTrails = explicitVal.HasValue ? explicitVal.Value : !cfg.SuppressVanillaTrails;
                    configChanged = true;
                    reply = "RevaleWeather: vanillatrails suppress=" + OnOff(cfg.SuppressVanillaTrails);
                    return true;

                case "vanilladust":
                case "vanillakick":
                    cfg.SuppressVanillaKickDust = explicitVal.HasValue ? explicitVal.Value : !cfg.SuppressVanillaKickDust;
                    configChanged = true;
                    reply = "RevaleWeather: vanilladust suppress=" + OnOff(cfg.SuppressVanillaKickDust);
                    return true;

                case "lensdirt":
                case "openvisorlensdirt":
                case "openlensdirt":
                    cfg.SuppressOpenVisorLensDirt = explicitVal.HasValue ? explicitVal.Value : !cfg.SuppressOpenVisorLensDirt;
                    configChanged = true;
                    reply = "RevaleWeather: open-visor lens dirt suppress=" + OnOff(cfg.SuppressOpenVisorLensDirt)
                        + " (off=always allow vanilla BloomDirtRatio)";
                    return true;

                case "cutoff":
                case "gpucutoff":
                case "safetycutoff":
                case "safety":
                    cfg.EnableGpuSafetyCutoff = explicitVal.HasValue ? explicitVal.Value : !cfg.EnableGpuSafetyCutoff;
                    configChanged = true;
                    if (!cfg.EnableGpuSafetyCutoff)
                        resetCutoffs = true;
                    reply = "RevaleWeather: GPU safety cutoff=" + OnOff(cfg.EnableGpuSafetyCutoff)
                        + " (threshold=" + cfg.GpuSafetyMs.ToString("0.0", CultureInfo.InvariantCulture) + "ms, manual opt-in)";
                    return true;

                case "all":
                {
                    bool next = explicitVal.HasValue ? explicitVal.Value : !(cfg.AnyLayerEnabled || cfg.EnableLightOptics);
                    cfg.SetAllLayers(next);
                    cfg.EnableLightOptics = next;
                    configChanged = true;
                    reply = "RevaleWeather: all layers=" + OnOff(next);
                    return true;
                }

                default:
                    reply = "Unknown layer '" + parts[1] + "'. Valid: coating|fog|precip|lightning|audio|clouds|sun|glass|visor|lights|optics|temp|rainbow|meteors|aurora|sonic|sonicsilence|synoptic|aerobridge|plasma|imprints|battlewear|kickdust|vanillatrails|vanilladust|lensdirt|cutoff|all";
                    return true;
            }
        }

        static bool HandleQuality(string[] parts, WeatherConfig cfg, out string reply, out bool configChanged)
        {
            configChanged = false;
            if (parts.Length < 2)
            {
                reply = "RevaleWeather: quality=" + cfg.Quality + " (valid: low|balanced|high)";
                return true;
            }

            switch (parts[1].ToLowerInvariant())
            {
                case "low":
                    cfg.Quality = QualityPreset.Low;
                    configChanged = true;
                    reply = "RevaleWeather: quality=Low";
                    return true;

                case "balanced":
                case "med":
                case "medium":
                    cfg.Quality = QualityPreset.Balanced;
                    configChanged = true;
                    reply = "RevaleWeather: quality=Balanced";
                    return true;

                case "high":
                    cfg.Quality = QualityPreset.High;
                    configChanged = true;
                    reply = "RevaleWeather: quality=High";
                    return true;

                default:
                    reply = "Usage: /rw quality <low|balanced|high>";
                    return true;
            }
        }

        static bool HandleDebug(string[] parts, WeatherConfig cfg, WeatherDriver driver, out string reply, out bool configChanged)
        {
            configChanged = false;
            string mode = parts.Length >= 2 ? parts[1].ToLowerInvariant() : "off";
            switch (mode)
            {
                case "off": case "0": driver.DebugMode = DebugOverlayMode.Off; break;
                case "shelter": case "1": driver.DebugMode = DebugOverlayMode.Shelter; break;
                case "room": case "2": driver.DebugMode = DebugOverlayMode.Room; break;
                case "roof": case "3": driver.DebugMode = DebugOverlayMode.Roof; break;
                case "puddle": case "4": driver.DebugMode = DebugOverlayMode.Puddle; break;
                case "wet": case "5": driver.DebugMode = DebugOverlayMode.Wet; break;
                case "snow": case "6": driver.DebugMode = DebugOverlayMode.Snow; break;
                case "normal": case "7": driver.DebugMode = DebugOverlayMode.Normal; break;
                case "fog": case "8": driver.DebugMode = DebugOverlayMode.Fog; break;
                case "precip": case "9": driver.DebugMode = DebugOverlayMode.Precip; break;
                case "clouds": case "cloud": case "10": driver.DebugMode = DebugOverlayMode.Clouds; break;
                case "glass": case "worldglass": case "11": driver.DebugMode = DebugOverlayMode.Glass; break;
                case "lights": case "spotlights": case "spotlight": case "12": driver.DebugMode = DebugOverlayMode.Lights; break;
                case "imprints": case "imprint": case "tracks": case "13":
                    driver.DebugMode = DebugOverlayMode.Imprints;
                    if (!cfg.EnableImprints) { cfg.EnableImprints = true; configChanged = true; }
                    break;
                default:
                    reply = "Debug modes: off|shelter|room|roof|puddle|wet|snow|normal|fog|precip|clouds|glass|lights|imprints";
                    return true;
            }

            if (driver.DebugMode == DebugOverlayMode.Fog)
            {
                if (!cfg.EnableFog) { cfg.EnableFog = true; configChanged = true; }
            }
            else if (driver.DebugMode == DebugOverlayMode.Precip)
            {
                if (!cfg.EnablePrecipitation) { cfg.EnablePrecipitation = true; configChanged = true; }
            }
            else if (driver.DebugMode == DebugOverlayMode.Clouds)
            {
                if (!cfg.EnableClouds) { cfg.EnableClouds = true; configChanged = true; }
            }
            else if (driver.DebugMode == DebugOverlayMode.Glass)
            {
                if (!cfg.EnableWorldGlass) { cfg.EnableWorldGlass = true; configChanged = true; }
            }
            else if (driver.DebugMode == DebugOverlayMode.Lights)
            {
                if (!cfg.EnableSpotlights) { cfg.EnableSpotlights = true; configChanged = true; }
            }
            else if (driver.DebugMode == DebugOverlayMode.Imprints)
            {
                if (!cfg.EnableCoating) { cfg.EnableCoating = true; configChanged = true; }
                if (!cfg.EnableImprints) { cfg.EnableImprints = true; configChanged = true; }
            }
            else if (driver.DebugMode != DebugOverlayMode.Off)
            {
                if (!cfg.EnableCoating) { cfg.EnableCoating = true; configChanged = true; }
            }

            reply = "RevaleWeather: debug=" + driver.DebugMode;
            return true;
        }

        public static string FormatStatus(ChatStatusInfo s, WeatherConfig cfg)
        {
            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder(256);

            string mode = s.IsManualOverride
                ? "MANUAL"
                : ("AUTO(" + (string.IsNullOrEmpty(s.LiveWeatherName) ? "Clear" : s.LiveWeatherName) + ")");

            string visorState = s.InClosedCockpit
                ? "Cockpit"
                : ((s.HelmetEnabled ? "HelmetOn" : "HelmetOff") + "/" + (s.IsFirstPerson ? "1P" : "3P"));

            QualityPreset q = s.HasQuality ? s.Quality : (cfg != null ? cfg.Quality : s.Quality);

            sb.AppendFormat(ci, "{0} {1}({2:0.00}) | shelter={3} visor={4} | supp=P:{5} F:{6} L:{7} A:{8} C:{9} S:{10} G:{11} V:{12} SL:{13} O:{14} | gpu(ms) Coat={15:0.00} Fog={16:0.00} Precip={17:0.00} Light={18:0.00} Cloud={19:0.00} Visor={20:0.00} Lights={21:0.00} Aurora={26:0.00} Aero={27:0.00} Total={22:0.00} | qual={23} | Synoptic={24} AeroBridge={25}",
                mode,
                s.ActiveArchetype,
                s.Intensity,
                s.ShelterState,
                visorState,
                s.SuppressParticles ? "on" : "off",
                s.SuppressFog ? "on" : "off",
                s.SuppressLightning ? "on" : "off",
                s.SuppressAudio ? "on" : "off",
                s.SuppressClouds ? "on" : "off",
                s.SuppressSun ? "on" : "off",
                s.GlassEnabled ? "on" : "off",
                s.VisorEnabled ? "on" : "off",
                s.SpotlightsEnabled ? "on" : "off",
                s.LightOpticsEnabled ? "on" : "off",
                s.CoatGpuMs,
                s.FogGpuMs,
                s.PrecipGpuMs,
                s.LightGpuMs,
                s.CloudGpuMs,
                s.VisorGpuMs,
                s.LightsGpuMs,
                s.TotalGpuMs,
                q,
                OnOff(s.SynopticActive),
                OnOff(s.AeroBridgeActive),
                s.AuroraGpuMs,
                s.AeroGpuMs);

            if (cfg != null)
            {
                sb.Append(" | Rainbow=").Append(OnOff(cfg.EnableRainbow))
                  .Append(" Meteors=").Append(OnOff(cfg.EnableMeteorFx))
                  .Append(" Aurora=").Append(FormatAuroraState(cfg))
                  .Append(" Temp=").Append(OnOff(cfg.EnableRealisticTemperature))
                  .Append(" Sonic=").Append(OnOff(cfg.EnableSonicBooms))
                  .Append("(M1=").Append(cfg.SonicMach1Mps.ToString("0", ci)).Append(")")
                  .Append(" Plasma=").Append(s.LocalCockpitPlasma01.ToString("0.00", ci))
                  .Append(cfg.EnableReentryPlasma ? string.Empty : "(off)")
                  .Append(" SonicSilence=").Append(OnOff(cfg.EnableSonicApproachSilence))
                  .Append(" Imprints=").Append(OnOff(cfg.EnableImprints))
                  .Append(" Wear=").Append(OnOff(cfg.EnableBattleWear))
                  .Append(" Kick=").Append(OnOff(cfg.EnableKickDust))
                  .Append(" OpenVisorDirt=").Append(OnOff(!cfg.SuppressOpenVisorLensDirt))
                  .Append(" Bloom=").Append(cfg.BloomScale.ToString("0.00", ci)).Append('x')
                  .Append(cfg.EnableGpuSafetyCutoff ? " Cutoff=ON(" + cfg.GpuSafetyMs.ToString("0.0", ci) + "ms)" : " Cutoff=OFF");
            }

            sb.AppendFormat(ci, " | BT3 Imprints={0:0.00}ms Kick={1:0.00}ms decals={2} kick={3} atlas={4} vTrail={5} vDust={6}",
                s.ImprintsGpuMs, s.KickGpuMs, s.ActiveBattleDecals, s.ActiveKickParticles, OnOff(s.HasAtlasContent),
                OnOff(s.SuppressVanillaTrails), OnOff(s.SuppressVanillaKickDust));

            if (s.MaxVisibleSpotlights > 0 || s.MaxShadowedSpotlights > 0)
                sb.AppendFormat(ci, " | Optics={0}/{1}", s.MaxVisibleSpotlights, s.MaxShadowedSpotlights);

            if (s.HasCloudRegime)
            {
                bool forced = cfg != null && cfg.CloudRegimeOverride >= 0;
                sb.AppendFormat(ci, " | Sky={0}({1:0.00}){2}", s.CloudRegime, s.CloudBaseCoverage, forced ? "[forced]" : string.Empty);
            }

            if (s.CombinedTripped || s.CoatTripped || s.FogTripped || s.PrecipTripped || s.LightTripped || s.CloudTripped || s.VisorTripped || s.LightsTripped || s.AuroraTripped || s.AeroTripped || s.ImprintsTripped || s.KickTripped)
            {
                sb.Append(" | CUTOFF(");
                bool first = true;
                if (s.CombinedTripped) { sb.Append("Combined"); first = false; }
                if (s.CoatTripped) { if (!first) sb.Append(','); sb.Append("Coat"); first = false; }
                if (s.FogTripped) { if (!first) sb.Append(','); sb.Append("Fog"); first = false; }
                if (s.PrecipTripped) { if (!first) sb.Append(','); sb.Append("Precip"); first = false; }
                if (s.LightTripped) { if (!first) sb.Append(','); sb.Append("Light"); first = false; }
                if (s.CloudTripped) { if (!first) sb.Append(','); sb.Append("Cloud"); first = false; }
                if (s.VisorTripped) { if (!first) sb.Append(','); sb.Append("Visor"); first = false; }
                if (s.LightsTripped) { if (!first) sb.Append(','); sb.Append("Lights"); first = false; }
                if (s.AuroraTripped) { if (!first) sb.Append(','); sb.Append("Aurora"); first = false; }
                if (s.AeroTripped) { if (!first) sb.Append(','); sb.Append("Aero"); first = false; }
                if (s.ImprintsTripped) { if (!first) sb.Append(','); sb.Append("Imprints"); first = false; }
                if (s.KickTripped) { if (!first) sb.Append(','); sb.Append("Kick"); }
                sb.Append(')');
            }

            if (!string.IsNullOrEmpty(s.StencilTagStatus))
                sb.Append(" | ").Append(s.StencilTagStatus);

            if (s.HasPreGlassSplitInfo)
                sb.Append(" | splits=").Append(s.PreGlassSplits.ToString(ci));

            if (!string.IsNullOrEmpty(s.InitError))
                sb.Append(" | ERR(").Append(s.InitError).Append(')');

            return sb.ToString();
        }

        static string HelpText()
        {
            return "/rw (or /wc): status | auto | clear | regime <auto|clear|partly|broken|overcast> | aurora <auto|on|off|0..1|here [0..1]> | mach <mps|reset> | bloom <0..2|default|vanilla> | cutoff <on|off|1.5..25|default> | sonicpreview | plasmapreview | imprintpreview | imprints clear | <rain|thunder|storm|snow|blizzard|hail|dust|sandstorm|ash|fog|spores> [0..1] | on|off | toggle <coating|fog|precip|lightning|audio|clouds|sun|glass|visor|lights|optics|temp|rainbow|meteors|aurora|sonic|sonicsilence|synoptic|aerobridge|imprints|battlewear|kickdust|vanillatrails|vanilladust|lensdirt|cutoff|plasma|all> [on|off] | meteorpreview | quality <low|balanced|high> | debug <off|shelter|room|roof|puddle|wet|snow|normal|fog|precip|clouds|glass|lights|imprints> | forecast [planet] [hours] | schedule <add|list|remove|clear|reload> | reset | help";
        }

        static bool HandleCutoff(string[] parts, WeatherConfig cfg, out string reply, out bool configChanged, ref bool resetCutoffs)
        {
            configChanged = false;
            var ci = CultureInfo.InvariantCulture;
            if (parts.Length < 2)
            {
                reply = "RevaleWeather: cutoff=" + OnOff(cfg.EnableGpuSafetyCutoff)
                    + " (threshold=" + cfg.GpuSafetyMs.ToString("0.0", ci)
                    + "ms, manual opt-in; usage: /rw toggle cutoff on|off | /rw cutoff <on|off|1.5..25|default>)";
                return true;
            }

            string token = parts[1].ToLowerInvariant();
            if (token == "on" || token == "true")
            {
                cfg.EnableGpuSafetyCutoff = true;
                configChanged = true;
                reply = "RevaleWeather: GPU safety cutoff=ON (threshold=" + cfg.GpuSafetyMs.ToString("0.0", ci) + "ms, manual opt-in)";
                return true;
            }
            if (token == "off" || token == "false")
            {
                cfg.EnableGpuSafetyCutoff = false;
                configChanged = true;
                resetCutoffs = true;
                reply = "RevaleWeather: GPU safety cutoff=OFF (timing telemetry stays active)";
                return true;
            }
            if (token == "default")
            {
                cfg.GpuSafetyMs = WeatherConfig.DefaultGpuSafetyMs;
                configChanged = true;
                reply = "RevaleWeather: GPU safety threshold=" + cfg.GpuSafetyMs.ToString("0.0", ci)
                    + "ms (cutoff=" + OnOff(cfg.EnableGpuSafetyCutoff) + ", manual opt-in)";
                return true;
            }
            if (token == "reset")
            {
                cfg.GpuSafetyMs = WeatherConfig.DefaultGpuSafetyMs;
                configChanged = true;
                resetCutoffs = true;
                reply = "RevaleWeather: GPU safety threshold=" + cfg.GpuSafetyMs.ToString("0.0", ci)
                    + "ms, cutoffs cleared (cutoff=" + OnOff(cfg.EnableGpuSafetyCutoff) + ", manual opt-in)";
                return true;
            }

            float v;
            if (float.TryParse(parts[1], NumberStyles.Float, ci, out v) && !float.IsNaN(v) && !float.IsInfinity(v))
            {
                cfg.GpuSafetyMs = v < 1.5f ? 1.5f : (v > 25f ? 25f : v);
                configChanged = true;
                reply = "RevaleWeather: GPU safety threshold=" + cfg.GpuSafetyMs.ToString("0.0", ci)
                    + "ms (cutoff=" + OnOff(cfg.EnableGpuSafetyCutoff) + ", manual opt-in)";
                return true;
            }

            reply = "Usage: /rw cutoff <on|off|1.5..25|default>";
            return true;
        }

        static bool HandleBloom(string[] parts, WeatherConfig cfg, out string reply, out bool configChanged)
        {
            configChanged = false;
            var ci = CultureInfo.InvariantCulture;
            string dirtState = OnOff(!cfg.SuppressOpenVisorLensDirt);
            if (parts.Length < 2)
            {
                reply = string.Format(ci,
                    "RevaleWeather: bloom={0:0.00}x (default={1:0.00}, vanilla=1.00; OpenVisorDirt={2}; usage: /rw bloom <0..2|default|vanilla>)",
                    cfg.BloomScale,
                    VisorWeatherState.DefaultBloomScale,
                    dirtState);
                return true;
            }

            string token = parts[1].ToLowerInvariant();
            if (token == "default" || token == "reset")
            {
                cfg.BloomScale = VisorWeatherState.DefaultBloomScale;
                configChanged = true;
                reply = string.Format(ci,
                    "RevaleWeather: bloom={0:0.00}x (realistic default; saved)",
                    cfg.BloomScale);
                return true;
            }

            if (token == "vanilla")
            {
                cfg.BloomScale = 1.0f;
                configChanged = true;
                reply = "RevaleWeather: bloom=1.00x (vanilla-equivalent scale; saved)";
                return true;
            }

            float v;
            if (float.TryParse(parts[1], NumberStyles.Float, ci, out v)
                && !float.IsNaN(v) && !float.IsInfinity(v))
            {
                cfg.BloomScale = VisorWeatherState.SanitizeBloomScale(v);
                configChanged = true;
                reply = string.Format(ci, "RevaleWeather: bloom={0:0.00}x (saved)", cfg.BloomScale);
                return true;
            }

            reply = "Usage: /rw bloom <0..2|default|vanilla>";
            return true;
        }

        static bool HandleAurora(string[] parts, WeatherConfig cfg, out string reply, out bool configChanged)
        {
            configChanged = false;
            if (parts.Length < 2)
            {
                reply = "RevaleWeather: aurora=" + FormatAuroraState(cfg) + " (usage: /rw aurora <auto|on|off|0..1|here [0..1]>)";
                return true;
            }

            string token = parts[1].ToLowerInvariant();
            if (token == "auto" || token == "reset")
            {
                cfg.AuroraOverride = -1.0f;
                cfg.AuroraLocalPreview = false;
                reply = "RevaleWeather: aurora=AUTO (Viktor se-aurora polar night curtains)";
                return true;
            }
            if (token == "off" || token == "0")
            {
                cfg.AuroraOverride = 0.0f;
                cfg.AuroraLocalPreview = false;
                reply = "RevaleWeather: aurora=OFF (session override; /rw aurora auto restores)";
                return true;
            }
            if (token == "on")
            {
                if (!cfg.EnableAurora) { cfg.EnableAurora = true; configChanged = true; }
                cfg.AuroraOverride = 0.85f;
                cfg.AuroraLocalPreview = false;
                reply = "RevaleWeather: aurora=0.85 (geomagnetic polar superstorm; /rw aurora auto restores)";
                return true;
            }

            if (token == "here")
            {
                float strength = 0.85f;
                if (parts.Length > 2 && (!float.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out strength)
                    || float.IsNaN(strength) || float.IsInfinity(strength) || strength < 0f || strength > 1f))
                {
                    reply = "Usage: /rw aurora here [0..1]";
                    return true;
                }
                if (strength <= 0f)
                {
                    cfg.AuroraOverride = 0f;
                    cfg.AuroraLocalPreview = false;
                    reply = "RevaleWeather: aurora=OFF (session override; /rw aurora auto restores)";
                    return true;
                }
                if (!cfg.EnableAurora) { cfg.EnableAurora = true; configChanged = true; }
                cfg.AuroraOverride = strength;
                cfg.AuroraLocalPreview = true;
                reply = "RevaleWeather: aurora=" + strength.ToString("0.00", CultureInfo.InvariantCulture)
                    + " (local preview; /rw aurora auto restores)";
                return true;
            }

            float v;
            if (float.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out v)
                && !float.IsNaN(v) && !float.IsInfinity(v))
            {
                float clamped = Clamp01(v);
                if (clamped > 0f && !cfg.EnableAurora) { cfg.EnableAurora = true; configChanged = true; }
                cfg.AuroraOverride = clamped;
                cfg.AuroraLocalPreview = false;
                reply = clamped <= 0f
                    ? "RevaleWeather: aurora=OFF (session override; /rw aurora auto restores)"
                    : ("RevaleWeather: aurora=" + clamped.ToString("0.00", CultureInfo.InvariantCulture) + " (geomagnetic polar superstorm; /rw aurora auto restores)");
                return true;
            }

            reply = "Usage: /rw aurora <auto|on|off|0..1|here [0..1]>";
            return true;
        }

        static bool HandleMach(string[] parts, WeatherConfig cfg, out string reply, out bool configChanged)
        {
            configChanged = false;
            var ci = CultureInfo.InvariantCulture;
            if (parts.Length < 2)
            {
                reply = string.Format(ci,
                    "RevaleWeather: Mach 1 = {0:0.#} m/s (transonic vapor {1:0.#}-{2:0.#} m/s, sonic={3}; usage: /rw mach <60..400|reset>)",
                    cfg.SonicMach1Mps,
                    cfg.SonicMach1Mps * SonicBoomCore.TransonicMinMach,
                    cfg.SonicMach1Mps * SonicBoomCore.TransonicMaxMach,
                    OnOff(cfg.EnableSonicBooms));
                return true;
            }

            string token = parts[1].ToLowerInvariant();
            if (token == "reset" || token == "default")
            {
                cfg.SonicMach1Mps = SonicBoomCore.DefaultMach1Mps;
                configChanged = true;
                reply = "RevaleWeather: Mach 1 reset to 120 m/s (transonic vapor 105.6-127.2 m/s)";
                return true;
            }

            float v;
            if (float.TryParse(parts[1], NumberStyles.Float, ci, out v)
                && !float.IsNaN(v) && !float.IsInfinity(v))
            {
                float clamped = Math.Max(SonicBoomCore.MinMach1Mps, Math.Min(SonicBoomCore.MaxMach1Mps, v));
                cfg.SonicMach1Mps = clamped;
                if (!cfg.EnableSonicBooms) cfg.EnableSonicBooms = true;
                configChanged = true;
                reply = string.Format(ci,
                    "RevaleWeather: Mach 1 = {0:0.#} m/s (transonic vapor {1:0.#}-{2:0.#} m/s; saved)",
                    clamped,
                    clamped * SonicBoomCore.TransonicMinMach,
                    clamped * SonicBoomCore.TransonicMaxMach);
                return true;
            }

            reply = "Usage: /rw mach <60..400|reset>";
            return true;
        }

        static string FormatAuroraState(WeatherConfig cfg)
        {
            if (cfg == null) return "off";
            if (!cfg.EnableAurora) return "off";
            if (cfg.AuroraOverride == 0f) return "off[ovr]";
            if (cfg.AuroraOverride > 0f) return cfg.AuroraOverride.ToString("0.00", CultureInfo.InvariantCulture) + (cfg.AuroraLocalPreview ? "[here]" : "[polar]");
            return "on";
        }

        /// <summary>
        /// /rw regime &lt;auto|clear|partly|broken|overcast&gt;: session-only synoptic sky regime A/B override.
        /// </summary>
        static bool HandleRegime(string[] parts, WeatherConfig cfg, out string reply)
        {
            if (parts.Length < 2)
            {
                reply = "RevaleWeather: regime=" + FormatRegimeOverride(cfg.CloudRegimeOverride) + " (usage: /rw regime <auto|clear|partly|broken|overcast>)";
                return true;
            }

            int value;
            switch (parts[1].ToLowerInvariant())
            {
                case "auto": value = -1; break;
                case "clear":
                case "fair": value = (int)SynopticRegime.Clear; break;
                case "partly":
                case "partlycloudy": value = (int)SynopticRegime.Partly; break;
                case "broken":
                case "frontal": value = (int)SynopticRegime.Broken; break;
                case "overcast":
                case "storm": value = (int)SynopticRegime.Overcast; break;
                default:
                    reply = "Usage: /rw regime <auto|clear|partly|broken|overcast>";
                    return true;
            }

            cfg.CloudRegimeOverride = value;
            reply = "RevaleWeather: sky regime=" + FormatRegimeOverride(value);
            return true;
        }

        static string FormatRegimeOverride(int value)
        {
            return (value >= 0 && value <= 3) ? ((SynopticRegime)value).ToString().ToUpperInvariant() : "AUTO";
        }

        static string[] TokenizeCommandArgs(string input)
        {
            var tokens = new List<string>();
            if (string.IsNullOrEmpty(input))
                return tokens.ToArray();

            var cur = new StringBuilder();
            bool inQuotes = false;
            for (int i = 0; i < input.Length; i++)
            {
                char c = input[i];
                if (c == '"')
                {
                    inQuotes = !inQuotes;
                    continue;
                }
                if (!inQuotes && (c == ' ' || c == '\t'))
                {
                    if (cur.Length > 0)
                    {
                        tokens.Add(cur.ToString());
                        cur.Length = 0;
                    }
                    continue;
                }
                cur.Append(c);
            }
            if (cur.Length > 0)
                tokens.Add(cur.ToString());
            return tokens.ToArray();
        }

        static string OnOff(bool v)
        {
            return v ? "ON" : "OFF";
        }

        static float Clamp01(float v)
        {
            if (float.IsNaN(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }
    }
}
