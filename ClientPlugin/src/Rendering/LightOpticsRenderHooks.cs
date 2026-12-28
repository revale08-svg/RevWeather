#if !WEATHER_NO_GAME
using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using HarmonyLib;
using SharpDX.Direct3D11;
using SharpDX.DXGI;
using VRage.Render.Scene;
using VRage.Render.Scene.Components;
using VRageMath;
using VRageRender;
using VRageRender.Messages;

namespace Revale.Weather
{
    /// <summary>
    /// Client-only zero-allocation render hooks for Phase 6 Physically Based Light Optics:
    /// 1. MyRenderProxy.UpdateRenderLight Prefix: stamps MyLightLayout._pad (innerCos, emitterRadius)
    ///    thread-safely from the ConcurrentDictionary pad table populated by LightOpticsHooks.
    /// 2. VRage.Render11.Scene.Components.MyLightComponent.UpdateData Postfix: forces
    ///    m_viewProjectionIndex = -1 on small ApertureCos or narrow-beam Range changes so shadow &amp;
    ///    ReflectorMask projections track every slider adjustment.
    /// 3. MyLightsRendering.CullSpotLights Prefix + RenderSpotlights IL Transpiler: raises the visible
    ///    spotlight cap from 32 to MaxVisibleSpotlights (default 128) with 10% distance hysteresis.
    /// 4. MyShadows.PrepareSpotlights Prefix: drives CachedSpotShadowScheduler for up to
    ///    MaxShadowedSpotlights (default 16) cached light-world-space shadow maps while strictly
    ///    emitting &lt;= 4 per-frame depth renders (ViewIndex 0..3) and VRAM-tiering slots &gt;= 4 (&lt;= 512 px).
    ///
    /// Excluded from RevaleWeatherTorch.csproj (lives in src/Rendering/); toggles back to exact vanilla
    /// 32 visible / 4 shadowed / _pad == (0,0) when WeatherConfig.EnableLightOptics == false.
    /// </summary>
    public static class LightOpticsRenderHooks
    {
        private struct PadEntry
        {
            public float SpotPadX;
            public float SpotPadY;
            public float PointPadX;
            public float PointPadY;
            public bool HasSpot;
            public bool HasPoint;
        }

        private sealed class ApertureBox
        {
            public bool Initialized;
            public float ApertureCos;
            public float Range;
        }

        private delegate void AddShadowmapQueryDelegate(
            object queriesObj,
            object depthTexObj,
            Vector2I texSize,
            Vector3D camPos,
            MatrixD worldToProj,
            MatrixD localToProj,
            Matrix proj,
            Vector3D viewOrigin,
            int viewIndex,
            HashSet<uint> ignoredEntities);

        private static readonly object _installLock = new object();
        private static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installedPatches =
            new List<KeyValuePair<MethodBase, MethodInfo>>();

        // Thread-safe pad table: written from worker threads in MyLightingLogic.UpdateLightProperties,
        // read from MyRenderProxy.UpdateRenderLight.
        private static readonly ConcurrentDictionary<uint, PadEntry> _padTable =
            new ConcurrentDictionary<uint, PadEntry>();

        // GC-safe per-MyLightComponent ApertureCos/Range tracker (zero leaks when lights are destroyed).
        private static readonly ConditionalWeakTable<object, ApertureBox> _apertureTracker =
            new ConditionalWeakTable<object, ApertureBox>();

        // Render-thread-only scheduler, hysteresis culler, and reusable scratch buffers (zero steady-state allocs).
        private static readonly CachedSpotShadowScheduler _shadowScheduler = new CachedSpotShadowScheduler();
        private static readonly SpotlightHysteresisCuller _spotCuller = new SpotlightHysteresisCuller();

        private static readonly List<KeyValuePair<long, float>> _cullDistScratch =
            new List<KeyValuePair<long, float>>(256);
        private static readonly List<int> _cullSelectedScratch = new List<int>(256);

        private static readonly List<ShadowSpotCandidate> _shadowCandidatesScratch =
            new List<ShadowSpotCandidate>(64);
        private static readonly List<object> _shadowCandidateLightsScratch = new List<object>(64);
        private static readonly Dictionary<long, object> _shadowCandidateByKeyScratch =
            new Dictionary<long, object>(64);
        private static readonly List<ShadowRenderAssignment> _shadowRenderScratch =
            new List<ShadowRenderAssignment>(CachedSpotShadowScheduler.MaxPerFrameRenderViews);
        private static readonly List<KeyValuePair<long, int>> _shadowReadyScratch =
            new List<KeyValuePair<long, int>>(CachedSpotShadowScheduler.MaxSupportedPoolSlots);

        private static volatile WeatherConfig _config = WeatherConfig.CreateDefault();
        private static volatile bool _serverOpticsAllowed = true;
        private static Action<string> _log;

        // Cross-thread atomic reset flags (set on UpdateThread in ResetSessionState, consumed on RenderThread).
        private static int _pendingShadowReset;
        private static int _pendingCullReset;

        private static bool _cullWasActive;
        private static bool _shadowSchedulerWasActive;
        private static int _lastObservedPoolCount;

        private static int _cullFaultLogged;
        private static int _shadowFaultLogged;

        private static bool _reflectionInitialized;
        private static bool _cullDelegatesReady;
        private static bool _shadowDelegatesReady;
        private static volatile bool _renderSpotTranspilerMatched;

        // Resolved VRage.Render11 types (via AccessTools.TypeByName — no VRage.Render11.dll csproj reference)
        private static Type _r11LightCompType;
        private static Type _lightsRenderingType;
        private static Type _shadowsType;
        private static MethodInfo _prepareSpotlightsMethod;
        private static Action<object> _invokeOriginalPrepareSpotlights;

        // Compiled zero-allocation Expression delegates for MyLightComponent
        private static Action<object, int> _setViewProjectionIndex;
        private static Action<object, float> _setViewerDistSqFast;
        private static Action<object, int> _setLastSpotShadowIndex;
        private static Func<object, MatrixD> _getSpotlightViewProj;
        private static Func<object, Matrix> _getSpotlightProj;
        private static Func<object, HashSet<uint>> _getEntitiesIgnoringShadow;

        // Compiled zero-allocation Expression delegates for MyLightsRendering.CullSpotLights
        private static Func<object, object> _getCullQueryResults;
        private static Func<object, IList> _getCullResultsSpotLights;
        private static Action<object, object> _setCullResultsSpotLights;
        private static Func<IList> _getLightsOutputList;
        private static Action<object> _setLightsOutputList;
        private static Action<object> _clearFastSpotList;

        // Compiled zero-allocation Expression delegates for MyShadows.PrepareSpotlights
        private static Func<object, IList> _getTempShadowLights;
        private static Func<object, object> _getShadowMapsPool;
        private static Func<object, object> _getShadowmapQueries;
        private static Action<object, int> _setUsedShadowMaps;
        private static Func<object, int> _getShadowPoolCount;
        private static Func<object, int, object> _getShadowPoolTexture;
        private static Action<object, int, object> _setShadowPoolLight;
        private static Action<object, object, object> _addShadowPoolEntry;
        private static Func<int> _getUserShadowSpotResolution;
        private static Func<Vector3D> _getRenderCameraPosition;
        private static Func<int, object> _createDepthTexture;
        private static Func<object, Vector2I> _getTextureSize;
        private static AddShadowmapQueryDelegate _addShadowmapQuery;

        public static bool IsInstalled { get; private set; }
        public static bool RenderSpotlightsTranspilerMatched { get { return _renderSpotTranspilerMatched; } }
        public static bool CullDelegatesReady { get { return _cullDelegatesReady; } }
        public static bool ShadowDelegatesReady { get { return _shadowDelegatesReady; } }

