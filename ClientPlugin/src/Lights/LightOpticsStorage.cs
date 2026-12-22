#if !WEATHER_NO_GAME
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.EntityComponents;
using VRage.Collections;
using VRage.Game.Definitions;

namespace Revale.Weather
{
    /// <summary>
    /// Thread-safe per-block persistence and cache for physically based light optics settings.
    /// Backed by each block's MyModStorageComponent under LightOpticsModel.StorageGuid so settings
    /// persist across world saves, blueprints, copy/paste, and projectors without dirtying untouched blocks.
    /// Strictly server-safe: zero SharpDX, RevRenderBus, VRage.Audio, or VRage.Render references.
    /// </summary>
    public static class LightOpticsStorage
    {
        private static readonly ConcurrentDictionary<long, LightOpticsSettings> _cache =
            new ConcurrentDictionary<long, LightOpticsSettings>();

        private static readonly object _guidRegLock = new object();

        /// <summary>
        /// Retrieves cached or persisted optics settings for a light block, clamping strictly against
        /// the block's definition bounds and active WeatherConfig limits. Never mutates block.Storage
        /// when falling back to defaults on untouched blocks.
        /// </summary>
        public static LightOpticsSettings GetOrLoad(
            MyCubeBlock block,
            bool isReflector,
            bool isLargeGrid,
            float defMin,
            float defMax,
            float defRadiusDefault,
            float defConeDeg,
            float defFalloffDefault,
            WeatherConfig cfg)
        {
            float maxOptDist = cfg != null ? cfg.MaxSpotlightDistanceMeters : LightOpticsModel.DefaultMaxOpticalDistance;
            float maxLargeInt = cfg != null ? cfg.MaxLargeInteriorLightRadius : LightOpticsModel.DefaultMaxLargeInteriorRadius;

            if (block == null)
            {
                LightOpticsSettings fallback = LightOpticsModel.CreateDefault(
                    isReflector, isLargeGrid, defRadiusDefault, defConeDeg, defFalloffDefault);
                return LightOpticsModel.ClampSettings(
                    fallback, isReflector, isLargeGrid, defMin, defMax, maxOptDist, maxLargeInt);
            }

            long entityId = block.EntityId;
            LightOpticsSettings cached;
            if (_cache.TryGetValue(entityId, out cached))
            {
                LightOpticsSettings clampedCached = LightOpticsModel.ClampSettings(
                    cached, isReflector, isLargeGrid, defMin, defMax, maxOptDist, maxLargeInt);
                if (SettingsDiffer(cached, clampedCached))
                    _cache[entityId] = clampedCached;
                return clampedCached;
            }

            LightOpticsSettings loaded;
            string raw;
            if (block.Storage != null
                && block.Storage.TryGetValue(LightOpticsModel.StorageGuid, out raw)
                && LightOpticsModel.TryParseStorage(raw, out loaded))
            {
                loaded.HasCustomOptics = true;
                LightOpticsSettings clampedLoaded = LightOpticsModel.ClampSettings(
                    loaded, isReflector, isLargeGrid, defMin, defMax, maxOptDist, maxLargeInt);
                _cache[entityId] = clampedLoaded;
                return clampedLoaded;
            }

            LightOpticsSettings defaults = LightOpticsModel.CreateDefault(
                isReflector, isLargeGrid, defRadiusDefault, defConeDeg, defFalloffDefault);
            defaults.HasCustomOptics = false;
            LightOpticsSettings clampedDefaults = LightOpticsModel.ClampSettings(
                defaults, isReflector, isLargeGrid, defMin, defMax, maxOptDist, maxLargeInt);
            _cache[entityId] = clampedDefaults;
            return clampedDefaults;
        }

        /// <summary>
        /// Marks settings as customized, lazily attaches MyModStorageComponent if needed, writes the
        /// formatted payload under LightOpticsModel.StorageGuid, and updates the concurrent cache.
        /// </summary>
        public static void SaveAndCache(MyCubeBlock block, LightOpticsSettings settings)
        {
            if (block == null)
                return;

            settings.HasCustomOptics = true;
            EnsureStorageGuidRegistered();

            if (block.Storage == null)
                block.Storage = new MyModStorageComponent();

            if (block.Storage != null)
                block.Storage.SetValue(LightOpticsModel.StorageGuid, LightOpticsModel.FormatStorage(settings));

            _cache[block.EntityId] = settings;
        }

