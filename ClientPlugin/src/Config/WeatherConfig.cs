using System;
using System.Globalization;
using System.IO;
using System.Text;

namespace Revale.Weather
{
    /// <summary>
    /// Configuration for RevaleWeather with automatic one-time migration from legacy
    /// RevaleWeatherCoating.cfg files.
    /// </summary>
    public sealed class WeatherConfig
    {
        public const int CurrentConfigVersion = 6;

        public int ConfigVersion = CurrentConfigVersion;
        public bool Migrated;

        // Per-layer toggles
        public bool EnableCoating = true;
        public bool EnableFog = true;
        public bool EnablePrecipitation = true;
        public bool EnableLightning = true;
        public bool EnableAudio = true;
        public bool EnableClouds = true;
        public bool EnableSun = true;
        public bool EnableWorldGlass = true;
        public bool EnableVisor = true;
        public bool EnableSpotlights = true;
        /// <summary>Optional off-by-default survival gameplay feature: altitude/latitude/snow/ocean cooling affecting outdoor farm plots and suit energy (also runs on dedicated servers).</summary>
        public volatile bool EnableRealisticTemperature = false;

        /// <summary>Physical antisolar double rainbows during/after liquid precipitation (default ON; /rw toggle rainbow).</summary>
        public bool EnableRainbow = true;

        /// <summary>Falling planetary MyMeteor nighttime bolide lights, plasma trails, flashes and sonic booms (default ON; /rw toggle meteors).</summary>
        public bool EnableMeteorFx = true;

        /// <summary>Polar-band night-sky GPU Aurora Borealis curtains (default ON; /rw toggle aurora, /rw aurora).</summary>
        public bool EnableAurora = true;

        /// <summary>BT-11 Part 1 ship transonic condensation collars &amp; retarded Mach-cone sonic booms (default ON; /rw toggle sonic, /rw mach).</summary>
        public bool EnableSonicBooms = true;

        /// <summary>Reference sea-level Mach 1 speed of sound in m/s (default 120 m/s; clamped 60..400; /rw mach).</summary>
        public float SonicMach1Mps = SonicBoomCore.DefaultMach1Mps;

        /// <summary>BT-11 Part 2 client GPU reentry bow-shock plasma sheath, cockpit/visor glow and legacy Aerodynamic Physics visual suppression (default ON; /rw toggle plasma, /rw plasmapreview).</summary>
        public bool EnableReentryPlasma = true;

        /// <summary>BT-3 toroidal terrain/pad tire tracks, footprints, and thruster scorch in the coating pass (default ON; /rw toggle imprints).</summary>
        public bool EnableImprints = true;

        /// <summary>BT-3 moving-grid deferred hull battle-wear OBB decals (default ON; /rw toggle battlewear).</summary>
        public bool EnableBattleWear = true;

        /// <summary>BT-3 GPU replacement for vanilla wheel/foot dust (default ON; /rw toggle kickdust).</summary>
        public bool EnableKickDust = true;

        /// <summary>Fail-closed suppression of vanilla wheel/foot trail decals when BT-3 is healthy (default ON; /rw toggle vanillatrails).</summary>
        public bool SuppressVanillaTrails = true;

        /// <summary>Fail-closed suppression of vanilla wheel/foot dust particles when kick-dust is healthy (default ON; /rw toggle vanilladust).</summary>
        public bool SuppressVanillaKickDust = true;

        /// <summary>Suppress vanilla post-process lens dirt (BloomDirtRatio) when the helmet visor is open or the player is not in closed-helmet first-person (default ON; /rw toggle lensdirt).</summary>
        public bool SuppressOpenVisorLensDirt = true;

        /// <summary>Global bloom intensity scale with open-visor dirt compensation (default 0.70; /rw bloom).</summary>
        public float BloomScale = VisorWeatherState.DefaultBloomScale;

        /// <summary>Global imprint visual strength (default 1.0; clamped 0.2..2.0).</summary>
        public float ImprintStrength = 1.0f;

        /// <summary>GPU kick-dust intensity scale (default 1.0; clamped 0.2..2.0).</summary>
        public float KickDustIntensity = 1.0f;