        public static bool Install(Harmony harmony, WeatherConfig cfg, Action<string> log)
        {
            lock (_installLock)
            {
                _config = cfg ?? WeatherConfig.CreateDefault();
                _log = log;

                if (harmony == null)
                    return false;
                if (IsInstalled)
                    return true;

                Interlocked.Exchange(ref _cullFaultLogged, 0);
                Interlocked.Exchange(ref _shadowFaultLogged, 0);
                _renderSpotTranspilerMatched = false;

                EnsureRender11Reflection();

                const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags statAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic;
                Type self = typeof(LightOpticsRenderHooks);

                // 1. MyRenderProxy.UpdateRenderLight(ref UpdateRenderLightData data) Prefix
                MethodInfo updateRenderLight = typeof(MyRenderProxy).GetMethod(
                    "UpdateRenderLight",
                    statAll,
                    null,
                    new[] { typeof(UpdateRenderLightData).MakeByRefType() },
                    null);
                TryPatch(
                    harmony,
                    updateRenderLight,
                    prefix: self.GetMethod(nameof(UpdateRenderLightPrefix), statNonPub),
                    postfix: null,
                    transpiler: null,
                    label: "MyRenderProxy.UpdateRenderLight");

                // 2. VRage.Render11.Scene.Components.MyLightComponent.UpdateData(ref UpdateRenderLightData data) Postfix
                if (_r11LightCompType != null && _setViewProjectionIndex != null)
                {
                    MethodInfo updateData = _r11LightCompType.GetMethod(
                        "UpdateData",
                        instAll,
                        null,
                        new[] { typeof(UpdateRenderLightData).MakeByRefType() },
                        null);
                    TryPatch(
                        harmony,
                        updateData,
                        prefix: null,
                        postfix: self.GetMethod(nameof(LightComponentUpdateDataPostfix), statNonPub),
                        transpiler: null,
                        label: "MyLightComponent.UpdateData");
                }
                else
                {
                    Log("[LightOpticsRenderHooks] MyLightComponent.UpdateData hook skipped (reflection unavailable).");
                }

                // 3. MyLightsRendering.RenderSpotlights IL Transpiler + CullSpotLights Prefix
                if (_lightsRenderingType != null)
                {
                    MethodInfo renderSpotlights = _lightsRenderingType.GetMethod("RenderSpotlights", statAll);
                    TryPatch(
                        harmony,
                        renderSpotlights,
                        prefix: null,
                        postfix: null,
                        transpiler: self.GetMethod(nameof(RenderSpotlightsTranspiler), statNonPub),
                        label: "MyLightsRendering.RenderSpotlights");

                    if (_cullDelegatesReady)
                    {
                        MethodInfo cullSpotLights = _lightsRenderingType.GetMethod("CullSpotLights", statAll);
                        TryPatch(
                            harmony,
                            cullSpotLights,
                            prefix: self.GetMethod(nameof(CullSpotLightsPrefix), statNonPub),
                            postfix: null,
                            transpiler: null,
                            label: "MyLightsRendering.CullSpotLights");
                    }
                    else
                    {
                        Log("[LightOpticsRenderHooks] MyLightsRendering.CullSpotLights hook skipped (delegates unavailable).");
                    }
                }
                else
                {
                    Log("[LightOpticsRenderHooks] VRage.Render11.LightingStage.MyLightsRendering type not found.");
                }

                // 4. VRageRender.MyShadows.PrepareQueries Transpiler -> PrepareSpotlightsTrampoline
                // Intercepts the sole call to PrepareSpotlights() inside PrepareQueries(MyRenderContext)
                // (zero modreq) so Harmony 3 on .NET Framework 4.8 does not fail re-emitting
                // PrepareSpotlights() IL (which calls IMyActor.get_WorldMatrix() modreq(InAttribute)).
                if (_shadowsType != null && _shadowDelegatesReady)
                {
                    _prepareSpotlightsMethod = _shadowsType.GetMethod("PrepareSpotlights", instAll, null, Type.EmptyTypes, null);
                    MethodInfo prepareQueries = null;
                    MethodInfo[] shadowMethods = _shadowsType.GetMethods(instAll);
                    for (int i = 0; i < shadowMethods.Length; i++)
                    {
                        if (shadowMethods[i].Name == "PrepareQueries" && shadowMethods[i].GetParameters().Length == 1)
                        {
                            prepareQueries = shadowMethods[i];
                            break;
                        }
                    }

                    TryPatch(
                        harmony,
                        prepareQueries,
                        prefix: null,
                        postfix: null,
                        transpiler: self.GetMethod(nameof(PrepareQueriesTranspiler), statNonPub),
                        label: "MyShadows.PrepareQueries->PrepareSpotlights");
                }
                else
                {
                    Log("[LightOpticsRenderHooks] MyShadows.PrepareSpotlights hook skipped (delegates unavailable).");
                }

                IsInstalled = _installedPatches.Count > 0;
                Log("[LightOpticsRenderHooks] Installed patches=" + _installedPatches.Count
                    + " (cullReady=" + _cullDelegatesReady
                    + ", transpilerMatched=" + _renderSpotTranspilerMatched
                    + ", shadowReady=" + _shadowDelegatesReady + ")");
                return IsInstalled;
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (_installLock)
            {
                if (harmony != null)
                {
                    for (int i = _installedPatches.Count - 1; i >= 0; i--)
                    {
                        KeyValuePair<MethodBase, MethodInfo> entry = _installedPatches[i];
                        try
                        {
                            harmony.Unpatch(entry.Key, entry.Value);
                        }
                        catch (Exception ex)
                        {
                            Log("[LightOpticsRenderHooks] Unpatch failed for " + entry.Key + ": " + ex.Message);
                        }
                    }
                }

                _installedPatches.Clear();
                _padTable.Clear();
                _serverOpticsAllowed = true;
                Interlocked.Exchange(ref _pendingShadowReset, 1);
                Interlocked.Exchange(ref _pendingCullReset, 1);
                _renderSpotTranspilerMatched = false;
                _prepareSpotlightsMethod = null;
                _invokeOriginalPrepareSpotlights = null;
                IsInstalled = false;
                _log = null;
            }
        }

        public static void UpdateConfig(WeatherConfig cfg)
        {
            _config = cfg ?? WeatherConfig.CreateDefault();
        }

        /// <summary>
        /// Applies session-scoped authoritative server optics enable state received from LightOpticsHooks
        /// (via MsgServerLimits 0x04) without mutating the client's local WeatherConfig.
        /// </summary>
        public static void SetServerOpticsAllowed(bool allowed)
        {
            _serverOpticsAllowed = allowed;
        }

        /// <summary>
        /// Thread-safe session unload reset: clears the concurrent pad table immediately, restores
        /// server-allowed state to true, and flags the render-thread shadow scheduler &amp; hysteresis
        /// culler for atomic reset on their next tick.
        /// </summary>
        public static void ResetSessionState()
        {
            _padTable.Clear();
            _serverOpticsAllowed = true;
            Interlocked.Exchange(ref _pendingShadowReset, 1);
            Interlocked.Exchange(ref _pendingCullReset, 1);
        }

        /// <summary>
        /// Thread-safe per-render-object _pad update called from LightOpticsHooks (including parallel
        /// worker threads inside MyLightingLogic.UpdateLightProperties).
        /// </summary>
        public static void SetLightPad(uint renderObjectId, float padX, float padY, bool isSpot)
        {
            if (renderObjectId == uint.MaxValue)
                return;

            float safeX = IsFinite(padX) ? padX : 0f;
            float safeY = IsFinite(padY) ? padY : 0f;

            _padTable.AddOrUpdate(
                renderObjectId,
                delegate(uint key)
                {
                    var fresh = default(PadEntry);
                    if (isSpot)
                    {
                        fresh.SpotPadX = safeX;
                        fresh.SpotPadY = safeY;
                        fresh.HasSpot = true;
                    }
                    else
                    {
                        fresh.PointPadX = safeX;
                        fresh.PointPadY = safeY;
                        fresh.HasPoint = true;
                    }
                    return fresh;
                },
                delegate(uint key, PadEntry existing)
                {
                    if (isSpot)
                    {
                        existing.SpotPadX = safeX;
                        existing.SpotPadY = safeY;
                        existing.HasSpot = true;
                    }
                    else
                    {
                        existing.PointPadX = safeX;
                        existing.PointPadY = safeY;
                        existing.HasPoint = true;
                    }
                    return existing;
                });
        }

        public static void RemoveLightPad(uint renderObjectId)
        {
            if (renderObjectId == uint.MaxValue)
                return;

            PadEntry ignored;
            _padTable.TryRemove(renderObjectId, out ignored);
        }

        private static bool IsOpticsEnabled()
        {
            WeatherConfig cfg = _config;
            return cfg != null && cfg.EnableLightOptics && _serverOpticsAllowed;
        }

        /// <summary>
        /// Dynamic spotlight draw cap called directly by the transpiled MyLightsRendering.RenderSpotlights loop.
        /// Reverts cleanly to vanilla 32 whenever local or authoritative server EnableLightOptics is disabled.
        /// </summary>
        public static int GetEffectiveMaxVisibleSpotlights()
        {
            WeatherConfig cfg = _config;
            if (cfg == null || !cfg.EnableLightOptics || !_serverOpticsAllowed)
                return 32;

            return ClampInt(cfg.MaxVisibleSpotlights, 32, 256);
        }

        // ---------------------------------------------------------------------
        // Harmony callbacks (all hot-path callbacks are zero steady-state alloc)
        // ---------------------------------------------------------------------

        private static void UpdateRenderLightPrefix(ref UpdateRenderLightData data)
        {
            if (!IsOpticsEnabled())
                return;

            PadEntry entry;
            if (!_padTable.TryGetValue(data.ID, out entry))
                return;

            if (entry.HasSpot)
                data.SpotLight.Light._pad = new Vector2(entry.SpotPadX, entry.SpotPadY);
            if (entry.HasPoint)
                data.PointLight._pad = new Vector2(entry.PointPadX, entry.PointPadY);
        }

        private static void LightComponentUpdateDataPostfix(object __instance, ref UpdateRenderLightData data)
        {
            if (__instance == null || _setViewProjectionIndex == null)
                return;

            if (!data.SpotLightOn)
                return;

            // Track ApertureCos/Range unconditionally (even when EnableLightOptics is false) so toggling
            // optics off->on or on->off with small angle/range deltas always invalidates m_viewProjectionIndex.
            ApertureBox box = _apertureTracker.GetOrCreateValue(__instance);
            float curCos = data.SpotLight.ApertureCos;
            float curRange = data.SpotLight.Light.Range;

            if (box.Initialized)
            {
                if (Math.Abs(curCos - box.ApertureCos) > 1e-4f
                    || Math.Abs(curRange - box.Range) > 1e-2f)
                {
                    _setViewProjectionIndex(__instance, -1);
                }
            }
            else
            {
                box.Initialized = true;
            }

            box.ApertureCos = curCos;
            box.Range = curRange;
        }

        private static bool CullSpotLightsPrefix(object query)
        {
            if (Interlocked.Exchange(ref _pendingCullReset, 0) != 0)
            {
                _spotCuller.Reset();
                _cullWasActive = false;
            }

            if (!IsOpticsEnabled() || !_cullDelegatesReady || query == null)
            {
                if (_cullWasActive)
                {
                    _spotCuller.Reset();
                    _cullWasActive = false;
                }
                return true; // vanilla 32-spotlight cull
            }

            try
            {
                object results = _getCullQueryResults(query);
                if (results == null)
                    return true;

                IList spotLights = _getCullResultsSpotLights(results);
                if (spotLights == null)
                    return true;

                _cullWasActive = true;
                int count = spotLights.Count;
                int maxVisible = _renderSpotTranspilerMatched ? GetEffectiveMaxVisibleSpotlights() : 32;

                _cullDistScratch.Clear();
                for (int i = 0; i < count; i++)
                {
                    var lc = spotLights[i] as MyLightComponent;
                    float distSq = float.MaxValue;
                    long key = 0L;

                    if (lc != null)
                    {
                        IMyActor owner = lc.Owner;
                        if (owner != null && !owner.IsDestroyed)
                        {
                            distSq = MathHelper.RoundOn2(owner.CalculateCameraDistanceSquaredFast());
                            key = ComputeLightKey(lc, owner);
                        }
                        else
                        {
                            key = ComputeLightKey(lc, null);
                        }

                        if (_setViewerDistSqFast != null)
                            _setViewerDistSqFast(lc, distSq);
                    }

                    _cullDistScratch.Add(new KeyValuePair<long, float>(key, distSq));
                }

                _spotCuller.SelectVisibleIndices(
                    _cullDistScratch,
                    maxVisible,
                    SpotlightHysteresisCuller.DefaultHysteresisFactor,
                    _cullSelectedScratch);

                if (count <= maxVisible)
                    return false; // hysteresis visible set updated; skip vanilla 32 cull

                IList outputList = _getLightsOutputList();
                if (outputList == null)
                    return true;

                _clearFastSpotList(outputList);
                int selCount = _cullSelectedScratch.Count;
                for (int i = 0; i < selCount; i++)
                {
                    int idx = _cullSelectedScratch[i];
                    if ((uint)idx < (uint)count)
                        outputList.Add(spotLights[idx]);
                }

                _setCullResultsSpotLights(results, outputList);
                _setLightsOutputList(spotLights);
                _clearFastSpotList(spotLights);
                return false;
            }
            catch (Exception ex)
            {
                LogFaultOnce(ref _cullFaultLogged, "CullSpotLightsPrefix error (reverting to vanilla 32-spotlight cull): " + ex.Message);
                return true;
            }
        }

        private static IEnumerable<CodeInstruction> RenderSpotlightsTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            MethodInfo getMaxMethod = typeof(LightOpticsRenderHooks).GetMethod(
                nameof(GetEffectiveMaxVisibleSpotlights),
                BindingFlags.Static | BindingFlags.Public);

            if (getMaxMethod == null)
            {
                _renderSpotTranspilerMatched = false;
                Log("[LightOpticsRenderHooks] RenderSpotlightsTranspiler: getter not found; leaving vanilla IL intact.");
                return list;
            }

            int matchIdx = -1;
            int matchCount = 0;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ci = list[i];
                bool isConst32 =
                    (ci.opcode == OpCodes.Ldc_I4_S && ci.operand is sbyte && (sbyte)ci.operand == 32)
                    || (ci.opcode == OpCodes.Ldc_I4 && ci.operand is int && (int)ci.operand == 32);

                if (isConst32)
                {
                    matchIdx = i;
                    matchCount++;
                }
            }

