using System;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using HarmonyLib;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using VRage.Game;
using VRage.ModAPI;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Dynamic session-scoped Harmony bridge for Workshop 571920453 (Aerodynamic Physics / SEDrag.CoreDrag).
    /// Runs identically on BOTH Dedicated/Torch servers and Pulsar clients (571920453 sets
    /// SERVER_ONLY_PHYSICS = false) so drag/lift, CAP/Thin-Wings/Control-Surfaces (2831593561),
    /// wind turbines, HUD gauges, volumetric clouds, and precipitation all obey ONE identical
    /// deterministic <see cref="SynopticWindField"/>.
    /// Zero SharpDX, RevRenderBus, or audio references (100% headless Torch-safe).
    /// </summary>
    public sealed class AeroWindBridge : IDisposable
    {
        public const string HarmonyId = "rev.revaleweather.aerobridge";
        const string CoreDragFullName = "SEDrag.CoreDrag";

        /// <summary>
        /// Pure cubic radial weather sphere intensity matching SE 1.211 MySectorWeatherComponent.GetWeatherRatio
        /// ((1 - r^3) * Clamp01(intensity) for dist &lt; radius, 0 otherwise) without camera-coupled
        /// AdjustIntensity or capsule-corridor matching. Identical on client and dedicated server.
        /// </summary>
        public static float ComputeRadialSphereIntensity(double distanceMeters, float radiusMeters, float sphereIntensity)
        {
            if (double.IsNaN(distanceMeters) || double.IsInfinity(distanceMeters) || distanceMeters < 0.0)
                return 0f;
            if (float.IsNaN(radiusMeters) || float.IsInfinity(radiusMeters) || radiusMeters <= 0f)
                return 0f;
            if (float.IsNaN(sphereIntensity) || float.IsInfinity(sphereIntensity) || sphereIntensity <= 0f)
                return 0f;
            if (distanceMeters >= (double)radiusMeters)
                return 0f;

            double r = distanceMeters / (double)radiusMeters;
            double ratio = 1.0 - r * r * r;
            if (ratio <= 0.0)
                return 0f;

            float clampedInt = sphereIntensity > 1f ? 1f : sphereIntensity;
            float res = (float)(ratio * clampedInt);
            return (!float.IsNaN(res) && !float.IsInfinity(res) && res > 0f) ? res : 0f;
        }

        static volatile bool _suppressPlasmaVisuals;

        /// <summary>
        /// Client-only gate (default false, ALWAYS false on a dedicated server): while true, Aerodynamic Physics' legacy
        /// reentry particle 2801 and "HeatLight" are suppressed in favour of the Revale GPU plasma sheath.
        /// Drag, lift, heat accumulation and ablation damage are never touched.
        /// </summary>
        public static bool SuppressPlasmaVisuals { get { return _suppressPlasmaVisuals; } }

        /// <summary>Pure gate predicate: suppression is only ever honored on non-dedicated clients.</summary>
        public static bool ShouldSuppressLegacyPlasmaVisuals(bool suppressRequested, bool isDedicated)
        {
            return suppressRequested && !isDedicated;
        }

        /// <summary>Plugin game thread: opens/closes the legacy visual suppression gate (closed instantly on fault, disable or GPU cutoff).</summary>
        public static void SetSuppressPlasmaVisuals(bool wanted, bool isDedicated)
        {
            _suppressPlasmaVisuals = ShouldSuppressLegacyPlasmaVisuals(wanted, isDedicated);
        }

#if !WEATHER_NO_GAME
        static readonly object _gate = new object();

        // Volatile/snapshot state read safely from SEDrag ParallelTasks worker threads
        static volatile bool _bridgeEnabled;
        static volatile bool _bridgeInstalled;
        static IWindFieldProvider _windProvider = SynopticWindField.Default;

        static Func<object> _getCoreDragInstance;
        static Func<object, object> _getBurningParticle;
        static Func<object, object> _getBurningLight;
        static Action<object> _closeParticle;
        static Action<object> _closeLight;
        static Func<object, object> _getSettings;
        static Func<object, bool> _getSimulateWind;
        static Func<object, float> _getGlobalWindMult;

        Harmony _harmony;
        readonly List<KeyValuePair<MethodBase, MethodInfo>> _installedPatches =
            new List<KeyValuePair<MethodBase, MethodInfo>>();

        bool _isSeDragDetected;
        bool _loggedStandbyForSession;
        Action<string> _log;

        public bool IsSeDragDetected
        {
            get { return _isSeDragDetected; }
        }

        public bool IsEnabled
        {
            get { return _bridgeEnabled; }
        }

        public bool IsActive
        {
            get { return _isSeDragDetected && _bridgeInstalled && _bridgeEnabled; }
        }

        public void SetEnabled(bool enabled)
        {
            _bridgeEnabled = enabled;
        }

        public void InstallForCurrentSession(WeatherConfig config, Action<string> log = null)
        {
            InstallForCurrentSession(
                enabled: config == null || config.EnableAeroWindBridge,
                provider: SynopticWindField.Default,
                log: log);
        }

        public void InstallForCurrentSession(bool enabled, IWindFieldProvider provider = null, Action<string> log = null)
        {
            lock (_gate)
            {
                _log = log ?? _log;
                _bridgeEnabled = enabled;
                _windProvider = provider ?? SynopticWindField.Default;

                if (_bridgeInstalled)
                    return;

                Type coreDragType = FindLiveCoreDragType();
                if (coreDragType == null)
                {
                    _isSeDragDetected = false;
                    if (!_loggedStandbyForSession)
                    {
                        _loggedStandbyForSession = true;
                        Log("[AeroWindBridge] SEDrag.CoreDrag (571920453) not loaded in this session — standby.");
                    }
                    return;
                }

                _isSeDragDetected = true;
                if (!CacheCoreDragAccessors(coreDragType))
                {
                    Log("[AeroWindBridge] Found SEDrag.CoreDrag but failed caching settings accessors — leaving 571920453 wind untouched.");
                    return;
                }

                const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo getWeatherMethod = coreDragType.GetMethod(
                    "GetWeatherAtPointWithWeather",
                    instAll,
                    null,
                    new[] { typeof(MyPlanet), typeof(Vector3D), typeof(double), typeof(IMyEntity) },
                    null);

                if (getWeatherMethod == null)
                {
                    Log("[AeroWindBridge] Missing SEDrag.CoreDrag.GetWeatherAtPointWithWeather(MyPlanet, Vector3D, double, IMyEntity) — standby.");
                    return;
                }

                MethodInfo weatherPrefix = typeof(AeroWindBridge).GetMethod(
                    nameof(GetWeatherAtPointWithWeatherPrefix),
                    BindingFlags.Static | BindingFlags.NonPublic);

                try
                {
                    _harmony = new Harmony(HarmonyId);
                    _harmony.Patch(getWeatherMethod, prefix: new HarmonyMethod(weatherPrefix));
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(getWeatherMethod, weatherPrefix));

                    if (!Sync.IsDedicated)
                    {
                        MethodInfo applyBaseWind = coreDragType.GetMethod("ApplyWindtoBaseGame", instAll, null, Type.EmptyTypes, null);
                        MethodInfo applyPrefix = typeof(AeroWindBridge).GetMethod(
                            nameof(ApplyWindtoBaseGamePrefix),
                            BindingFlags.Static | BindingFlags.NonPublic);

                        if (applyBaseWind != null && applyPrefix != null)
                        {
                            _harmony.Patch(applyBaseWind, prefix: new HarmonyMethod(applyPrefix));
                            _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(applyBaseWind, applyPrefix));
                        }
                    }

                    if (!Sync.IsDedicated)
                        InstallPlasmaVisualPatches(coreDragType.Assembly);

                    _bridgeInstalled = true;
                    Log("[AeroWindBridge] Bridged SEDrag.CoreDrag (571920453) -> SynopticWindField (patches="
                        + _installedPatches.Count + ", enabled=" + (_bridgeEnabled ? "ON" : "OFF") + ").");
                }
                catch (Exception ex)
                {
                    Log("[AeroWindBridge] Failed patching SEDrag.CoreDrag: " + ex.Message);
                    UninstallInternal();
                }
            }
        }

        public void Uninstall()
        {
            lock (_gate)
            {
                UninstallInternal();
                _loggedStandbyForSession = false;
            }
        }

        public void Dispose()
        {
            Uninstall();
        }

        void UninstallInternal()
        {
            _bridgeInstalled = false;
            _suppressPlasmaVisuals = false;

            if (_harmony != null)
            {
                for (int i = _installedPatches.Count - 1; i >= 0; i--)
                {
                    KeyValuePair<MethodBase, MethodInfo> entry = _installedPatches[i];
                    try
                    {
                        _harmony.Unpatch(entry.Key, entry.Value);
                    }
                    catch (Exception ex)
                    {
                        Log("[AeroWindBridge] Unpatch failed for " + entry.Key + ": " + ex.Message);
                    }
                }
                _harmony = null;
            }

            _installedPatches.Clear();
            _getCoreDragInstance = null;
            _getSettings = null;
            _getSimulateWind = null;
            _getGlobalWindMult = null;
            _getBurningParticle = null;
            _getBurningLight = null;
            _closeParticle = null;
            _closeLight = null;
            _isSeDragDetected = false;
        }

        /// <summary>
        /// Fail-soft Harmony prefixes on SEDrag.SEDrag.UpdateParticle / MyLightMethod (verified in 571920453 SEDrag.cs).
        /// Missing members simply leave the legacy visuals untouched.
        /// </summary>
        void InstallPlasmaVisualPatches(Assembly seDragAssembly)
        {
            try
            {
                Type seDrag = seDragAssembly != null ? seDragAssembly.GetType("SEDrag.SEDrag", false) : null;
                if (seDrag == null)
                {
                    Log("[AeroWindBridge] SEDrag.SEDrag not found — legacy reentry visuals left untouched.");
                    return;
                }

                const BindingFlags inst = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo updateParticle = seDrag.GetMethod("UpdateParticle", inst, null, Type.EmptyTypes, null);
                MethodInfo closeParticle = seDrag.GetMethod("CloseParticle", inst, null, Type.EmptyTypes, null);
                MethodInfo lightMethod = seDrag.GetMethod("MyLightMethod", inst, null, Type.EmptyTypes, null);
                MethodInfo closeLight = seDrag.GetMethod("CloseLight", inst, null, Type.EmptyTypes, null);
                FieldInfo particleField = FindInstanceField(seDrag, "burningparticle");
                FieldInfo lightField = FindInstanceField(seDrag, "burninglight");

                if (updateParticle != null && closeParticle != null && particleField != null)
                {
                    _getBurningParticle = CompileInstanceFieldGetter<object>(seDrag, particleField);
                    _closeParticle = CompileInstanceAction(seDrag, closeParticle);
                    MethodInfo prefix = typeof(AeroWindBridge).GetMethod(
                        nameof(UpdateParticlePrefix), BindingFlags.Static | BindingFlags.NonPublic);
                    if (_getBurningParticle != null && _closeParticle != null && prefix != null)
                    {
                        _harmony.Patch(updateParticle, prefix: new HarmonyMethod(prefix));
                        _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(updateParticle, prefix));
                    }
                }

                if (lightMethod != null && closeLight != null && lightField != null)
                {
                    _getBurningLight = CompileInstanceFieldGetter<object>(seDrag, lightField);
                    _closeLight = CompileInstanceAction(seDrag, closeLight);
                    MethodInfo prefix = typeof(AeroWindBridge).GetMethod(
                        nameof(MyLightMethodPrefix), BindingFlags.Static | BindingFlags.NonPublic);
                    if (_getBurningLight != null && _closeLight != null && prefix != null)
                    {
                        _harmony.Patch(lightMethod, prefix: new HarmonyMethod(prefix));
                        _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(lightMethod, prefix));
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[AeroWindBridge] Legacy reentry visual patches skipped: " + ex.Message);
            }
        }

        static FieldInfo FindInstanceField(Type type, string name)
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (Type t = type; t != null; t = t.BaseType)
            {
                FieldInfo fi = t.GetField(name, flags);
                if (fi != null)
                    return fi;
            }
            return null;
        }

        static Action<object> CompileInstanceAction(Type ownerType, MethodInfo method)
        {
            try
            {
                ParameterExpression obj = Expression.Parameter(typeof(object), "o");
                return Expression.Lambda<Action<object>>(
                    Expression.Call(Expression.Convert(obj, ownerType), method), obj).Compile();
            }
            catch
            {
                return null;
            }
        }

        static bool UpdateParticlePrefix(object __instance)
        {
            try
            {
                if (!ShouldSuppressLegacyPlasmaVisuals(_suppressPlasmaVisuals, Sync.IsDedicated))
                    return true;
                Func<object, object> getter = _getBurningParticle;
                Action<object> close = _closeParticle;
                if (getter != null && close != null && __instance != null && getter(__instance) != null)
                    close(__instance);
                return false;
            }
            catch
            {
                return true;
            }
        }

        static bool MyLightMethodPrefix(object __instance)
        {
            try
            {
                if (!ShouldSuppressLegacyPlasmaVisuals(_suppressPlasmaVisuals, Sync.IsDedicated))
                    return true;
                Func<object, object> getter = _getBurningLight;
                Action<object> close = _closeLight;
                if (getter != null && close != null && __instance != null && getter(__instance) != null)
                    close(__instance);
                return false;
            }
            catch
            {
                return true;
            }
        }

        static Type FindLiveCoreDragType()
        {
            Assembly[] assemblies;
            try
            {
                assemblies = AppDomain.CurrentDomain.GetAssemblies();
            }
            catch
            {
                return null;
            }

            // Scan newest assemblies first and ONLY return a type whose static CoreDrag.instance is live
            // (never fall back to a dead unloaded world's stale script assembly across reloads).
            for (int i = assemblies.Length - 1; i >= 0; i--)
            {
                Assembly asm = assemblies[i];
                if (asm == null)
                    continue;

                Type candidate = null;
                try
                {
                    candidate = asm.GetType(CoreDragFullName, throwOnError: false);
                }
                catch
                {
                    continue;
                }

                if (candidate == null)
                    continue;

                try
                {
                    FieldInfo instField = candidate.GetField("instance", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                    if (instField != null && instField.GetValue(null) != null)
                        return candidate;
                }
                catch
                {
                }
            }

            return null;
        }

        static bool CacheCoreDragAccessors(Type coreDragType)
        {
            const BindingFlags staticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags instFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            FieldInfo instanceField = coreDragType.GetField("instance", staticFlags);
            FieldInfo settingsField = coreDragType.GetField("settings", instFlags);
            PropertyInfo settingsProp = settingsField == null ? coreDragType.GetProperty("settings", instFlags) : null;

            Type settingsType = settingsField != null
                ? settingsField.FieldType
                : (settingsProp != null ? settingsProp.PropertyType : null);

            if (settingsType == null)
                return false;

            Func<object> getInstance = instanceField != null
                ? CompileStaticFieldGetter(instanceField)
                : null;
            Func<object, object> getSettings = settingsField != null
                ? CompileInstanceFieldGetter<object>(coreDragType, settingsField)
                : CompileInstancePropertyGetter<object>(coreDragType, settingsProp);

            if (getSettings == null)
                return false;

            Func<object, bool> getSimulateWind = CompileMemberGetter<bool>(settingsType, "SimulateWind", instFlags);
            Func<object, float> getGlobalWindMult = CompileMemberGetter<float>(settingsType, "GlobalWindSpeedMultiplier", instFlags);

            if (getSimulateWind == null || getGlobalWindMult == null)
                return false;

            _getCoreDragInstance = getInstance;
            _getSettings = getSettings;
            _getSimulateWind = getSimulateWind;
            _getGlobalWindMult = getGlobalWindMult;
            return true;
        }

        static Func<object> CompileStaticFieldGetter(FieldInfo fi)
        {
            try
            {
                Expression access = Expression.Convert(Expression.Field(null, fi), typeof(object));
                return Expression.Lambda<Func<object>>(access).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, TVal> CompileMemberGetter<TVal>(Type ownerType, string memberName, BindingFlags flags)
        {
            PropertyInfo pi = ownerType.GetProperty(memberName, flags);
            if (pi != null && typeof(TVal).IsAssignableFrom(pi.PropertyType))
                return CompileInstancePropertyGetter<TVal>(ownerType, pi);

            FieldInfo fi = ownerType.GetField(memberName, flags);
            if (fi != null && typeof(TVal).IsAssignableFrom(fi.FieldType))
                return CompileInstanceFieldGetter<TVal>(ownerType, fi);

            return null;
        }

        static Func<object, TVal> CompileInstanceFieldGetter<TVal>(Type ownerType, FieldInfo fi)
        {
            try
            {
                ParameterExpression obj = Expression.Parameter(typeof(object), "o");
                Expression access = Expression.Field(Expression.Convert(obj, ownerType), fi);
                if (fi.FieldType != typeof(TVal))
                    access = Expression.Convert(access, typeof(TVal));
                return Expression.Lambda<Func<object, TVal>>(access, obj).Compile();
            }
            catch
            {
                return null;
            }
        }

        static Func<object, TVal> CompileInstancePropertyGetter<TVal>(Type ownerType, PropertyInfo pi)
        {
            try
            {
                ParameterExpression obj = Expression.Parameter(typeof(object), "o");
                Expression access = Expression.Property(Expression.Convert(obj, ownerType), pi);
                if (pi.PropertyType != typeof(TVal))
                    access = Expression.Convert(access, typeof(TVal));
                return Expression.Lambda<Func<object, TVal>>(access, obj).Compile();
            }
            catch
            {
                return null;
            }
        }

        static bool GetWeatherAtPointWithWeatherPrefix(
            object __instance,
            MyPlanet __0,
            Vector3D __1,
            ref Vector3D __result)
        {
            if (!_bridgeEnabled || !_bridgeInstalled)
                return true;

            // Snapshot delegates locally so concurrent Uninstall() can never race to NullReferenceException
            Func<object> getInstance = _getCoreDragInstance;
            Func<object, object> getSettings = _getSettings;
            Func<object, bool> getSimulateWind = _getSimulateWind;
            Func<object, float> getGlobalWindMult = _getGlobalWindMult;
            IWindFieldProvider provider = _windProvider ?? SynopticWindField.Default;

            if (getSettings == null || getSimulateWind == null || getGlobalWindMult == null)
                return true;

            try
            {
                object owner = __instance ?? (getInstance != null ? getInstance() : null);
                object settings = owner != null ? getSettings(owner) : null;
                if (settings == null)
                {
                    __result = Vector3D.Zero;
                    return false;
                }

                // RF-4: strictly obey 571920453's SimulateWind setting
                bool simulateWind = getSimulateWind(settings);
                if (!simulateWind)
                {
                    __result = Vector3D.Zero;
                    return false;
                }

                MyPlanet planet = __0;
                if (planet == null || planet.Closed || planet.MarkedForClose || !planet.HasAtmosphere || planet.PositionComp == null)
                {
                    __result = Vector3D.Zero;
                    return false;
                }

                float globalMult = getGlobalWindMult(settings);
                if (!CloudField.IsFiniteFloat(globalMult) || globalMult <= 0f)
                {
                    __result = Vector3D.Zero;
                    return false;
                }

                MySession session = MySession.Static;
                double syncedSimSec = WeatherDriver.ResolveSyncedSimSeconds(
                    session != null ? session.GameplayFrameCounter : 0,
                    0.0);

                bool hasWeather = false;
                Vector3D stormVel = Vector3D.Zero;
                float windMod = 0f;
                float intensity = 0f;

                try
                {
                    MySectorWeatherComponent weatherComp = session != null
                        ? session.GetComponent<MySectorWeatherComponent>()
                        : null;
                    List<MyObjectBuilder_WeatherPlanetData> planetDataList = weatherComp != null
                        ? weatherComp.GetWeatherPlanetData()
                        : null;
                    if (planetDataList != null)
                    {
                        long targetPlanetId = planet.EntityId;
                        MyObjectBuilder_WeatherEffect bestEffect = null;
                        float bestIntensity = 0f;

                        int pCount = planetDataList.Count;
                        for (int p = 0; p < pCount; p++)
                        {
                            MyObjectBuilder_WeatherPlanetData pData = planetDataList[p];
                            if (pData == null || pData.PlanetId != targetPlanetId || pData.Weathers == null)
                                continue;

                            List<MyObjectBuilder_WeatherEffect> weathers = pData.Weathers;
                            int wCount = weathers.Count;
                            for (int w = 0; w < wCount; w++)
                            {
                                MyObjectBuilder_WeatherEffect ef = weathers[w];
                                if (ef == null || ef.Radius <= 0f || string.IsNullOrEmpty(ef.Weather))
                                    continue;

                                double dist = Vector3D.Distance(__1, ef.Position);
                                float candIntensity = ComputeRadialSphereIntensity(dist, ef.Radius, ef.Intensity);
                                if (candIntensity > bestIntensity)
                                {
                                    bestIntensity = candIntensity;
                                    bestEffect = ef;
                                }
                            }
                            break;
                        }

                        if (bestEffect != null && bestIntensity > 0.001f)
                        {
                            hasWeather = true;
                            stormVel = bestEffect.Velocity;
                            intensity = bestIntensity;
                            MyWeatherEffectDefinition def = MyDefinitionManager.Static != null
                                ? MyDefinitionManager.Static.GetWeatherEffect(bestEffect.Weather)
                                : null;
                            if (def != null)
                                windMod = def.WindOutputModifier;
                        }
                    }
                }
                catch
                {
                }

                var query = new SynopticWindQuery
                {
                    PlanetCenter = planet.PositionComp.GetPosition(),
                    WorldPos = __1,
                    PlanetAvgRadius = planet.AverageRadius,
                    SyncedSimSec = syncedSimSec,
                    SimulateWindEnabled = true,
                    GlobalWindSpeedMultiplier = globalMult,
                    BasePlanetWindSpeed = SynopticWindField.DefaultBasePlanetWindSpeed,
                    HasActiveWeather = hasWeather,
                    ActiveStormVelocity = stormVel,
                    ActiveWeatherWindOutputModifier = windMod,
                    ActiveWeatherIntensity = intensity,
                    HeadingOverrideDeg = float.NaN,
                };

                __result = provider.EvaluateWind(query);
                return false;
            }
            catch
            {
                return true;
            }
        }

        static bool ApplyWindtoBaseGamePrefix()
        {
            return !(_bridgeEnabled && _bridgeInstalled && VanillaWeatherSuppression.SuppressParticles);
        }

        void Log(string msg)
        {
            if (_log != null)
            {
                try { _log(msg); }
                catch { }
            }
        }
#else
        public bool IsSeDragDetected { get { return false; } }
        public bool IsEnabled { get { return false; } }
        public bool IsActive { get { return false; } }
        public void SetEnabled(bool enabled) { }
        public void Uninstall() { }
        public void Dispose() { }
#endif
    }
}