        /// <summary>Safe reversible supersonic approach silence: an external craft approaching ahead of its Mach cone has its thruster sound muted until the boom arrives (default ON; /rw toggle sonicsilence). Only active while EnableSonicBooms is on.</summary>
        public bool EnableSonicApproachSilence = true;

        /// <summary>
        /// Session-only aurora override: negative = auto, zero = off, positive = polar storm.
        /// Neither this nor AuroraLocalPreview is persisted.
        /// </summary>
        public float AuroraOverride = -1.0f;
        public bool AuroraLocalPreview = false;

        // Phase 6 physically based light optics (persists across /rw off; toggled via /rw toggle optics or /rw toggle all)
        public bool EnableLightOptics = true;
        public float MaxSpotlightConeBaseRadius = LightOpticsModel.DefaultMaxConeBaseRadius;
        public float MaxSpotlightDistanceMeters = LightOpticsModel.DefaultMaxOpticalDistance;
        public int MaxVisibleSpotlights = LightOpticsModel.DefaultMaxVisibleSpotlights;
        public int MaxShadowedSpotlights = LightOpticsModel.DefaultMaxShadowedSpotlights;
        public float MaxLargeInteriorLightRadius = LightOpticsModel.DefaultMaxLargeInteriorRadius;

        // Phase 4 server/simulation & forecast toggles
        public bool EnableSynopticScheduler = true;
        public bool EnableAeroWindBridge = true;
        public bool AllowPublicForecastCommand = true;

        // Quality & intensity/comfort sliders
        public QualityPreset Quality = QualityPreset.Balanced;
        public float FogDensityScale = 1.0f;
        public float PrecipIntensityScale = 1.0f;
        public float CloudCoverageBias = 0.0f;

        /// <summary>
        /// Session-only synoptic sky regime override for live A/B testing (/rw regime, /rw clear):
        /// -1 = automatic planet-seeded regime, 0..3 = SynopticRegime. Intentionally NOT persisted by Save().
        /// </summary>
        public int CloudRegimeOverride = -1;

        public float VisorIntensity = 1.0f;
        public float WorldGlassIntensity = 1.0f;
        public float ThunderVolumeScale = 1.0f;
        public float SpotlightIntensityScale = 1.0f;

        // Surface coating strengths & fade distances (carried over from RevaleWeatherCoating)
        public float WetStrength = 1.0f;
        public float PuddleStrength = 1.0f;
        public float RippleStrength = 1.0f;
        public float WallStreakStrength = 0.85f;
        public float SnowStrength = 1.0f;
        public float DustStrength = 1.0f;
        public float AshStrength = 1.0f;
        public float DetailFadeStart = 22.0f;
        public float DetailFadeEnd = 38.0f;
        public float ShelterFadeStart = 105.0f;
        public float ShelterFadeEnd = 140.0f;
        public float FarFadeStart = 8000.0f;
        public float MaxDistance = 18000.0f;
        public float DissipationScale = 1.0f;
        public const float DefaultGpuSafetyMs = 6.0f;
        public float GpuSafetyMs = DefaultGpuSafetyMs;
        /// <summary>Manual opt-in only. OFF by default so weather layers/clouds/trails are never silently shut off by the GPU safety timer. Timing telemetry stays active regardless.</summary>
        public volatile bool EnableGpuSafetyCutoff = false;

        public bool AnyLayerEnabled
        {
            get
            {
                return EnableCoating || EnableFog || EnablePrecipitation || EnableLightning
                    || EnableAudio || EnableClouds || EnableSun || EnableWorldGlass || EnableVisor || EnableSpotlights
                    || EnableRainbow || EnableMeteorFx || EnableAurora || EnableSonicBooms || EnableReentryPlasma
                    || EnableRealisticTemperature
                    || EnableImprints || EnableBattleWear || EnableKickDust;
            }
        }