            if (matchCount != 1 || matchIdx < 0)
            {
                _renderSpotTranspilerMatched = false;
                Log("[LightOpticsRenderHooks] RenderSpotlightsTranspiler: expected 1 ldc.i4 32 site, found " + matchCount + "; leaving vanilla IL intact.");
                return list;
            }

            // Mutating opcode/operand in place preserves labels and exception blocks on the instruction.
            list[matchIdx].opcode = OpCodes.Call;
            list[matchIdx].operand = getMaxMethod;
            _renderSpotTranspilerMatched = true;
            Log("[LightOpticsRenderHooks] RenderSpotlightsTranspiler: patched spotlight draw cap at IL index " + matchIdx + " -> GetEffectiveMaxVisibleSpotlights().");
            return list;
        }

        private static IEnumerable<CodeInstruction> PrepareQueriesTranspiler(IEnumerable<CodeInstruction> instructions)
        {
            var list = new List<CodeInstruction>(instructions);
            MethodInfo prepareSpotlights = _prepareSpotlightsMethod;
            MethodInfo trampoline = typeof(LightOpticsRenderHooks).GetMethod(
                nameof(PrepareSpotlightsTrampoline),
                BindingFlags.Static | BindingFlags.Public);

            if (prepareSpotlights == null || trampoline == null)
            {
                Log("[LightOpticsRenderHooks] PrepareQueriesTranspiler: target or trampoline missing; leaving vanilla IL intact.");
                return list;
            }

            int matchIdx = -1;
            int matchCount = 0;
            MethodInfo matchedCall = null;
            for (int i = 0; i < list.Count; i++)
            {
                CodeInstruction ci = list[i];
                if ((ci.opcode == OpCodes.Call || ci.opcode == OpCodes.Callvirt) && ci.operand is MethodInfo mi)
                {
                    bool isOriginal = mi == prepareSpotlights;
                    bool isPriorTrampoline = mi != trampoline && mi.IsStatic && mi.Name == "PrepareSpotlightsTrampoline"
                        && mi.ReturnType == typeof(void) && mi.GetParameters().Length == 1;
                    if (isOriginal || isPriorTrampoline)
                    {
                        matchIdx = i;
                        matchedCall = mi;
                        matchCount++;
                    }
                }
            }

            if (matchCount != 1 || matchIdx < 0 || matchedCall == null)
            {
                Log("[LightOpticsRenderHooks] PrepareQueriesTranspiler: expected 1 PrepareSpotlights call, found " + matchCount + "; leaving vanilla IL intact.");
                return list;
            }

            try
            {
                ParameterExpression pShadows = Expression.Parameter(typeof(object), "shadows");
                Expression callExpr = matchedCall.IsStatic
                    ? Expression.Call(matchedCall, Expression.Convert(pShadows, matchedCall.GetParameters()[0].ParameterType))
                    : Expression.Call(Expression.Convert(pShadows, matchedCall.DeclaringType), matchedCall);
                _invokeOriginalPrepareSpotlights = Expression.Lambda<Action<object>>(callExpr, pShadows).Compile();
            }
            catch (Exception ex)
            {
                Log("[LightOpticsRenderHooks] PrepareQueriesTranspiler: delegate compile failed: " + ex.Message);
                return list;
            }

            list[matchIdx].opcode = OpCodes.Call;
            list[matchIdx].operand = trampoline;
            return list;
        }