        /// <summary>
        /// Caches externally received MP settings for an entity that may not be streamed in locally yet.
        /// </summary>
        internal static void CacheExternal(long entityId, LightOpticsSettings settings)
        {
            if (entityId == 0L)
                return;

            settings.HasCustomOptics = true;
            _cache[entityId] = settings;
        }

        /// <summary>
        /// Updates the in-memory cache without mutating MyModStorageComponent (used for non-authoritative
        /// local tracking on MP clients when native Sync values arrive).
        /// </summary>
        internal static void UpdateCacheOnly(long entityId, LightOpticsSettings settings)
        {
            if (entityId == 0L)
                return;

            _cache[entityId] = settings;
        }

        public static bool TryGetCached(long entityId, out LightOpticsSettings settings)
        {
            return _cache.TryGetValue(entityId, out settings);
        }

        public static void Remove(long entityId)
        {
            LightOpticsSettings ignored;
            _cache.TryRemove(entityId, out ignored);
        }

        public static void Clear()
        {
            _cache.Clear();
        }

        /// <summary>
        /// Copies all cached entries with HasCustomOptics == true into dst for server join-sync batching.
        /// </summary>
        public static void CopyAllCustomized(List<KeyValuePair<long, LightOpticsSettings>> dst)
        {
            if (dst == null)
                return;

            dst.Clear();
            foreach (KeyValuePair<long, LightOpticsSettings> kv in _cache)
            {
                if (kv.Value.HasCustomOptics)
                    dst.Add(kv);
            }
        }

        /// <summary>
        /// Ensures LightOpticsModel.StorageGuid is registered on an active MyModStorageComponentDefinition
        /// in MyDefinitionManager so SE 1.211's MyModStorageComponent.Serialize saves our plugin GUID
        /// into world saves and blueprints without "not claimed" warnings (since plugins ship no .sbc).
        /// </summary>
        internal static bool EnsureStorageGuidRegistered()
        {
            MyDefinitionManager defMgr = MyDefinitionManager.Static;
            if (defMgr == null)
                return false;

            lock (_guidRegLock)
            {
                try
                {
                    ListReader<MyModStorageComponentDefinition> defs =
                        defMgr.GetEntityComponentDefinitions<MyModStorageComponentDefinition>();
                    if (defs.Count == 0)
                        return false;

                    MyModStorageComponentDefinition target = null;
                    for (int i = 0; i < defs.Count; i++)
                    {
                        MyModStorageComponentDefinition def = defs[i];
                        if (def == null)
                            continue;
                        if (target == null)
                            target = def;

                        Guid[] guids = def.RegisteredStorageGuids;
                        if (guids != null)
                        {
                            for (int j = 0; j < guids.Length; j++)
                            {
                                if (guids[j] == LightOpticsModel.StorageGuid)
                                    return true;
                            }
                        }
                    }

                    if (target == null)
                        return false;

                    Guid[] existing = target.RegisteredStorageGuids;
                    int oldLen = existing != null ? existing.Length : 0;
                    Guid[] updated = new Guid[oldLen + 1];
                    if (oldLen > 0)
                        Array.Copy(existing, updated, oldLen);
                    updated[oldLen] = LightOpticsModel.StorageGuid;
                    target.RegisteredStorageGuids = updated;
                    return true;
                }
                catch
                {
                    return false;
                }
            }
        }

        private static bool SettingsDiffer(LightOpticsSettings a, LightOpticsSettings b)
        {
            return a.HasCustomOptics != b.HasCustomOptics
                || Math.Abs(a.Distance - b.Distance) > 1e-4f
                || Math.Abs(a.BeamAngleDeg - b.BeamAngleDeg) > 1e-4f
                || Math.Abs(a.Penumbra - b.Penumbra) > 1e-4f
                || Math.Abs(a.EmitterRadius - b.EmitterRadius) > 1e-4f
                || Math.Abs(a.SpotFalloff - b.SpotFalloff) > 1e-4f;
        }
    }
}
#endif