        public void SetAllLayers(bool enabled)
        {
            EnableCoating = enabled;
            EnableFog = enabled;
            EnablePrecipitation = enabled;
            EnableLightning = enabled;
            EnableAudio = enabled;
            EnableClouds = enabled;
            EnableSun = enabled;
            EnableWorldGlass = enabled;
            EnableVisor = enabled;
            EnableSpotlights = enabled;
            EnableRainbow = enabled;
            EnableMeteorFx = enabled;
            EnableAurora = enabled;
            EnableSonicBooms = enabled;
            EnableReentryPlasma = enabled;
            EnableImprints = enabled;
            EnableBattleWear = enabled;
            EnableKickDust = enabled;
            EnableRealisticTemperature = enabled;
        }

        public WeatherConfig Clone()
        {
            var c = new WeatherConfig();
            c.ConfigVersion = ConfigVersion;
            c.Migrated = Migrated;
            c.EnableCoating = EnableCoating;
            c.EnableFog = EnableFog;
            c.EnablePrecipitation = EnablePrecipitation;
            c.EnableLightning = EnableLightning;
            c.EnableAudio = EnableAudio;
            c.EnableClouds = EnableClouds;
            c.EnableSun = EnableSun;
            c.EnableWorldGlass = EnableWorldGlass;
            c.EnableVisor = EnableVisor;
            c.EnableSpotlights = EnableSpotlights;
            c.EnableRealisticTemperature = EnableRealisticTemperature;
            c.EnableRainbow = EnableRainbow;
            c.EnableMeteorFx = EnableMeteorFx;
            c.EnableAurora = EnableAurora;
            c.EnableSonicBooms = EnableSonicBooms;
            c.SonicMach1Mps = SonicMach1Mps;
            c.EnableReentryPlasma = EnableReentryPlasma;
            c.EnableImprints = EnableImprints;
            c.EnableBattleWear = EnableBattleWear;
            c.EnableKickDust = EnableKickDust;
            c.SuppressVanillaTrails = SuppressVanillaTrails;
            c.SuppressVanillaKickDust = SuppressVanillaKickDust;
            c.SuppressOpenVisorLensDirt = SuppressOpenVisorLensDirt;
            c.BloomScale = BloomScale;
            c.ImprintStrength = ImprintStrength;
            c.KickDustIntensity = KickDustIntensity;
            c.EnableSonicApproachSilence = EnableSonicApproachSilence;
            c.AuroraOverride = AuroraOverride;
            c.AuroraLocalPreview = AuroraLocalPreview;
            c.EnableLightOptics = EnableLightOptics;
            c.MaxSpotlightConeBaseRadius = MaxSpotlightConeBaseRadius;
            c.MaxSpotlightDistanceMeters = MaxSpotlightDistanceMeters;
            c.MaxVisibleSpotlights = MaxVisibleSpotlights;
            c.MaxShadowedSpotlights = MaxShadowedSpotlights;
            c.MaxLargeInteriorLightRadius = MaxLargeInteriorLightRadius;
            c.EnableSynopticScheduler = EnableSynopticScheduler;
            c.EnableAeroWindBridge = EnableAeroWindBridge;
            c.AllowPublicForecastCommand = AllowPublicForecastCommand;
            c.Quality = Quality;
            c.FogDensityScale = FogDensityScale;
            c.PrecipIntensityScale = PrecipIntensityScale;
            c.CloudCoverageBias = CloudCoverageBias;
            c.CloudRegimeOverride = CloudRegimeOverride;
            c.VisorIntensity = VisorIntensity;
            c.WorldGlassIntensity = WorldGlassIntensity;
            c.ThunderVolumeScale = ThunderVolumeScale;
            c.SpotlightIntensityScale = SpotlightIntensityScale;
            c.WetStrength = WetStrength;
            c.PuddleStrength = PuddleStrength;
            c.RippleStrength = RippleStrength;
            c.WallStreakStrength = WallStreakStrength;
            c.SnowStrength = SnowStrength;
            c.DustStrength = DustStrength;
            c.AshStrength = AshStrength;
            c.DetailFadeStart = DetailFadeStart;
            c.DetailFadeEnd = DetailFadeEnd;
            c.ShelterFadeStart = ShelterFadeStart;
            c.ShelterFadeEnd = ShelterFadeEnd;
            c.FarFadeStart = FarFadeStart;
            c.MaxDistance = MaxDistance;
            c.DissipationScale = DissipationScale;
            c.GpuSafetyMs = GpuSafetyMs;
            c.EnableGpuSafetyCutoff = EnableGpuSafetyCutoff;
            return c;
        }