        public static void PrepareSpotlightsTrampoline(object shadowsInstance)
        {
            if (PrepareSpotlightsPrefix(shadowsInstance))
            {
                Action<object> orig = _invokeOriginalPrepareSpotlights;
                if (orig != null)
                    orig(shadowsInstance);
            }
        }

        private static bool PrepareSpotlightsPrefix(object __instance)
        {
            if (Interlocked.Exchange(ref _pendingShadowReset, 0) != 0)
            {
                _shadowScheduler.Reset();
                _shadowSchedulerWasActive = false;
                _lastObservedPoolCount = 0;
            }

            WeatherConfig cfg = _config;
            bool opticsActive = IsOpticsEnabled()
                && cfg != null
                && cfg.MaxShadowedSpotlights > CachedSpotShadowScheduler.MaxPerFrameRenderViews;

            if (!opticsActive || !_shadowDelegatesReady || __instance == null)
            {
                if (_shadowSchedulerWasActive)
                {
                    _shadowScheduler.Reset();
                    _shadowSchedulerWasActive = false;
                    _lastObservedPoolCount = 0;

                    if (_shadowDelegatesReady && __instance != null)
                    {
                        try
                        {
                            object rollbackPool = _getShadowMapsPool(__instance);
                            if (rollbackPool != null)
                            {
                                int cnt = _getShadowPoolCount(rollbackPool);
                                for (int i = 0; i < cnt; i++)
                                    _setShadowPoolLight(rollbackPool, i, null);
                            }
                        }
                        catch
                        {
                        }
                    }
                }
                return true; // vanilla 4-shadow PrepareSpotlights runs untouched
            }

            object queries = null;
            bool addedAnyQuery = false;
            try
            {
                IList tempLights = _getTempShadowLights(__instance);
                object pool = _getShadowMapsPool(__instance);
                queries = _getShadowmapQueries(__instance);
                if (tempLights == null || pool == null || queries == null)
                    return true;

                int poolCount = _getShadowPoolCount(pool);

                // Device-reset / MyShadows.UnloadResources() guard:
                // if pool textures were disposed and cleared, force scheduler reset so recreated slots re-render cleanly.
                if (poolCount == 0 && (_shadowScheduler.ActiveReadySlotCount > 0 || _lastObservedPoolCount > 0))
                    _shadowScheduler.Reset();

                _shadowSchedulerWasActive = true;

                Vector3D camPos = _getRenderCameraPosition();
                int userSpotRes = _getUserShadowSpotResolution();
                int maxPoolSlots = ClampInt(
                    cfg.MaxShadowedSpotlights,
                    CachedSpotShadowScheduler.MaxPerFrameRenderViews,
                    CachedSpotShadowScheduler.MaxSupportedPoolSlots);

                _shadowCandidatesScratch.Clear();
                _shadowCandidateLightsScratch.Clear();
                _shadowCandidateByKeyScratch.Clear();

                int tempCount = tempLights.Count;
                for (int i = 0; i < tempCount; i++)
                {
                    object lcObj = tempLights[i];
                    if (lcObj == null)
                        continue;

                    // Match vanilla MyShadows.cs:136 — reset every shadow candidate before binding ready slots.
                    _setLastSpotShadowIndex(lcObj, int.MaxValue);

                    var lc = lcObj as MyLightComponent;
                    if (lc == null)
                        continue;

                    IMyActor owner = lc.Owner;
                    if (owner == null || owner.IsDestroyed)
                        continue;

                    UpdateRenderLightData data = lc.Data;
                    if (!data.SpotLightOn || !data.CastShadows)
                        continue;

                    MatrixD wm = owner.WorldMatrix;
                    long lightKey = ComputeLightKey(lc, owner);
                    float distSq = (float)Vector3D.DistanceSquared(wm.Translation, camPos);

                    _shadowCandidatesScratch.Add(new ShadowSpotCandidate
                    {
                        LightKey = lightKey,
                        WorldPos = wm.Translation,
                        Forward = new Vector3((float)wm.Forward.X, (float)wm.Forward.Y, (float)wm.Forward.Z),
                        Up = new Vector3((float)wm.Up.X, (float)wm.Up.Y, (float)wm.Up.Z),
                        Range = data.SpotLight.Light.Range,
                        ApertureCos = data.SpotLight.ApertureCos,
                        ViewerDistSq = distSq,
                    });
                    _shadowCandidateLightsScratch.Add(lcObj);
                    _shadowCandidateByKeyScratch[lightKey] = lcObj;
                }

                _shadowRenderScratch.Clear();
                _shadowReadyScratch.Clear();
                _shadowScheduler.ScheduleFrame(
                    _shadowCandidatesScratch,
                    maxPoolSlots,
                    _shadowRenderScratch,
                    _shadowReadyScratch);

                int highestSlotNeeded = -1;
                for (int i = 0; i < _shadowReadyScratch.Count; i++)
                {
                    int slot = _shadowReadyScratch[i].Value;
                    if (slot > highestSlotNeeded)
                        highestSlotNeeded = slot;
                }
                for (int i = 0; i < _shadowRenderScratch.Count; i++)
                {
                    int slot = _shadowRenderScratch[i].PoolSlot;
                    if (slot > highestSlotNeeded)
                        highestSlotNeeded = slot;
                }

                // Lazily grow m_shadowmapsPool with VRAM-tiered resolution (slots >= 4 capped at <= 512 px).
                while (poolCount <= highestSlotNeeded)
                {
                    int slotRes = CachedSpotShadowScheduler.ComputePoolSlotResolution(poolCount, userSpotRes);
                    object tex = _createDepthTexture(slotRes);
                    if (tex == null)
                        throw new InvalidOperationException("MyManagers.RwTextures.CreateDepth returned null for pool slot " + poolCount);
                    _addShadowPoolEntry(pool, tex, null);
                    poolCount++;
                }
                _lastObservedPoolCount = poolCount;

                // Clear all pool Light references first so evicted or unrendered slots are never matched by GetShadowMap.
                for (int i = 0; i < poolCount; i++)
                    _setShadowPoolLight(pool, i, null);

                // RF-3 Never-Rendered Safety Guard: expose ONLY ready bindings returned by ScheduleFrame.
                int highestReadySlot = -1;
                for (int i = 0; i < _shadowReadyScratch.Count; i++)
                {
                    KeyValuePair<long, int> binding = _shadowReadyScratch[i];
                    int slot = binding.Value;
                    if (slot < 0 || slot >= poolCount)
                        continue;

                    object lcObj;
                    if (!_shadowCandidateByKeyScratch.TryGetValue(binding.Key, out lcObj) || lcObj == null)
                        continue;

                    _setShadowPoolLight(pool, slot, lcObj);
                    _setLastSpotShadowIndex(lcObj, slot);
                    if (slot > highestReadySlot)
                        highestReadySlot = slot;
                }

                _setUsedShadowMaps(__instance, highestReadySlot + 1);

                // Append ONLY the <= 4 scheduled depth render passes (strict ViewIndex 0..3 invariant!).
                MatrixD camTrans = MatrixD.CreateTranslation(camPos);
                int renderCount = _shadowRenderScratch.Count;
                if (renderCount > CachedSpotShadowScheduler.MaxPerFrameRenderViews)
                    renderCount = CachedSpotShadowScheduler.MaxPerFrameRenderViews;

                for (int i = 0; i < renderCount; i++)
                {
                    ShadowRenderAssignment assign = _shadowRenderScratch[i];
                    if (assign.ViewIndex < 0 || assign.ViewIndex >= CachedSpotShadowScheduler.MaxPerFrameRenderViews)
                        continue;
                    if (assign.PoolSlot < 0 || assign.PoolSlot >= poolCount)
                        continue;
                    if ((uint)assign.CandidateIndex >= (uint)_shadowCandidateLightsScratch.Count)
                        continue;

                    object lcObj = _shadowCandidateLightsScratch[assign.CandidateIndex];
                    var lc = lcObj as MyLightComponent;
                    if (lc == null || lc.Owner == null || lc.Owner.IsDestroyed)
                        continue;

                    object depthTex = _getShadowPoolTexture(pool, assign.PoolSlot);
                    if (depthTex == null)
                        continue;

                    Vector2I texSize = _getTextureSize(depthTex);
                    if (texSize.X <= 0 || texSize.Y <= 0)
                        continue;

                    MatrixD worldToProj = _getSpotlightViewProj(lcObj);
                    MatrixD localToProj = camTrans * worldToProj;
                    Matrix proj = _getSpotlightProj(lcObj);
                    Vector3D viewOrigin = lc.Owner.WorldMatrix.Translation;
                    HashSet<uint> ignoredEntities = _getEntitiesIgnoringShadow(lcObj);

                    _addShadowmapQuery(
                        queries,
                        depthTex,
                        texSize,
                        camPos,
                        worldToProj,
                        localToProj,
                        proj,
                        viewOrigin,
                        assign.ViewIndex,
                        ignoredEntities);
                    addedAnyQuery = true;
                }

                return false;
            }
            catch (Exception ex)
            {
                LogFaultOnce(ref _shadowFaultLogged, "PrepareSpotlightsPrefix error (reverting to vanilla 4-shadow path): " + ex.Message);
                _shadowScheduler.Reset();
                _shadowSchedulerWasActive = false;
                if (addedAnyQuery)
                {
                    IList queryList = queries as IList;
                    if (queryList != null)
                    {
                        try { queryList.Clear(); }
                        catch { }
                    }
                }
                return true;
            }
        }

