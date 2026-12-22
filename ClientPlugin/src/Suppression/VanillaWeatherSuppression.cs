using System;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Engine.Utils;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Audio;
using VRage.Game;
using VRageRender;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Health-gated Harmony suppression hooks for vanilla MySectorWeatherComponent visuals/audio
    /// and MyCloudRenderer. Every gate defaults false until enabled &amp; healthy, flips cleanly on
    /// fault/cutoff for instant next-frame vanilla rollback, and forces false on Sync.IsDedicated.
    /// Server-authoritative gameplay (MyExplosions, scheduling, hazards, solar/wind) is never altered.
    /// </summary>
    public static class VanillaWeatherSuppression
    {
        // Volatile per-layer suppression gates (all default false / uint.MaxValue)
        public static volatile bool SuppressParticles;
        public static volatile bool SuppressFog;
        public static volatile bool SuppressLightningDraw;
        public static volatile bool SuppressInstantThunder;
        public static volatile bool SuppressAmbientAudio;
        public static volatile uint SuppressCloudAtmosphereId = uint.MaxValue;
        public static volatile float SuppressCloudOrbitFade;
        public static volatile bool SuppressVanillaSun;
        public static volatile bool SuppressRandomWeather;
        public static volatile bool IsDedicatedOverride;
        public static volatile bool IsInstantThunderHooked;
        public static volatile bool IsCloudAlphaBlendHooked;
        public static volatile bool HasExternalFogOverride;

        // Captured vanilla fog properties (updated by ApplyCurrentWeather postfix BEFORE zeroing)
        public static Vector3 LastCapturedFogColor { get; private set; }
        public static float LastCapturedFogDensity { get; private set; }
        public static float LastCapturedFogMultiplier { get; private set; }
        public static float LastCapturedFogSkybox { get; private set; }
        public static float LastCapturedFogAtmo { get; private set; }
        public static bool HasCapturedFog { get; private set; }

        static bool _wasSuppressingAmbientAudio;

#if !WEATHER_NO_GAME
        // Live ambient acoustic context supplied by WeatherFrameSnapshot each frame
        static bool _hasAmbientContext;
        static float _liveWeatherIntensity;
        static float _liveWindGust;
        static CameraShelterState _liveShelterState;
        static bool _liveHelmetClosed;
        static bool _liveRealisticSound;
        static float _liveUnderwaterFactor;
        static float _liveUnderwaterEyeDepthM;

        static bool _particlesStoppedForSuppression;

        static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installedPatches =
            new List<KeyValuePair<MethodBase, MethodInfo>>();
        static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installedServerPatches =
            new List<KeyValuePair<MethodBase, MethodInfo>>();
        static Harmony _serverHarmony;

        static Action<string> _log;
        static bool _reflectionInitialized;

        static Func<MySectorWeatherComponent, List<MyParticleEffect>> _getParticleEffects;
        static Func<MySectorWeatherComponent, IMySourceVoice> _getAmbientSound;
        static Func<MySectorWeatherComponent, MyWeatherEffectDefinition> _getCurrentWeather;
        static Func<MySectorWeatherComponent, float> _getCurrentTransition;
        static Func<MySectorWeatherComponent, float> _getWeatherIntensity;
        static Func<MySectorWeatherComponent, float> _getVolumeTransitionSpeed;
        static Func<MySectorWeatherComponent, bool> _getInsideClosedCockpit;

        static MyCueId _lastAmbientCue;
        static bool _hasLastAmbientCue;

        // Vanilla sun flare. Revale Weather draws the disc. Hopeless Cosmos is not consulted.
        static bool _sunFlareReflectAttempted;
        static FieldInfo _sunFlareField;
        static PropertyInfo _sunFlareGlareOnProp;
        static MethodInfo _sunFlareUpdateLightMethod;
        static ReflectionFastPaths.FlareAccessors _flare; // compiled typed accessors: no object[]/boxed bool per call
        static bool _flareOffByUs;
        static long _flareNextCheckTicks;
        static int _flareBurstChecks;

        public static bool IsInstalled { get; private set; }
        public static bool IsServerHooksInstalled { get; private set; }
#else
        public static bool IsInstalled
        {
            get { return false; }
        }

        public static bool IsServerHooksInstalled
        {
            get { return false; }
        }
#endif

        public static bool ShouldSuppressParticles(bool isDedicated)
        {
            return !isDedicated && !IsDedicatedOverride && SuppressParticles;
        }

        public static bool ShouldSuppressFog(bool isDedicated)
        {
            return !isDedicated && !IsDedicatedOverride && SuppressFog;
        }

        /// <summary>
        /// Fog suppression gate evaluated inside ApplyCurrentWeatherPostfix: never clobber an external
        /// mod/plugin's IMyWeatherEffects fog override (such as RevaleTidewright / HopelessWater's
        /// FogTag + EncodeMult underwater optical fog or drained-room window fog).
        /// </summary>
        public static bool ShouldSuppressAppliedFog(bool isDedicated, bool hasExternalFogOverride)
        {
            return !hasExternalFogOverride && ShouldSuppressFog(isDedicated);
        }

        public static bool ShouldSuppressLightningDraw(bool isDedicated)
        {
            return !isDedicated && !IsDedicatedOverride && SuppressLightningDraw;
        }

        public static bool ShouldSuppressInstantThunder(bool isDedicated)
        {
            return !isDedicated && !IsDedicatedOverride && SuppressInstantThunder;
        }

        public static bool CanRunDelayedThunder(bool enableAudio, bool isInstalled, bool isDedicated)
        {
            return !isDedicated && !IsDedicatedOverride && enableAudio && isInstalled && IsInstantThunderHooked;
        }

        public static bool ShouldSuppressAmbientAudio(bool isDedicated)
        {
            return !isDedicated && !IsDedicatedOverride && SuppressAmbientAudio;
        }

        public static bool ShouldSuppressVanillaSun(bool isDedicated)
        {
            return !isDedicated && !IsDedicatedOverride && SuppressVanillaSun;
        }

        /// <summary>
        /// Pure server-side predicate controlling surgical suppression of SE's automatic
        /// MySectorWeatherComponent.CreateRandomWeather timer. Returns true ONLY when the
        /// synoptic scheduler is enabled on the server, the call is an automatic timer call
        /// (feedback == null, preserving Admin /weather random), the planet has an atmosphere,
        /// and PersistentWeather is unset.
        /// </summary>
        public static bool ShouldSuppressRandomWeather(
            bool enableSynoptic,
            bool isServer,
            bool hasFeedback,
            bool hasAtmosphere,
            bool hasPersistentWeather)
        {
            return enableSynoptic && isServer && !hasFeedback && hasAtmosphere && !hasPersistentWeather;
        }

        public static uint ComputeCloudSuppressionAtmosphereId(
            bool installed,
            bool busAfterAtmoActive,
            bool enableClouds,
            bool cloudsHealthy,
            bool combinedTripped,
            bool hasCloudPlanet,
            uint cloudAtmosphereId,
            float cloudOrbitFade,
            bool allowSmoothCrossfade = false)
        {
            float minFade = allowSmoothCrossfade ? 1e-4f : 0.5f;
            if (!installed
                || !busAfterAtmoActive
                || !enableClouds
                || !cloudsHealthy
                || combinedTripped
                || !hasCloudPlanet
                || cloudAtmosphereId == uint.MaxValue
                || float.IsNaN(cloudOrbitFade)
                || float.IsInfinity(cloudOrbitFade)
                || cloudOrbitFade <= minFade)
            {
                return uint.MaxValue;
            }
            return cloudAtmosphereId;
        }

        public static bool ShouldSuppressCloudsForAtmosphere(uint atmosphereId, bool isDedicated)
        {
            if (isDedicated || IsDedicatedOverride)
                return false;

            uint gate = SuppressCloudAtmosphereId;
            return gate != uint.MaxValue && atmosphereId == gate;
        }

        /// <summary>
        /// Computes the smooth alpha multiplier [0..1] for vanilla MyCloudRenderer on the given
        /// atmosphereId so deep-orbit handoff crossfades continuously (vanilla = 1 - volumetricFade)
        /// with zero single-frame pop-in.
        /// </summary>
        public static float ComputeVanillaCloudAlphaScale(uint atmosphereId, bool isDedicated)
        {
            if (!ShouldSuppressCloudsForAtmosphere(atmosphereId, isDedicated))
                return 1f;

            float fade = SuppressCloudOrbitFade;
            if (float.IsNaN(fade) || float.IsInfinity(fade) || fade <= 0f)
                return 1f;
            if (fade >= 0.999f)
                return 0f;
            return 1f - fade;
        }

        /// <summary>
        /// True when MyCloudRenderer.Render can be skipped completely (zero draw cost):
        /// either smooth alpha blending is hooked and volumetric fade is >= 0.999,
        /// or alpha blending is unavailable and legacy binary suppression is active.
        /// </summary>
        public static bool ShouldSkipVanillaCloudRender(uint atmosphereId, bool isDedicated)
        {
            if (!ShouldSuppressCloudsForAtmosphere(atmosphereId, isDedicated))
                return false;

            if (!IsCloudAlphaBlendHooked)
                return true;

            float fade = SuppressCloudOrbitFade;
            return !float.IsNaN(fade) && !float.IsInfinity(fade) && fade >= 0.999f;
        }

        public static bool ShouldSuppressParticlesLive()
        {
            return ShouldSuppressParticles(IsLiveDedicated());
        }

        public static bool ShouldSuppressFogLive()
        {
            return ShouldSuppressFog(IsLiveDedicated());
        }

        public static bool ShouldSuppressLightningDrawLive()
        {
            return ShouldSuppressLightningDraw(IsLiveDedicated());
        }

        public static bool ShouldSuppressInstantThunderLive()
        {
            return ShouldSuppressInstantThunder(IsLiveDedicated());
        }

        public static bool ShouldSuppressAmbientAudioLive()
        {
            return ShouldSuppressAmbientAudio(IsLiveDedicated());
        }

        public static bool ShouldSuppressVanillaSunLive()
        {
            return ShouldSuppressVanillaSun(IsLiveDedicated());
        }

        public static bool IsPendingAmbientPitchRestore
        {
            get { return _wasSuppressingAmbientAudio; }
        }

        /// <summary>
        /// Evaluates one frame's ambient audio suppression state and emits true on the first
        /// unsuppressed pass after suppression so an active voice restores FrequencyRatio = 1.0f.
        /// </summary>
        public static bool EvaluateAmbientAudioStep(bool suppressNow, out bool shouldRestorePitch)
        {
            if (!suppressNow)
            {
                shouldRestorePitch = _wasSuppressingAmbientAudio;
                _wasSuppressingAmbientAudio = false;
                return false;
            }

            _wasSuppressingAmbientAudio = true;
            shouldRestorePitch = false;
            return true;
        }

        public static void ResetAllGates()
        {
            SuppressParticles = false;
            SuppressFog = false;
            SuppressLightningDraw = false;
            SuppressInstantThunder = false;
            SuppressAmbientAudio = false;
            SuppressCloudAtmosphereId = uint.MaxValue;
            SuppressCloudOrbitFade = 0f;
            SuppressVanillaSun = false;
            SuppressRandomWeather = false;
            IsDedicatedOverride = false;
            HasExternalFogOverride = false;
#if !WEATHER_NO_GAME
            _particlesStoppedForSuppression = false;
            _hasLastAmbientCue = false;
#endif
        }

        public static void ResetCapturedFog()
        {
            LastCapturedFogColor = Vector3.Zero;
            LastCapturedFogDensity = 0f;
            LastCapturedFogMultiplier = 0f;
            LastCapturedFogSkybox = 0f;
            LastCapturedFogAtmo = 0f;
            HasCapturedFog = false;
        }

        public static void UpdateAmbientContext(WeatherFrameSnapshot snapshot)
        {
            if (snapshot == null)
            {
#if !WEATHER_NO_GAME
                _hasAmbientContext = false;
#endif
                return;
            }

            UpdateAmbientContext(
                snapshot.SmoothedIntensity,
                snapshot.WindGust,
                snapshot.ShelterState,
                snapshot.HelmetEnabled,
                snapshot.RealisticSound,
                snapshot.UnderwaterFactor,
                snapshot.UnderwaterEyeDepthM);
        }

        public static void UpdateAmbientContext(
            float weatherIntensity,
            float windGust,
            CameraShelterState shelter,
            bool helmetClosed,
            bool realisticSound,
            float underwaterFactor = 0f,
            float underwaterEyeDepthM = 0f)
        {
#if !WEATHER_NO_GAME
            _liveWeatherIntensity = weatherIntensity;
            _liveWindGust = windGust;
            _liveShelterState = shelter;
            _liveHelmetClosed = helmetClosed;
            _liveRealisticSound = realisticSound;
            _liveUnderwaterFactor = underwaterFactor;
            _liveUnderwaterEyeDepthM = underwaterEyeDepthM;
            _hasAmbientContext = true;
#endif
        }

        public static void SyncExternalSunInterop(bool takeOverSun)
        {
#if !WEATHER_NO_GAME
            if (Sync.IsDedicated || IsDedicatedOverride)
                takeOverSun = false;

            long nowTicks = Stopwatch.GetTimestamp();

            // Vanilla MySector.m_sunFlare glare toggle (checked every 1s while active).
            try
            {
                EnsureSunFlareReflection();
                ReflectionFastPaths.FlareAccessors flare = _flare;
                if (flare != null)
                {
                    // State-transition gate: nothing to do while we are not taking over and never switched the glare off.
                    // While taking over, re-assert at 1 Hz (vanilla may re-enable it) and during the post-switch burst.
                    bool needCheck = takeOverSun
                        ? (!_flareOffByUs || _flareBurstChecks > 0 || nowTicks >= _flareNextCheckTicks)
                        : _flareOffByUs;
                    if (needCheck)
                    {
                        if (_flareBurstChecks > 0)
                            _flareBurstChecks--;
                        _flareNextCheckTicks = nowTicks + Stopwatch.Frequency;
                        object light = flare.GetTarget();
                        if (light != null)
                        {
                            bool on = flare.GetFlag(light);
                            if (takeOverSun && on)
                            {
                                flare.SetFlag(light, false);
                                flare.Update(light);
                                _flareOffByUs = true;
                                _flareBurstChecks = 3;
                            }
                            else if (!takeOverSun && _flareOffByUs)
                            {
                                if (!on)
                                {
                                    flare.SetFlag(light, MyFakes.SUN_GLARE);
                                    flare.Update(light);
                                }
                                _flareOffByUs = false;
                            }
                        }
                    }
                }
            }
            catch
            {
            }
#endif
        }

        static bool IsLiveDedicated()
        {
#if !WEATHER_NO_GAME
            return Sync.IsDedicated;
#else
            return false;
#endif
        }

#if !WEATHER_NO_GAME
        public static void Install(Harmony h, Action<string> log = null)
        {
            _log = log;
            if (h == null || IsInstalled)
                return;

            if (Sync.IsDedicated)
            {
                Log("[VanillaWeatherSuppression] Skipped patch installation on dedicated server.");
                return;
            }

            EnsureReflectionInitialized();

            const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            Type swc = typeof(MySectorWeatherComponent);

            // 1. ApplyParticle Prefix
            MethodInfo applyParticle = swc.GetMethod("ApplyParticle", instAll);
            TryPatch(h, applyParticle,
                prefix: typeof(VanillaWeatherSuppression).GetMethod(nameof(ApplyParticlePrefix), BindingFlags.Static | BindingFlags.NonPublic),
                postfix: null,
                transpiler: null,
                label: "MySectorWeatherComponent.ApplyParticle");

            // 2. ApplyCurrentWeather Postfix
            MethodInfo applyCurrentWeather = swc.GetMethod("ApplyCurrentWeather", instAll);
            TryPatch(h, applyCurrentWeather,
                prefix: null,
                postfix: typeof(VanillaWeatherSuppression).GetMethod(nameof(ApplyCurrentWeatherPostfix), BindingFlags.Static | BindingFlags.NonPublic),
                transpiler: null,
                label: "MySectorWeatherComponent.ApplyCurrentWeather");

            // 3. Draw Transpiler (guards only m_lightnings DrawLine loop; preserves debug sphere draw)
            MethodInfo draw = swc.GetMethod("Draw", instAll);
            TryPatch(h, draw,
                prefix: null,
                postfix: null,
                transpiler: typeof(VanillaWeatherSuppression).GetMethod(nameof(TranspileWeatherDraw), BindingFlags.Static | BindingFlags.NonPublic),
                label: "MySectorWeatherComponent.Draw");

            // 4. EffectLightning.Init Transpiler (guards ONLY client BoltEmitter.PlaySound; leaves Sync.IsServer explosion untouched)
            Type effectLightning = swc.GetNestedType("EffectLightning", BindingFlags.NonPublic | BindingFlags.Public);
            MethodInfo lightningInit = effectLightning != null ? effectLightning.GetMethod("Init", instAll) : null;
            TryPatch(h, lightningInit,
                prefix: null,
                postfix: null,
                transpiler: typeof(VanillaWeatherSuppression).GetMethod(nameof(TranspileEffectLightningInit), BindingFlags.Static | BindingFlags.NonPublic),
                label: "MySectorWeatherComponent+EffectLightning.Init");

            // 5. ApplySound Prefix + Postfix (Prefix captures pre-vanilla volume; Postfix applies shelter/gust acoustics)
            MethodInfo applySound = swc.GetMethod("ApplySound", instAll);
            TryPatch(h, applySound,
                prefix: typeof(VanillaWeatherSuppression).GetMethod(nameof(ApplySoundPrefix), BindingFlags.Static | BindingFlags.NonPublic),
                postfix: typeof(VanillaWeatherSuppression).GetMethod(nameof(ApplySoundPostfix), BindingFlags.Static | BindingFlags.NonPublic),
                transpiler: null,
                label: "MySectorWeatherComponent.ApplySound");

            // 6. MyCloudRenderer.Render(MyRenderContext, uint) Prefix + Smooth Alpha-Crossfade Transpiler
            MethodInfo cloudRender = FindCloudRendererRender();
            TryPatch(h, cloudRender,
                prefix: typeof(VanillaWeatherSuppression).GetMethod(nameof(CloudRenderPrefix), BindingFlags.Static | BindingFlags.NonPublic),
                postfix: null,
                transpiler: typeof(VanillaWeatherSuppression).GetMethod(nameof(TranspileCloudRender), BindingFlags.Static | BindingFlags.NonPublic),
                label: "MyCloudRenderer.Render");

            // 7. MyRenderProxy.UpdateRenderEnvironment(ref MyEnvironmentData, bool) Prefix (suppresses flat 4.6-deg vanilla sun disc)
            MethodInfo updateRenderEnv = typeof(MyRenderProxy).GetMethod("UpdateRenderEnvironment", BindingFlags.Public | BindingFlags.Static);
            TryPatch(h, updateRenderEnv,
                prefix: typeof(VanillaWeatherSuppression).GetMethod(nameof(UpdateRenderEnvironmentPrefix), BindingFlags.Static | BindingFlags.NonPublic),
                postfix: null,
                transpiler: null,
                label: "MyRenderProxy.UpdateRenderEnvironment");

            IsInstalled = _installedPatches.Count > 0;
            InstallServerHooks(h, log);
        }

        /// <summary>
        /// Installs ONLY server-safe Harmony hooks (MySectorWeatherComponent.CreateRandomWeather)
        /// without touching client rendering, particles, clouds, or audio types. Safe to call
        /// directly from headless Dedicated Server and Torch plugins.
        /// </summary>
        public static void InstallServerHooks(Harmony harmony, Action<string> log = null)
        {
            if (log != null)
                _log = log;

            if (harmony == null || IsServerHooksInstalled)
                return;

            const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo createRandomWeather = typeof(MySectorWeatherComponent).GetMethod(
                "CreateRandomWeather",
                instAll,
                null,
                new[] { typeof(MyPlanet), typeof(Action<string>), typeof(int?) },
                null);

            MethodInfo prefix = typeof(VanillaWeatherSuppression).GetMethod(
                nameof(CreateRandomWeatherPrefix),
                BindingFlags.Static | BindingFlags.NonPublic);

            if (createRandomWeather == null || prefix == null)
            {
                Log("[VanillaWeatherSuppression] Missing server target method: MySectorWeatherComponent.CreateRandomWeather(MyPlanet, Action<string>, int?)");
                return;
            }

            try
            {
                harmony.Patch(createRandomWeather, prefix: new HarmonyMethod(prefix));
                _installedServerPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(createRandomWeather, prefix));
                _serverHarmony = harmony;
                IsServerHooksInstalled = true;
            }
            catch (Exception ex)
            {
                Log("[VanillaWeatherSuppression] Failed to patch MySectorWeatherComponent.CreateRandomWeather: " + ex.Message);
            }
        }

        public static void UninstallServerHooks(Harmony harmony = null)
        {
            SuppressRandomWeather = false;
            Harmony h = harmony ?? _serverHarmony;

            if (h != null)
            {
                for (int i = _installedServerPatches.Count - 1; i >= 0; i--)
                {
                    KeyValuePair<MethodBase, MethodInfo> entry = _installedServerPatches[i];
                    try
                    {
                        h.Unpatch(entry.Key, entry.Value);
                    }
                    catch (Exception ex)
                    {
                        Log("[VanillaWeatherSuppression] Server unpatch failed for " + entry.Key + ": " + ex.Message);
                    }
                }
            }

            _installedServerPatches.Clear();
            _serverHarmony = null;
            IsServerHooksInstalled = false;
        }

        public static void Uninstall(Harmony h)
        {
            UninstallServerHooks(h);
            SyncExternalSunInterop(false);
            RestoreLiveAmbientPitchIfPending();
            WeatherAudioController.RestoreAllUnderwaterFilteredVoices();
            ResetAllGates();
            _wasSuppressingAmbientAudio = false;
            ResetCapturedFog();
            _hasAmbientContext = false;
            _hasLastAmbientCue = false;

            if (h != null)
            {
                for (int i = _installedPatches.Count - 1; i >= 0; i--)
                {
                    KeyValuePair<MethodBase, MethodInfo> entry = _installedPatches[i];
                    try
                    {
                        h.Unpatch(entry.Key, entry.Value);
                    }
                    catch (Exception ex)
                    {
                        Log("[VanillaWeatherSuppression] Unpatch failed for " + entry.Key + ": " + ex.Message);
                    }
                }
            }

            _installedPatches.Clear();
            IsInstalled = false;
            IsInstantThunderHooked = false;
            IsCloudAlphaBlendHooked = false;
            _log = null;
        }

        static void RestoreLiveAmbientPitchIfPending()
        {
            if (!_wasSuppressingAmbientAudio || Sync.IsDedicated || _getAmbientSound == null)
                return;

            try
            {
                MySession session = MySession.Static;
                if (session == null)
                    return;

                MySectorWeatherComponent comp = session.GetComponent<MySectorWeatherComponent>();
                if (comp == null)
                    return;

                IMySourceVoice voice = _getAmbientSound(comp);
                if (voice != null && voice.IsValid)
                    voice.FrequencyRatio = 1.0f;
                WeatherAudioController.RestoreAllUnderwaterFilteredVoices();
            }
            catch
            {
            }
        }

        static void TryPatch(Harmony h, MethodBase target, MethodInfo prefix, MethodInfo postfix, MethodInfo transpiler, string label)
        {
            if (target == null)
            {
                Log("[VanillaWeatherSuppression] Missing target method: " + label);
                return;
            }

            try
            {
                h.Patch(
                    target,
                    prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix != null ? new HarmonyMethod(postfix) : null,
                    transpiler != null ? new HarmonyMethod(transpiler) : null);

                if (prefix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, prefix));
                if (postfix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, postfix));
                if (transpiler != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, transpiler));
            }
            catch (Exception ex)
            {
                Log("[VanillaWeatherSuppression] Failed to patch " + label + ": " + ex.Message);
            }
        }

        static MethodInfo FindCloudRendererRender()
        {
            Type cloudRenderer = AccessTools.TypeByName("VRageRender.MyCloudRenderer");
            if (cloudRenderer == null)
                return null;

            const BindingFlags flags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            MethodInfo[] methods = cloudRenderer.GetMethods(flags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (m.Name != "Render")
                    continue;

                ParameterInfo[] p = m.GetParameters();
                if (p.Length == 2 && p[1].ParameterType == typeof(uint))
                    return m;
            }
            return null;
        }

        static void EnsureReflectionInitialized()
        {
            if (_reflectionInitialized)
                return;
            _reflectionInitialized = true;

            Type swc = typeof(MySectorWeatherComponent);
            _getParticleEffects = CompileFieldGetter<List<MyParticleEffect>>(swc, "m_particleEffects");
            _getAmbientSound = CompileFieldGetter<IMySourceVoice>(swc, "m_ambientSound");
            _getCurrentWeather = CompileFieldGetter<MyWeatherEffectDefinition>(swc, "m_currentWeather");
            _getCurrentTransition = CompileFieldGetter<float>(swc, "m_currentTransition");
            _getWeatherIntensity = CompileFieldGetter<float>(swc, "m_weatherIntensity");
            _getVolumeTransitionSpeed = CompileFieldGetter<float>(swc, "m_volumeTransitionSpeed");
            _getInsideClosedCockpit = CompileFieldGetter<bool>(swc, "m_insideClosedCockpit");
        }

        static Func<MySectorWeatherComponent, TField> CompileFieldGetter<TField>(Type ownerType, string fieldName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                FieldInfo fi = ownerType.GetField(fieldName, flags);
                if (fi == null || !typeof(TField).IsAssignableFrom(fi.FieldType))
                    return null;

                ParameterExpression param = Expression.Parameter(ownerType, "c");
                Expression access = fi.FieldType == typeof(TField)
                    ? (Expression)Expression.Field(param, fi)
                    : Expression.Convert(Expression.Field(param, fi), typeof(TField));
                return Expression.Lambda<Func<MySectorWeatherComponent, TField>>(access, param).Compile();
            }
            catch
            {
                return null;
            }
        }

        static bool ApplyParticlePrefix(MySectorWeatherComponent __instance)
        {
            if (!ShouldSuppressParticlesLive())
            {
                _particlesStoppedForSuppression = false;
                return true;
            }

            if (!_particlesStoppedForSuppression)
            {
                _particlesStoppedForSuppression = true;
                StopLingeringParticles(__instance);
            }
            return false;
        }

        static void StopLingeringParticles(MySectorWeatherComponent instance)
        {
            if (instance == null || _getParticleEffects == null)
                return;

            List<MyParticleEffect> effects = _getParticleEffects(instance);
            if (effects == null)
                return;

            for (int i = 0; i < effects.Count; i++)
            {
                MyParticleEffect fx = effects[i];
                if (fx != null)
                {
                    if (!fx.IsStopped)
                        fx.Stop(instant: false);
                    effects[i] = null;
                }
            }
        }

        static void ApplyCurrentWeatherPostfix(MySectorWeatherComponent __instance)
        {
            if (Sync.IsDedicated)
                return;

            // Preserve external IMyWeatherEffects fog overrides (e.g. RevaleTidewright / HopelessWater
            // underwater optical fog & drained-room FogTag/EncodeMult): never zero them, never pollute
            // LastCapturedFog* with bit-encoded underwater tags, and clear stale HasCapturedFog so
            // Plugin.Update() keeps WeatherSphereReader's fresh curWeather.FogProperties while submerged.
            bool hasExternalFogOverride = __instance != null
                && (__instance.FogDensityOverride.HasValue
                    || __instance.FogMultiplierOverride.HasValue
                    || __instance.FogColorOverride.HasValue);
            HasExternalFogOverride = hasExternalFogOverride;
            if (hasExternalFogOverride)
            {
                ResetCapturedFog();
                return;
            }

            MyFogProperties fog = MySector.FogProperties;
            LastCapturedFogColor = fog.FogColor;
            LastCapturedFogDensity = fog.FogDensity;
            LastCapturedFogMultiplier = fog.FogMultiplier;
            LastCapturedFogSkybox = fog.FogSkybox;
            LastCapturedFogAtmo = fog.FogAtmo;
            HasCapturedFog = true;

            if (ShouldSuppressAppliedFog(Sync.IsDedicated, false))
            {
                MySector.FogProperties.FogDensity = 0f;
                MySector.FogProperties.FogMultiplier = 0f;
            }
        }

        static void ApplySoundPrefix(MySectorWeatherComponent __instance, out float __state)
        {
            __state = 0f;
            if (Sync.IsDedicated || !ShouldSuppressAmbientAudioLive() || __instance == null || _getAmbientSound == null)
                return;

            IMySourceVoice voice = _getAmbientSound(__instance);
            if (voice != null && voice.IsPlaying)
                __state = voice.Volume;
        }

        static void ApplySoundPostfix(MySectorWeatherComponent __instance, float __state)
        {
            if (Sync.IsDedicated || __instance == null || _getAmbientSound == null)
                return;

            IMySourceVoice voice = _getAmbientSound(__instance);

            bool shouldRestorePitch;
            if (!EvaluateAmbientAudioStep(ShouldSuppressAmbientAudioLive(), out shouldRestorePitch))
            {
                if (shouldRestorePitch)
                {
                    _hasLastAmbientCue = false;
                    if (voice != null && voice.IsValid)
                        voice.FrequencyRatio = 1.0f;
                    WeatherAudioController.RestoreAllUnderwaterFilteredVoices();
                }
                return;
            }

            if (voice == null || !voice.IsPlaying)
            {
                _hasLastAmbientCue = false;
                if (_liveUnderwaterFactor <= 1e-4f)
                    WeatherAudioController.RestoreAllUnderwaterFilteredVoices();
                return;
            }

            float startVol = (_hasLastAmbientCue && _lastAmbientCue == voice.CueEnum) ? __state : 0f;
            _lastAmbientCue = voice.CueEnum;
            _hasLastAmbientCue = true;

            MyWeatherEffectDefinition curWeather = _getCurrentWeather != null ? _getCurrentWeather(__instance) : null;
            float baseVol = (curWeather != null && !float.IsNaN(curWeather.AmbientVolume) && curWeather.AmbientVolume >= 0f)
                ? curWeather.AmbientVolume
                : 0.8f;

            float transition = _getCurrentTransition != null
                ? MathHelper.Clamp(_getCurrentTransition(__instance), 0f, 1f)
                : 1f;

            float lerpSpeed = _getVolumeTransitionSpeed != null
                ? MathHelper.Clamp(_getVolumeTransitionSpeed(__instance), 0.01f, 1f)
                : 0.05f;

            float intensity;
            float windGust;
            CameraShelterState shelter;
            bool helmetClosed;
            bool realisticSound;

            if (_hasAmbientContext)
            {
                intensity = _liveWeatherIntensity;
                windGust = _liveWindGust;
                shelter = _liveShelterState;
                helmetClosed = _liveHelmetClosed;
                realisticSound = _liveRealisticSound;
            }
            else
            {
                intensity = _getWeatherIntensity != null ? _getWeatherIntensity(__instance) : 0f;
                windGust = 0f;
                bool closedCockpit = _getInsideClosedCockpit != null && _getInsideClosedCockpit(__instance);
                shelter = closedCockpit ? CameraShelterState.ClosedCockpit : CameraShelterState.OpenOutdoors;
                var session = MySession.Static;
                realisticSound = session != null && session.Settings != null && session.Settings.RealisticSound;
                var localChar = session != null ? session.LocalCharacter : null;
                helmetClosed = localChar != null && localChar.OxygenComponent != null && localChar.OxygenComponent.HelmetEnabled;
            }

            AmbientAcousticParams acoustic = WeatherAudioController.ComputeAmbientGain(
                intensity,
                windGust,
                shelter,
                helmetClosed,
                realisticSound);

            float targetVol = MathHelper.Clamp(baseVol * transition * acoustic.Volume, 0f, baseVol * 1.5f);
            double nowMono = HopelessUnderwaterContract.MonoSeconds();
            object heartbeat = AppDomain.CurrentDomain.GetData(WeatherAudioController.ExternalUnderwaterAudioFilterKey);
            bool externalActive = WeatherAudioController.IsExternalUnderwaterAudioFilterActive(nowMono, heartbeat);
            if (!externalActive && _liveUnderwaterFactor > 1e-4f)
                targetVol *= WeatherAudioController.ComputeUnderwaterVolumeScale(_liveUnderwaterFactor, _liveUnderwaterEyeDepthM);
            WeatherAudioController.ApplyVoiceUnderwaterFilter(voice, _liveUnderwaterFactor, _liveUnderwaterEyeDepthM, externalActive);

            voice.SetVolume(MathHelper.Lerp(startVol, targetVol, lerpSpeed));
            voice.FrequencyRatio = acoustic.PitchScale;
        }

        static bool CloudRenderPrefix(uint atmosphereID)
        {
            return !ShouldSkipVanillaCloudRender(atmosphereID, Sync.IsDedicated);
        }

        public static float ScaleVanillaCloudAlpha(float alpha, uint atmosphereID)
        {
            return alpha * ComputeVanillaCloudAlphaScale(atmosphereID, Sync.IsDedicated);
        }

        static IEnumerable<CodeInstruction> TranspileCloudRender(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            ConstructorInfo vec4Ctor = AccessTools.Constructor(
                typeof(Vector4),
                new[] { typeof(float), typeof(float), typeof(float), typeof(float) });
            MethodInfo scaleHelper = AccessTools.Method(
                typeof(VanillaWeatherSuppression),
                nameof(ScaleVanillaCloudAlpha));

            if (vec4Ctor == null || scaleHelper == null)
            {
                IsCloudAlphaBlendHooked = false;
                Log("[VanillaWeatherSuppression] MyCloudRenderer.Render transpiler skipped: missing Vector4 ctor or alpha helper.");
                return codes;
            }

            int matchIndex = -1;
            int matchCount = 0;
            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction c = codes[i];
                if (c.opcode == OpCodes.Newobj && Equals(c.operand, vec4Ctor))
                {
                    matchIndex = i;
                    matchCount++;
                }
            }

            if (matchCount != 1)
            {
                IsCloudAlphaBlendHooked = false;
                Log("[VanillaWeatherSuppression] MyCloudRenderer.Render transpiler IL pattern mismatch (matches=" + matchCount + "); using prefix fallback.");
                return codes;
            }

            // Stack top right before newobj Vector4(mult, mult, mult, w) is float w.
            // Push arg 1 (uint atmosphereID) and call ScaleVanillaCloudAlpha(w, atmosphereID) to crossfade smoothly!
            var insertLdArg = new CodeInstruction(OpCodes.Ldarg_1);
            if (codes[matchIndex].labels.Count > 0)
            {
                insertLdArg.labels.AddRange(codes[matchIndex].labels);
                codes[matchIndex].labels.Clear();
            }
            var insertCall = new CodeInstruction(OpCodes.Call, scaleHelper);
            codes.Insert(matchIndex, insertCall);
            codes.Insert(matchIndex, insertLdArg);
            IsCloudAlphaBlendHooked = true;
            return codes;
        }

        static void UpdateRenderEnvironmentPrefix(ref MyEnvironmentData data)
        {
            if (!ShouldSuppressVanillaSunLive())
                return;

            var l = data.EnvironmentLight;
            l.SunDiscIntensity = 0f;
            data.EnvironmentLight = l;
        }

        static bool CreateRandomWeatherPrefix(MyPlanet planet, Action<string> feedback)
        {
            bool hasAtmosphere = planet != null && planet.HasAtmosphere;
            bool hasPersistentWeather = planet != null
                && planet.Generator != null
                && !string.IsNullOrEmpty(planet.Generator.PersistentWeather);

            return !ShouldSuppressRandomWeather(
                SuppressRandomWeather,
                Sync.IsServer,
                feedback != null,
                hasAtmosphere,
                hasPersistentWeather);
        }

        static void EnsureSunFlareReflection()
        {
            if (_sunFlareReflectAttempted)
                return;
            _sunFlareReflectAttempted = true;

            try
            {
                _sunFlareField = typeof(MySector).GetField("m_sunFlare", BindingFlags.NonPublic | BindingFlags.Static);
                Type lightType = _sunFlareField != null ? _sunFlareField.FieldType : null;
                if (lightType != null)
                {
                    const BindingFlags instAll = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                    _sunFlareGlareOnProp = lightType.GetProperty("GlareOn", instAll);
                    _sunFlareUpdateLightMethod = lightType.GetMethod("UpdateLight", instAll, null, Type.EmptyTypes, null);
                    _flare = ReflectionFastPaths.CompileFlare(_sunFlareField, _sunFlareGlareOnProp, _sunFlareUpdateLightMethod);
                }
            }
            catch
            {
                _sunFlareField = null;
                _sunFlareGlareOnProp = null;
                _sunFlareUpdateLightMethod = null;
                _flare = null;
            }
        }

        static void LogInterop(Action<string> log, string msg)
        {
            Action<string> target = log ?? _log;
            if (target != null)
            {
                try { target(msg); }
                catch { }
            }
        }

        static IEnumerable<CodeInstruction> TranspileWeatherDraw(IEnumerable<CodeInstruction> instructions, ILGenerator il)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo getIsPaused = AccessTools.PropertyGetter(typeof(MySandboxGame), "IsPaused");
            MethodInfo shouldSuppress = AccessTools.Method(typeof(VanillaWeatherSuppression), nameof(ShouldSuppressLightningDrawLive));

            if (getIsPaused == null || shouldSuppress == null)
            {
                Log("[VanillaWeatherSuppression] Draw transpiler skipped: missing MySandboxGame.IsPaused or helper method.");
                return codes;
            }

            int matchIndex = -1;
            int matchCount = 0;

            for (int i = 0; i + 3 < codes.Count; i++)
            {
                CodeInstruction c0 = codes[i];
                if ((c0.opcode != OpCodes.Call && c0.opcode != OpCodes.Callvirt) || !Equals(c0.operand, getIsPaused))
                    continue;

                CodeInstruction c1 = codes[i + 1];
                if ((c1.opcode != OpCodes.Brfalse_S && c1.opcode != OpCodes.Brfalse) || !(c1.operand is Label))
                    continue;

                if (codes[i + 2].opcode != OpCodes.Ret)
                    continue;

                Label targetLabel = (Label)c1.operand;
                if (codes[i + 3].labels.Contains(targetLabel))
                {
                    matchIndex = i;
                    matchCount++;
                }
            }

            if (matchCount != 1)
            {
                Log("[VanillaWeatherSuppression] Draw transpiler IL pattern mismatch (matches=" + matchCount + "); leaving vanilla Draw untouched.");
                return codes;
            }

            int insertIdx = matchIndex + 3;
            Label origEntryLabel = (Label)codes[matchIndex + 1].operand;
            Label runLoopLabel = il.DefineLabel();

            CodeInstruction loopHead = codes[insertIdx];
            loopHead.labels.Remove(origEntryLabel);
            loopHead.labels.Add(runLoopLabel);

            var callGate = new CodeInstruction(OpCodes.Call, shouldSuppress);
            callGate.labels.Add(origEntryLabel);
            if (loopHead.blocks.Count > 0)
            {
                callGate.blocks.AddRange(loopHead.blocks);
                loopHead.blocks.Clear();
            }

            var brRunLoop = new CodeInstruction(OpCodes.Brfalse_S, runLoopLabel);
            var retEarly = new CodeInstruction(OpCodes.Ret);

            codes.Insert(insertIdx, retEarly);
            codes.Insert(insertIdx, brRunLoop);
            codes.Insert(insertIdx, callGate);
            return codes;
        }

        static IEnumerable<CodeInstruction> TranspileEffectLightningInit(IEnumerable<CodeInstruction> instructions)
        {
            var codes = new List<CodeInstruction>(instructions);
            MethodInfo targetPlaySound = AccessTools.Method(
                typeof(MyEntity3DSoundEmitter),
                "PlaySound",
                new[]
                {
                    typeof(MySoundPair),
                    typeof(bool),
                    typeof(bool),
                    typeof(bool),
                    typeof(bool),
                    typeof(bool),
                    typeof(bool?),
                    typeof(bool),
                });
            MethodInfo helperPlay = AccessTools.Method(
                typeof(VanillaWeatherSuppression),
                nameof(PlayBoltSoundOrSuppress));

            if (targetPlaySound == null || helperPlay == null)
            {
                IsInstantThunderHooked = false;
                Log("[VanillaWeatherSuppression] EffectLightning.Init transpiler skipped: missing PlaySound or helper method.");
                return codes;
            }

            int matchIndex = -1;
            int matchCount = 0;

            for (int i = 0; i < codes.Count; i++)
            {
                CodeInstruction c = codes[i];
                if ((c.opcode == OpCodes.Callvirt || c.opcode == OpCodes.Call) && Equals(c.operand, targetPlaySound))
                {
                    matchIndex = i;
                    matchCount++;
                }
            }

            if (matchCount != 1)
            {
                IsInstantThunderHooked = false;
                Log("[VanillaWeatherSuppression] EffectLightning.Init IL pattern mismatch (matches=" + matchCount + "); leaving vanilla Init untouched.");
                return codes;
            }

            // Replace ONLY the BoltEmitter.PlaySound callvirt; Sync.IsServer MyExplosions.AddExplosion stays 100% untouched.
            codes[matchIndex].opcode = OpCodes.Call;
            codes[matchIndex].operand = helperPlay;
            IsInstantThunderHooked = true;
            return codes;
        }

        public static bool PlayBoltSoundOrSuppress(
            MyEntity3DSoundEmitter emitter,
            MySoundPair soundId,
            bool stopPrevious,
            bool skipIntro,
            bool force2D,
            bool alwaysHearOnRealistic,
            bool skipToEnd,
            bool? force3D,
            bool forcePlaySound)
        {
            if (ShouldSuppressInstantThunderLive())
                return false;

            if (emitter == null)
                return false;

            return emitter.PlaySound(
                soundId,
                stopPrevious,
                skipIntro,
                force2D,
                alwaysHearOnRealistic,
                skipToEnd,
                force3D,
                forcePlaySound);
        }

        static void Log(string msg)
        {
            if (_log != null)
            {
                try { _log(msg); }
                catch { }
            }
        }
#endif
    }
}