        public void Sanitize()
        {
            BloomScale = VisorWeatherState.SanitizeBloomScale(BloomScale);
        }

        public static WeatherConfig CreateDefault()
        {
            return new WeatherConfig();
        }

        public static WeatherConfig Load(string configPath)
        {
            return LoadOrMigrate(configPath, null);
        }

        public static WeatherConfig LoadOrMigrate(string configPath, string legacyCoatingConfigPath)
        {
            var cfg = CreateDefault();

            if (!string.IsNullOrEmpty(configPath) && File.Exists(configPath))
            {
                ParseFile(configPath, cfg, isLegacyCoating: false);
                return cfg;
            }

            if (!string.IsNullOrEmpty(legacyCoatingConfigPath) && File.Exists(legacyCoatingConfigPath))
            {
                ParseFile(legacyCoatingConfigPath, cfg, isLegacyCoating: true);
                cfg.Migrated = true;
                return cfg;
            }

            return cfg;
        }

        static void ParseFile(string path, WeatherConfig cfg, bool isLegacyCoating)
        {
            int fileVersion = 1;
            foreach (string rawLine in File.ReadAllLines(path))
            {
                string line = rawLine.Trim();
                if (line.Length == 0 || line[0] == '#' || line[0] == ';')
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                string val = line.Substring(eq + 1).Trim();

                bool b;
                float f;
                int iv;
                QualityPreset qp;

                switch (key)
                {
                    case "configversion":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) fileVersion = iv;
                        break;

                    // Legacy coating flag maps cleanly to EnableCoating
                    case "enabled":
                    case "enablecoating":
                        if (TryParseBool(val, out b)) cfg.EnableCoating = b;
                        break;
                    case "enablefog":
                        if (TryParseBool(val, out b)) cfg.EnableFog = b;
                        break;
                    case "enableprecipitation":
                        if (TryParseBool(val, out b)) cfg.EnablePrecipitation = b;
                        break;
                    case "enablelightning":
                        if (TryParseBool(val, out b)) cfg.EnableLightning = b;
                        break;
                    case "enableaudio":
                        if (TryParseBool(val, out b)) cfg.EnableAudio = b;
                        break;
                    case "enableclouds":
                        if (TryParseBool(val, out b)) cfg.EnableClouds = b;
                        break;
                    case "enablesun":
                        if (TryParseBool(val, out b)) cfg.EnableSun = b;
                        break;
                    case "enableworldglass":
                        if (TryParseBool(val, out b)) cfg.EnableWorldGlass = b;
                        break;
                    case "enablevisor":
                        if (TryParseBool(val, out b)) cfg.EnableVisor = b;
                        break;
                    case "enablespotlights":
                        if (TryParseBool(val, out b)) cfg.EnableSpotlights = b;
                        break;
                    case "enablerealistictemperature":
                        if (TryParseBool(val, out b)) cfg.EnableRealisticTemperature = b;
                        break;
                    case "enablerainbow":
                        if (TryParseBool(val, out b)) cfg.EnableRainbow = b;
                        break;
                    case "enablemeteorfx":
                        if (TryParseBool(val, out b)) cfg.EnableMeteorFx = b;
                        break;
                    case "enableaurora":
                        if (TryParseBool(val, out b)) cfg.EnableAurora = b;
                        break;
                    case "enablesonicbooms":
                        if (TryParseBool(val, out b)) cfg.EnableSonicBooms = b;
                        break;
                    case "enablereentryplasma":
                        if (TryParseBool(val, out b)) cfg.EnableReentryPlasma = b;
                        break;
                    case "enablesonicapproachsilence":
                        if (TryParseBool(val, out b)) cfg.EnableSonicApproachSilence = b;
                        break;
                    case "sonicmach1mps":
                        if (TryParseFloat(val, out f)) cfg.SonicMach1Mps = Clamp(f, SonicBoomCore.MinMach1Mps, SonicBoomCore.MaxMach1Mps);
                        break;
                    case "enablelightoptics":
                        if (TryParseBool(val, out b)) cfg.EnableLightOptics = b;
                        break;
                    case "maxspotlightconebaseradius":
                        if (TryParseFloat(val, out f)) cfg.MaxSpotlightConeBaseRadius = Clamp(f, 60f, 220f);
                        break;
                    case "maxspotlightdistancemeters":
                        if (TryParseFloat(val, out f)) cfg.MaxSpotlightDistanceMeters = Clamp(f, 120f, 400f);
                        break;
                    case "maxvisiblespotlights":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) cfg.MaxVisibleSpotlights = ClampInt(iv, 32, 256);
                        break;
                    case "maxshadowedspotlights":
                        if (int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out iv)) cfg.MaxShadowedSpotlights = ClampInt(iv, 4, 24);
                        break;
                    case "maxlargeinteriorlightradius":
                        if (TryParseFloat(val, out f)) cfg.MaxLargeInteriorLightRadius = Clamp(f, 20f, 60f);
                        break;
                    case "enablesynopticscheduler":
                        if (TryParseBool(val, out b)) cfg.EnableSynopticScheduler = b;
                        break;
                    case "enableaerowindbridge":
                        if (TryParseBool(val, out b)) cfg.EnableAeroWindBridge = b;
                        break;
                    case "allowpublicforecastcommand":
                        if (TryParseBool(val, out b)) cfg.AllowPublicForecastCommand = b;
                        break;