        // ---------------------------------------------------------------------
        // Zero-allocation VRage.Render11 Expression compilation
        // ---------------------------------------------------------------------

        private static void EnsureRender11Reflection()
        {
            if (_reflectionInitialized)
                return;
            _reflectionInitialized = true;

            _r11LightCompType = AccessTools.TypeByName("VRage.Render11.Scene.Components.MyLightComponent");
            _lightsRenderingType = AccessTools.TypeByName("VRage.Render11.LightingStage.MyLightsRendering");
            _shadowsType = AccessTools.TypeByName("VRageRender.MyShadows");

            if (_r11LightCompType != null)
            {
                _setViewProjectionIndex = CompileObjectFieldSetter<int>(_r11LightCompType, "m_viewProjectionIndex");
                _setViewerDistSqFast = CompileObjectFieldSetter<float>(_r11LightCompType, "ViewerDistanceSquaredFast");
                _setLastSpotShadowIndex = CompileObjectFieldSetter<int>(_r11LightCompType, "LastSpotShadowIndex");
                _getSpotlightViewProj = CompileObjectPropertyGetter<MatrixD>(_r11LightCompType, "SpotlightViewProjection");
                _getSpotlightProj = CompileObjectPropertyGetter<Matrix>(_r11LightCompType, "SpotlightProjection");
                _getEntitiesIgnoringShadow = CompileObjectNoArgMethod<HashSet<uint>>(_r11LightCompType, "GetEntitiesIgnoringShadow");
            }

            CompileCullDelegates();
            CompileShadowDelegates();
        }

