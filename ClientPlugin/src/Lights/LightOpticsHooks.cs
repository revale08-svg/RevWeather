#if !WEATHER_NO_GAME
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq.Expressions;
using System.Reflection;
using System.Text;
using System.Threading;
using HarmonyLib;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Entities.Interfaces;
using Sandbox.Game.EntityComponents;
using Sandbox.Game.Gui;
using Sandbox.Game.Lights;
using Sandbox.Game.Multiplayer;
using VRage.Collections;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Sync;
using VRage.Utils;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Server-safe Harmony hooks for Space Engineers 1.211 lighting blocks (MyLightingBlock,
    /// MyReflectorLight, MyInteriorLight, MySearchlight) and MyLightingLogic.
    /// Drives widened range bounds, unlocked spotlight falloff, housing spill radius, live cone/range/
    /// penumbra/emitter updates, terminal sliders/actions, and MyModStorageComponent GUID claiming.
    /// STRICT TORCH ISOLATION: zero SharpDX, RevRenderBus, VRage.Audio, or VRage.Render references.
    /// Client rendering subscribes exclusively through OnLightRenderOpticsUpdated and OnLightRenderObjectClosed.
    /// </summary>
    public static class LightOpticsHooks
    {
        public const string ControlIdDistance = "RevaleLightDistance";
        public const string ControlIdBeamAngle = "RevaleBeamAngle";
        public const string ControlIdPenumbra = "RevalePenumbra";
        public const string ControlIdEmitterSize = "RevaleEmitterSize";

        /// <summary>
        /// Client-render seam invoked BEFORE MyLight.UpdateLight() so MyRenderProxy.UpdateRenderLight
        /// immediately stamps MyLightLayout._pad in the same render update call.
        /// Arguments: (renderObjectId, padX, padY, isSpot).
        /// </summary>
        public static Action<uint, float, float, bool> OnLightRenderOpticsUpdated;

        /// <summary>
        /// Client-render seam invoked before MyLight render objects are destroyed/removed.
        /// Arguments: (renderObjectId).
        /// </summary>
        public static Action<uint> OnLightRenderObjectClosed;

        /// <summary>
        /// Client-render seam invoked whenever the effective optics enable state changes
        /// (e.g. server MsgServerLimits toggle/clear or local UpdateConfig).
        /// Argument: (effectiveEnableOptics).
        /// </summary>
        public static Action<bool> OnEffectiveOpticsStateChanged;

        private struct BlockOpticsMeta
        {
            public bool IsReflector;
            public bool IsLargeGrid;
            public MyBounds OriginalRadiusBounds;
            public MyBounds OriginalReflectorRadiusBounds;
            public MyBounds OriginalFalloffBounds;
            public float DefConeDeg;
        }

        private struct UpdatePropsState
        {
            public bool SwappedReflectorRadius;
            public float OriginalReflectorRadius;
            public bool SwappedRadius;
            public float OriginalRadius;
        }

        private struct PushedPadKey : IEquatable<PushedPadKey>
        {
            public readonly float PadX;
            public readonly float PadY;
            public readonly bool IsSpot;

            public PushedPadKey(float padX, float padY, bool isSpot)
            {
                PadX = padX;
                PadY = padY;
                IsSpot = isSpot;
            }

            public bool Equals(PushedPadKey other)
            {
                return IsSpot == other.IsSpot
                    && Math.Abs(PadX - other.PadX) <= 1e-5f
                    && Math.Abs(PadY - other.PadY) <= 1e-5f;
            }

            public override bool Equals(object obj)
            {
                return obj is PushedPadKey && Equals((PushedPadKey)obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    int h = PadX.GetHashCode();
                    h = (h * 397) ^ PadY.GetHashCode();
                    h = (h * 397) ^ (IsSpot ? 1 : 0);
                    return h;
                }
            }
        }

        private sealed class BlockHookSubscription
        {
            public readonly MyCubeBlock Block;
            public readonly IMyLightingLogicSync SyncObj;
            public readonly Action<SyncBase> RadiusHandler;
            public readonly Action<SyncBase> FalloffHandler;
            public readonly Action<MyEntity> ClosingHandler;
            private int _detached;

            public BlockHookSubscription(
                MyCubeBlock block,
                IMyLightingLogicSync syncObj,
                Action<SyncBase> radiusHandler,
                Action<SyncBase> falloffHandler,
                Action<MyEntity> closingHandler)
            {
                Block = block;
                SyncObj = syncObj;
                RadiusHandler = radiusHandler;
                FalloffHandler = falloffHandler;
                ClosingHandler = closingHandler;
            }

            public void Detach()
            {
                if (Interlocked.Exchange(ref _detached, 1) != 0)
                    return;

                try { Block.OnClosing -= ClosingHandler; }
                catch { }

                if (SyncObj != null)
                {
                    try { SyncObj.LightRadiusSync.ValueChanged -= RadiusHandler; }
                    catch { }
                    try { SyncObj.LightFalloffSync.ValueChanged -= FalloffHandler; }
                    catch { }
                }
            }
        }

        private static readonly List<KeyValuePair<MethodBase, MethodInfo>> _installedPatches =
            new List<KeyValuePair<MethodBase, MethodInfo>>();

        private static readonly ConcurrentDictionary<long, BlockHookSubscription> _blockSubs =
            new ConcurrentDictionary<long, BlockHookSubscription>();

        private static readonly ConcurrentDictionary<uint, PushedPadKey> _lastPushedPads =
            new ConcurrentDictionary<uint, PushedPadKey>();

        private static readonly ConcurrentDictionary<Type, FieldInfo> _obRadiusFieldCache =
            new ConcurrentDictionary<Type, FieldInfo>();

        private static readonly ConcurrentDictionary<Type, FieldInfo> _obReflectorRadiusFieldCache =
            new ConcurrentDictionary<Type, FieldInfo>();

        private static readonly object _installLock = new object();
        private static readonly object _serverOverrideLock = new object();

        private static volatile WeatherConfig _config = WeatherConfig.CreateDefault();
        private static volatile bool _hasServerOverride;
        private static volatile bool _serverEnableOptics = true;
        private static float _serverMaxConeBaseRadius = LightOpticsModel.DefaultMaxConeBaseRadius;
        private static float _serverMaxSpotDistance = LightOpticsModel.DefaultMaxOpticalDistance;
        private static float _serverMaxLargeInteriorRadius = LightOpticsModel.DefaultMaxLargeInteriorRadius;
        private static volatile WeatherConfig _effectiveConfig;
        private static Action<string> _log;
        private static bool _reflectionInitialized;

        private static Type _searchlightType;
        private static Type _interiorLightType;

        private static Func<MyLightingBlock, MyLightingLogic> _getLightingBlockLogic;
        private static Func<object, MyLightingLogic> _getSearchlightLogic;
        private static Func<MyLightingLogic, MyFunctionalBlock> _getLogicBlock;
        private static Func<MyLightingLogic, float> _getLogicRadius;
        private static Action<MyLightingLogic, float> _setLogicRadius;
        private static Func<MyLightingLogic, float> _getLogicReflectorRadius;
        private static Action<MyLightingLogic, float> _setLogicReflectorRadius;
        private static Action<MyLight, bool> _setLightPropertiesDirty;

        private static FieldInfo _radiusBoundsBackingField;
        private static FieldInfo _reflectorRadiusBoundsBackingField;

        [ThreadStatic]
        private static int _internalSyncDepth;

        [ThreadStatic]
        private static int _updatePropsDepth;

        public static bool IsInstalled { get; private set; }

        public static bool Install(Harmony harmony, WeatherConfig cfg, Action<string> log)
        {
            lock (_installLock)
            {
                lock (_serverOverrideLock)
                {
                    _config = cfg ?? WeatherConfig.CreateDefault();
                    if (_hasServerOverride)
                        RebuildEffectiveConfigLocked();
                }
                _log = log;

                if (harmony == null)
                    return false;
                if (IsInstalled)
                    return true;

                EnsureReflectionInitialized();

                const BindingFlags instAll = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                const BindingFlags statNonPub = BindingFlags.Static | BindingFlags.NonPublic;
                Type self = typeof(LightOpticsHooks);
                Type[] initSig = new[] { typeof(MyObjectBuilder_CubeBlock), typeof(MyCubeGrid) };

                // 1. Block Init postfixes (widen bounds, load persisted optics, subscribe sync & closing)
                TryPatch(harmony,
                    typeof(MyLightingBlock).GetMethod("Init", instAll, null, initSig, null),
                    prefix: null,
                    postfix: self.GetMethod(nameof(LightingBlockInitPostfix), statNonPub),
                    finalizer: null,
                    label: "MyLightingBlock.Init");

                TryPatch(harmony,
                    typeof(MyReflectorLight).GetMethod("Init", instAll, null, initSig, null),
                    prefix: null,
                    postfix: self.GetMethod(nameof(ReflectorLightInitPostfix), statNonPub),
                    finalizer: null,
                    label: "MyReflectorLight.Init");

                if (_searchlightType != null)
                {
                    TryPatch(harmony,
                        _searchlightType.GetMethod("Init", instAll, null, initSig, null),
                        prefix: null,
                        postfix: self.GetMethod(nameof(SearchlightInitPostfix), statNonPub),
                        finalizer: null,
                        label: "MySearchlight.Init");
                }
                else
                {
                    Log("[LightOpticsHooks] SpaceEngineers.Game.Entities.Blocks.MySearchlight type not found; searchlight hooks skipped.");
                }

                // 2. SupportsFalloff postfixes (unlock Falloff slider on reflectors & searchlights)
                MethodInfo supportsFalloffPostfix = self.GetMethod(nameof(SupportsFalloffPostfix), statNonPub);
                TryPatch(harmony,
                    typeof(MyReflectorLight).GetMethod("get_SupportsFalloff", instAll),
                    prefix: null,
                    postfix: supportsFalloffPostfix,
                    finalizer: null,
                    label: "MyReflectorLight.get_SupportsFalloff");

                if (_searchlightType != null)
                {
                    TryPatch(harmony,
                        _searchlightType.GetMethod("get_SupportsFalloff", instAll),
                        prefix: null,
                        postfix: supportsFalloffPostfix,
                        finalizer: null,
                        label: "MySearchlight.get_SupportsFalloff");
                }

                // 3. UpdateRadius prefixes (replace Keen's 10 m rear back-spill with physical housing spill)
                MethodInfo updateRadiusPrefix = self.GetMethod(nameof(ReflectorUpdateRadiusPrefix), statNonPub);
                TryPatch(harmony,
                    typeof(MyReflectorLight).GetMethod("UpdateRadius", instAll, null, new[] { typeof(float) }, null),
                    prefix: updateRadiusPrefix,
                    postfix: null,
                    finalizer: null,
                    label: "MyReflectorLight.UpdateRadius");

                if (_searchlightType != null)
                {
                    TryPatch(harmony,
                        _searchlightType.GetMethod("UpdateRadius", instAll, null, new[] { typeof(float) }, null),
                        prefix: updateRadiusPrefix,
                        postfix: null,
                        finalizer: null,
                        label: "MySearchlight.UpdateRadius");
                }

                // 4. MyLightingLogic CreateLights / UpdateLightProperties / CloseLights
                TryPatch(harmony,
                    typeof(MyLightingLogic).GetMethod("CreateLights", instAll, null, Type.EmptyTypes, null),
                    prefix: null,
                    postfix: self.GetMethod(nameof(CreateLightsPostfix), statNonPub),
                    finalizer: null,
                    label: "MyLightingLogic.CreateLights");

                TryPatch(harmony,
                    typeof(MyLightingLogic).GetMethod("UpdateLightProperties", instAll, null, Type.EmptyTypes, null),
                    prefix: self.GetMethod(nameof(UpdateLightPropertiesPrefix), statNonPub),
                    postfix: self.GetMethod(nameof(UpdateLightPropertiesPostfix), statNonPub),
                    finalizer: self.GetMethod(nameof(UpdateLightPropertiesFinalizer), statNonPub),
                    label: "MyLightingLogic.UpdateLightProperties");

                TryPatch(harmony,
                    typeof(MyLightingLogic).GetMethod("CloseLights", instAll, null, Type.EmptyTypes, null),
                    prefix: self.GetMethod(nameof(CloseLightsPrefix), statNonPub),
                    postfix: null,
                    finalizer: null,
                    label: "MyLightingLogic.CloseLights");

                // 5. MyModStorageComponent.Serialize prefix (guarantees plugin StorageGuid is claimed before world/blueprint save)
                TryPatch(harmony,
                    typeof(MyModStorageComponent).GetMethod("Serialize", instAll, null, new[] { typeof(bool) }, null),
                    prefix: self.GetMethod(nameof(ModStorageSerializePrefix), statNonPub),
                    postfix: null,
                    finalizer: null,
                    label: "MyModStorageComponent.Serialize");

                // 6. Terminal controls postfixes
                TryPatch(harmony,
                    typeof(MyLightingBlock).GetMethod("CreateTerminalControls", instAll, null, Type.EmptyTypes, null),
                    prefix: null,
                    postfix: self.GetMethod(nameof(LightingBlockCreateTerminalControlsPostfix), statNonPub),
                    finalizer: null,
                    label: "MyLightingBlock.CreateTerminalControls");

                if (_searchlightType != null)
                {
                    TryPatch(harmony,
                        _searchlightType.GetMethod("CreateTerminalControls", instAll, null, Type.EmptyTypes, null),
                        prefix: null,
                        postfix: self.GetMethod(nameof(SearchlightCreateTerminalControlsPostfix), statNonPub),
                        finalizer: null,
                        label: "MySearchlight.CreateTerminalControls");
                }

                // Hot-install safety: if controls were already created before Install(), wire them now.
                EnsureTerminalControlsIfAlreadyCreated();

                IsInstalled = _installedPatches.Count > 0;
                return IsInstalled;
            }
        }

        public static void Uninstall(Harmony harmony)
        {
            lock (_installLock)
            {
                foreach (KeyValuePair<long, BlockHookSubscription> kv in _blockSubs)
                {
                    kv.Value.Detach();
                }
                _blockSubs.Clear();
                _lastPushedPads.Clear();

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
                            Log("[LightOpticsHooks] Unpatch failed for " + entry.Key + ": " + ex.Message);
                        }
                    }
                }

                _installedPatches.Clear();
                IsInstalled = false;
                _log = null;
            }

            ClearServerLimitsOverride();
        }

        public static bool HasServerLimitsOverride
        {
            get { return _hasServerOverride; }
        }

        public static bool IsServerOpticsAllowed
        {
            get { return !_hasServerOverride || _serverEnableOptics; }
        }

        public static float EffectiveMaxConeBaseRadius
        {
            get
            {
                if (_hasServerOverride)
                    return Volatile.Read(ref _serverMaxConeBaseRadius);
                WeatherConfig cfg = _config;
                return cfg != null ? cfg.MaxSpotlightConeBaseRadius : LightOpticsModel.DefaultMaxConeBaseRadius;
            }
        }

        public static float EffectiveMaxSpotDistance
        {
            get
            {
                if (_hasServerOverride)
                    return Volatile.Read(ref _serverMaxSpotDistance);
                WeatherConfig cfg = _config;
                return cfg != null ? cfg.MaxSpotlightDistanceMeters : LightOpticsModel.DefaultMaxOpticalDistance;
            }
        }

        public static float EffectiveMaxLargeInteriorRadius
        {
            get
            {
                if (_hasServerOverride)
                    return Volatile.Read(ref _serverMaxLargeInteriorRadius);
                WeatherConfig cfg = _config;
                return cfg != null ? cfg.MaxLargeInteriorLightRadius : LightOpticsModel.DefaultMaxLargeInteriorRadius;
            }
        }

        public static void UpdateConfig(WeatherConfig cfg)
        {
            lock (_serverOverrideLock)
            {
                _config = cfg ?? WeatherConfig.CreateDefault();
                if (_hasServerOverride)
                    RebuildEffectiveConfigLocked();
            }
            LightOpticsSync.UpdateConfig(_config);
            NotifyEffectiveOpticsStateChanged();
        }

        /// <summary>
        /// Applies session-scoped authoritative server optics limits received via MsgServerLimits (0x04)
        /// without mutating the client's local WeatherConfig or RevaleWeather.cfg.
        /// </summary>
        public static void SetServerLimitsOverride(
            bool enableOptics,
            float maxConeBaseRadius,
            float maxSpotDistance,
            float maxLargeInteriorRadius)
        {
            LightOpticsModel.SanitizeServerLimits(
                ref maxConeBaseRadius,
                ref maxSpotDistance,
                ref maxLargeInteriorRadius);

            lock (_serverOverrideLock)
            {
                _serverEnableOptics = enableOptics;
                Volatile.Write(ref _serverMaxConeBaseRadius, maxConeBaseRadius);
                Volatile.Write(ref _serverMaxSpotDistance, maxSpotDistance);
                Volatile.Write(ref _serverMaxLargeInteriorRadius, maxLargeInteriorRadius);
                _hasServerOverride = true;
                RebuildEffectiveConfigLocked();
            }

            NotifyEffectiveOpticsStateChanged();
        }

        /// <summary>
        /// Clears any session-scoped server optics override on session unload/disconnect so subsequent
        /// single-player or listen-host worlds revert cleanly to the local WeatherConfig.
        /// </summary>
        public static void ClearServerLimitsOverride()
        {
            lock (_serverOverrideLock)
            {
                _hasServerOverride = false;
                _serverEnableOptics = true;
                Volatile.Write(ref _serverMaxConeBaseRadius, LightOpticsModel.DefaultMaxConeBaseRadius);
                Volatile.Write(ref _serverMaxSpotDistance, LightOpticsModel.DefaultMaxOpticalDistance);
                Volatile.Write(ref _serverMaxLargeInteriorRadius, LightOpticsModel.DefaultMaxLargeInteriorRadius);
                _effectiveConfig = null;
            }

            NotifyEffectiveOpticsStateChanged();
        }

        /// <summary>
        /// Refreshes bounds, housing spill radius, and MyLight render properties across all loaded light
        /// blocks safely on the game thread so toggling EnableLightOptics or changing limits takes effect immediately.
        /// </summary>
        public static void RefreshAllLoadedLights()
        {
            MySandboxGame game = MySandboxGame.Static;
            if (game != null && game.UpdateThread != null && Thread.CurrentThread != game.UpdateThread)
            {
                game.Invoke(RefreshAllLoadedLightsOnGameThread, "RevaleWeather.LightOpticsHooks.RefreshAll");
                return;
            }

            RefreshAllLoadedLightsOnGameThread();
        }

        /// <summary>
        /// Applies validated settings received from local edits or remote MP packets onto a loaded block
        /// without triggering recursive sync callbacks.
        /// </summary>
        public static void ApplyExternalOpticsToBlock(
            MyCubeBlock block,
            LightOpticsSettings settings,
            bool isRemoteServerSync = false)
        {
            if (block == null || block.MarkedForClose || block.Closed)
                return;

            MyLightingLogic logic = GetLightingLogic(block);
            if (logic == null)
                return;

            WeatherConfig effCfg = GetEffectiveConfig();
            bool opticsEnabled = IsOpticsEnabled();
            // Server-verified remote packets preserve the server's saved custom distance against configured
            // server limits in storage even when server optics are currently OFF, while logic/sync below
            // stay strictly clamped to active bounds (vanilla .sbc [min, max] whenever !opticsEnabled).
            bool clampOpticsEnabled = isRemoteServerSync || opticsEnabled;
            BlockOpticsMeta meta;
            if (!TryGetBlockOpticsMeta(block, logic, out meta))
                return;

            LightOpticsSettings clamped = ClampSettingsWithMeta(settings, meta, effCfg, clampOpticsEnabled);
            clamped.HasCustomOptics = true;

            _internalSyncDepth++;
            try
            {
                ApplyBoundsToLogic(block, logic, meta, effCfg);
                IMyLightingLogicSync sync = block as IMyLightingLogicSync;

                if (meta.IsReflector)
                {
                    float appliedRefl = logic.ReflectorRadiusBounds.Clamp(clamped.Distance);
                    logic.ReflectorRadius = appliedRefl;
                    if (sync != null)
                        SetSyncFloat(sync.LightRadiusSync, appliedRefl);

                    float clampedFalloff = logic.FalloffBounds.Clamp(clamped.SpotFalloff);
                    logic.Falloff = clampedFalloff;
                    if (sync != null)
                        SetSyncFloat(sync.LightFalloffSync, clampedFalloff);

                    ApplyHousingSpillRadius(logic, clamped, opticsEnabled);
                }
                else
                {
                    float appliedRad = logic.RadiusBounds.Clamp(clamped.Distance);
                    logic.Radius = appliedRad;
                    if (sync != null)
                        SetSyncFloat(sync.LightRadiusSync, appliedRad);
                }
            }
            finally
            {
                _internalSyncDepth--;
            }

            EnsureBlockSubscriptions(block);
            ApplyOpticsToLights(block, logic, meta, clamped, effCfg, forceDirty: true);

            MyTerminalBlock term = block as MyTerminalBlock;
            if (term != null)
            {
                try { term.RaisePropertiesChanged(); }
                catch { }
            }
        }

        internal static bool IsSupportedLightBlock(MyCubeBlock block)
        {
            if (block == null)
                return false;
            return block is MyLightingBlock || IsSearchlight(block);
        }

        internal static LightOpticsSettings ClampSettingsForBlock(
            MyCubeBlock block,
            LightOpticsSettings settings,
            WeatherConfig cfgOverride = null,
            bool isRemoteServerSync = false)
        {
            WeatherConfig effCfg = GetEffectiveConfig(cfgOverride);
            bool opticsEnabled = isRemoteServerSync || IsOpticsEnabled(cfgOverride);
            MyLightingLogic logic = GetLightingLogic(block);
            BlockOpticsMeta meta;
            if (!TryGetBlockOpticsMeta(block, logic, out meta))
            {
                float maxOpt = effCfg != null ? effCfg.MaxSpotlightDistanceMeters : LightOpticsModel.DefaultMaxOpticalDistance;
                float maxInt = effCfg != null ? effCfg.MaxLargeInteriorLightRadius : LightOpticsModel.DefaultMaxLargeInteriorRadius;
                return LightOpticsModel.ClampSettings(settings, true, true, 10f, 160f, maxOpt, maxInt, opticsEnabled);
            }
            return ClampSettingsWithMeta(settings, meta, effCfg, opticsEnabled);
        }

        internal static bool TryLoadCustomizedFromBlock(MyCubeBlock block, out LightOpticsSettings settings)
        {
            settings = default(LightOpticsSettings);
            if (!IsSupportedLightBlock(block))
                return false;

            MyLightingLogic logic = GetLightingLogic(block);
            BlockOpticsMeta meta;
            if (!TryGetBlockOpticsMeta(block, logic, out meta))
                return false;

            LightOpticsSettings loaded = GetOrLoadWithMeta(block, logic, meta, GetEffectiveConfig());
            if (!loaded.HasCustomOptics)
                return false;

            settings = loaded;
            return true;
        }

        internal static void ScanLoadedBlocksIntoStorage()
        {
            try
            {
                MyConcurrentHashSet<MyEntity> entities = MyEntities.GetEntities();
                if (entities == null)
                    return;

                WeatherConfig cfg = GetEffectiveConfig();
                foreach (MyEntity entity in entities)
                {
                    MyCubeGrid grid = entity as MyCubeGrid;
                    if (grid == null || grid.MarkedForClose || grid.Closed || IsGhostOrPreviewGrid(grid))
                        continue;

                    ListReader<MyCubeBlock> fatBlocks = grid.GetFatBlocks();
                    for (int i = 0; i < fatBlocks.Count; i++)
                    {
                        MyCubeBlock block = fatBlocks[i];
                        if (block == null || block.MarkedForClose || block.Closed || !IsSupportedLightBlock(block))
                            continue;

                        MyLightingLogic logic = GetLightingLogic(block);
                        BlockOpticsMeta meta;
                        if (logic == null || !TryGetBlockOpticsMeta(block, logic, out meta))
                            continue;

                        GetOrLoadWithMeta(block, logic, meta, cfg);
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] ScanLoadedBlocksIntoStorage error: " + ex.Message);
            }
        }

        /// <summary>
        /// Re-clamps any loaded customized light blocks whose persisted/cached settings exceed newly
        /// tightened server limits, persists updated values to MyModStorageComponent, applies them
        /// locally, and records changed entries in changedOut for MP broadcast. Must run on UpdateThread.
        /// </summary>
        internal static void ReclampLoadedCustomizedBlocks(
            WeatherConfig serverCfg,
            List<KeyValuePair<long, LightOpticsSettings>> changedOut)
        {
            try
            {
                MyConcurrentHashSet<MyEntity> entities = MyEntities.GetEntities();
                if (entities == null)
                    return;

                WeatherConfig effCfg = serverCfg ?? GetEffectiveConfig();
                bool enabled = IsOpticsEnabled(effCfg);

                foreach (MyEntity entity in entities)
                {
                    MyCubeGrid grid = entity as MyCubeGrid;
                    if (grid == null || grid.MarkedForClose || grid.Closed || IsGhostOrPreviewGrid(grid))
                        continue;

                    ListReader<MyCubeBlock> fatBlocks = grid.GetFatBlocks();
                    for (int i = 0; i < fatBlocks.Count; i++)
                    {
                        MyCubeBlock block = fatBlocks[i];
                        if (block == null || block.MarkedForClose || block.Closed || !IsSupportedLightBlock(block))
                            continue;

                        MyLightingLogic logic = GetLightingLogic(block);
                        BlockOpticsMeta meta;
                        if (logic == null || !TryGetBlockOpticsMeta(block, logic, out meta))
                            continue;

                        LightOpticsSettings raw;
                        bool hasCustom = false;
                        string rawStr;
                        if (block.Storage != null
                            && block.Storage.TryGetValue(LightOpticsModel.StorageGuid, out rawStr)
                            && LightOpticsModel.TryParseStorage(rawStr, out raw))
                        {
                            raw.HasCustomOptics = true;
                            hasCustom = true;
                        }
                        else if (LightOpticsStorage.TryGetCached(block.EntityId, out raw) && raw.HasCustomOptics)
                        {
                            hasCustom = true;
                        }

                        if (!hasCustom)
                            continue;

                        LightOpticsSettings clamped = ClampSettingsWithMeta(raw, meta, effCfg, opticsEnabled: true);
                        clamped.HasCustomOptics = true;

                        bool changed = Math.Abs(clamped.Distance - raw.Distance) > 1e-4f
                            || Math.Abs(clamped.BeamAngleDeg - raw.BeamAngleDeg) > 1e-4f
                            || Math.Abs(clamped.Penumbra - raw.Penumbra) > 1e-4f
                            || Math.Abs(clamped.EmitterRadius - raw.EmitterRadius) > 1e-4f
                            || Math.Abs(clamped.SpotFalloff - raw.SpotFalloff) > 1e-4f;
                        if (!changed)
                            continue;

                        LightOpticsStorage.SaveAndCache(block, clamped);
                        if (enabled)
                        {
                            ApplyExternalOpticsToBlock(block, clamped);
                        }
                        else
                        {
                            _internalSyncDepth++;
                            try
                            {
                                ApplyBoundsToLogic(block, logic, meta, effCfg);
                                ApplyOpticsToLights(block, logic, meta, clamped, effCfg, forceDirty: true);
                            }
                            finally
                            {
                                _internalSyncDepth--;
                            }
                        }

                        if (changedOut != null)
                            changedOut.Add(new KeyValuePair<long, LightOpticsSettings>(block.EntityId, clamped));
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] ReclampLoadedCustomizedBlocks error: " + ex.Message);
            }
        }

        internal static void ClearRenderPadCache()
        {
            _lastPushedPads.Clear();
        }

        private static void RefreshAllLoadedLightsOnGameThread()
        {
            try
            {
                MyConcurrentHashSet<MyEntity> entities = MyEntities.GetEntities();
                if (entities == null)
                    return;

                WeatherConfig cfg = GetEffectiveConfig();
                bool enabled = IsOpticsEnabled();

                foreach (MyEntity entity in entities)
                {
                    MyCubeGrid grid = entity as MyCubeGrid;
                    if (grid == null || grid.MarkedForClose || grid.Closed || IsGhostOrPreviewGrid(grid))
                        continue;

                    ListReader<MyCubeBlock> fatBlocks = grid.GetFatBlocks();
                    for (int i = 0; i < fatBlocks.Count; i++)
                    {
                        MyCubeBlock block = fatBlocks[i];
                        if (block == null || block.MarkedForClose || block.Closed || !IsSupportedLightBlock(block))
                            continue;

                        MyLightingLogic logic = GetLightingLogic(block);
                        BlockOpticsMeta meta;
                        if (logic == null || !TryGetBlockOpticsMeta(block, logic, out meta))
                            continue;

                        _internalSyncDepth++;
                        try
                        {
                            ApplyBoundsToLogic(block, logic, meta, cfg);
                            LightOpticsSettings settings = GetOrLoadWithMeta(block, logic, meta, cfg);

                            if (enabled && settings.HasCustomOptics)
                            {
                                IMyLightingLogicSync sync = block as IMyLightingLogicSync;
                                if (meta.IsReflector)
                                {
                                    float targetRefl = logic.ReflectorRadiusBounds.Clamp(settings.Distance);
                                    if (Math.Abs(logic.ReflectorRadius - targetRefl) > 1e-4f)
                                    {
                                        logic.ReflectorRadius = targetRefl;
                                        if (sync != null)
                                            SetSyncFloat(sync.LightRadiusSync, targetRefl);
                                    }
                                }
                                else
                                {
                                    float targetRad = logic.RadiusBounds.Clamp(settings.Distance);
                                    if (Math.Abs(logic.Radius - targetRad) > 1e-4f)
                                    {
                                        logic.Radius = targetRad;
                                        if (sync != null)
                                            SetSyncFloat(sync.LightRadiusSync, targetRad);
                                    }
                                }
                            }

                            if (meta.IsReflector)
                                ApplyHousingSpillRadius(logic, settings, enabled);

                            ApplyOpticsToLights(block, logic, meta, settings, cfg, forceDirty: true);
                        }
                        finally
                        {
                            _internalSyncDepth--;
                        }

                        MyTerminalBlock term = block as MyTerminalBlock;
                        if (term != null)
                        {
                            try { term.RaisePropertiesChanged(); }
                            catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] RefreshAllLoadedLights error: " + ex.Message);
            }
        }

        // ---------------------------------------------------------------------
        // Harmony patch callbacks
        // ---------------------------------------------------------------------

        private static void LightingBlockInitPostfix(MyLightingBlock __instance, MyObjectBuilder_CubeBlock objectBuilder, MyCubeGrid cubeGrid)
        {
            // MyReflectorLight runs its own Init right after base.Init (setting IsReflector = true and
            // overwriting LightRadiusSync.ValidateRange), so handle reflectors in ReflectorLightInitPostfix.
            if (__instance == null || __instance is MyReflectorLight)
                return;

            InitializeLightBlockPost(__instance, objectBuilder, cubeGrid);
        }

        private static void ReflectorLightInitPostfix(MyReflectorLight __instance, MyObjectBuilder_CubeBlock objectBuilder, MyCubeGrid cubeGrid)
        {
            if (__instance == null)
                return;

            InitializeLightBlockPost(__instance, objectBuilder, cubeGrid);
        }

        private static void SearchlightInitPostfix(MyCubeBlock __instance, MyObjectBuilder_CubeBlock objectBuilder, MyCubeGrid cubeGrid)
        {
            if (__instance == null)
                return;

            InitializeLightBlockPost(__instance, objectBuilder, cubeGrid);
        }

        private static void InitializeLightBlockPost(MyCubeBlock block, MyObjectBuilder_CubeBlock objectBuilder, MyCubeGrid cubeGrid)
        {
            try
            {
                MyCubeGrid grid = cubeGrid ?? block.CubeGrid;
                if (IsGhostOrPreviewGrid(grid))
                    return;

                MyLightingLogic logic = GetLightingLogic(block);
                if (logic == null)
                    return;

                BlockOpticsMeta meta;
                if (!TryGetBlockOpticsMeta(block, logic, out meta))
                    return;

                WeatherConfig cfg = GetEffectiveConfig();
                bool enabled = IsOpticsEnabled();

                _internalSyncDepth++;
                LightOpticsSettings settings;
                try
                {
                    ApplyBoundsToLogic(block, logic, meta, cfg);

                    // Restore any radius saved in the ObjectBuilder above the original .sbc max
                    // (vanilla Init clamped it before our postfix widened the bounds).
                    if (enabled && objectBuilder != null)
                    {
                        float obRadius;
                        bool restoredObRadius = false;
                        if (meta.IsReflector)
                        {
                            if (TryReadObjectBuilderFloat(objectBuilder, _obReflectorRadiusFieldCache, "ReflectorRadius", out obRadius)
                                && IsFinite(obRadius)
                                && obRadius > meta.OriginalReflectorRadiusBounds.Max)
                            {
                                logic.ReflectorRadius = logic.ReflectorRadiusBounds.Clamp(obRadius);
                                restoredObRadius = true;
                            }
                        }
                        else
                        {
                            if (TryReadObjectBuilderFloat(objectBuilder, _obRadiusFieldCache, "Radius", out obRadius)
                                && IsFinite(obRadius)
                                && obRadius > meta.OriginalRadiusBounds.Max)
                            {
                                logic.Radius = logic.RadiusBounds.Clamp(obRadius);
                                restoredObRadius = true;
                            }
                        }

                        if (restoredObRadius)
                        {
                            LightOpticsSettings existingCached;
                            if (LightOpticsStorage.TryGetCached(block.EntityId, out existingCached) && !existingCached.HasCustomOptics)
                                LightOpticsStorage.Remove(block.EntityId);
                        }
                    }

                    settings = GetOrLoadWithMeta(block, logic, meta, cfg);

                    IMyLightingLogicSync sync = block as IMyLightingLogicSync;
                    if (settings.HasCustomOptics)
                    {
                        if (meta.IsReflector)
                        {
                            logic.ReflectorRadius = logic.ReflectorRadiusBounds.Clamp(settings.Distance);
                            if (sync != null)
                                sync.LightRadiusSync.SetLocalValue(logic.ReflectorRadius);

                            float clampedFalloff = logic.FalloffBounds.Clamp(settings.SpotFalloff);
                            logic.Falloff = clampedFalloff;
                            if (sync != null)
                                sync.LightFalloffSync.SetLocalValue(clampedFalloff);
                        }
                        else
                        {
                            logic.Radius = logic.RadiusBounds.Clamp(settings.Distance);
                            if (sync != null)
                                sync.LightRadiusSync.SetLocalValue(logic.Radius);
                        }

                        // On MP clients whose cache was populated by MsgBatchSync before stream-in,
                        // persist into local block.Storage so client blueprints also capture custom optics.
                        if (!Sync.IsServer && (block.Storage == null || !block.Storage.ContainsKey(LightOpticsModel.StorageGuid)))
                            LightOpticsStorage.SaveAndCache(block, settings);
                    }

                    if (meta.IsReflector && enabled)
                        ApplyHousingSpillRadius(logic, settings, true);
                }
                finally
                {
                    _internalSyncDepth--;
                }

                EnsureBlockSubscriptions(block);
                ApplyOpticsToLights(block, logic, meta, settings, cfg, forceDirty: true);

                if (!Sync.IsServer && !settings.HasCustomOptics)
                    LightOpticsSync.RequestBlockSyncIfNeeded(block.EntityId);
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] Init postfix error: " + ex.Message);
            }
        }

        private static void SupportsFalloffPostfix(ref bool __result)
        {
            if (IsOpticsEnabled())
                __result = true;
        }

        private static bool ReflectorUpdateRadiusPrefix(MyCubeBlock __instance)
        {
            if (__instance == null)
                return true;

            try
            {
                MyLightingLogic logic = GetLightingLogic(__instance);
                if (logic == null)
                    return true;

                BlockOpticsMeta meta;
                bool hasMeta = TryGetBlockOpticsMeta(__instance, logic, out meta);

                if (!IsOpticsEnabled())
                {
                    // When optics are rolled back, keep vanilla housing spill clamped to <= 10 m
                    // even if saved ReflectorRadius exceeds restored .sbc ReflectorRadiusBounds.Max.
                    MyBounds reflBounds = hasMeta ? meta.OriginalReflectorRadiusBounds : logic.ReflectorRadiusBounds;
                    float refl = logic.ReflectorRadius;
                    float clampedRefl = reflBounds.Clamp(refl);
                    if (Math.Abs(refl - clampedRefl) > 1e-4f)
                    {
                        float maxRefl = Math.Max(reflBounds.Max, 1f);
                        logic.Radius = 10f * (clampedRefl / maxRefl);
                        return false;
                    }
                    return true;
                }

                if (!hasMeta)
                    return true;

                LightOpticsSettings settings = GetOrLoadWithMeta(__instance, logic, meta, GetEffectiveConfig());
                logic.Radius = LightOpticsModel.ComputeHousingSpillRadius(settings.EmitterRadius, settings.BeamAngleDeg);
                return false;
            }
            catch
            {
                return true;
            }
        }

        private static void CreateLightsPostfix(MyLightingLogic __instance)
        {
            if (__instance == null || __instance.Lights == null || __instance.Lights.Count == 0)
                return;

            try
            {
                MyCubeBlock block = GetLogicBlock(__instance);
                if (!IsSupportedLightBlock(block) || IsGhostOrPreviewGrid(block.CubeGrid))
                    return;

                BlockOpticsMeta meta;
                if (!TryGetBlockOpticsMeta(block, __instance, out meta))
                    return;

                WeatherConfig cfg = GetEffectiveConfig();
                LightOpticsSettings settings = GetOrLoadWithMeta(block, __instance, meta, cfg);
                ApplyOpticsToLights(block, __instance, meta, settings, cfg, forceDirty: true);
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] CreateLights postfix error: " + ex.Message);
            }
        }

        private static void UpdateLightPropertiesPrefix(MyLightingLogic __instance, out UpdatePropsState __state)
        {
            __state = default(UpdatePropsState);
            if (_updatePropsDepth > 0 || __instance == null || __instance.Lights == null || __instance.Lights.Count == 0)
                return;

            _updatePropsDepth++;
            try
            {
                MyCubeBlock block = GetLogicBlock(__instance);
                if (!IsSupportedLightBlock(block) || IsGhostOrPreviewGrid(block.CubeGrid))
                    return;

                BlockOpticsMeta meta;
                if (!TryGetBlockOpticsMeta(block, __instance, out meta))
                    return;

                WeatherConfig cfg = GetEffectiveConfig();
                bool enabled = IsOpticsEnabled();
                List<MyLight> lights = __instance.Lights;

                if (enabled)
                {
                    LightOpticsSettings settings = GetOrLoadWithMeta(block, __instance, meta, cfg);
                    if (meta.IsReflector)
                    {
                        float effectiveRange = ComputeEffectiveRangeWithMeta(settings, meta, cfg);
                        float innerCos = LightOpticsModel.ComputeInnerApertureCos(settings.BeamAngleDeg, settings.Penumbra);
                        float renderFalloff = LightOpticsModel.MapSpotFalloffToRender(settings.SpotFalloff);

                        // Temporarily substitute effectiveRange into m_reflectorRadius so vanilla's
                        // UpdateLightProperties writes the capped range directly without 160 -> 82 -> 160 AABB churn.
                        if (_getLogicReflectorRadius != null && _setLogicReflectorRadius != null)
                        {
                            float orig = _getLogicReflectorRadius(__instance);
                            if (Math.Abs(orig - effectiveRange) > 1e-4f)
                            {
                                __state.OriginalReflectorRadius = orig;
                                __state.SwappedReflectorRadius = true;
                                _setLogicReflectorRadius(__instance, effectiveRange);
                            }
                        }

                        for (int i = 0; i < lights.Count; i++)
                        {
                            MyLight light = lights[i];
                            if (light == null)
                                continue;

                            light.ReflectorConeDegrees = settings.BeamAngleDeg;
                            light.ReflectorFalloff = renderFalloff;
                            // Emit pad BEFORE vanilla's light.UpdateLight() stamps MyRenderProxy.UpdateRenderLight.
                            EmitPadAndDirtyIfChanged(light, innerCos, settings.EmitterRadius, true, forceDirty: false);
                        }
                    }
                    else
                    {
                        for (int i = 0; i < lights.Count; i++)
                        {
                            MyLight light = lights[i];
                            if (light == null)
                                continue;

                            EmitPadAndDirtyIfChanged(light, settings.EmitterRadius, 0f, false, forceDirty: false);
                        }
                    }
                }
                else
                {
                    // Clean rollback to vanilla cone, falloff, zero _pad sentinel, and original .sbc range bounds
                    // (temporarily clamped during vanilla UpdateLightProperties so persisted custom distance is preserved).
                    if (meta.IsReflector)
                    {
                        if (_getLogicReflectorRadius != null && _setLogicReflectorRadius != null)
                        {
                            float origRefl = _getLogicReflectorRadius(__instance);
                            float clampedRefl = meta.OriginalReflectorRadiusBounds.Clamp(origRefl);
                            if (Math.Abs(origRefl - clampedRefl) > 1e-4f)
                            {
                                __state.OriginalReflectorRadius = origRefl;
                                __state.SwappedReflectorRadius = true;
                                _setLogicReflectorRadius(__instance, clampedRefl);
                            }
                        }
                    }
                    else
                    {
                        if (_getLogicRadius != null && _setLogicRadius != null)
                        {
                            float origRad = _getLogicRadius(__instance);
                            float clampedRad = meta.OriginalRadiusBounds.Clamp(origRad);
                            if (Math.Abs(origRad - clampedRad) > 1e-4f)
                            {
                                __state.OriginalRadius = origRad;
                                __state.SwappedRadius = true;
                                _setLogicRadius(__instance, clampedRad);
                            }
                        }
                    }

                    for (int i = 0; i < lights.Count; i++)
                    {
                        MyLight light = lights[i];
                        if (light == null)
                            continue;

                        if (meta.IsReflector)
                        {
                            light.ReflectorConeDegrees = __instance.ReflectorConeDegrees;
                            light.ReflectorFalloff = 0.5f;
                        }
                        EmitPadAndDirtyIfChanged(light, 0f, 0f, meta.IsReflector, forceDirty: false);
                    }
                }
            }
            catch
            {
                RestoreSwappedRadii(__instance, ref __state);
            }
            finally
            {
                _updatePropsDepth--;
            }
        }

        private static void UpdateLightPropertiesPostfix(MyLightingLogic __instance, UpdatePropsState __state)
        {
            RestoreSwappedRadii(__instance, ref __state);
        }

        private static Exception UpdateLightPropertiesFinalizer(MyLightingLogic __instance, UpdatePropsState __state, Exception __exception)
        {
            if (__exception != null)
            {
                try { RestoreSwappedRadii(__instance, ref __state); }
                catch { }
            }
            return __exception;
        }

        private static void RestoreSwappedRadii(MyLightingLogic logic, ref UpdatePropsState state)
        {
            if (logic == null)
                return;

            if (state.SwappedReflectorRadius && _setLogicReflectorRadius != null)
            {
                _setLogicReflectorRadius(logic, state.OriginalReflectorRadius);
                state.SwappedReflectorRadius = false;
            }
            if (state.SwappedRadius && _setLogicRadius != null)
            {
                _setLogicRadius(logic, state.OriginalRadius);
                state.SwappedRadius = false;
            }
        }

        private static void CloseLightsPrefix(MyLightingLogic __instance)
        {
            if (__instance == null)
                return;

            try
            {
                List<MyLight> lights = __instance.Lights;
                if (lights != null && lights.Count > 0)
                {
                    Action<uint> onClosed = OnLightRenderObjectClosed;
                    for (int i = 0; i < lights.Count; i++)
                    {
                        MyLight light = lights[i];
                        if (light == null)
                            continue;

                        uint rid = light.RenderObjectID;
                        if (rid == uint.MaxValue)
                            continue;

                        PushedPadKey ignored;
                        _lastPushedPads.TryRemove(rid, out ignored);

                        if (onClosed != null)
                        {
                            try { onClosed(rid); }
                            catch { }
                        }
                    }
                }

                MyCubeBlock block = GetLogicBlock(__instance);
                if (block != null && (block.MarkedForClose || block.Closed))
                {
                    LightOpticsStorage.Remove(block.EntityId);
                    BlockHookSubscription sub;
                    if (_blockSubs.TryRemove(block.EntityId, out sub))
                        sub.Detach();
                }
            }
            catch
            {
            }
        }

        private static void ModStorageSerializePrefix(MyModStorageComponent __instance)
        {
            if (__instance == null || __instance.Storage == null)
                return;

            if (__instance.Storage.ContainsKey(LightOpticsModel.StorageGuid))
                LightOpticsStorage.EnsureStorageGuidRegistered();
        }

        // ---------------------------------------------------------------------
        // Terminal controls (MyLightingBlock + MySearchlight)
        // ---------------------------------------------------------------------

        private static void LightingBlockCreateTerminalControlsPostfix()
        {
            try
            {
                EnsureControlsInstalledGeneric<MyLightingBlock>(isSearchlightType: false);
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] Failed creating MyLightingBlock terminal controls: " + ex.Message);
            }
        }

        private static void SearchlightCreateTerminalControlsPostfix()
        {
            if (_searchlightType == null)
                return;

            try
            {
                InvokeEnsureControlsForType(_searchlightType, isSearchlightType: true);
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] Failed creating MySearchlight terminal controls: " + ex.Message);
            }
        }

        private static void EnsureTerminalControlsIfAlreadyCreated()
        {
            try
            {
                if (MyTerminalControlFactory.AreControlsCreated<MyLightingBlock>())
                {
                    EnsureControlsInstalledGeneric<MyLightingBlock>(isSearchlightType: false);
                    EnsureDerivedSubclassHasControls(typeof(MyReflectorLight), typeof(MyLightingBlock));
                    if (_interiorLightType != null)
                        EnsureDerivedSubclassHasControls(_interiorLightType, typeof(MyLightingBlock));
                }

                if (_searchlightType != null && MyTerminalControlFactory.AreControlsCreated(_searchlightType))
                    InvokeEnsureControlsForType(_searchlightType, isSearchlightType: true);
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] Hot-install terminal control check error: " + ex.Message);
            }
        }

        private static void InvokeEnsureControlsForType(Type blockType, bool isSearchlightType)
        {
            MethodInfo genericMethod = typeof(LightOpticsHooks).GetMethod(
                nameof(EnsureControlsInstalledGeneric),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (genericMethod == null)
                return;

            MethodInfo closed = genericMethod.MakeGenericMethod(blockType);
            closed.Invoke(null, new object[] { isSearchlightType });
        }

        private static void EnsureDerivedSubclassHasControls(Type derivedType, Type baseType)
        {
            if (derivedType == null || !MyTerminalControlFactory.AreControlsCreated(derivedType))
                return;

            UniqueListReader<ITerminalControl> derivedControls = MyTerminalControlFactory.GetControls(derivedType);
            foreach (ITerminalControl c in derivedControls)
            {
                if (c != null && string.Equals(c.Id, ControlIdBeamAngle, StringComparison.Ordinal))
                    return;
            }

            UniqueListReader<ITerminalControl> baseControls = MyTerminalControlFactory.GetControls(baseType);
            foreach (ITerminalControl c in baseControls)
            {
                if (c == null)
                    continue;
                if (string.Equals(c.Id, ControlIdDistance, StringComparison.Ordinal)
                    || string.Equals(c.Id, ControlIdBeamAngle, StringComparison.Ordinal)
                    || string.Equals(c.Id, ControlIdPenumbra, StringComparison.Ordinal)
                    || string.Equals(c.Id, ControlIdEmitterSize, StringComparison.Ordinal))
                {
                    MyTerminalControlFactory.AddControl(derivedType, c);
                }
            }
        }

        private static void EnsureControlsInstalledGeneric<TBlock>(bool isSearchlightType) where TBlock : MyTerminalBlock
        {
            if (!MyTerminalControlFactory.AreControlsCreated<TBlock>())
                return;

            UniqueListReader<ITerminalControl> existing = MyTerminalControlFactory.GetControls(typeof(TBlock));
            MyTerminalControl<TBlock> radiusControl = null;
            MyTerminalControl<TBlock> falloffControl = null;

            foreach (ITerminalControl ctrl in existing)
            {
                if (ctrl == null)
                    continue;

                // Idempotency guard across repeated block construction & session reloads.
                if (string.Equals(ctrl.Id, ControlIdBeamAngle, StringComparison.Ordinal))
                    return;

                if (radiusControl == null && string.Equals(ctrl.Id, "Radius", StringComparison.Ordinal))
                    radiusControl = ctrl as MyTerminalControl<TBlock>;
                else if (falloffControl == null && string.Equals(ctrl.Id, "Falloff", StringComparison.Ordinal))
                    falloffControl = ctrl as MyTerminalControl<TBlock>;
            }

            Func<TBlock, bool> isReflectorVisible = delegate(TBlock b)
            {
                return (Sync.IsServer || _hasServerOverride) && IsOpticsEnabled() && (isSearchlightType || IsReflectorTerminalBlock(b));
            };

            Func<TBlock, bool> isAnyLightOpticsVisible = delegate(TBlock b)
            {
                return (Sync.IsServer || _hasServerOverride) && IsOpticsEnabled();
            };

            // Spotlight Radius sync on vanilla MP servers (Viktor's PR #530 finding): On multiplayer clients
            // (`MultiplayerActive && !IsServer`), ONLY hide the vanilla Radius slider and show the extended
            // Distance slider / `SetLocalValue` / channel `48721` path when `_hasServerOverride == true`
            // (i.e. server sent `MsgServerLimits`). When connected to a vanilla server without the Torch
            // companion, leave the vanilla Radius control active so vanilla replication & saving work normally!
            if (radiusControl != null)
            {
                Func<TBlock, bool> origVisible = radiusControl.Visible;
                radiusControl.Visible = delegate(TBlock b)
                {
                    if (origVisible != null && !origVisible(b))
                        return false;
                    if ((Sync.IsServer || _hasServerOverride) && IsOpticsEnabled() && (isSearchlightType || IsReflectorTerminalBlock(b)))
                        return false;
                    return true;
                };
            }
            // Unlock vanilla "Falloff" slider on reflectors & searchlights when mod UI is active
            // (shields MySearchlight against RyuJIT inlining of its non-virtual 2-byte SupportsFalloff => false).
            if (falloffControl != null)
            {
                Func<TBlock, bool> origFalloffVisible = falloffControl.Visible;
                falloffControl.Visible = delegate(TBlock b)
                {
                    if ((Sync.IsServer || _hasServerOverride) && IsOpticsEnabled() && (isSearchlightType || IsReflectorTerminalBlock(b)))
                        return true;
                    return origFalloffVisible == null || origFalloffVisible(b);
                };
            }

            // 1. Distance slider (replaces Radius visually on reflectors/searchlights)
            var distanceSlider = new MyTerminalControlSlider<TBlock>(
                ControlIdDistance,
                MyStringId.GetOrCompute("Distance"),
                MyStringId.GetOrCompute("Maximum throw distance of the directional light beam (m). Wide beam angles cap effective range to bound frustum volume."),
                isAutoscaleEnabled: true,
                isAutoEllipsisEnabled: true);
            distanceSlider.SetLimits(
                delegate(TBlock b)
                {
                    BlockOpticsMeta meta;
                    return TryGetBlockOpticsMeta(b, GetLightingLogic(b), out meta)
                        ? meta.OriginalReflectorRadiusBounds.Min
                        : 10f;
                },
                delegate(TBlock b)
                {
                    BlockOpticsMeta meta;
                    float defMax = TryGetBlockOpticsMeta(b, GetLightingLogic(b), out meta)
                        ? meta.OriginalReflectorRadiusBounds.Max
                        : 120f;
                    return IsOpticsEnabled()
                        ? LightOpticsModel.ComputeSliderMaxDistance(defMax, EffectiveMaxSpotDistance)
                        : defMax;
                });
            distanceSlider.DefaultValueGetter = delegate(TBlock b)
            {
                BlockOpticsMeta meta;
                return TryGetBlockOpticsMeta(b, GetLightingLogic(b), out meta)
                    ? meta.OriginalReflectorRadiusBounds.Default
                    : 120f;
            };
            distanceSlider.Getter = delegate(TBlock b)
            {
                return GetSettingsForTerminal(b).Distance;
            };
            distanceSlider.Setter = delegate(TBlock b, float v)
            {
                if (!IsFinite(v) || !IsOpticsEnabled())
                    return;

                LightOpticsSettings s = GetSettingsForTerminal(b);
                s.Distance = v;
                s.HasCustomOptics = true;
                LightOpticsSettings clamped = ClampSettingsForBlock(b, s);
                clamped.HasCustomOptics = true;

                // Let LightOpticsSync.NotifyLocalEdit own single-channel MP sync (channel 48721 path) when attached.
                // The extended Distance slider + SetLocalValue fallback only when _hasServerOverride == true on MP clients
                // (vanilla server without Torch companion uses native Radius control & replication instead).
                if (!LightOpticsSync.IsAttached)
                {
                    IMyLightingLogicSync sync = b as IMyLightingLogicSync;
                    MyLightingLogic logic = GetLightingLogic(b);
                    _internalSyncDepth++;
                    try
                    {
                        if (logic != null)
                            logic.ReflectorRadius = clamped.Distance;
                        if (sync != null)
                            sync.LightRadiusSync.Value = clamped.Distance;
                    }
                    finally
                    {
                        _internalSyncDepth--;
                    }
                }
                else
                {
                    LightOpticsSync.NotifyLocalEdit(b, clamped);
                }
            };
            distanceSlider.Writer = delegate(TBlock b, StringBuilder result)
            {
                LightOpticsSettings s = GetSettingsForTerminal(b);
                float req = s.Distance;
                float eff = ComputeEffectiveRangeForBlock(b, s);
                result.Append(MyValueFormatter.GetFormatedFloat(req, 1)).Append(" m");
                if (eff < req - 0.5f)
                    result.Append(" (eff. ").Append(MyValueFormatter.GetFormatedFloat(eff, 0)).Append(" m)");
            };
            distanceSlider.CompactWriter = delegate(TBlock b, StringBuilder result)
            {
                LightOpticsSettings s = GetSettingsForTerminal(b);
                float eff = ComputeEffectiveRangeForBlock(b, s);
                result.Append(MyValueFormatter.GetFormatedFloat(eff, 0)).Append(" m");
            };
            distanceSlider.Visible = isReflectorVisible;
            distanceSlider.SetMinStep(0.1f);
            distanceSlider.EnableActions(0.05f, isReflectorVisible);
            MyTerminalControlFactory.AddControl(distanceSlider);

            // 2. Beam Angle slider (16°..120°, default = .sbc ReflectorConeDegrees, cockpit hotbar zoom!)
            var angleSlider = new MyTerminalControlSlider<TBlock>(
                ControlIdBeamAngle,
                MyStringId.GetOrCompute("Beam Angle"),
                MyStringId.GetOrCompute("Full outer cone angle of the spotlight beam in degrees (16° narrow searchlight to 120° wide floodlight)."),
                isAutoscaleEnabled: true,
                isAutoEllipsisEnabled: true);
            angleSlider.SetLimits(LightOpticsModel.MinBeamAngleDeg, LightOpticsModel.MaxBeamAngleDeg);
            angleSlider.DefaultValueGetter = delegate(TBlock b)
            {
                BlockOpticsMeta meta;
                if (TryGetBlockOpticsMeta(b, GetLightingLogic(b), out meta))
                {
                    LightOpticsSettings def = LightOpticsModel.CreateDefault(true, meta.IsLargeGrid, 120f, meta.DefConeDeg, 1.5f);
                    return def.BeamAngleDeg;
                }
                return 52f;
            };
            angleSlider.Getter = delegate(TBlock b)
            {
                return GetSettingsForTerminal(b).BeamAngleDeg;
            };
            angleSlider.Setter = delegate(TBlock b, float v)
            {
                if (!IsFinite(v) || !IsOpticsEnabled())
                    return;

                LightOpticsSettings s = GetSettingsForTerminal(b);
                s.BeamAngleDeg = v;
                s.HasCustomOptics = true;
                LightOpticsSync.NotifyLocalEdit(b, s);
            };
            angleSlider.Writer = delegate(TBlock b, StringBuilder result)
            {
                float deg = GetSettingsForTerminal(b).BeamAngleDeg;
                result.Append(((int)Math.Round(deg)).ToString(CultureInfo.InvariantCulture)).Append("°");
            };
            angleSlider.Visible = isReflectorVisible;
            angleSlider.SetMinStep(1f);
            angleSlider.EnableActions(0.05f, isReflectorVisible);
            MyTerminalControlFactory.AddControl(angleSlider);

            // 3. Penumbra slider (0..100%, default 35%)
            var penumbraSlider = new MyTerminalControlSlider<TBlock>(
                ControlIdPenumbra,
                MyStringId.GetOrCompute("Penumbra"),
                MyStringId.GetOrCompute("Angular edge softness of the spotlight cone (0% crisp collimated rim, 100% smooth floodlight rolloff)."),
                isAutoscaleEnabled: true,
                isAutoEllipsisEnabled: true);
            penumbraSlider.SetLimits(0f, 100f);
            penumbraSlider.DefaultValueGetter = delegate(TBlock b)
            {
                return LightOpticsModel.DefaultPenumbra * 100f;
            };
            penumbraSlider.Getter = delegate(TBlock b)
            {
                return GetSettingsForTerminal(b).Penumbra * 100f;
            };
            penumbraSlider.Setter = delegate(TBlock b, float v)
            {
                if (!IsFinite(v) || !IsOpticsEnabled())
                    return;

                LightOpticsSettings s = GetSettingsForTerminal(b);
                s.Penumbra = v * 0.01f;
                s.HasCustomOptics = true;
                LightOpticsSync.NotifyLocalEdit(b, s);
            };
            penumbraSlider.Writer = delegate(TBlock b, StringBuilder result)
            {
                float pct = GetSettingsForTerminal(b).Penumbra * 100f;
                result.Append(((int)Math.Round(pct)).ToString(CultureInfo.InvariantCulture)).Append("%");
            };
            penumbraSlider.Visible = isReflectorVisible;
            penumbraSlider.SetMinStep(1f);
            penumbraSlider.EnableActions(0.05f, isReflectorVisible);
            MyTerminalControlFactory.AddControl(penumbraSlider);

            // 4. Emitter Size slider (0.00..1.50 m reflectors / 0.00..1.00 m interior lights)
            var emitterSlider = new MyTerminalControlSlider<TBlock>(
                ControlIdEmitterSize,
                MyStringId.GetOrCompute("Emitter Size"),
                MyStringId.GetOrCompute("Physical lens or bulb radius in meters. Broadens glossy armor reflections, softens shadow edges, and widens volumetric beam origins."),
                isAutoscaleEnabled: true,
                isAutoEllipsisEnabled: true);
            emitterSlider.SetLimits(
                delegate(TBlock b) { return 0f; },
                delegate(TBlock b)
                {
                    bool refl = isSearchlightType || IsReflectorTerminalBlock(b);
                    return refl ? LightOpticsModel.MaxSpotEmitterRadius : LightOpticsModel.MaxInteriorEmitterRadius;
                });
            emitterSlider.DefaultValueGetter = delegate(TBlock b)
            {
                BlockOpticsMeta meta;
                if (TryGetBlockOpticsMeta(b, GetLightingLogic(b), out meta))
                {
                    return meta.IsReflector
                        ? (meta.IsLargeGrid ? LightOpticsModel.DefaultLargeSpotEmitterRadius : LightOpticsModel.DefaultSmallSpotEmitterRadius)
                        : (meta.IsLargeGrid ? LightOpticsModel.DefaultLargeInteriorEmitterRadius : LightOpticsModel.DefaultSmallInteriorEmitterRadius);
                }
                return isSearchlightType
                    ? LightOpticsModel.DefaultLargeSpotEmitterRadius
                    : LightOpticsModel.DefaultLargeInteriorEmitterRadius;
            };
            emitterSlider.Getter = delegate(TBlock b)
            {
                return GetSettingsForTerminal(b).EmitterRadius;
            };
            emitterSlider.Setter = delegate(TBlock b, float v)
            {
                if (!IsFinite(v) || !IsOpticsEnabled())
                    return;

                LightOpticsSettings s = GetSettingsForTerminal(b);
                s.EmitterRadius = v;
                s.HasCustomOptics = true;
                LightOpticsSync.NotifyLocalEdit(b, s);
            };
            emitterSlider.Writer = delegate(TBlock b, StringBuilder result)
            {
                float r = GetSettingsForTerminal(b).EmitterRadius;
                result.Append(r.ToString("0.00", CultureInfo.InvariantCulture)).Append(" m");
            };
            emitterSlider.CompactWriter = delegate(TBlock b, StringBuilder result)
            {
                float r = GetSettingsForTerminal(b).EmitterRadius;
                result.Append(r.ToString("0.00", CultureInfo.InvariantCulture)).Append("m");
            };
            emitterSlider.Visible = isAnyLightOpticsVisible;
            emitterSlider.SetMinStep(0.01f);
            emitterSlider.EnableActions(0.05f, isAnyLightOpticsVisible);
            MyTerminalControlFactory.AddControl(emitterSlider);
        }

        // ---------------------------------------------------------------------
        // Per-block sync & lifecycle subscriptions
        // ---------------------------------------------------------------------

        private static void EnsureBlockSubscriptions(MyCubeBlock block)
        {
            if (block == null || block.EntityId == 0L)
                return;

            long entityId = block.EntityId;
            if (_blockSubs.ContainsKey(entityId))
                return;

            IMyLightingLogicSync syncObj = block as IMyLightingLogicSync;

            Action<SyncBase> radiusHandler = delegate(SyncBase sb)
            {
                OnBlockLightRadiusSyncChanged(block, syncObj);
            };
            Action<SyncBase> falloffHandler = delegate(SyncBase sb)
            {
                OnBlockLightFalloffSyncChanged(block, syncObj);
            };
            Action<MyEntity> closingHandler = delegate(MyEntity ent)
            {
                BlockHookSubscription removed;
                if (_blockSubs.TryRemove(entityId, out removed))
                    removed.Detach();
                LightOpticsStorage.Remove(entityId);
            };

            var sub = new BlockHookSubscription(block, syncObj, radiusHandler, falloffHandler, closingHandler);
            if (_blockSubs.TryAdd(entityId, sub))
            {
                block.OnClosing += closingHandler;
                if (syncObj != null)
                {
                    syncObj.LightRadiusSync.ValueChanged += radiusHandler;
                    syncObj.LightFalloffSync.ValueChanged += falloffHandler;
                }
            }
        }

        private static void OnBlockLightRadiusSyncChanged(MyCubeBlock block, IMyLightingLogicSync syncObj)
        {
            if (_internalSyncDepth > 0 || block == null || syncObj == null || block.MarkedForClose || block.Closed)
                return;

            try
            {
                if (!IsOpticsEnabled())
                {
                    LightOpticsSettings cached;
                    if (LightOpticsStorage.TryGetCached(block.EntityId, out cached) && !cached.HasCustomOptics)
                        LightOpticsStorage.Remove(block.EntityId);
                    return;
                }

                float newRadius = syncObj.LightRadiusSync.Value;
                if (!IsFinite(newRadius))
                    return;

                MyLightingLogic logic = GetLightingLogic(block);
                BlockOpticsMeta meta;
                if (logic == null || !TryGetBlockOpticsMeta(block, logic, out meta))
                    return;

                WeatherConfig cfg = GetEffectiveConfig();
                LightOpticsSettings current = GetOrLoadWithMeta(block, logic, meta, cfg);
                if (current.HasCustomOptics && Math.Abs(current.Distance - newRadius) < 1e-4f)
                    return;

                current.Distance = newRadius;
                current.HasCustomOptics = true;
                LightOpticsSettings clamped = ClampSettingsWithMeta(current, meta, cfg, IsOpticsEnabled());
                clamped.HasCustomOptics = true;

                if (Sync.IsServer)
                {
                    // Server (including SP, Listen Host, and DS/PB execution) persists & broadcasts.
                    LightOpticsSync.NotifyLocalEdit(block, clamped);
                }
                else
                {
                    // On MP clients, LightRadiusSync itself replicates natively; update local cache & light without echo.
                    LightOpticsStorage.UpdateCacheOnly(block.EntityId, clamped);
                    ApplyOpticsToLights(block, logic, meta, clamped, cfg, forceDirty: true);
                }
            }
            catch
            {
            }
        }

        private static void OnBlockLightFalloffSyncChanged(MyCubeBlock block, IMyLightingLogicSync syncObj)
        {
            if (_internalSyncDepth > 0 || block == null || syncObj == null || block.MarkedForClose || block.Closed)
                return;

            try
            {
                if (!IsOpticsEnabled())
                    return;

                float newFalloff = syncObj.LightFalloffSync.Value;
                if (!IsFinite(newFalloff))
                    return;

                MyLightingLogic logic = GetLightingLogic(block);
                BlockOpticsMeta meta;
                if (logic == null || !TryGetBlockOpticsMeta(block, logic, out meta) || !meta.IsReflector)
                    return;

                WeatherConfig cfg = GetEffectiveConfig();
                LightOpticsSettings current = GetOrLoadWithMeta(block, logic, meta, cfg);
                if (current.HasCustomOptics && Math.Abs(current.SpotFalloff - newFalloff) < 1e-4f)
                    return;

                current.SpotFalloff = newFalloff;
                current.HasCustomOptics = true;
                LightOpticsSettings clamped = ClampSettingsWithMeta(current, meta, cfg, IsOpticsEnabled());
                clamped.HasCustomOptics = true;

                if (Sync.IsServer)
                {
                    LightOpticsSync.NotifyLocalEdit(block, clamped);
                }
                else
                {
                    LightOpticsStorage.UpdateCacheOnly(block.EntityId, clamped);
                    ApplyOpticsToLights(block, logic, meta, clamped, cfg, forceDirty: true);
                }
            }
            catch
            {
            }
        }

        // ---------------------------------------------------------------------
        // Core optics application & helpers
        // ---------------------------------------------------------------------

        private static void ApplyOpticsToLights(
            MyCubeBlock block,
            MyLightingLogic logic,
            BlockOpticsMeta meta,
            LightOpticsSettings settings,
            WeatherConfig cfg,
            bool forceDirty)
        {
            if (logic == null || logic.Lights == null || logic.Lights.Count == 0)
                return;

            bool enabled = IsOpticsEnabled(cfg);
            List<MyLight> lights = logic.Lights;

            if (enabled)
            {
                if (meta.IsReflector)
                {
                    float effectiveRange = ComputeEffectiveRangeWithMeta(settings, meta, cfg);
                    float innerCos = LightOpticsModel.ComputeInnerApertureCos(settings.BeamAngleDeg, settings.Penumbra);
                    float renderFalloff = LightOpticsModel.MapSpotFalloffToRender(settings.SpotFalloff);

                    for (int i = 0; i < lights.Count; i++)
                    {
                        MyLight light = lights[i];
                        if (light == null)
                            continue;

                        light.ReflectorConeDegrees = settings.BeamAngleDeg;
                        light.ReflectorRange = effectiveRange;
                        light.ReflectorFalloff = renderFalloff;

                        // Emit pad BEFORE light.UpdateLight() so Task 6 stamps _pad in the exact same call.
                        EmitPadAndDirtyIfChanged(light, innerCos, settings.EmitterRadius, true, forceDirty);
                        light.UpdateLight();
                    }
                }
                else
                {
                    for (int i = 0; i < lights.Count; i++)
                    {
                        MyLight light = lights[i];
                        if (light == null)
                            continue;

                        light.Range = logic.Radius;
                        EmitPadAndDirtyIfChanged(light, settings.EmitterRadius, 0f, false, forceDirty);
                        light.UpdateLight();
                    }
                }
            }
            else
            {
                for (int i = 0; i < lights.Count; i++)
                {
                    MyLight light = lights[i];
                    if (light == null)
                        continue;

                    if (meta.IsReflector)
                    {
                        light.ReflectorConeDegrees = logic.ReflectorConeDegrees;
                        light.ReflectorRange = meta.OriginalReflectorRadiusBounds.Clamp(logic.ReflectorRadius);
                        light.ReflectorFalloff = 0.5f;
                    }
                    else
                    {
                        light.Range = meta.OriginalRadiusBounds.Clamp(logic.Radius);
                    }

                    EmitPadAndDirtyIfChanged(light, 0f, 0f, meta.IsReflector, forceDirty);
                    light.UpdateLight();
                }
            }
        }

        private static void EmitPadAndDirtyIfChanged(MyLight light, float padX, float padY, bool isSpot, bool forceDirty)
        {
            if (light == null)
                return;

            uint rid = light.RenderObjectID;
            if (rid == uint.MaxValue)
                return;

            var next = new PushedPadKey(padX, padY, isSpot);
            PushedPadKey prev;
            bool changed = forceDirty || !_lastPushedPads.TryGetValue(rid, out prev) || !prev.Equals(next);
            if (changed)
            {
                _lastPushedPads[rid] = next;

                Action<uint, float, float, bool> handler = OnLightRenderOpticsUpdated;
                if (handler != null)
                {
                    try { handler(rid, padX, padY, isSpot); }
                    catch { }
                }

                // Mark m_propertiesDirty so light.UpdateLight() always forwards updated _pad even when
                // only Penumbra or EmitterRadius changed (vanilla properties unchanged).
                if (_setLightPropertiesDirty != null)
                    _setLightPropertiesDirty(light, true);
            }
        }

        private static void ApplyBoundsToLogic(MyCubeBlock block, MyLightingLogic logic, BlockOpticsMeta meta, WeatherConfig cfg)
        {
            if (logic == null)
                return;

            bool enabled = IsOpticsEnabled(cfg);
            IMyLightingLogicSync sync = block as IMyLightingLogicSync;

            if (meta.IsReflector)
            {
                float defMin = meta.OriginalReflectorRadiusBounds.Min;
                float defMax = meta.OriginalReflectorRadiusBounds.Max;
                float defDefault = meta.OriginalReflectorRadiusBounds.Default;
                float maxOpt = cfg != null ? cfg.MaxSpotlightDistanceMeters : EffectiveMaxSpotDistance;
                bool allowExtendedRadius = Sync.IsServer || _hasServerOverride;
                float targetMax = enabled && allowExtendedRadius
                    ? LightOpticsModel.ComputeSliderMaxDistance(defMax, maxOpt)
                    : defMax;
                float safeMax = Math.Max(defMin, targetMax);
                MyBounds bounds = new MyBounds(defMin, safeMax, MathHelper.Clamp(defDefault, defMin, safeMax));

                if (_reflectorRadiusBoundsBackingField != null)
                    _reflectorRadiusBoundsBackingField.SetValue(logic, bounds);
                if (sync != null)
                    sync.LightRadiusSync.ValidateRange(bounds);
            }
            else
            {
                float defMin = meta.OriginalRadiusBounds.Min;
                float defMax = meta.OriginalRadiusBounds.Max;
                float defDefault = meta.OriginalRadiusBounds.Default;
                float maxInt = cfg != null ? cfg.MaxLargeInteriorLightRadius : EffectiveMaxLargeInteriorRadius;
                bool allowExtendedRadius = Sync.IsServer || _hasServerOverride;
                float targetMax = enabled && allowExtendedRadius
                    ? LightOpticsModel.ComputeInteriorRadiusMax(meta.IsLargeGrid, defMax, maxInt)
                    : defMax;
                float safeMax = Math.Max(defMin, targetMax);
                MyBounds bounds = new MyBounds(defMin, safeMax, MathHelper.Clamp(defDefault, defMin, safeMax));

                if (_radiusBoundsBackingField != null)
                    _radiusBoundsBackingField.SetValue(logic, bounds);
                if (sync != null)
                    sync.LightRadiusSync.ValidateRange(bounds);
            }
        }

        private static void ApplyHousingSpillRadius(MyLightingLogic logic, LightOpticsSettings settings, bool opticsEnabled)
        {
            if (logic == null)
                return;

            if (opticsEnabled)
            {
                logic.Radius = LightOpticsModel.ComputeHousingSpillRadius(settings.EmitterRadius, settings.BeamAngleDeg);
            }
            else
            {
                float maxRefl = Math.Max(logic.ReflectorRadiusBounds.Max, 1f);
                float clampedRefl = logic.ReflectorRadiusBounds.Clamp(logic.ReflectorRadius);
                logic.Radius = 10f * (clampedRefl / maxRefl);
            }
        }

        private static LightOpticsSettings GetSettingsForTerminal(MyCubeBlock block)
        {
            if (block == null)
                return LightOpticsModel.CreateDefault(true, true, 120f, 52f, 1.5f);

            MyLightingLogic logic = GetLightingLogic(block);
            BlockOpticsMeta meta;
            if (!TryGetBlockOpticsMeta(block, logic, out meta))
                return LightOpticsModel.CreateDefault(true, true, 120f, 52f, 1.5f);

            return GetOrLoadWithMeta(block, logic, meta, GetEffectiveConfig());
        }

        private static LightOpticsSettings GetOrLoadWithMeta(
            MyCubeBlock block,
            MyLightingLogic logic,
            BlockOpticsMeta meta,
            WeatherConfig cfg)
        {
            MyBounds primary = meta.IsReflector ? meta.OriginalReflectorRadiusBounds : meta.OriginalRadiusBounds;
            float liveRadius = primary.Default;
            if (logic != null)
            {
                float cur = meta.IsReflector ? logic.ReflectorRadius : logic.Radius;
                if (IsFinite(cur) && cur > 0f)
                    liveRadius = cur;
            }

            float liveFalloff = meta.OriginalFalloffBounds.Default;
            if (logic != null && IsFinite(logic.Falloff) && logic.Falloff > 0f)
                liveFalloff = logic.Falloff;

            return LightOpticsStorage.GetOrLoad(
                block,
                meta.IsReflector,
                meta.IsLargeGrid,
                primary.Min,
                primary.Max,
                liveRadius,
                meta.DefConeDeg,
                liveFalloff,
                cfg);
        }

        private static LightOpticsSettings ClampSettingsWithMeta(
            LightOpticsSettings settings,
            BlockOpticsMeta meta,
            WeatherConfig cfg,
            bool opticsEnabled)
        {
            MyBounds primary = meta.IsReflector ? meta.OriginalReflectorRadiusBounds : meta.OriginalRadiusBounds;
            float maxOpt = cfg != null ? cfg.MaxSpotlightDistanceMeters : EffectiveMaxSpotDistance;
            float maxInt = cfg != null ? cfg.MaxLargeInteriorLightRadius : EffectiveMaxLargeInteriorRadius;
            return LightOpticsModel.ClampSettings(
                settings, meta.IsReflector, meta.IsLargeGrid, primary.Min, primary.Max, maxOpt, maxInt, opticsEnabled);
        }

        private static float ComputeEffectiveRangeForBlock(MyCubeBlock block, LightOpticsSettings settings)
        {
            MyLightingLogic logic = GetLightingLogic(block);
            BlockOpticsMeta meta;
            if (!TryGetBlockOpticsMeta(block, logic, out meta))
                return settings.Distance;

            return ComputeEffectiveRangeWithMeta(settings, meta, GetEffectiveConfig());
        }

        private static float ComputeEffectiveRangeWithMeta(LightOpticsSettings settings, BlockOpticsMeta meta, WeatherConfig cfg)
        {
            float maxOpt = cfg != null ? cfg.MaxSpotlightDistanceMeters : EffectiveMaxSpotDistance;
            float maxBase = cfg != null ? cfg.MaxSpotlightConeBaseRadius : EffectiveMaxConeBaseRadius;
            float defMin = meta.OriginalReflectorRadiusBounds.Min;
            float sliderMax = LightOpticsModel.ComputeSliderMaxDistance(meta.OriginalReflectorRadiusBounds.Max, maxOpt);
            return LightOpticsModel.ComputeEffectiveRange(settings.Distance, settings.BeamAngleDeg, defMin, sliderMax, maxBase);
        }

        private static bool TryGetBlockOpticsMeta(MyCubeBlock block, MyLightingLogic logic, out BlockOpticsMeta meta)
        {
            meta = default(BlockOpticsMeta);
            if (block == null)
                return false;

            bool isSearchlight = IsSearchlight(block);
            bool isReflector = (logic != null && logic.IsReflector) || (block is MyReflectorLight) || isSearchlight;
            bool isLargeGrid = block.CubeGrid != null
                ? (block.CubeGrid.GridSizeEnum == MyCubeSize.Large)
                : (block.BlockDefinition != null && block.BlockDefinition.CubeSize == MyCubeSize.Large);

            MyLightingBlockDefinition lbd = block.BlockDefinition as MyLightingBlockDefinition;
            if (lbd != null)
            {
                meta.IsReflector = isReflector;
                meta.IsLargeGrid = isLargeGrid;
                meta.OriginalRadiusBounds = lbd.LightRadius;
                meta.OriginalReflectorRadiusBounds = lbd.LightReflectorRadius;
                meta.OriginalFalloffBounds = lbd.LightFalloff;
                meta.DefConeDeg = lbd.ReflectorConeDegrees;
                return true;
            }

            MySearchlightDefinition sld = block.BlockDefinition as MySearchlightDefinition;
            if (sld != null)
            {
                meta.IsReflector = true;
                meta.IsLargeGrid = isLargeGrid;
                meta.OriginalRadiusBounds = sld.LightRadius;
                meta.OriginalReflectorRadiusBounds = sld.LightReflectorRadius;
                meta.OriginalFalloffBounds = sld.LightFalloff;
                meta.DefConeDeg = sld.ReflectorConeDegrees;
                return true;
            }

            if (logic != null)
            {
                meta.IsReflector = isReflector;
                meta.IsLargeGrid = isLargeGrid;
                meta.OriginalRadiusBounds = logic.RadiusBounds;
                meta.OriginalReflectorRadiusBounds = logic.ReflectorRadiusBounds;
                meta.OriginalFalloffBounds = logic.FalloffBounds;
                meta.DefConeDeg = logic.ReflectorConeDegrees;
                return true;
            }

            return false;
        }

        private static bool IsReflectorTerminalBlock(MyTerminalBlock block)
        {
            if (block == null)
                return false;
            if (block is MyReflectorLight || IsSearchlight(block))
                return true;
            MyLightingLogic logic = GetLightingLogic(block);
            return logic != null && logic.IsReflector;
        }

        private static bool IsSearchlight(object obj)
        {
            return obj != null && _searchlightType != null && _searchlightType.IsInstanceOfType(obj);
        }

        private static bool IsGhostOrPreviewGrid(MyCubeGrid grid)
        {
            if (grid == null)
                return true;
            return grid.IsPreview || grid.Projector != null || (!grid.CreatePhysics && grid.Physics == null);
        }

        public static bool IsOpticsEnabled()
        {
            return IsOpticsEnabled(null);
        }

        private static bool IsOpticsEnabled(WeatherConfig cfgOverride)
        {
            WeatherConfig src = (cfgOverride == null || ReferenceEquals(cfgOverride, _effectiveConfig))
                ? _config
                : cfgOverride;
            if (src == null || !src.EnableLightOptics)
                return false;
            return !_hasServerOverride || _serverEnableOptics;
        }

        private static WeatherConfig GetEffectiveConfig(WeatherConfig cfgOverride = null)
        {
            if (_hasServerOverride)
            {
                WeatherConfig eff = _effectiveConfig;
                if (eff != null)
                    return eff;
            }
            return cfgOverride ?? _config;
        }

        private static void RebuildEffectiveConfigLocked()
        {
            if (!_hasServerOverride)
            {
                _effectiveConfig = null;
                return;
            }

            WeatherConfig local = _config ?? WeatherConfig.CreateDefault();
            WeatherConfig eff = WeatherConfig.CreateDefault();
            eff.EnableLightOptics = local.EnableLightOptics && _serverEnableOptics;
            eff.MaxSpotlightConeBaseRadius = _serverMaxConeBaseRadius;
            eff.MaxSpotlightDistanceMeters = _serverMaxSpotDistance;
            eff.MaxLargeInteriorLightRadius = _serverMaxLargeInteriorRadius;
            eff.MaxVisibleSpotlights = local.MaxVisibleSpotlights;
            eff.MaxShadowedSpotlights = local.MaxShadowedSpotlights;
            _effectiveConfig = eff;
        }

        private static void NotifyEffectiveOpticsStateChanged()
        {
            Action<bool> handler = OnEffectiveOpticsStateChanged;
            if (handler != null)
            {
                try { handler(IsOpticsEnabled()); }
                catch { }
            }
        }

        private static void SetSyncFloat(Sync<float, SyncDirection.BothWays> syncProp, float value)
        {
            if (syncProp == null || !IsFinite(value))
                return;

            if (Sync.IsServer)
                syncProp.Value = value;
            else if (_hasServerOverride)  // SetLocalValue / 48721 path only for modded-server MP clients
                syncProp.SetLocalValue(value);
        }

        private static MyLightingLogic GetLightingLogic(MyCubeBlock block)
        {
            if (block == null)
                return null;

            MyLightingBlock lb = block as MyLightingBlock;
            if (lb != null)
                return _getLightingBlockLogic != null ? _getLightingBlockLogic(lb) : null;

            if (IsSearchlight(block))
                return _getSearchlightLogic != null ? _getSearchlightLogic(block) : null;

            return null;
        }

        private static MyCubeBlock GetLogicBlock(MyLightingLogic logic)
        {
            if (logic == null || _getLogicBlock == null)
                return null;
            return _getLogicBlock(logic);
        }

        private static bool TryReadObjectBuilderFloat(
            MyObjectBuilder_CubeBlock ob,
            ConcurrentDictionary<Type, FieldInfo> cache,
            string fieldName,
            out float value)
        {
            value = 0f;
            if (ob == null)
                return false;

            Type t = ob.GetType();
            FieldInfo fi;
            if (!cache.TryGetValue(t, out fi))
            {
                fi = t.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                cache[t] = fi;
            }

            if (fi == null || fi.FieldType != typeof(float))
                return false;

            object raw = fi.GetValue(ob);
            if (raw is float)
            {
                value = (float)raw;
                return true;
            }
            return false;
        }

        // ---------------------------------------------------------------------
        // Reflection & Harmony setup helpers
        // ---------------------------------------------------------------------

        private static void EnsureReflectionInitialized()
        {
            if (_reflectionInitialized)
                return;
            _reflectionInitialized = true;

            _searchlightType = AccessTools.TypeByName("SpaceEngineers.Game.Entities.Blocks.MySearchlight");
            _interiorLightType = AccessTools.TypeByName("SpaceEngineers.Game.Entities.Blocks.MyInteriorLight");

            _getLightingBlockLogic = CompileFieldGetter<MyLightingBlock, MyLightingLogic>("m_lightingLogic");
            if (_searchlightType != null)
                _getSearchlightLogic = CompileObjectFieldGetter<MyLightingLogic>(_searchlightType, "m_lightingLogic");

            _getLogicBlock = CompileFieldGetter<MyLightingLogic, MyFunctionalBlock>("m_block");
            _getLogicRadius = CompileFieldGetter<MyLightingLogic, float>("m_radius");
            _setLogicRadius = CompileFieldSetter<MyLightingLogic, float>("m_radius");
            _getLogicReflectorRadius = CompileFieldGetter<MyLightingLogic, float>("m_reflectorRadius");
            _setLogicReflectorRadius = CompileFieldSetter<MyLightingLogic, float>("m_reflectorRadius");
            _setLightPropertiesDirty = CompileFieldSetter<MyLight, bool>("m_propertiesDirty");

            const BindingFlags instNonPub = BindingFlags.Instance | BindingFlags.NonPublic;
            _radiusBoundsBackingField = typeof(MyLightingLogic).GetField("<RadiusBounds>k__BackingField", instNonPub);
            _reflectorRadiusBoundsBackingField = typeof(MyLightingLogic).GetField("<ReflectorRadiusBounds>k__BackingField", instNonPub);
        }

        private static Func<TOwner, TField> CompileFieldGetter<TOwner, TField>(string fieldName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                FieldInfo fi = typeof(TOwner).GetField(fieldName, flags);
                if (fi == null || !typeof(TField).IsAssignableFrom(fi.FieldType))
                    return null;

                ParameterExpression param = Expression.Parameter(typeof(TOwner), "x");
                Expression access = fi.FieldType == typeof(TField)
                    ? (Expression)Expression.Field(param, fi)
                    : Expression.Convert(Expression.Field(param, fi), typeof(TField));
                return Expression.Lambda<Func<TOwner, TField>>(access, param).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Func<object, TField> CompileObjectFieldGetter<TField>(Type ownerType, string fieldName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                FieldInfo fi = ownerType.GetField(fieldName, flags);
                if (fi == null || !typeof(TField).IsAssignableFrom(fi.FieldType))
                    return null;

                ParameterExpression param = Expression.Parameter(typeof(object), "o");
                UnaryExpression cast = Expression.Convert(param, ownerType);
                Expression access = fi.FieldType == typeof(TField)
                    ? (Expression)Expression.Field(cast, fi)
                    : Expression.Convert(Expression.Field(cast, fi), typeof(TField));
                return Expression.Lambda<Func<object, TField>>(access, param).Compile();
            }
            catch
            {
                return null;
            }
        }

        private static Action<TOwner, TField> CompileFieldSetter<TOwner, TField>(string fieldName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                FieldInfo fi = typeof(TOwner).GetField(fieldName, flags);
                if (fi == null || fi.IsInitOnly || !fi.FieldType.IsAssignableFrom(typeof(TField)))
                    return null;

                ParameterExpression target = Expression.Parameter(typeof(TOwner), "x");
                ParameterExpression val = Expression.Parameter(typeof(TField), "v");
                BinaryExpression assign = Expression.Assign(Expression.Field(target, fi), val);
                return Expression.Lambda<Action<TOwner, TField>>(assign, target, val).Compile();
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
            MethodInfo finalizer,
            string label)
        {
            if (target == null)
            {
                Log("[LightOpticsHooks] Missing target method: " + label);
                return;
            }

            try
            {
                harmony.Patch(
                    target,
                    prefix: prefix != null ? new HarmonyMethod(prefix) : null,
                    postfix: postfix != null ? new HarmonyMethod(postfix) : null,
                    transpiler: null,
                    finalizer: finalizer != null ? new HarmonyMethod(finalizer) : null);

                if (prefix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, prefix));
                if (postfix != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, postfix));
                if (finalizer != null)
                    _installedPatches.Add(new KeyValuePair<MethodBase, MethodInfo>(target, finalizer));
            }
            catch (Exception ex)
            {
                Log("[LightOpticsHooks] Failed patching " + label + ": " + ex.Message);
            }
        }

        private static bool IsFinite(float v)
        {
            return !float.IsNaN(v) && !float.IsInfinity(v);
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