                    case "quality":
                        if (TryParseQuality(val, out qp)) cfg.Quality = qp;
                        break;
                    case "fogdensityscale":
                        if (TryParseFloat(val, out f)) cfg.FogDensityScale = Clamp(f, 0f, 3f);
                        break;
                    case "precipintensityscale":
                        if (TryParseFloat(val, out f)) cfg.PrecipIntensityScale = Clamp(f, 0f, 3f);
                        break;
                    case "cloudcoveragebias":
                        if (TryParseFloat(val, out f)) cfg.CloudCoverageBias = Clamp(f, -1f, 1f);
                        break;
                    case "visorintensity":
                        if (TryParseFloat(val, out f)) cfg.VisorIntensity = Clamp(f, 0f, 2f);
                        break;
                    case "worldglassintensity":
                        if (TryParseFloat(val, out f)) cfg.WorldGlassIntensity = Clamp(f, 0f, 2f);
                        break;
                    case "thundervolumescale":
                        if (TryParseFloat(val, out f)) cfg.ThunderVolumeScale = Clamp(f, 0f, 2f);
                        break;
                    case "spotlightintensityscale":
                        if (TryParseFloat(val, out f)) cfg.SpotlightIntensityScale = Clamp(f, 0f, 3f);
                        break;

                    case "wetstrength":
                        if (TryParseFloat(val, out f)) cfg.WetStrength = Clamp(f, 0f, 2f);
                        break;
                    case "puddlestrength":
                        if (TryParseFloat(val, out f)) cfg.PuddleStrength = Clamp(f, 0f, 2f);
                        break;
                    case "ripplestrength":
                        if (TryParseFloat(val, out f)) cfg.RippleStrength = Clamp(f, 0f, 2f);
                        break;
                    case "wallstreakstrength":
                        if (TryParseFloat(val, out f)) cfg.WallStreakStrength = Clamp(f, 0f, 2f);
                        break;
                    case "snowstrength":
                        if (TryParseFloat(val, out f)) cfg.SnowStrength = Clamp(f, 0f, 2f);
                        break;
                    case "duststrength":
                        if (TryParseFloat(val, out f)) cfg.DustStrength = Clamp(f, 0f, 2f);
                        break;
                    case "ashstrength":
                        if (TryParseFloat(val, out f)) cfg.AshStrength = Clamp(f, 0f, 2f);
                        break;
                    case "detailfadestart":
                        if (TryParseFloat(val, out f)) cfg.DetailFadeStart = Clamp(f, 5f, 120f);
                        break;
                    case "detailfadeend":
                        if (TryParseFloat(val, out f)) cfg.DetailFadeEnd = Clamp(f, 10f, 160f);
                        break;
                    case "shelterfadestart":
                        if (TryParseFloat(val, out f)) cfg.ShelterFadeStart = Clamp(f, 30f, 220f);
                        break;
                    case "shelterfadeend":
                        if (TryParseFloat(val, out f)) cfg.ShelterFadeEnd = Clamp(f, 40f, 260f);
                        break;
                    case "farfadestart":
                        if (TryParseFloat(val, out f)) cfg.FarFadeStart = Clamp(f, 80f, 35000f);
                        break;
                    case "maxdistance":
                        if (TryParseFloat(val, out f)) cfg.MaxDistance = Clamp(f, 100f, 50000f);
                        break;
                    case "dissipationscale":
                        if (TryParseFloat(val, out f)) cfg.DissipationScale = Clamp(f, 0.1f, 10f);
                        break;
                    case "gpusafetyms":
                        if (TryParseFloat(val, out f)) cfg.GpuSafetyMs = Clamp(f, 1.5f, 25f);
                        break;
                    case "enablegpusafetycutoff":
                    case "gpusafetycutoff":
                        if (TryParseBool(val, out b)) cfg.EnableGpuSafetyCutoff = b;
                        break;
                    case "enableimprints":
                        if (TryParseBool(val, out b)) cfg.EnableImprints = b;
                        break;
                    case "enablebattlewear":
                    case "enablewear":
                        if (TryParseBool(val, out b)) cfg.EnableBattleWear = b;
                        break;
                    case "enablekickdust":
                        if (TryParseBool(val, out b)) cfg.EnableKickDust = b;
                        break;
                    case "suppressvanillatrails":
                        if (TryParseBool(val, out b)) cfg.SuppressVanillaTrails = b;
                        break;
                    case "suppressvanillakickdust":
                    case "suppressvanilladust":
                        if (TryParseBool(val, out b)) cfg.SuppressVanillaKickDust = b;
                        break;
                    case "suppressopenvisorlensdirt":
                        if (TryParseBool(val, out b)) cfg.SuppressOpenVisorLensDirt = b;
                        break;
                    case "bloomscale":
                        if (TryParseFloat(val, out f)) cfg.BloomScale = VisorWeatherState.SanitizeBloomScale(f);
                        break;
                    case "imprintstrength":
                        if (TryParseFloat(val, out f)) cfg.ImprintStrength = Clamp(f, 0.2f, 2.0f);
                        break;
                    case "kickdustintensity":
                        if (TryParseFloat(val, out f)) cfg.KickDustIntensity = Clamp(f, 0.2f, 2.0f);
                        break;
                }
            }

            // Auto-upgrade legacy v1 400m distance cap to distant-terrain horizon defaults
            if (fileVersion < 2 && cfg.FarFadeStart <= 261f && cfg.MaxDistance <= 401f)
            {
                cfg.FarFadeStart = 8000.0f;
                cfg.MaxDistance = 18000.0f;
                cfg.Migrated = true;
            }
            cfg.ConfigVersion = CurrentConfigVersion;

            if (cfg.DetailFadeEnd <= cfg.DetailFadeStart + 1f)
                cfg.DetailFadeEnd = cfg.DetailFadeStart + 10f;
            if (cfg.ShelterFadeEnd <= cfg.ShelterFadeStart + 1f)
                cfg.ShelterFadeEnd = cfg.ShelterFadeStart + 20f;
            if (cfg.MaxDistance <= cfg.FarFadeStart + 10f)
                cfg.MaxDistance = cfg.FarFadeStart + 2000f;

            cfg.Sanitize();
        }

        public void Save(string path)
        {
            if (string.IsNullOrEmpty(path))
                throw new ArgumentException("Config path must not be null or empty", "path");

            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            var ci = CultureInfo.InvariantCulture;
            var sb = new StringBuilder();
            sb.AppendLine("# RevaleWeather configuration");
            sb.Append("ConfigVersion=").AppendLine(CurrentConfigVersion.ToString(ci));

            sb.Append("EnableCoating=").AppendLine(EnableCoating ? "true" : "false");
            sb.Append("EnableFog=").AppendLine(EnableFog ? "true" : "false");
            sb.Append("EnablePrecipitation=").AppendLine(EnablePrecipitation ? "true" : "false");
            sb.Append("EnableLightning=").AppendLine(EnableLightning ? "true" : "false");
            sb.Append("EnableAudio=").AppendLine(EnableAudio ? "true" : "false");
            sb.Append("EnableClouds=").AppendLine(EnableClouds ? "true" : "false");
            sb.Append("EnableSun=").AppendLine(EnableSun ? "true" : "false");
            sb.Append("EnableWorldGlass=").AppendLine(EnableWorldGlass ? "true" : "false");
            sb.Append("EnableVisor=").AppendLine(EnableVisor ? "true" : "false");
            sb.Append("EnableSpotlights=").AppendLine(EnableSpotlights ? "true" : "false");
            sb.Append("EnableRealisticTemperature=").AppendLine(EnableRealisticTemperature ? "true" : "false");
            sb.Append("EnableRainbow=").AppendLine(EnableRainbow ? "true" : "false");
            sb.Append("EnableMeteorFx=").AppendLine(EnableMeteorFx ? "true" : "false");
            sb.Append("EnableAurora=").AppendLine(EnableAurora ? "true" : "false");
            sb.Append("EnableSonicBooms=").AppendLine(EnableSonicBooms ? "true" : "false");
            sb.Append("EnableReentryPlasma=").AppendLine(EnableReentryPlasma ? "true" : "false");
            sb.Append("EnableImprints=").AppendLine(EnableImprints ? "true" : "false");
            sb.Append("EnableBattleWear=").AppendLine(EnableBattleWear ? "true" : "false");
            sb.Append("EnableKickDust=").AppendLine(EnableKickDust ? "true" : "false");
            sb.Append("SuppressVanillaTrails=").AppendLine(SuppressVanillaTrails ? "true" : "false");
            sb.Append("SuppressVanillaKickDust=").AppendLine(SuppressVanillaKickDust ? "true" : "false");
            sb.Append("SuppressOpenVisorLensDirt=").AppendLine(SuppressOpenVisorLensDirt ? "true" : "false");
            sb.Append("BloomScale=").AppendLine(VisorWeatherState.SanitizeBloomScale(BloomScale).ToString("0.###", ci));
            sb.Append("ImprintStrength=").AppendLine(Clamp(ImprintStrength, 0.2f, 2.0f).ToString("0.###", ci));
            sb.Append("KickDustIntensity=").AppendLine(Clamp(KickDustIntensity, 0.2f, 2.0f).ToString("0.###", ci));
            sb.Append("EnableSonicApproachSilence=").AppendLine(EnableSonicApproachSilence ? "true" : "false");
            sb.Append("SonicMach1Mps=").AppendLine(ClampFinite(SonicMach1Mps, SonicBoomCore.MinMach1Mps, SonicBoomCore.MaxMach1Mps, SonicBoomCore.DefaultMach1Mps).ToString("0.##", ci));
            sb.Append("EnableLightOptics=").AppendLine(EnableLightOptics ? "true" : "false");
            sb.Append("MaxSpotlightConeBaseRadius=").AppendLine(ClampFinite(MaxSpotlightConeBaseRadius, 60f, 220f, LightOpticsModel.DefaultMaxConeBaseRadius).ToString("0.###", ci));
            sb.Append("MaxSpotlightDistanceMeters=").AppendLine(ClampFinite(MaxSpotlightDistanceMeters, 120f, 400f, LightOpticsModel.DefaultMaxOpticalDistance).ToString("0.###", ci));
            sb.Append("MaxVisibleSpotlights=").AppendLine(ClampInt(MaxVisibleSpotlights, 32, 256).ToString(ci));
            sb.Append("MaxShadowedSpotlights=").AppendLine(ClampInt(MaxShadowedSpotlights, 4, 24).ToString(ci));
            sb.Append("MaxLargeInteriorLightRadius=").AppendLine(ClampFinite(MaxLargeInteriorLightRadius, 20f, 60f, LightOpticsModel.DefaultMaxLargeInteriorRadius).ToString("0.###", ci));
            sb.Append("EnableSynopticScheduler=").AppendLine(EnableSynopticScheduler ? "true" : "false");
            sb.Append("EnableAeroWindBridge=").AppendLine(EnableAeroWindBridge ? "true" : "false");
            sb.Append("AllowPublicForecastCommand=").AppendLine(AllowPublicForecastCommand ? "true" : "false");

            sb.Append("Quality=").AppendLine(Quality.ToString());
            sb.Append("FogDensityScale=").AppendLine(FogDensityScale.ToString("0.###", ci));
            sb.Append("PrecipIntensityScale=").AppendLine(PrecipIntensityScale.ToString("0.###", ci));
            sb.Append("CloudCoverageBias=").AppendLine(CloudCoverageBias.ToString("0.###", ci));
            sb.Append("VisorIntensity=").AppendLine(VisorIntensity.ToString("0.###", ci));
            sb.Append("WorldGlassIntensity=").AppendLine(WorldGlassIntensity.ToString("0.###", ci));
            sb.Append("ThunderVolumeScale=").AppendLine(ThunderVolumeScale.ToString("0.###", ci));
            sb.Append("SpotlightIntensityScale=").AppendLine(SpotlightIntensityScale.ToString("0.###", ci));

            sb.Append("WetStrength=").AppendLine(WetStrength.ToString("0.###", ci));
            sb.Append("PuddleStrength=").AppendLine(PuddleStrength.ToString("0.###", ci));
            sb.Append("RippleStrength=").AppendLine(RippleStrength.ToString("0.###", ci));
            sb.Append("WallStreakStrength=").AppendLine(WallStreakStrength.ToString("0.###", ci));
            sb.Append("SnowStrength=").AppendLine(SnowStrength.ToString("0.###", ci));
            sb.Append("DustStrength=").AppendLine(DustStrength.ToString("0.###", ci));
            sb.Append("AshStrength=").AppendLine(AshStrength.ToString("0.###", ci));
            sb.Append("DetailFadeStart=").AppendLine(DetailFadeStart.ToString("0.#", ci));
            sb.Append("DetailFadeEnd=").AppendLine(DetailFadeEnd.ToString("0.#", ci));
            sb.Append("ShelterFadeStart=").AppendLine(ShelterFadeStart.ToString("0.#", ci));
            sb.Append("ShelterFadeEnd=").AppendLine(ShelterFadeEnd.ToString("0.#", ci));
            sb.Append("FarFadeStart=").AppendLine(FarFadeStart.ToString("0.#", ci));
            sb.Append("MaxDistance=").AppendLine(MaxDistance.ToString("0.#", ci));
            sb.Append("DissipationScale=").AppendLine(DissipationScale.ToString("0.###", ci));
            sb.Append("GpuSafetyMs=").AppendLine(GpuSafetyMs.ToString("0.##", ci));
            sb.Append("EnableGpuSafetyCutoff=").AppendLine(EnableGpuSafetyCutoff ? "true" : "false");

            File.WriteAllText(path, sb.ToString());
        }

        static bool TryParseQuality(string s, out QualityPreset quality)
        {
            switch (s.Trim().ToLowerInvariant())
            {
                case "low":
                case "0":
                    quality = QualityPreset.Low;
                    return true;
                case "balanced":
                case "medium":
                case "med":
                case "1":
                    quality = QualityPreset.Balanced;
                    return true;
                case "high":
                case "2":
                    quality = QualityPreset.High;
                    return true;
                default:
                    quality = QualityPreset.Balanced;
                    return false;
            }
        }

        static bool TryParseBool(string s, out bool val)
        {
            if (bool.TryParse(s, out val)) return true;
            if (s == "1") { val = true; return true; }
            if (s == "0") { val = false; return true; }
            return false;
        }

        static bool TryParseFloat(string s, out float val)
        {
            if (float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out val))
                return !float.IsNaN(val) && !float.IsInfinity(val);
            return false;
        }

        static float Clamp(float v, float lo, float hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        static float ClampFinite(float v, float lo, float hi, float fallback)
        {
            if (float.IsNaN(v) || float.IsInfinity(v))
                v = fallback;
            return Clamp(v, lo, hi);
        }

        static int ClampInt(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }
    }
}