        private static void CompileCullDelegates()
        {
            _cullDelegatesReady = false;
            try
            {
                Type cullQueryType = AccessTools.TypeByName("VRage.Render11.Culling.MyCullQuery");
                Type cullResultsType = AccessTools.TypeByName("VRage.Render11.Culling.MyCullResults");
                if (cullQueryType == null || cullResultsType == null || _lightsRenderingType == null)
                    return;

                const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags statAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                FieldInfo fResults = cullQueryType.GetField("Results", instAll);
                FieldInfo fSpotLights = cullResultsType.GetField("SpotLights", instAll);
                FieldInfo fOutputList = _lightsRenderingType.GetField("m_outputList", statAll);
                if (fResults == null || fSpotLights == null || fOutputList == null)
                    return;

                MethodInfo mClearFast = fSpotLights.FieldType.GetMethod("ClearFast", instAll, null, Type.EmptyTypes, null);
                if (mClearFast == null)
                    mClearFast = fSpotLights.FieldType.GetMethod("Clear", instAll, null, Type.EmptyTypes, null);
                if (mClearFast == null)
                    return;

                // query => (object)((MyCullQuery)query).Results
                {
                    ParameterExpression p = Expression.Parameter(typeof(object), "q");
                    _getCullQueryResults = Expression.Lambda<Func<object, object>>(
                        Expression.Convert(Expression.Field(Expression.Convert(p, cullQueryType), fResults), typeof(object)),
                        p).Compile();
                }

                // results => (IList)((MyCullResults)results).SpotLights
                {
                    ParameterExpression p = Expression.Parameter(typeof(object), "r");
                    _getCullResultsSpotLights = Expression.Lambda<Func<object, IList>>(
                        Expression.Convert(Expression.Field(Expression.Convert(p, cullResultsType), fSpotLights), typeof(IList)),
                        p).Compile();
                }

                // (results, list) => ((MyCullResults)results).SpotLights = (MyList<MyLightComponent>)list
                {
                    ParameterExpression pRes = Expression.Parameter(typeof(object), "r");
                    ParameterExpression pList = Expression.Parameter(typeof(object), "l");
                    _setCullResultsSpotLights = Expression.Lambda<Action<object, object>>(
                        Expression.Assign(
                            Expression.Field(Expression.Convert(pRes, cullResultsType), fSpotLights),
                            Expression.Convert(pList, fSpotLights.FieldType)),
                        pRes, pList).Compile();
                }

                // () => (IList)MyLightsRendering.m_outputList
                _getLightsOutputList = Expression.Lambda<Func<IList>>(
                    Expression.Convert(Expression.Field(null, fOutputList), typeof(IList))).Compile();

                // list => MyLightsRendering.m_outputList = (MyList<MyLightComponent>)list
                {
                    ParameterExpression pList = Expression.Parameter(typeof(object), "l");
                    _setLightsOutputList = Expression.Lambda<Action<object>>(
                        Expression.Assign(
                            Expression.Field(null, fOutputList),
                            Expression.Convert(pList, fOutputList.FieldType)),
                        pList).Compile();
                }

                // list => ((MyList<MyLightComponent>)list).ClearFast()
                {
                    ParameterExpression pList = Expression.Parameter(typeof(object), "l");
                    _clearFastSpotList = Expression.Lambda<Action<object>>(
                        Expression.Call(Expression.Convert(pList, fSpotLights.FieldType), mClearFast),
                        pList).Compile();
                }

                _cullDelegatesReady =
                    _getCullQueryResults != null
                    && _getCullResultsSpotLights != null
                    && _setCullResultsSpotLights != null
                    && _getLightsOutputList != null
                    && _setLightsOutputList != null
                    && _clearFastSpotList != null;
            }
            catch (Exception ex)
            {
                Log("[LightOpticsRenderHooks] CompileCullDelegates failed: " + ex.Message);
                _cullDelegatesReady = false;
            }
        }

