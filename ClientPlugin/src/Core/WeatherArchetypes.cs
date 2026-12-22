using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// High-level weather visual/acoustic archetypes covering all 32 vanilla
    /// WeatherEffects.sbc subtypes plus modded weather definitions.
    /// </summary>
    public enum WeatherArchetype
    {
        Clear = 0,
        Fog = 1,
        Rain = 2,
        Thunderstorm = 3,
        Hail = 4,
        Snow = 5,
        Blizzard = 6,
        Dust = 7,
        Sandstorm = 8,
        VolcanicAsh = 9,
        AlienSpores = 10,
        ElectricStorm = 11,
        WindOnly = 12,
    }

    /// <summary>
    /// Surface coating material channel driven by the active weather archetype.
    /// </summary>
    public enum CoatingKind
    {
        None = 0,
        Rain = 1,
        Snow = 2,
        Dust = 3,
        Ash = 4,
    }

    /// <summary>
    /// Pure metadata extracted from MyWeatherEffectDefinition (or tests) to classify
    /// unknown modded weather definitions without touching SE render or SBC types in Core/.
    /// </summary>
    public struct WeatherDefHints
    {
        public Vector3 FogColor;
        public float FogDensity;
        public float FogMultiplier;
        public string EffectName;
        public bool HasLightning;
    }

    /// <summary>
    /// Deterministic weather classifier, coating-channel mapper, and manual-preview defaults.
    /// </summary>
    public static class WeatherArchetypes
    {
        public static WeatherArchetype Classify(string name)
        {
            return Classify(name, default(WeatherDefHints));
        }

        struct ClassifyCacheEntry
        {
            public WeatherDefHints Hints;
            public WeatherArchetype Result;
        }

        // G4: per-name memo so per-frame front/sphere classification never re-runs Trim().ToLowerInvariant().
        const int ClassifyCacheLimit = 256;
        static readonly object ClassifyCacheLock = new object();
        static readonly System.Collections.Generic.Dictionary<string, ClassifyCacheEntry> ClassifyCache =
            new System.Collections.Generic.Dictionary<string, ClassifyCacheEntry>(64, System.StringComparer.Ordinal);

        /// <summary>
        /// Classifies a weather subtype name (memoized per exact name + hints; 0 B on cache hits).
        /// </summary>
        public static WeatherArchetype Classify(string name, WeatherDefHints hints)
        {
            if (string.IsNullOrWhiteSpace(name))
                return WeatherArchetype.Clear;

            lock (ClassifyCacheLock)
            {
                ClassifyCacheEntry entry;
                if (ClassifyCache.TryGetValue(name, out entry) && HintsEqual(ref entry.Hints, ref hints))
                    return entry.Result;
            }

            WeatherArchetype result = ClassifyUncached(name, hints);
            lock (ClassifyCacheLock)
            {
                if (ClassifyCache.Count >= ClassifyCacheLimit)
                    ClassifyCache.Clear();
                ClassifyCache[name] = new ClassifyCacheEntry { Hints = hints, Result = result };
            }
            return result;
        }

        static bool HintsEqual(ref WeatherDefHints a, ref WeatherDefHints b)
        {
            return a.HasLightning == b.HasLightning
                && a.FogDensity.Equals(b.FogDensity)
                && a.FogMultiplier.Equals(b.FogMultiplier)
                && a.FogColor.X.Equals(b.FogColor.X)
                && a.FogColor.Y.Equals(b.FogColor.Y)
                && a.FogColor.Z.Equals(b.FogColor.Z)
                && string.Equals(a.EffectName, b.EffectName, System.StringComparison.Ordinal);
        }

        static WeatherArchetype ClassifyUncached(string name, WeatherDefHints hints)
        {
            string s = name.Trim().ToLowerInvariant();
            if (s == "clear" || s == "none")
                return WeatherArchetype.Clear;

            // Phase 1: Known vanilla subtypes and well-established keyword archetypes
            // (checked before hint fallback so FogHeavy / AlienFogHeavy / MarsStormHeavy keep
            // their primary archetype even though vanilla SBC attaches lightning bolts to them).
            if (s.Contains("coldfront") || s.Contains("extremecold") ||
                s.Contains("heatwave") || s.Contains("extremeheat") ||
                s.Contains("lowwind") || s.Contains("highwind") ||
                s == "windonly" || s == "wind")
            {
                return WeatherArchetype.WindOnly;
            }

            if (s.Contains("electricstorm") || (s.Contains("electric") && s.Contains("storm")))
                return WeatherArchetype.ElectricStorm;

            if (s.Contains("ash") || s.Contains("volcan") || s.Contains("fallout") || s.Contains("ember") || s.Contains("cinder"))
                return WeatherArchetype.VolcanicAsh;

            if (s.Contains("hail"))
                return WeatherArchetype.Hail;

            if (s.Contains("blizzard") || s == "snowheavy" ||
                (s.Contains("snow") && (s.Contains("heavy") || s.Contains("storm") || s.Contains("extreme"))))
            {
                return WeatherArchetype.Blizzard;
            }

            if (s.Contains("snow") || s.Contains("frost") || s.Contains("sleet"))
                return WeatherArchetype.Snow;

            if (s.Contains("thunder"))
                return WeatherArchetype.Thunderstorm;

            if (s.Contains("rain") || s.Contains("drizzle") || s.Contains("monsoon"))
                return hints.HasLightning ? WeatherArchetype.Thunderstorm : WeatherArchetype.Rain;

            if (s.Contains("sand"))
                return WeatherArchetype.Sandstorm;

            if (s.Contains("dust") || (s.Contains("mars") && s.Contains("storm")))
                return WeatherArchetype.Dust;

            if (s.Contains("spore") || (s.Contains("alien") && s.Contains("fog")))
                return WeatherArchetype.AlienSpores;

            if (s.Contains("fog") || s.Contains("mist") || s.Contains("haze"))
                return WeatherArchetype.Fog;

            // Phase 2: Unknown modded weather fallback using WeatherDefHints
            return ClassifyFromHints(hints);
        }

        static WeatherArchetype ClassifyFromHints(WeatherDefHints hints)
        {
            float fogDensity = SanitizePositive(hints.FogDensity);
            Vector3 fogColor = SanitizeColor(hints.FogColor);
            bool warmDustHue = fogColor.X > fogColor.Z * 1.3f && fogColor.X > 0.35f;
            bool greenSporeHue = fogColor.Y > fogColor.X * 1.15f && fogColor.Y > fogColor.Z * 1.15f;

            string eff = string.IsNullOrWhiteSpace(hints.EffectName)
                ? string.Empty
                : hints.EffectName.Trim().ToLowerInvariant();

            if (eff.Length > 0)
            {
                if (eff.Contains("spore") || eff.Contains("alien"))
                    return WeatherArchetype.AlienSpores;
                if (eff.Contains("ash") || eff.Contains("volcan") || eff.Contains("ember") || eff.Contains("cinder") || eff.Contains("fallout"))
                    return WeatherArchetype.VolcanicAsh;
                if (eff.Contains("hail"))
                    return WeatherArchetype.Hail;
                if (eff.Contains("blizzard"))
                    return WeatherArchetype.Blizzard;
                if (eff.Contains("snow"))
                    return WeatherArchetype.Snow;
                if (eff.Contains("sand"))
                    return hints.HasLightning ? WeatherArchetype.ElectricStorm : WeatherArchetype.Sandstorm;
                if (eff.Contains("dust") || (eff.Contains("mars") && eff.Contains("storm")))
                    return hints.HasLightning ? WeatherArchetype.ElectricStorm : WeatherArchetype.Dust;
                if (eff.Contains("rain") || eff.Contains("drizzle") || eff.Contains("squall"))
                    return hints.HasLightning ? WeatherArchetype.Thunderstorm : WeatherArchetype.Rain;
                if (eff.Contains("wind"))
                    return WeatherArchetype.WindOnly;

                // Unknown non-empty particle effect name: infer cleanly from lightning + fog palette
                if (hints.HasLightning)
                    return warmDustHue ? WeatherArchetype.ElectricStorm : WeatherArchetype.Thunderstorm;
                if (greenSporeHue)
                    return WeatherArchetype.AlienSpores;
                if (warmDustHue)
                    return WeatherArchetype.Dust;
                return WeatherArchetype.Rain;
            }

            // No particle EffectName: fall back to fog density / lightning hints
            if (fogDensity > 1e-5f)
            {
                if (hints.HasLightning && warmDustHue)
                    return WeatherArchetype.ElectricStorm;
                return WeatherArchetype.Fog;
            }

            if (hints.HasLightning)
                return WeatherArchetype.Thunderstorm;

            return WeatherArchetype.Clear;
        }

        public static CoatingKind ToCoatingKind(WeatherArchetype archetype)
        {
            switch (archetype)
            {
                case WeatherArchetype.Rain:
                case WeatherArchetype.Thunderstorm:
                    return CoatingKind.Rain;

                case WeatherArchetype.Hail:
                case WeatherArchetype.Snow:
                case WeatherArchetype.Blizzard:
                    return CoatingKind.Snow;

                case WeatherArchetype.Dust:
                case WeatherArchetype.Sandstorm:
                case WeatherArchetype.AlienSpores:
                case WeatherArchetype.ElectricStorm:
                    return CoatingKind.Dust;

                case WeatherArchetype.VolcanicAsh:
                    return CoatingKind.Ash;

                default:
                    return CoatingKind.None;
            }
        }

        public static void GetDefaultFogProperties(
            WeatherArchetype archetype,
            float intensity,
            out Vector3 fogColor,
            out float fogDensity,
            out float fogMultiplier)
        {
            float t = Clamp01(intensity);
            switch (archetype)
            {
                case WeatherArchetype.Fog:
                    fogColor = new Vector3(0.81f, 0.81f, 0.81f);
                    fogDensity = 0.0085f * t;
                    fogMultiplier = t > 0f ? 1.0f : 0f;
                    break;

                case WeatherArchetype.Rain:
                case WeatherArchetype.Thunderstorm:
                    fogColor = new Vector3(0.75f, 0.78f, 0.82f);
                    fogDensity = 0.0022f * t;
                    fogMultiplier = t > 0f ? 1.0f : 0f;
                    break;

                case WeatherArchetype.Hail:
                    fogColor = new Vector3(0.80f, 0.82f, 0.84f);
                    fogDensity = 0.0045f * t;
                    fogMultiplier = t > 0f ? 0.8f : 0f;
                    break;

                case WeatherArchetype.Snow:
                    fogColor = new Vector3(0.81f, 0.81f, 0.83f);
                    fogDensity = 0.0018f * t;
                    fogMultiplier = t > 0f ? 1.0f : 0f;
                    break;

                case WeatherArchetype.Blizzard:
                    fogColor = new Vector3(0.81f, 0.82f, 0.85f);
                    fogDensity = 0.0065f * t;
                    fogMultiplier = t > 0f ? 1.0f : 0f;
                    break;

                case WeatherArchetype.Dust:
                    fogColor = new Vector3(0.69f, 0.50f, 0.36f);
                    fogDensity = 0.0250f * t;
                    fogMultiplier = t > 0f ? 0.75f : 0f;
                    break;

                case WeatherArchetype.Sandstorm:
                case WeatherArchetype.ElectricStorm:
                    fogColor = new Vector3(0.6925f, 0.5275f, 0.35f);
                    fogDensity = 0.0320f * t;
                    fogMultiplier = t > 0f ? 1.0f : 0f;
                    break;

                case WeatherArchetype.VolcanicAsh:
                    fogColor = new Vector3(0.32f, 0.29f, 0.28f);
                    fogDensity = 0.0180f * t;
                    fogMultiplier = t > 0f ? 1.0f : 0f;
                    break;

                case WeatherArchetype.AlienSpores:
                    fogColor = new Vector3(0.68f, 0.96f, 0.68f);
                    fogDensity = 0.0075f * t;
                    fogMultiplier = t > 0f ? 1.0f : 0f;
                    break;

                default:
                    fogColor = Vector3.Zero;
                    fogDensity = 0f;
                    fogMultiplier = 0f;
                    break;
            }
        }

        static float SanitizePositive(float v)
        {
            return (float.IsNaN(v) || float.IsInfinity(v) || v <= 0f) ? 0f : v;
        }

        static Vector3 SanitizeColor(Vector3 c)
        {
            return new Vector3(
                SanitizePositive(c.X),
                SanitizePositive(c.Y),
                SanitizePositive(c.Z));
        }

        static float Clamp01(float v)
        {
            if (float.IsNaN(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }
    }
}