        private static void CompileShadowDelegates()
        {
            _shadowDelegatesReady = false;
            try
            {
                if (_shadowsType == null || _r11LightCompType == null)
                    return;

                const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags statAll = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

                Type shadowMapType = _shadowsType.GetNestedType("ShadowMap", BindingFlags.Public | BindingFlags.NonPublic);
                Type queryType = AccessTools.TypeByName("VRageRender.MyShadowmapQuery");
                Type projInfoType = AccessTools.TypeByName("VRageRender.MyProjectionInfo");
                Type depthTexType = AccessTools.TypeByName("VRage.Render11.Resources.IDepthTexture");
                Type dsvBindableType = AccessTools.TypeByName("VRage.Render11.Resources.IDsvBindable");
                Type resourceType = AccessTools.TypeByName("VRage.Render11.Resources.IResource");
                Type render11Type = AccessTools.TypeByName("VRageRender.MyRender11");
                Type settingsExtType = AccessTools.TypeByName("VRageRender.MyRenderSettings1Extensions");
                Type managersType = AccessTools.TypeByName("VRage.Render11.Common.MyManagers");

                if (shadowMapType == null || queryType == null || projInfoType == null
                    || depthTexType == null || dsvBindableType == null || resourceType == null
                    || render11Type == null || settingsExtType == null || managersType == null)
                {
                    return;
                }

                FieldInfo fTempLights = _shadowsType.GetField("m_tempShadowLights", instAll);
                FieldInfo fPool = _shadowsType.GetField("m_shadowmapsPool", instAll);
                FieldInfo fQueries = _shadowsType.GetField("m_shadowmapQueries", instAll);
                FieldInfo fUsed = _shadowsType.GetField("m_usedShadowMaps", instAll);

                FieldInfo fSmTexture = shadowMapType.GetField("Texture", instAll);
                FieldInfo fSmLight = shadowMapType.GetField("Light", instAll);

                if (fTempLights == null || fPool == null || fQueries == null || fUsed == null
                    || fSmTexture == null || fSmLight == null)
                {
                    return;
                }

                // MyShadows instance field accessors
                _getTempShadowLights = CompileObjectFieldGetter<IList>(_shadowsType, "m_tempShadowLights");
                _getShadowMapsPool = CompileObjectFieldGetter<object>(_shadowsType, "m_shadowmapsPool");
                _getShadowmapQueries = CompileObjectFieldGetter<object>(_shadowsType, "m_shadowmapQueries");
                _setUsedShadowMaps = CompileObjectFieldSetter<int>(_shadowsType, "m_usedShadowMaps");

                // List<ShadowMap> zero-boxing helpers
                Type poolListType = fPool.FieldType;
                PropertyInfo pPoolCount = poolListType.GetProperty("Count", instAll);
                PropertyInfo pPoolItem = poolListType.GetProperty("Item", instAll);
                MethodInfo mPoolAdd = poolListType.GetMethod("Add", instAll, null, new[] { shadowMapType }, null);
                if (pPoolCount == null || pPoolItem == null || mPoolAdd == null)
                    return;

                {
                    ParameterExpression pPool = Expression.Parameter(typeof(object), "pool");
                    _getShadowPoolCount = Expression.Lambda<Func<object, int>>(
                        Expression.Property(Expression.Convert(pPool, poolListType), pPoolCount),
                        pPool).Compile();
                }

                {
                    ParameterExpression pPool = Expression.Parameter(typeof(object), "pool");
                    ParameterExpression pSlot = Expression.Parameter(typeof(int), "slot");
                    Expression itemExpr = Expression.Property(Expression.Convert(pPool, poolListType), pPoolItem, pSlot);
                    _getShadowPoolTexture = Expression.Lambda<Func<object, int, object>>(
                        Expression.Convert(Expression.Field(itemExpr, fSmTexture), typeof(object)),
                        pPool, pSlot).Compile();
                }

                {
                    ParameterExpression pPool = Expression.Parameter(typeof(object), "pool");
                    ParameterExpression pSlot = Expression.Parameter(typeof(int), "slot");
                    ParameterExpression pLight = Expression.Parameter(typeof(object), "light");
                    ParameterExpression vList = Expression.Variable(poolListType, "list");
                    ParameterExpression vSm = Expression.Variable(shadowMapType, "sm");
                    Expression body = Expression.Block(
                        new[] { vList, vSm },
                        Expression.Assign(vList, Expression.Convert(pPool, poolListType)),
                        Expression.Assign(vSm, Expression.Property(vList, pPoolItem, pSlot)),
                        Expression.Assign(Expression.Field(vSm, fSmLight), Expression.Convert(pLight, _r11LightCompType)),
                        Expression.Assign(Expression.Property(vList, pPoolItem, pSlot), vSm));
                    _setShadowPoolLight = Expression.Lambda<Action<object, int, object>>(body, pPool, pSlot, pLight).Compile();
                }

                {
                    ParameterExpression pPool = Expression.Parameter(typeof(object), "pool");
                    ParameterExpression pTex = Expression.Parameter(typeof(object), "tex");
                    ParameterExpression pLight = Expression.Parameter(typeof(object), "light");
                    ParameterExpression vSm = Expression.Variable(shadowMapType, "sm");
                    Expression body = Expression.Block(
                        new[] { vSm },
                        Expression.Assign(vSm, Expression.Default(shadowMapType)),
                        Expression.Assign(Expression.Field(vSm, fSmTexture), Expression.Convert(pTex, depthTexType)),
                        Expression.Assign(Expression.Field(vSm, fSmLight), Expression.Convert(pLight, _r11LightCompType)),
                        Expression.Call(Expression.Convert(pPool, poolListType), mPoolAdd, vSm));
                    _addShadowPoolEntry = Expression.Lambda<Action<object, object, object>>(body, pPool, pTex, pLight).Compile();
                }

                // MyRender11.Settings.User.ShadowMemoryQuality.ShadowSpotResolution()
                FieldInfo fSettings = render11Type.GetField("Settings", statAll);
                FieldInfo fUser = fSettings != null ? fSettings.FieldType.GetField("User", instAll) : null;
                FieldInfo fShadowMemQual = fUser != null ? fUser.FieldType.GetField("ShadowMemoryQuality", instAll) : null;
                MethodInfo mSpotRes = fShadowMemQual != null
                    ? settingsExtType.GetMethod("ShadowSpotResolution", statAll, null, new[] { fShadowMemQual.FieldType }, null)
                    : null;
                if (fSettings == null || fUser == null || fShadowMemQual == null || mSpotRes == null)
                    return;

                _getUserShadowSpotResolution = Expression.Lambda<Func<int>>(
                    Expression.Call(
                        mSpotRes,
                        Expression.Field(
                            Expression.Field(
                                Expression.Field(null, fSettings),
                                fUser),
                            fShadowMemQual))).Compile();

                // MyRender11.Environment.Matrices.CameraPosition
                FieldInfo fEnv = render11Type.GetField("Environment", statAll);
                FieldInfo fMats = fEnv != null ? fEnv.FieldType.GetField("Matrices", instAll) : null;
                FieldInfo fCamPos = fMats != null ? fMats.FieldType.GetField("CameraPosition", instAll) : null;
                if (fEnv == null || fMats == null || fCamPos == null)
                    return;

                _getRenderCameraPosition = Expression.Lambda<Func<Vector3D>>(
                    Expression.Field(
                        Expression.Field(
                            Expression.Field(null, fEnv),
                            fMats),
                        fCamPos)).Compile();

                // MyManagers.RwTextures.CreateDepth("ShadowmapsPool.Item", res, res, Format.R32_Typeless, Format.R32_Float, Format.D32_Float, ...)
                FieldInfo fRwTextures = managersType.GetField("RwTextures", statAll);
                if (fRwTextures == null)
                    return;
                MethodInfo mCreateDepth = fRwTextures.FieldType.GetMethod(
                    "CreateDepth",
                    instAll,
                    null,
                    new[]
                    {
                        typeof(string),
                        typeof(int),
                        typeof(int),
                        typeof(Format),
                        typeof(Format),
                        typeof(Format),
                        typeof(int),
                        typeof(int),
                        typeof(ResourceOptionFlags),
                        typeof(int),
                        typeof(CpuAccessFlags),
                    },
                    null);
                if (mCreateDepth == null)
                    return;

                {
                    ParameterExpression pRes = Expression.Parameter(typeof(int), "res");
                    Expression call = Expression.Call(
                        Expression.Field(null, fRwTextures),
                        mCreateDepth,
                        Expression.Constant("ShadowmapsPool.Item"),
                        pRes,
                        pRes,
                        Expression.Constant(Format.R32_Typeless),
                        Expression.Constant(Format.R32_Float),
                        Expression.Constant(Format.D32_Float),
                        Expression.Constant(1),
                        Expression.Constant(0),
                        Expression.Constant(ResourceOptionFlags.None),
                        Expression.Constant(1),
                        Expression.Constant(CpuAccessFlags.None));
                    _createDepthTexture = Expression.Lambda<Func<int, object>>(
                        Expression.Convert(call, typeof(object)),
                        pRes).Compile();
                }

                // ((IResource)tex).Size
                PropertyInfo pResSize = resourceType.GetProperty("Size", instAll);
                if (pResSize == null || pResSize.PropertyType != typeof(Vector2I))
                    return;
                {
                    ParameterExpression pTex = Expression.Parameter(typeof(object), "tex");
                    _getTextureSize = Expression.Lambda<Func<object, Vector2I>>(
                        Expression.Property(Expression.Convert(pTex, resourceType), pResSize),
                        pTex).Compile();
                }

                // Build MyProjectionInfo + MyShadowmapQuery and append to List<MyShadowmapQuery> without boxing
                Type queryListType = fQueries.FieldType;
                MethodInfo mQueriesAdd = queryListType.GetMethod("Add", instAll, null, new[] { queryType }, null);
                ConstructorInfo projInfoCtor = projInfoType.GetConstructor(instAll, null, Type.EmptyTypes, null);
                ConstructorInfo viewportCtor = typeof(MyViewport).GetConstructor(new[] { typeof(Vector2I) });
                PropertyInfo pDsvRo = depthTexType.GetProperty("DsvRo", instAll);

                FieldInfo fPiWorldCam = projInfoType.GetField("WorldCameraOffsetPosition", instAll);
                FieldInfo fPiWorldToProj = projInfoType.GetField("WorldToProjection", instAll);
                FieldInfo fPiLocalToProj = projInfoType.GetField("LocalToProjection", instAll);
                FieldInfo fPiLocalToProjExt = projInfoType.GetField("LocalToProjectionExtruded", instAll);
                FieldInfo fPiProj = projInfoType.GetField("Projection", instAll);
                FieldInfo fPiViewOrigin = projInfoType.GetField("ViewOrigin", instAll);

                FieldInfo fQDepth = queryType.GetField("DepthBuffer", instAll);
                FieldInfo fQDepthRo = queryType.GetField("DepthBufferRo", instAll);
                FieldInfo fQViewport = queryType.GetField("Viewport", instAll);
                FieldInfo fQViewType = queryType.GetField("ViewType", instAll);
                FieldInfo fQViewIndex = queryType.GetField("ViewIndex", instAll);
                FieldInfo fQProjInfo = queryType.GetField("ProjectionInfo", instAll);
                FieldInfo fQIgnored = queryType.GetField("IgnoredEntities", instAll);

                if (mQueriesAdd == null || projInfoCtor == null || viewportCtor == null || pDsvRo == null
                    || fPiWorldCam == null || fPiWorldToProj == null || fPiLocalToProj == null
                    || fPiLocalToProjExt == null || fPiProj == null || fPiViewOrigin == null
                    || fQDepth == null || fQDepthRo == null || fQViewport == null || fQViewType == null
                    || fQViewIndex == null || fQProjInfo == null || fQIgnored == null)
                {
                    return;
                }

                {
                    ParameterExpression pQueries = Expression.Parameter(typeof(object), "queries");
                    ParameterExpression pDepthTex = Expression.Parameter(typeof(object), "depthTex");
                    ParameterExpression pTexSize = Expression.Parameter(typeof(Vector2I), "texSize");
                    ParameterExpression pCamPos = Expression.Parameter(typeof(Vector3D), "camPos");
                    ParameterExpression pWorldToProj = Expression.Parameter(typeof(MatrixD), "worldToProj");
                    ParameterExpression pLocalToProj = Expression.Parameter(typeof(MatrixD), "localToProj");
                    ParameterExpression pProj = Expression.Parameter(typeof(Matrix), "proj");
                    ParameterExpression pViewOrigin = Expression.Parameter(typeof(Vector3D), "viewOrigin");
                    ParameterExpression pViewIndex = Expression.Parameter(typeof(int), "viewIndex");
                    ParameterExpression pIgnored = Expression.Parameter(typeof(HashSet<uint>), "ignored");

                    ParameterExpression vDepth = Expression.Variable(depthTexType, "d");
                    ParameterExpression vPi = Expression.Variable(projInfoType, "pi");
                    ParameterExpression vQ = Expression.Variable(queryType, "q");

                    Expression body = Expression.Block(
                        new[] { vDepth, vPi, vQ },
                        Expression.Assign(vDepth, Expression.Convert(pDepthTex, depthTexType)),
                        Expression.Assign(vPi, Expression.New(projInfoCtor)),
                        Expression.Assign(Expression.Field(vPi, fPiWorldCam), pCamPos),
                        Expression.Assign(Expression.Field(vPi, fPiWorldToProj), pWorldToProj),
                        Expression.Assign(Expression.Field(vPi, fPiLocalToProj), pLocalToProj),
                        Expression.Assign(Expression.Field(vPi, fPiLocalToProjExt), pLocalToProj),
                        Expression.Assign(Expression.Field(vPi, fPiProj), pProj),
                        Expression.Assign(Expression.Field(vPi, fPiViewOrigin), pViewOrigin),
                        Expression.Assign(vQ, Expression.Default(queryType)),
                        Expression.Assign(Expression.Field(vQ, fQDepth), Expression.Convert(vDepth, dsvBindableType)),
                        Expression.Assign(Expression.Field(vQ, fQDepthRo), Expression.Property(vDepth, pDsvRo)),
                        Expression.Assign(Expression.Field(vQ, fQViewport), Expression.New(viewportCtor, pTexSize)),
                        Expression.Assign(Expression.Field(vQ, fQViewType), Expression.Constant(MyViewType.ShadowProjection)),
                        Expression.Assign(Expression.Field(vQ, fQViewIndex), pViewIndex),
                        Expression.Assign(Expression.Field(vQ, fQProjInfo), vPi),
                        Expression.Assign(Expression.Field(vQ, fQIgnored), pIgnored),
                        Expression.Call(Expression.Convert(pQueries, queryListType), mQueriesAdd, vQ));

                    _addShadowmapQuery = Expression.Lambda<AddShadowmapQueryDelegate>(
                        body,
                        pQueries, pDepthTex, pTexSize, pCamPos, pWorldToProj, pLocalToProj, pProj, pViewOrigin, pViewIndex, pIgnored).Compile();
                }

                _shadowDelegatesReady =
                    _getTempShadowLights != null
                    && _getShadowMapsPool != null
                    && _getShadowmapQueries != null
                    && _setUsedShadowMaps != null
                    && _getShadowPoolCount != null
                    && _getShadowPoolTexture != null
                    && _setShadowPoolLight != null
                    && _addShadowPoolEntry != null
                    && _getUserShadowSpotResolution != null
                    && _getRenderCameraPosition != null
                    && _createDepthTexture != null
                    && _getTextureSize != null
                    && _setLastSpotShadowIndex != null
                    && _getSpotlightViewProj != null
                    && _getSpotlightProj != null
                    && _getEntitiesIgnoringShadow != null
                    && _addShadowmapQuery != null;
            }
            catch (Exception ex)
            {
                Log("[LightOpticsRenderHooks] CompileShadowDelegates failed: " + ex.Message);
                _shadowDelegatesReady = false;
            }
        }

        private static Func<object, TField> CompileObjectFieldGetter<TField>(Type ownerType, string fieldName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo fi = ownerType.GetField(fieldName, flags);
                if (fi == null || !typeof(TField).IsAssignableFrom(fi.FieldType))
                    return null;

                ParameterExpression p = Expression.Parameter(typeof(object), "o");
                Expression access = Expression.Field(Expression.Convert(p, ownerType), fi);
                if (fi.FieldType != typeof(TField))
                    access = Expression.Convert(access, typeof(TField));
                return Expression.Lambda<Func<object, TField>>(access, p).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Action<object, TField> CompileObjectFieldSetter<TField>(Type ownerType, string fieldName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                FieldInfo fi = ownerType.GetField(fieldName, flags);
                if (fi == null || fi.IsInitOnly || !fi.FieldType.IsAssignableFrom(typeof(TField)))
                    return null;

                ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
                ParameterExpression pVal = Expression.Parameter(typeof(TField), "v");
                Expression valExpr = fi.FieldType == typeof(TField)
                    ? (Expression)pVal
                    : Expression.Convert(pVal, fi.FieldType);
                BinaryExpression assign = Expression.Assign(
                    Expression.Field(Expression.Convert(pObj, ownerType), fi),
                    valExpr);
                return Expression.Lambda<Action<object, TField>>(assign, pObj, pVal).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<object, TProp> CompileObjectPropertyGetter<TProp>(Type ownerType, string propName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                PropertyInfo pi = ownerType.GetProperty(propName, flags);
                if (pi == null || !typeof(TProp).IsAssignableFrom(pi.PropertyType))
                    return null;

                ParameterExpression p = Expression.Parameter(typeof(object), "o");
                Expression access = Expression.Property(Expression.Convert(p, ownerType), pi);
                if (pi.PropertyType != typeof(TProp))
                    access = Expression.Convert(access, typeof(TProp));
                return Expression.Lambda<Func<object, TProp>>(access, p).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<object, TResult> CompileObjectNoArgMethod<TResult>(Type ownerType, string methodName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                MethodInfo mi = ownerType.GetMethod(methodName, flags, null, Type.EmptyTypes, null);
                if (mi == null || !typeof(TResult).IsAssignableFrom(mi.ReturnType))
                    return null;

                ParameterExpression p = Expression.Parameter(typeof(object), "o");
                Expression call = Expression.Call(Expression.Convert(p, ownerType), mi);
                if (mi.ReturnType != typeof(TResult))
                    call = Expression.Convert(call, typeof(TResult));
                return Expression.Lambda<Func<object, TResult>>(call, p).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static void TryPatch(
            Harmony harmony,
            MethodBase target,
            MethodInfo prefix,
            MethodInfo postfix,
            MethodInfo transpiler,
            string label)
        {
            if (target == null)
            {
                Log("[LightOpticsRenderHooks] Missing target method: " + label);
                return;
            }

            try
            {
                harmony.Patch(
                    target,
                    prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                    transpiler: transpiler != null ? new HarmonyMethod(transpiler) : null,
                    finalizer: null);

                if (prefix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, prefix));
                if (postfix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, postfix));
                if (transpiler != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, transpiler));
            }
            catch (Exception ex)
            {
                Log("[LightOpticsRenderHooks] Failed patching " + label + ": " + ex.Message);
            }
        }

        private static long ComputeLightKey(object lcObj, IMyActor owner)
        {
            if (owner != null && owner.ID != 0u)
                return (long)owner.ID;
            return (1L << 40) | (uint)RuntimeHelpers.GetHashCode(lcObj);
        }

        private static int ClampInt(int v, int lo, int hi)
        {
            return v < lo ? lo : (v > hi ? hi : v);
        }

        private static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
        }

        private static void LogFaultOnce(ref int flag, string msg)
        {
            if (Interlocked.Exchange(ref flag, 1) == 0)
                Log("[LightOpticsRenderHooks] " + msg);
        }

        private static void Log(string msg)
        {
            Action<string> logger = _log;
            if (logger != null)
            {
                try { logger(msg); }
                catch { }
            }
        }
    }
}
#endif
