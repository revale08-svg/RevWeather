#if !WEATHER_NO_GAME
using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using Sandbox;
using Sandbox.Engine.Physics;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Blocks;
using Sandbox.Game.Entities.Character;
using Sandbox.Game.Entities.Cube;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.RenderDirect.ActorComponents;
using VRage.Game;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.Utils;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Game-thread orchestrator for BT-3 imprint atlas, grid battle wear, and GPU kick-dust replacement.
    /// Collectors drain thread-safe ring buffers once per frame; GPU passes consume staged buffers elsewhere.
    /// </summary>
    public sealed class ImprintController : IDisposable
    {
        public const int WheelTrailQueueCapacity = 256;
        public const int FootstepQueueCapacity = 128;
        public const int BlockDamageQueueCapacity = 64;
        public const int BlockIntegrityQueueCapacity = 64;
        public const int ExplosionQueueCapacity = 32;
        public const int PruneGridQueueCapacity = 32;

        public const double ThrusterScanRadiusM = 120.0;
        public const double WheelPollRadiusM = 120.0;
        public const int MaxThrustersPerTick = 12;
        public const int MaxWheelsPollPerTick = 32;

        readonly ImprintAtlasCore _atlasCore = new ImprintAtlasCore();
        readonly GridWearTracker _wearTracker = new GridWearTracker();
        readonly KickDustSim _kickSim = new KickDustSim();
        readonly ImprintStampGpu[] _stampUpload = new ImprintStampGpu[ImprintAtlasCore.MaxStampsPerFrame];
        readonly GridWearDecalGpu[] _wearUpload = new GridWearDecalGpu[GridWearTracker.MaxDecals];
        readonly KickParticleGpu[] _kickUpload = new KickParticleGpu[KickDustSim.MaxParticles];

        readonly object _intakeLock = new object();
        readonly WheelTrailCapture[] _wheelTrailRing = new WheelTrailCapture[WheelTrailQueueCapacity];
        readonly FootstepCapture[] _footRing = new FootstepCapture[FootstepQueueCapacity];
        readonly BlockDamageCapture[] _damageRing = new BlockDamageCapture[BlockDamageQueueCapacity];
        readonly BlockIntegrityCapture[] _integrityRing = new BlockIntegrityCapture[BlockIntegrityQueueCapacity];
        readonly ExplosionCapture[] _explosionRing = new ExplosionCapture[ExplosionQueueCapacity];

        int _wheelHead;
        int _wheelTail;
        int _wheelCount;
        int _footHead;
        int _footTail;
        int _footCount;
        int _damageHead;
        int _damageTail;
        int _damageCount;
        int _integrityHead;
        int _integrityTail;
        int _integrityCount;
        int _explosionHead;
        int _explosionTail;
        int _explosionCount;
        readonly long[] _pruneGridRing = new long[PruneGridQueueCapacity];
        int _pruneHead;
        int _pruneTail;
        int _pruneCount;

        readonly List<MyEntity> _entityScratch = new List<MyEntity>(128);
        readonly List<MyCubeGrid> _gridScratch = new List<MyCubeGrid>(64);
        long[] _gridIdScratch = new long[64];
        static readonly Comparison<MyCubeGrid> GridEntityIdComparer = CompareGridEntityId;
        static readonly Comparison<MyMotorSuspension> SuspensionEntityIdComparer = CompareSuspensionEntityId;

        static int CompareGridEntityId(MyCubeGrid a, MyCubeGrid b)
        {
            long ia = a != null ? a.EntityId : 0L;
            long ib = b != null ? b.EntityId : 0L;
            return ia < ib ? -1 : (ia > ib ? 1 : 0);
        }

        static int CompareSuspensionEntityId(MyMotorSuspension a, MyMotorSuspension b)
        {
            long ia = a != null ? a.EntityId : 0L;
            long ib = b != null ? b.EntityId : 0L;
            return ia < ib ? -1 : (ia > ib ? 1 : 0);
        }

        int CollectSortedGridsFromEntityScratch()
        {
            _gridScratch.Clear();
            int n = _entityScratch.Count;
            for (int i = 0; i < n; i++)
            {
                MyCubeGrid g = _entityScratch[i] as MyCubeGrid;
                if (g != null && g.InScene && !g.Closed && !g.MarkedForClose && g.Physics != null)
                    _gridScratch.Add(g);
            }
            int count = _gridScratch.Count;
            if (count > 1)
                _gridScratch.Sort(GridEntityIdComparer);
            if (_gridIdScratch.Length < count)
            {
                int cap = _gridIdScratch.Length;
                while (cap < count) cap <<= 1;
                _gridIdScratch = new long[cap];
            }
            for (int i = 0; i < count; i++)
                _gridIdScratch[i] = _gridScratch[i].EntityId;
            return count;
        }
        readonly List<MyPhysics.HitInfo> _rayHits = new List<MyPhysics.HitInfo>(16);
        readonly HashSet<MyCubeGrid> _subscribedGrids = new HashSet<MyCubeGrid>();
        struct CachedWheelMat { public string Voxel; public string Phys; }
        readonly Dictionary<long, CachedWheelMat> _wheelMatCache = new Dictionary<long, CachedWheelMat>(64);
        struct WheelTrailAnchor
        {
            public Vector3D LastPos;
            public Vector3 LastNormal;
            public double LastSeenSec;
        }
        const int MaxWheelAnchors = 256;
        const double WheelAnchorStaleSec = 10.0;
        readonly Dictionary<long, WheelTrailAnchor> _wheelAnchors = new Dictionary<long, WheelTrailAnchor>(64);
        readonly List<long> _wheelAnchorPruneScratch = new List<long>(32);
        readonly List<MyPhysics.HitInfo> _subRayHits = new List<MyPhysics.HitInfo>(8);
        readonly List<MyPhysics.HitInfo> _skyRayHits = new List<MyPhysics.HitInfo>(8);
        readonly List<MyMotorSuspension> _susScratch = new List<MyMotorSuspension>(32);
        int _wheelAnchorPruneTick;
        readonly WheelTrailCapture[] _wheelDrainScratch = new WheelTrailCapture[WheelTrailQueueCapacity];
        readonly FootstepCapture[] _footDrainScratch = new FootstepCapture[FootstepQueueCapacity];
        readonly BlockDamageCapture[] _damageDrainScratch = new BlockDamageCapture[BlockDamageQueueCapacity];
        readonly BlockIntegrityCapture[] _integrityDrainScratch = new BlockIntegrityCapture[BlockIntegrityQueueCapacity];
        readonly ExplosionCapture[] _explosionDrainScratch = new ExplosionCapture[ExplosionQueueCapacity];
        readonly long[] _pruneDrainScratch = new long[PruneGridQueueCapacity];

        ImprintScanCursor _thrusterCursor;
        ImprintScanCursor _wheelCursor;
        bool _sessionAttached;
        bool _hooksWired;
        bool _disposed;

        // Compiled typed getter for MyThrust.m_lastHitInfo (FieldInfo.GetValue would box the HitInfo struct per thruster per frame).
        static Func<MyThrust, MyPhysics.HitInfo?> _thrustLastHitGetter;
        static bool _thrustReflectReady;

        public ImprintAtlasCore AtlasCore { get { return _atlasCore; } }
        public GridWearTracker WearTracker { get { return _wearTracker; } }
        public KickDustSim KickSim { get { return _kickSim; } }

        public int ActiveDecalCount { get; private set; }
        public int ActiveKickCount { get; private set; }
        public bool HasAtlasContent { get; private set; }
        public int TrackedVanillaTrailCount { get { return ImprintSuppressionHooks.TrailWeather.TrackedCount; } }

        public int PendingStampUploadCount { get; private set; }
        public int PackedWearDecalCount { get; private set; }
        public int PackedKickParticleCount { get; private set; }

        public ImprintStampGpu[] StampUploadBuffer { get { return _stampUpload; } }
        public GridWearDecalGpu[] WearUploadBuffer { get { return _wearUpload; } }
        public KickParticleGpu[] KickUploadBuffer { get { return _kickUpload; } }

        static bool IsDedicated { get { return Sync.IsDedicated || MySandboxGame.IsDedicated; } }

        public void AttachSession()
        {
            if (_disposed || _sessionAttached || IsDedicated)
                return;

            try
            {
                WireHookRelays();
                MyEntities.OnEntityAdd += OnEntityAdd;
                MyEntities.OnEntityRemove += OnEntityRemove;
                foreach (MyEntity ent in MyEntities.GetEntities())
                    SubscribeGrid(ent as MyCubeGrid);
                _sessionAttached = true;
            }
            catch
            {
                DetachSession();
            }
        }

        public void DetachSession()
        {
            if (_sessionAttached)
            {
                try { MyEntities.OnEntityAdd -= OnEntityAdd; } catch { }
                try { MyEntities.OnEntityRemove -= OnEntityRemove; } catch { }
                UnsubscribeAllGrids();
                _sessionAttached = false;
            }

            UnwireHookRelays();
        }

        void OnEntityAdd(MyEntity entity)
        {
            SubscribeGrid(entity as MyCubeGrid);
        }

        void SubscribeGrid(MyCubeGrid grid)
        {
            if (grid == null || grid.Closed || grid.MarkedForClose || !_subscribedGrids.Add(grid))
                return;
            try
            {
                grid.OnGridBlockDamaged += OnGridBlockDamaged;
                grid.OnBlockIntegrityChanged += OnBlockIntegrityChanged;
            }
            catch
            {
                _subscribedGrids.Remove(grid);
            }
        }

        void UnsubscribeGrid(MyCubeGrid grid)
        {
            if (grid == null || !_subscribedGrids.Remove(grid))
                return;
            try { grid.OnGridBlockDamaged -= OnGridBlockDamaged; } catch { }
            try { grid.OnBlockIntegrityChanged -= OnBlockIntegrityChanged; } catch { }
        }

        void UnsubscribeAllGrids()
        {
            foreach (MyCubeGrid grid in _subscribedGrids)
            {
                if (grid == null)
                    continue;
                try { grid.OnGridBlockDamaged -= OnGridBlockDamaged; } catch { }
                try { grid.OnBlockIntegrityChanged -= OnBlockIntegrityChanged; } catch { }
            }
            _subscribedGrids.Clear();
        }

        public void ResetSession()
        {
            ClearIntakeQueues();
            _atlasCore.Clear();
            _wearTracker.Clear();
            _kickSim.Clear();
            _wheelMatCache.Clear();
            _wheelAnchors.Clear();
            _wheelAnchorPruneScratch.Clear();
            _subRayHits.Clear();
            _skyRayHits.Clear();
            _entityScratch.Clear();
            _gridScratch.Clear();
            _susScratch.Clear();
            _wheelAnchorPruneTick = 0;
            ImprintSuppressionHooks.ClearCharacterFootStampHistory();
            _thrusterCursor = default(ImprintScanCursor);
            _wheelCursor = default(ImprintScanCursor);
            ActiveDecalCount = 0;
            ActiveKickCount = 0;
            HasAtlasContent = false;
            PendingStampUploadCount = 0;
            PackedWearDecalCount = 0;
            PackedKickParticleCount = 0;
        }

        public void ClearAll()
        {
            ImprintSuppressionHooks.ClearAllVanillaTrails();
            ResetSession();
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            DetachSession();
            ResetSession();
            _disposed = true;
        }

        public void TriggerPreview(WeatherFrameSnapshot snap, Vector3D camForward)
        {
            if (_disposed || snap == null)
                return;

            double refRadius = snap.PlanetRefRadius > 1.0 ? snap.PlanetRefRadius : 60000.0;
            Vector3 fwd = (Vector3)camForward;
            if (fwd.LengthSquared() < 1e-8f)
                fwd = MySector.MainCamera != null ? MySector.MainCamera.ForwardVector : Vector3.Forward;
            if (fwd.LengthSquared() < 1e-8f)
                fwd = Vector3.Forward;

            Vector3 up = snap.PlanetUp.LengthSquared() > 0.25f ? snap.PlanetUp : Vector3.Up;
            Vector3D origin = snap.CameraPos;
            Vector3D endAhead = origin + (Vector3D)fwd * 18.0;
            MyPhysics.HitInfo? hit = null;
            try
            {
                hit = MyPhysics.CastRay(origin, endAhead, 15);
                if (!hit.HasValue)
                {
                    Vector3D endDown = origin - (Vector3D)up * 42.0;
                    hit = MyPhysics.CastRay(origin, endDown, 15);
                }
            }
            catch
            {
            }

            if (snap.HasPlanet)
            {
                if (hit.HasValue)
                    _atlasCore.TriggerPreviewAtGround(hit.Value.Position, fwd, up, refRadius, snap.PlanetCenter);
                else
                    _atlasCore.TriggerPreview(snap.CameraPos, fwd, up, refRadius, snap.PlanetCenter);
            }

            if (hit.HasValue)
            {
                Vector3 worldNormal = hit.Value.HkHitInfo.Normal;
                if (worldNormal.LengthSquared() < 1e-8f)
                    worldNormal = Vector3.Up;
                else
                    worldNormal.Normalize();

                long gridId = 0L;
                Vector3I cell = Vector3I.Zero;
                MatrixD? gridWorldInv = null;
                MyEntity hitEnt = null;
                try
                {
                    hitEnt = hit.Value.HkHitInfo.GetHitEntity() as MyEntity;
                }
                catch
                {
                }
                MyCubeGrid grid = hitEnt != null ? hitEnt.GetTopMostParent() as MyCubeGrid : null;
                if (grid != null && grid.PositionComp != null)
                {
                    gridId = grid.EntityId;
                    cell = grid.WorldToGridInteger(hit.Value.Position);
                    gridWorldInv = grid.PositionComp.WorldMatrixInvScaled;
                }

                _wearTracker.TriggerPreviewAtSurface(hit.Value.Position, worldNormal, gridId, cell, gridWorldInv, snap.TimeSeconds);
            }
            else
            {
                _wearTracker.TriggerPreview(snap.CameraPos, fwd, up, snap.TimeSeconds);
            }

            _kickSim.TriggerPreview(snap.CameraPos, fwd, up, snap.Wetness, snap.SnowLevel);
            HasAtlasContent = snap.HasPlanet;
        }

        public void Update(double dt, WeatherFrameSnapshot snap, WeatherConfig cfg, bool sessionReady)
        {
            if (_disposed || IsDedicated || !sessionReady || snap == null || cfg == null)
                return;

            bool enableImprints = cfg.EnableImprints;
            bool enableKick = cfg.EnableKickDust;
            bool enableWear = cfg.EnableBattleWear;
            float imprintStrength = cfg.ImprintStrength;
            float kickIntensity = cfg.KickDustIntensity;

            // v0.5.2: footprints & tire tracks use Keen's native PBR stencils (MyScreenDecals) with
            // weather-intertwined persistence; thruster terrain scorch & blast craters use high-res
            // screen-space OBB decals in GridWearPass (coarse 10 cm world atlas retired).
            bool imprintsActive = enableImprints && snap.HasPlanet && !snap.SkipWhenSubmerged;
            float snowRate = (snap.EffectiveArchetype == WeatherArchetype.Snow || snap.EffectiveArchetype == WeatherArchetype.Blizzard)
                ? snap.SmoothedIntensity : 0f;
            float rainRate = (snap.EffectiveArchetype == WeatherArchetype.Rain || snap.EffectiveArchetype == WeatherArchetype.Thunderstorm || snap.EffectiveArchetype == WeatherArchetype.Hail)
                ? snap.SmoothedIntensity : 0f;
            float dustRate = (snap.EffectiveArchetype == WeatherArchetype.Dust || snap.EffectiveArchetype == WeatherArchetype.Sandstorm || snap.EffectiveArchetype == WeatherArchetype.VolcanicAsh)
                ? snap.SmoothedIntensity : 0f;

            ImprintSuppressionHooks.WeatherSnowRate01 = snowRate;
            ImprintSuppressionHooks.WeatherSnowLevel = snap.SnowLevel;
            ImprintSuppressionHooks.WeatherRainRate01 = rainRate;
            ImprintSuppressionHooks.WeatherDustRate01 = dustRate;
            ImprintSuppressionHooks.AllowSnowBypassTrails = imprintsActive && snap.SnowLevel >= 0.25f;
            ImprintSuppressionHooks.ActiveTrailQualityLevel = (int)snap.Quality;

            _wearTracker.AdvanceWeatherDecay((float)dt, snowRate, rainRate, dustRate, snap.SnowLevel);

            DrainPendingGridPrunes();

            DrainIntakeQueues(snap, imprintStrength, kickIntensity, (float)dt, imprintsActive, enableWear, enableKick);

            // v0.5.15: nothing to scan while the camera is submerged (no scorch / kick / tire imprints apply underwater);
            // in deep space (no planet) only thruster battle-wear on grids remains, wheels and planetary kick dust cannot apply.
            bool submerged = snap.SkipWhenSubmerged;
            if (!submerged && (imprintsActive || enableWear || enableKick) && (snap.HasPlanet || enableWear))
                ScanNearbyThrusters(snap, cfg, imprintStrength, kickIntensity, (float)dt, imprintsActive, enableWear, enableKick);
            if (!submerged && snap.HasPlanet && (enableImprints || enableKick))
                PollNearbyWheels(snap, imprintStrength, kickIntensity, (float)dt, false, enableKick);
            if (ImprintSuppressionHooks.EnhanceVanillaTrails)
                PollLocalCharacterFallbackFootsteps(snap, kickIntensity, enableKick);

            Vector3 wind = snap.WindDir * snap.WindGust;
            _kickSim.Step((float)dt, wind, snap.PlanetUp);

            float wearScale = imprintStrength;
            float maxWearDist = Math.Max(120f, snap.DetailFadeEnd + 60f);
            bool packWear = enableWear || imprintsActive;
            PackedWearDecalCount = packWear
                ? _wearTracker.PackCameraRelative(snap.TimeSeconds, snap.CameraPos, maxWearDist, (GridMatrixResolver)ResolveGridMatrix, _wearUpload, wearScale)
                : 0;
            ActiveDecalCount = CountActiveWearDecals();

            float kickDrawDist = 90f;
            PackedKickParticleCount = enableKick
                ? _kickSim.PackCameraRelative(snap.CameraPos, kickDrawDist, _kickUpload)
                : 0;
            ActiveKickCount = _kickSim.ActiveCount;

            PendingStampUploadCount = 0;
            HasAtlasContent = false;
        }

        void WireHookRelays()
        {
            if (_hooksWired)
                return;

            ImprintSuppressionHooks.OnWheelTrail = EnqueueWheelTrail;
            ImprintSuppressionHooks.OnFootstep = EnqueueFootstep;
            ImprintSuppressionHooks.OnBlockDamaged = EnqueueBlockDamage;
            ImprintSuppressionHooks.OnBlockIntegrityChanged = EnqueueBlockIntegrity;
            ImprintSuppressionHooks.OnExplosion = EnqueueExplosion;
            _hooksWired = true;
        }

        void UnwireHookRelays()
        {
            if (!_hooksWired)
                return;

            ImprintSuppressionHooks.OnWheelTrail = null;
            ImprintSuppressionHooks.OnFootstep = null;
            ImprintSuppressionHooks.OnBlockDamaged = null;
            ImprintSuppressionHooks.OnBlockIntegrityChanged = null;
            ImprintSuppressionHooks.OnExplosion = null;

            _hooksWired = false;
        }

        void OnEntityRemove(MyEntity entity)
        {
            MyCubeGrid grid = entity as MyCubeGrid;
            if (grid != null)
            {
                UnsubscribeGrid(grid);
                EnqueuePruneGrid(grid.EntityId);
            }
        }

        void EnqueuePruneGrid(long gridId)
        {
            if (gridId == 0L)
                return;
            lock (_intakeLock)
            {
                if (_pruneCount >= PruneGridQueueCapacity)
                {
                    _pruneTail = (_pruneTail + 1) % PruneGridQueueCapacity;
                    _pruneCount--;
                }
                _pruneGridRing[_pruneHead] = gridId;
                _pruneHead = (_pruneHead + 1) % PruneGridQueueCapacity;
                _pruneCount++;
            }
        }

        void DrainPendingGridPrunes()
        {
            int n = 0;
            lock (_intakeLock)
            {
                n = _pruneCount;
                for (int i = 0; i < n; i++)
                {
                    _pruneDrainScratch[i] = _pruneGridRing[_pruneTail];
                    _pruneTail = (_pruneTail + 1) % PruneGridQueueCapacity;
                }
                _pruneCount = 0;
            }
            for (int i = 0; i < n; i++)
                _wearTracker.PruneClosedGrid(_pruneDrainScratch[i]);
        }

        void OnGridBlockDamaged(IMySlimBlock slim, float damage, MyHitInfo? hitInfo, long attackerId)
        {
            if (slim == null || slim.CubeGrid == null)
                return;

            MyCubeGrid grid = slim.CubeGrid as MyCubeGrid;
            if (grid == null || grid.PositionComp == null)
                return;
            Vector3D worldHit;
            Vector3 worldNormal;
            if (hitInfo.HasValue)
            {
                worldHit = hitInfo.Value.Position;
                worldNormal = hitInfo.Value.Normal;
            }
            else
            {
                slim.ComputeWorldCenter(out worldHit);
                worldNormal = Vector3.Up;
            }

            MatrixD inv = grid.PositionComp.WorldMatrixInvScaled;
            Vector3 localPos = (Vector3)Vector3D.Transform(worldHit, inv);
            Vector3 localNormal = Vector3.TransformNormal(worldNormal, inv);
            if (localNormal.LengthSquared() < 1e-8f)
                localNormal = Vector3.Up;
            else
                localNormal.Normalize();

            float normDamage = Clamp01(damage / Math.Max(slim.MaxIntegrity * 0.35f, 25f));

            EnqueueBlockDamage(new BlockDamageCapture
            {
                GridId = grid.EntityId,
                BlockCell = slim.Position,
                LocalPos = localPos,
                LocalNormal = localNormal,
                Damage = normDamage,
                Kind = GridWearKind.BallisticScorch,
            });
        }

        void OnBlockIntegrityChanged(MySlimBlock block)
        {
            if (block == null || block.CubeGrid == null)
                return;

            EnqueueBlockIntegrity(new BlockIntegrityCapture
            {
                GridId = block.CubeGrid.EntityId,
                BlockCell = block.Position,
                DamageRatio = Clamp01(block.CurrentDamage / Math.Max(block.MaxIntegrity, 1e-6f)),
            });
        }

        void EnqueueWheelTrail(WheelTrailCapture capture)
        {
            lock (_intakeLock)
            {
                if (_wheelCount >= WheelTrailQueueCapacity)
                {
                    _wheelTail = (_wheelTail + 1) % WheelTrailQueueCapacity;
                    _wheelCount--;
                }
                _wheelTrailRing[_wheelHead] = capture;
                _wheelHead = (_wheelHead + 1) % WheelTrailQueueCapacity;
                _wheelCount++;
            }
        }

        void EnqueueFootstep(FootstepCapture capture)
        {
            lock (_intakeLock)
            {
                if (_footCount >= FootstepQueueCapacity)
                {
                    _footTail = (_footTail + 1) % FootstepQueueCapacity;
                    _footCount--;
                }
                _footRing[_footHead] = capture;
                _footHead = (_footHead + 1) % FootstepQueueCapacity;
                _footCount++;
            }
        }

        void EnqueueBlockDamage(BlockDamageCapture capture)
        {
            lock (_intakeLock)
            {
                if (_damageCount >= BlockDamageQueueCapacity)
                {
                    _damageTail = (_damageTail + 1) % BlockDamageQueueCapacity;
                    _damageCount--;
                }
                _damageRing[_damageHead] = capture;
                _damageHead = (_damageHead + 1) % BlockDamageQueueCapacity;
                _damageCount++;
            }
        }

        void EnqueueBlockIntegrity(BlockIntegrityCapture capture)
        {
            lock (_intakeLock)
            {
                if (_integrityCount >= BlockIntegrityQueueCapacity)
                {
                    _integrityTail = (_integrityTail + 1) % BlockIntegrityQueueCapacity;
                    _integrityCount--;
                }
                _integrityRing[_integrityHead] = capture;
                _integrityHead = (_integrityHead + 1) % BlockIntegrityQueueCapacity;
                _integrityCount++;
            }
        }

        void EnqueueExplosion(ExplosionCapture capture)
        {
            lock (_intakeLock)
            {
                if (_explosionCount >= ExplosionQueueCapacity)
                {
                    _explosionTail = (_explosionTail + 1) % ExplosionQueueCapacity;
                    _explosionCount--;
                }
                _explosionRing[_explosionHead] = capture;
                _explosionHead = (_explosionHead + 1) % ExplosionQueueCapacity;
                _explosionCount++;
            }
        }

        void ClearIntakeQueues()
        {
            lock (_intakeLock)
            {
                _wheelHead = _wheelTail = _wheelCount = 0;
                _footHead = _footTail = _footCount = 0;
                _damageHead = _damageTail = _damageCount = 0;
                _integrityHead = _integrityTail = _integrityCount = 0;
                _explosionHead = _explosionTail = _explosionCount = 0;
                _pruneHead = _pruneTail = _pruneCount = 0;
            }
        }

        void DrainIntakeQueues(
            WeatherFrameSnapshot snap,
            float imprintStrength,
            float kickIntensity,
            float dt,
            bool atlasEnabled,
            bool enableWear,
            bool enableKick)
        {
            double nowSec = snap.TimeSeconds;
            float snow = snap.SnowLevel;
            float wet = snap.Wetness;
            Vector3 up = snap.PlanetUp;

            int wheelN = 0;
            int footN = 0;
            int dmgN = 0;
            int intN = 0;
            int expN = 0;

            lock (_intakeLock)
            {
                wheelN = _wheelCount;
                for (int i = 0; i < wheelN; i++)
                {
                    _wheelDrainScratch[i] = _wheelTrailRing[_wheelTail];
                    _wheelTail = (_wheelTail + 1) % WheelTrailQueueCapacity;
                }
                _wheelCount = 0;

                footN = _footCount;
                for (int i = 0; i < footN; i++)
                {
                    _footDrainScratch[i] = _footRing[_footTail];
                    _footTail = (_footTail + 1) % FootstepQueueCapacity;
                }
                _footCount = 0;

                dmgN = _damageCount;
                for (int i = 0; i < dmgN; i++)
                {
                    _damageDrainScratch[i] = _damageRing[_damageTail];
                    _damageTail = (_damageTail + 1) % BlockDamageQueueCapacity;
                }
                _damageCount = 0;

                intN = _integrityCount;
                for (int i = 0; i < intN; i++)
                {
                    _integrityDrainScratch[i] = _integrityRing[_integrityTail];
                    _integrityTail = (_integrityTail + 1) % BlockIntegrityQueueCapacity;
                }
                _integrityCount = 0;

                expN = _explosionCount;
                for (int i = 0; i < expN; i++)
                {
                    _explosionDrainScratch[i] = _explosionRing[_explosionTail];
                    _explosionTail = (_explosionTail + 1) % ExplosionQueueCapacity;
                }
                _explosionCount = 0;
            }

            for (int i = 0; i < wheelN; i++)
                ProcessWheelTrail(_wheelDrainScratch[i], snap, imprintStrength, kickIntensity, dt, snow, wet, up, nowSec, atlasEnabled, enableKick);

            for (int i = 0; i < footN; i++)
                ProcessFootstep(_footDrainScratch[i], snap, imprintStrength, kickIntensity, snow, wet, up, atlasEnabled, enableKick);

            if (enableWear)
            {
                for (int i = 0; i < dmgN; i++)
                {
                    BlockDamageCapture d = _damageDrainScratch[i];
                    _wearTracker.RecordBlockDamage(d.GridId, d.BlockCell, d.LocalPos, d.LocalNormal, d.Damage, d.Kind, nowSec);
                }

                for (int i = 0; i < intN; i++)
                {
                    BlockIntegrityCapture b = _integrityDrainScratch[i];
                    _wearTracker.RecordBlockIntegrity(b.GridId, b.BlockCell, b.DamageRatio);
                }
            }

            for (int i = 0; i < expN; i++)
                ProcessExplosion(_explosionDrainScratch[i], snap, atlasEnabled, enableWear, nowSec);
        }

        void ProcessWheelTrail(
            WheelTrailCapture cap,
            WeatherFrameSnapshot snap,
            float imprintStrength,
            float kickIntensity,
            float dt,
            float snow,
            float wet,
            Vector3 up,
            double nowSec,
            bool atlasEnabled,
            bool enableKick)
        {
            string vox = cap.VoxelMaterial ?? string.Empty;
            string phys = cap.PhysicalMaterial ?? string.Empty;
            if (cap.WheelEntityId != 0L && (!string.IsNullOrEmpty(vox) || !string.IsNullOrEmpty(phys)))
            {
                if (_wheelMatCache.Count > 256)
                    _wheelMatCache.Clear();
                _wheelMatCache[cap.WheelEntityId] = new CachedWheelMat { Voxel = vox, Phys = phys };
            }

            // Nearby wheels (<= WheelPollRadiusM) are owned exclusively by 60 Hz PollNearbyWheels
            // to prevent position-fighting and gaps between Keen's sparse AddTrails and live wheel contact.
            double pollLim = WheelPollRadiusM - 2.0;
            if ((cap.Position - snap.CameraPos).LengthSquared() <= pollLim * pollLim)
                return;

            var mat = SurfaceMaterialClassifier.Classify(vox, phys, snow, wet, cap.IsTerrain);

            Vector3 normal = cap.Normal;
            if (normal.LengthSquared() < 1e-8f)
                normal = up;
            else
                normal.Normalize();

            Vector3 forward = cap.Forward;
            if (forward.LengthSquared() < 1e-8f)
                forward = Vector3.Forward;
            else
                forward.Normalize();

            Vector3 wheelVel = forward * cap.SpeedMps;

            float kickScale = kickIntensity * imprintStrength;
            if (enableKick && kickScale > 0.01f)
            {
                _kickSim.EmitWheelKick(
                    cap.Position,
                    normal,
                    wheelVel,
                    up,
                    cap.HalfWidthM * 2f,
                    cap.Slip01,
                    mat,
                    wet,
                    snow,
                    dt * kickScale);
            }
        }

        void ProcessFootstep(
            FootstepCapture cap,
            WeatherFrameSnapshot snap,
            float imprintStrength,
            float kickIntensity,
            float snow,
            float wet,
            Vector3 up,
            bool atlasEnabled,
            bool enableKick)
        {
            string vox = cap.VoxelMaterial ?? string.Empty;
            string phys = cap.PhysicalMaterial ?? string.Empty;
            var mat = SurfaceMaterialClassifier.Classify(vox, phys, snow, wet, cap.IsTerrain);

            Vector3 forward = cap.Forward;
            if (forward.LengthSquared() < 1e-8f)
                forward = Vector3.Forward;
            else
                forward.Normalize();

            float kickScale = kickIntensity * imprintStrength;
            if (enableKick && kickScale > 0.01f)
                _kickSim.EmitFootKick(cap.Position, forward, up, cap.IsRunning || cap.IsSprinting, mat, wet, snow);
        }

        void ProcessExplosion(ExplosionCapture cap, WeatherFrameSnapshot snap, bool atlasEnabled, bool enableWear, double nowSec)
        {
            if (atlasEnabled && snap.HasPlanet)
            {
                Vector3D rel = cap.Center - snap.PlanetCenter;
                double dist = rel.Length();
                double alt = dist - snap.PlanetRefRadius;
                if (alt >= -2.0 && alt <= 120.0)
                {
                    Vector3 up = snap.PlanetUp.LengthSquared() > 0.25f ? snap.PlanetUp : Vector3.Up;
                    try
                    {
                        MyPhysics.HitInfo? gHit = MyPhysics.CastRay(cap.Center + (Vector3D)up * 1.5, cap.Center - (Vector3D)up * (cap.Radius + 4.0), 15);
                        if (gHit.HasValue && (gHit.Value.HkHitInfo.GetHitEntity() is MyVoxelBase))
                        {
                            Vector3 craterNormal = gHit.Value.HkHitInfo.Normal;
                            if (craterNormal.LengthSquared() > 1e-6f)
                                craterNormal.Normalize();
                            else
                                craterNormal = up;
                            _wearTracker.RecordTerrainExplosion(gHit.Value.Position, craterNormal, cap.Radius, snap.SnowLevel, nowSec);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            if (!enableWear)
                return;

            MyCubeGrid grid = null;
            if (cap.HitEntityId != 0L)
            {
                MyEntity ent = null;
                try
                {
                    MyEntities.TryGetEntityById(cap.HitEntityId, out ent);
                }
                catch
                {
                }
                grid = ent != null ? ent.GetTopMostParent() as MyCubeGrid : null;
            }
            else
            {
                var sphere = new BoundingSphereD(cap.Center, cap.Radius + 2f);
                _entityScratch.Clear();
                try
                {
                    MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, _entityScratch, MyEntityQueryType.Both);
                }
                catch
                {
                    _entityScratch.Clear();
                    return;
                }

                double bestDist2 = double.MaxValue;
                for (int i = 0; i < _entityScratch.Count; i++)
                {
                    MyCubeGrid candidate = _entityScratch[i] as MyCubeGrid;
                    if (candidate == null || !candidate.InScene || candidate.Closed || candidate.MarkedForClose)
                        continue;
                    double d2 = (candidate.PositionComp.GetPosition() - cap.Center).LengthSquared();
                    if (d2 < bestDist2)
                    {
                        bestDist2 = d2;
                        grid = candidate;
                    }
                }
                _entityScratch.Clear();
            }

            if (grid == null || grid.Closed || grid.MarkedForClose || grid.PositionComp == null)
                return;

            Vector3D localD = Vector3D.Transform(cap.Center, grid.PositionComp.WorldMatrixInvScaled);
            Vector3 localPos = (Vector3)localD;
            Vector3I cell = grid.WorldToGridInteger(cap.Center);
            _wearTracker.RecordExplosion(grid.EntityId, cell, localPos, Vector3.Up, cap.Radius, nowSec);
        }

        void ScanNearbyThrusters(
            WeatherFrameSnapshot snap,
            WeatherConfig cfg,
            float imprintStrength,
            float kickIntensity,
            float dt,
            bool atlasEnabled,
            bool enableWear,
            bool enableKick)
        {
            EnsureThrustReflection();
            float camSpeed = snap.CameraVelocity.Length();
            bool allowVoxelRay = camSpeed <= 25f;

            var sphere = new BoundingSphereD(snap.CameraPos, ThrusterScanRadiusM);
            _entityScratch.Clear();
            try
            {
                MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, _entityScratch, MyEntityQueryType.Both);
            }
            catch
            {
                _entityScratch.Clear();
                return;
            }

            int gridCount = CollectSortedGridsFromEntityScratch();
            _entityScratch.Clear();
            if (gridCount <= 0)
            {
                _gridScratch.Clear();
                return;
            }

            // Wall-clock sliced round-robin on canonical EntityId-sorted grids: at least one thruster per tick, then
            // stop at ~0.4 ms or MaxThrustersPerTick and resume by stable GridEntityId next tick.
            long sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long sliceTicks = ImprintScanBudget.SliceTicks;
            int startGrid;
            int startUnit;
            _thrusterCursor.BeginById(_gridIdScratch, gridCount, out startGrid, out startUnit);

            int evaluated = 0;
            bool stopped = false;
            long stopGridId = 0;
            int stopUnit = 0;
            for (int gi = 0; gi < gridCount && !stopped; gi++)
            {
                int idx = (startGrid + gi) % gridCount;
                MyCubeGrid grid = _gridScratch[idx];
                if (gi > 0 && (evaluated >= MaxThrustersPerTick
                    || ImprintScanBudget.Exhausted(sliceStart, System.Diagnostics.Stopwatch.GetTimestamp(), sliceTicks, evaluated + gi)))
                {
                    stopped = true;
                    stopGridId = grid.EntityId;
                    stopUnit = 0;
                    break;
                }

                int skipUnits = gi == 0 ? startUnit : 0;
                int ti = -1;
                foreach (MyThrust thrust in grid.GetFatBlocks<MyThrust>())
                {
                    ti++;
                    if (ti < skipUnits)
                        continue;
                    if (thrust == null || thrust.Closed || thrust.MarkedForClose || !thrust.IsFunctional || !thrust.IsWorking)
                        continue;
                    if (thrust.CurrentStrength <= 0.02f)
                        continue;

                    if (evaluated >= MaxThrustersPerTick
                        || ImprintScanBudget.Exhausted(sliceStart, System.Diagnostics.Stopwatch.GetTimestamp(), sliceTicks, evaluated))
                    {
                        stopped = true;
                        stopGridId = grid.EntityId;
                        stopUnit = ti;
                        break;
                    }

                    evaluated++;
                    ProcessThruster(thrust, snap, imprintStrength, kickIntensity, dt, allowVoxelRay, atlasEnabled, enableWear, enableKick);
                }
            }

            if (stopped)
                _thrusterCursor.StopAtId(stopGridId, stopUnit);
            else
                _thrusterCursor.AdvanceById(_gridIdScratch, gridCount, startGrid);
            _gridScratch.Clear();
        }

        void ProcessThruster(
            MyThrust thrust,
            WeatherFrameSnapshot snap,
            float imprintStrength,
            float kickIntensity,
            float dt,
            bool allowVoxelRay,
            bool atlasEnabled,
            bool enableWear,
            bool enableKick)
        {
            int flameCount = thrust.Flames.Count;
            if (flameCount <= 0)
                return;

            float strength = Clamp01(thrust.CurrentStrength);
            if (strength <= 0.02f)
                return;

            Matrix localMatrix;
            thrust.GetLocalMatrix(out localMatrix);
            Vector3 translation = localMatrix.Translation;
            MatrixD gridWorld = thrust.CubeGrid.WorldMatrix;
            MyEntity ownTop = thrust.CubeGrid.GetTopMostParent();
            float defLenScale = thrust.BlockDefinition != null ? thrust.BlockDefinition.FlameLengthScale : 1f;
            string subtype = thrust.BlockDefinition != null ? thrust.BlockDefinition.Id.SubtypeId.String : string.Empty;
            string typeName = thrust.BlockDefinition != null ? thrust.BlockDefinition.Id.TypeId.ToString() : string.Empty;
            var plumeClass = SurfaceMaterialClassifier.ClassifyThruster(subtype, typeName);

            int maxFlames = Math.Min(flameCount, 4);
            for (int fi = 0; fi < maxFlames; fi++)
            {
                MyThrustFlameAnimator.FlameInfo flame = thrust.Flames[fi];
                Vector3D normal = Vector3D.TransformNormal(flame.Direction, (MatrixD)localMatrix);
                Vector3D flameLocal = Vector3D.TransformNormal(flame.Position, (MatrixD)localMatrix) + translation;
                Vector3D position = Vector3D.Transform(flameLocal, gridWorld);
                normal = Vector3D.TransformNormal(normal, gridWorld);
                if (normal.LengthSquared() < 1e-8f)
                    continue;
                normal.Normalize();

                double distCam = (position - snap.CameraPos).Length();
                if (distCam > ThrusterScanRadiusM)
                    continue;

                float estLen = Math.Max(thrust.ThrustLengthRand, strength * 10f * defLenScale) * 2.5f * flame.Radius;
                float flameLen = Math.Min(24f, Math.Max(flame.Radius * 4.0f, estLen));

                MyPhysics.HitInfo? hit = null;
                MyEntity hitEnt = null;

                // Always prefer a live raycast within WheelPollRadiusM so hovering/strafing ships never stamp
                // 100-tick-stale (1.67 s) m_lastHitInfo blotches behind themselves; only fall back to Keen's
                // cached m_lastHitInfo for distant thrusters (65..120 m) and reject stale hits past flameLen.
                if (distCam <= WheelPollRadiusM && flameLen > 0.05f)
                {
                    Vector3D end = position + normal * flameLen;
                    _rayHits.Clear();
                    try
                    {
                        int layer = allowVoxelRay ? 15 : MyPhysics.CollisionLayers.NoVoxelCollisionLayer;
                        MyPhysics.CastRay(position, end, _rayHits, layer);
                        float bestFrac = float.MaxValue;
                        for (int hi = 0; hi < _rayHits.Count; hi++)
                        {
                            MyEntity candidate = _rayHits[hi].HkHitInfo.GetHitEntity() as MyEntity;
                            if (candidate == null || candidate.GetTopMostParent() == ownTop)
                                continue;
                            if (_rayHits[hi].HkHitInfo.HitFraction < bestFrac)
                            {
                                bestFrac = _rayHits[hi].HkHitInfo.HitFraction;
                                hit = _rayHits[hi];
                                hitEnt = candidate;
                            }
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        _rayHits.Clear();
                    }
                }
                else if (fi == 0 && _thrustLastHitGetter != null)
                {
                    try
                    {
                        MyPhysics.HitInfo? cachedHit = _thrustLastHitGetter(thrust);
                        if (cachedHit.HasValue)
                        {
                            double cachedDist = (cachedHit.Value.Position - position).Length();
                            if (cachedDist <= flameLen * 1.15f)
                            {
                                MyEntity ce = cachedHit.Value.HkHitInfo.GetHitEntity() as MyEntity;
                                if (ce != null && ce.GetTopMostParent() != ownTop)
                                {
                                    hit = cachedHit;
                                    hitEnt = ce;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }

                if (!hit.HasValue || hitEnt == null)
                    continue;

                Vector3D hitPos = hit.Value.Position;
                Vector3 hitNormal = hit.Value.HkHitInfo.Normal;
                if (hitNormal.LengthSquared() < 1e-8f)
                    hitNormal = Vector3.Up;
                else
                    hitNormal.Normalize();

                double hitDist = (hitPos - position).Length();
                float distAtten = 1f - Clamp01((float)(hitDist / Math.Max(flameLen, 1f)) * 0.65f);
                float effStrength = Clamp01((0.35f + 0.65f * (float)Math.Pow(strength, 0.5)) * distAtten);
                float blastRadius = Math.Max(0.75f, flame.Radius * 1.45f);

                bool onVoxel = hitEnt is MyVoxelBase;
                string vox = onVoxel ? "Soil" : string.Empty;
                string phys = onVoxel ? string.Empty : "Metal";
                if (onVoxel)
                {
                    try
                    {
                        MyVoxelBase voxEnt = hitEnt as MyVoxelBase;
                        MyVoxelBase voxBase = voxEnt != null ? (voxEnt.RootVoxel ?? voxEnt) : null;
                        if (voxBase != null)
                        {
                            Vector3D samplePos = hitPos;
                            var voxDef = voxBase.GetMaterialAt(ref samplePos);
                            if (voxDef != null)
                            {
                                vox = voxDef.Id.SubtypeName ?? vox;
                                phys = voxDef.MaterialTypeName ?? string.Empty;
                            }
                        }
                    }
                    catch
                    {
                    }
                }
                var mat = SurfaceMaterialClassifier.Classify(vox, phys, snap.SnowLevel, snap.Wetness, onVoxel);

                if (onVoxel)
                {
                    if (atlasEnabled)
                    {
                        _wearTracker.RecordThrusterTerrainHit(
                            hitPos,
                            hitNormal,
                            blastRadius,
                            effStrength * imprintStrength,
                            plumeClass,
                            snap.SnowLevel,
                            mat.IsSnowy,
                            dt,
                            snap.TimeSeconds);
                    }
                    if (enableKick)
                        _kickSim.EmitThrusterDownwash(hitPos, hitNormal, blastRadius, effStrength * kickIntensity, plumeClass, mat, snap.Wetness, snap.SnowLevel, dt);
                }
                else
                {
                    MyCubeGrid hitGrid = hitEnt.GetTopMostParent() as MyCubeGrid;
                    if (hitGrid != null && (enableWear || atlasEnabled))
                    {
                        MatrixD inv = hitGrid.PositionComp.WorldMatrixInvScaled;
                        Vector3 localPos = (Vector3)Vector3D.Transform(hitPos, inv);
                        Vector3 localNormal = Vector3.TransformNormal(hitNormal, inv);
                        if (localNormal.LengthSquared() < 1e-8f)
                            localNormal = Vector3.Up;
                        else
                            localNormal.Normalize();
                        Vector3I cell = hitGrid.WorldToGridInteger(hitPos);
                        _wearTracker.RecordThrusterPadHit(hitGrid.EntityId, cell, localPos, localNormal, blastRadius, effStrength * imprintStrength, plumeClass, snap.TimeSeconds, snap.SnowLevel, dt);
                    }
                    if (enableKick)
                        _kickSim.EmitThrusterDownwash(hitPos, hitNormal, blastRadius, effStrength * kickIntensity, plumeClass, mat, snap.Wetness, snap.SnowLevel, dt);
                }
            }
        }

        void PollNearbyWheels(WeatherFrameSnapshot snap, float imprintStrength, float kickIntensity, float dt, bool atlasEnabled, bool enableKick)
        {
            var sphere = new BoundingSphereD(snap.CameraPos, WheelPollRadiusM);
            _entityScratch.Clear();
            try
            {
                MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, _entityScratch, MyEntityQueryType.Dynamic);
            }
            catch
            {
                _entityScratch.Clear();
                return;
            }

            int gridCount = CollectSortedGridsFromEntityScratch();
            _entityScratch.Clear();
            int polled = 0;
            long sliceStart = System.Diagnostics.Stopwatch.GetTimestamp();
            long sliceTicks = ImprintScanBudget.SliceTicks;
            bool stopped = false;
            long stopGridId = 0;
            int stopUnit = 0;
            int startGrid;
            int startUnit;
            _wheelCursor.BeginById(_gridIdScratch, gridCount, out startGrid, out startUnit);
            double nowSec = snap.TimeSeconds;
            double nowGameSec = MySandboxGame.TotalGamePlayTimeInMilliseconds * 0.001; // same clock as WheelAddTrailsPrefix
            Vector3 upRef = snap.PlanetUp.LengthSquared() > 0.25f ? snap.PlanetUp : Vector3.Up;

            try
            {
                for (int gi = 0; gi < gridCount && !stopped; gi++)
                {
                    int idx = (startGrid + gi) % gridCount;
                    MyCubeGrid grid = _gridScratch[idx];
                    if (gi > 0 && (polled >= MaxWheelsPollPerTick
                        || ImprintScanBudget.Exhausted(sliceStart, System.Diagnostics.Stopwatch.GetTimestamp(), sliceTicks, polled + gi)))
                    {
                        stopped = true;
                        stopGridId = grid.EntityId;
                        stopUnit = 0;
                        break;
                    }

                    MyEntity chassisTop = grid.GetTopMostParent();
                    Vector3 vel = grid.Physics.LinearVelocity;
                    float speed = vel.Length();

                    _susScratch.Clear();
                    foreach (MyMotorSuspension s in grid.GetFatBlocks<MyMotorSuspension>())
                    {
                        if (s != null)
                            _susScratch.Add(s);
                    }
                    if (_susScratch.Count > 1)
                        _susScratch.Sort(SuspensionEntityIdComparer);

                    // Linear (gridEntityId, startUnit) slice across EntityId-sorted suspensions — mirrors ScanNearbyThrusters
                    // so neither multi-rover scenes nor 36+ wheel rovers can ever lock onto one grid or starve tail wheels.
                    int susCount = _susScratch.Count;
                    int skipUnits = gi == 0 ? startUnit : 0;
                    for (int si = skipUnits; si < susCount; si++)
                    {
                        MyMotorSuspension sus = _susScratch[si];
                        if (sus == null || sus.TopBlock == null)
                            continue;
                        MyWheel wheel = sus.TopBlock as MyWheel;
                        if (wheel == null || wheel.PositionComp == null)
                            continue;

                        if (polled >= MaxWheelsPollPerTick
                            || ImprintScanBudget.Exhausted(sliceStart, System.Diagnostics.Stopwatch.GetTimestamp(), sliceTicks, polled))
                        {
                            stopped = true;
                            stopGridId = grid.EntityId;
                            stopUnit = si;
                            break;
                        }

                        polled++;
                    Vector3D pos = wheel.PositionComp.GetPosition();
                    BoundingBox local = wheel.PositionComp.LocalAABB;
                    float halfW = Math.Max(0.10f, local.Extents.Y * 0.42f);
                    float radiusM = Math.Max(0.18f, Math.Max(local.Extents.X, local.Extents.Z) * 0.5f);

                    if (wheel.LastTrail != null)
                    {
                        string tv = wheel.LastTrail.VoxelMaterial != MyStringHash.NullOrEmpty ? wheel.LastTrail.VoxelMaterial.String : string.Empty;
                        string tp = wheel.LastTrail.PhysicalMaterial != MyStringHash.NullOrEmpty ? wheel.LastTrail.PhysicalMaterial.String : string.Empty;
                        if (!string.IsNullOrEmpty(tv) || !string.IsNullOrEmpty(tp))
                        {
                            if (_wheelMatCache.Count > 256)
                                _wheelMatCache.Clear();
                            _wheelMatCache[wheel.EntityId] = new CachedWheelMat { Voxel = tv, Phys = tp };
                        }
                    }

                    MyStringHash wheelSource = wheel.BlockDefinition != null ? wheel.BlockDefinition.Id.SubtypeId : MyStringHash.NullOrEmpty;
                    float xOffset = wheelSource != MyStringHash.NullOrEmpty ? ImprintSuppressionHooks.GetWheelXOffset(wheelSource) : 0f;
                    if (ImprintSuppressionHooks.EnhanceVanillaTrails && wheelSource != MyStringHash.NullOrEmpty)
                        ImprintSuppressionHooks.ClaimWheel(wheel.EntityId, nowGameSec);
                    else
                        ImprintSuppressionHooks.ReleaseWheelClaim(wheel.EntityId);
                    Vector3 wheelUp = (Vector3)wheel.WorldMatrix.Up;
                    Vector3 wheelDown = (Vector3)wheel.WorldMatrix.Down;
                    // Exact tire centerline (decal XOffset along the axle) + Havok contact history
                    Vector3D tireCenter = pos - (Vector3D)wheelUp * xOffset;
                    bool havokGrounded = wheel.FramesSinceLastContact <= 15 || wheel.IsConsideredInContactWithStaticSurface;
                    MyEntity wheelTop = wheel.CubeGrid != null ? wheel.CubeGrid.GetTopMostParent() : null;

                    // Live 64-bit ground contact ray under the tire centerline (skips self chassis + wheel)
                    Vector3D contactPos;
                    Vector3 normal;
                    MyEntity hitEnt;
                    bool groundFound = TryCastSurfaceRay(
                        tireCenter + (Vector3D)upRef * (radiusM * 0.35),
                        tireCenter - (Vector3D)upRef * (radiusM * 1.25 + 0.35),
                        _rayHits, chassisTop, wheelTop, wheel, grid,
                        out contactPos, out normal, out hitEnt);

                    double downDist = groundFound ? Vector3D.Dot(tireCenter - contactPos, (Vector3D)upRef) : double.MaxValue;
                    bool grounded = groundFound && (downDist <= radiusM + 0.25 || havokGrounded);
                    if (!grounded || TrailStampingMath.IsWheelSidewallOnly(normal, wheelDown))
                    {
                        _wheelAnchors.Remove(wheel.EntityId);
                        continue;
                    }

                    // Parked wheel: contact has not moved >2 cm, so skip voxel reads, stamping and kick dust.
                    WheelTrailAnchor parkedAnchor;
                    if (speed < 0.05f && _wheelAnchors.TryGetValue(wheel.EntityId, out parkedAnchor)
                        && Vector3D.DistanceSquared(contactPos, parkedAnchor.LastPos) < 0.0004)
                    {
                        parkedAnchor.LastSeenSec = nowSec;
                        _wheelAnchors[wheel.EntityId] = parkedAnchor;
                        continue;
                    }

                    bool isTerrain = hitEnt is MyVoxelBase;
                    MyStringHash voxHash = MyStringHash.NullOrEmpty;
                    MyStringHash physHash = MyStringHash.NullOrEmpty;
                    MyVoxelBase hitVox = hitEnt as MyVoxelBase;
                    if (hitVox != null
                        && !ImprintSuppressionHooks.TryResolveVoxelMaterialAt(hitVox, contactPos, normal, out voxHash, out physHash))
                    {
                        // Never pass an unknown material past the decal blacklist: reuse the last known real one.
                        if (wheel.LastTrail != null && wheel.LastTrail.VoxelMaterial != MyStringHash.NullOrEmpty)
                        {
                            voxHash = wheel.LastTrail.VoxelMaterial;
                            physHash = wheel.LastTrail.PhysicalMaterial;
                        }
                        else
                        {
                            CachedWheelMat cm;
                            if (_wheelMatCache.TryGetValue(wheel.EntityId, out cm) && !string.IsNullOrEmpty(cm.Voxel))
                            {
                                voxHash = MyStringHash.GetOrCompute(cm.Voxel);
                                physHash = string.IsNullOrEmpty(cm.Phys) ? MyStringHash.NullOrEmpty : MyStringHash.GetOrCompute(cm.Phys);
                            }
                        }
                    }

                    Vector3 velFlat = vel - normal * Vector3.Dot(vel, normal);
                    Vector3 forward = velFlat.LengthSquared() > 0.04f
                        ? Vector3.Normalize(velFlat)
                        : (Vector3)sus.WorldMatrix.Forward;

                    if (ImprintSuppressionHooks.EnhanceVanillaTrails && wheelSource != MyStringHash.NullOrEmpty)
                        StampWheelContinuous(snap, wheel, chassisTop, wheelTop, grid, wheelSource, hitEnt, contactPos, normal, forward, speed, voxHash, physHash, nowSec);
                    else
                        _wheelAnchors.Remove(wheel.EntityId);

                    float slip = 0f;
                    if (speed > 0.1f)
                        slip = Math.Abs(Vector3.Dot(velFlat, wheel.WorldMatrix.Down)) / Math.Max(speed, 0.1f);

                    string lastVox = string.Empty;
                    string lastPhys = isTerrain ? string.Empty : "Metal";
                    if (isTerrain)
                    {
                        if (voxHash != MyStringHash.NullOrEmpty)
                            lastVox = voxHash.String;
                        if (physHash != MyStringHash.NullOrEmpty)
                            lastPhys = physHash.String;
                        if (string.IsNullOrEmpty(lastVox) && string.IsNullOrEmpty(lastPhys))
                        {
                            CachedWheelMat cached;
                            if (_wheelMatCache.TryGetValue(wheel.EntityId, out cached))
                            {
                                lastVox = cached.Voxel ?? string.Empty;
                                lastPhys = cached.Phys ?? string.Empty;
                            }
                        }
                        if (string.IsNullOrEmpty(lastVox) && string.IsNullOrEmpty(lastPhys))
                            lastVox = "Soil";
                    }

                    var mat = SurfaceMaterialClassifier.Classify(lastVox, lastPhys, snap.SnowLevel, snap.Wetness, isTerrain);
                    if (atlasEnabled)
                        _atlasCore.RecordWheelContact(wheel.EntityId, contactPos, normal, forward, halfW, speed, slip, mat, isTerrain, nowSec);
                    if (enableKick)
                        _kickSim.EmitWheelKick(contactPos, normal, vel, snap.PlanetUp, halfW * 2f, slip, mat, snap.Wetness, snap.SnowLevel, dt * kickIntensity);
                    }

                    _susScratch.Clear();
                }

                if (++_wheelAnchorPruneTick >= 60 || _wheelAnchors.Count > 64)
                {
                    _wheelAnchorPruneTick = 0;
                    PruneWheelAnchors(nowSec);
                }

                if (stopped)
                    _wheelCursor.StopAtId(stopGridId, stopUnit);
                else
                    _wheelCursor.AdvanceById(_gridIdScratch, gridCount, startGrid);
            }
            finally
            {
                _susScratch.Clear();
                _gridScratch.Clear();
            }
        }

        void PruneWheelAnchors(double nowSec)
        {
            if (_wheelAnchors.Count == 0)
                return;
            _wheelAnchorPruneScratch.Clear();
            foreach (KeyValuePair<long, WheelTrailAnchor> kv in _wheelAnchors)
            {
                if (nowSec - kv.Value.LastSeenSec > WheelAnchorStaleSec || kv.Value.LastSeenSec > nowSec + 1.0)
                    _wheelAnchorPruneScratch.Add(kv.Key);
            }
            for (int i = 0; i < _wheelAnchorPruneScratch.Count; i++)
                _wheelAnchors.Remove(_wheelAnchorPruneScratch[i]);
            _wheelAnchorPruneScratch.Clear();
        }

        /// <summary>Nearest raycast hit that is not the wheel's own chassis/wheel. Zero-alloc (reuses <paramref name="scratch"/>).</summary>
        static bool TryCastSurfaceRay(
            Vector3D from,
            Vector3D to,
            List<MyPhysics.HitInfo> scratch,
            MyEntity chassisTop,
            MyEntity wheelTop,
            MyEntity wheel,
            MyEntity grid,
            out Vector3D pos,
            out Vector3 norm,
            out MyEntity ent)
        {
            pos = to;
            norm = Vector3.Up;
            ent = null;
            bool found = false;
            scratch.Clear();
            try
            {
                MyPhysics.CastRay(from, to, scratch, 15);
                float bestFrac = float.MaxValue;
                for (int hi = 0; hi < scratch.Count; hi++)
                {
                    MyEntity cand = scratch[hi].HkHitInfo.GetHitEntity() as MyEntity;
                    if (cand == null)
                        continue;
                    MyEntity top = cand.GetTopMostParent();
                    if (top == chassisTop || top == wheelTop || cand == wheel || cand == grid)
                        continue;
                    if (scratch[hi].HkHitInfo.HitFraction < bestFrac)
                    {
                        bestFrac = scratch[hi].HkHitInfo.HitFraction;
                        pos = scratch[hi].Position;
                        Vector3 n = scratch[hi].HkHitInfo.Normal;
                        norm = n.LengthSquared() > 1e-6f ? Vector3.Normalize(n) : Vector3.Up;
                        ent = cand;
                        found = true;
                    }
                }
            }
            catch
            {
                found = false;
            }
            finally
            {
                scratch.Clear();
            }
            return found;
        }

        static MyCubeGrid AsGrid(MyEntity ent)
        {
            if (ent == null)
                return null;
            return ent as MyCubeGrid ?? ent.GetTopMostParent() as MyCubeGrid;
        }

        static Vector3D TreadForward(Vector3 wheelDown, Vector3 normal, Vector3D fallback)
        {
            Vector3D f = Vector3D.Cross((Vector3D)wheelDown, (Vector3D)normal);
            if (f.LengthSquared() > 1e-6)
            {
                f.Normalize();
                return f;
            }
            return fallback;
        }

        /// <summary>
        /// Gap-free native tire-track stamping: places stencils every Keen-intended linear step along the
        /// wheel's live contact path, bridging bumps/missed rays; owns all native wheel decals (vanilla AddTrails suppressed).
        /// </summary>
        void StampWheelContinuous(
            WeatherFrameSnapshot snap,
            MyWheel wheel,
            MyEntity chassisTop,
            MyEntity wheelTop,
            MyCubeGrid grid,
            MyStringHash wheelSource,
            MyEntity hitEnt,
            Vector3D contactPos,
            Vector3 normal,
            Vector3 forward,
            float speed,
            MyStringHash voxHash,
            MyStringHash physHash,
            double nowSec)
        {
            long wid = wheel.EntityId;
            MyVoxelBase hitVox = hitEnt as MyVoxelBase;
            MyCubeGrid hitGrid = hitVox == null ? AsGrid(hitEnt) : null;
            if (hitVox == null && (hitGrid == null || !ImprintSuppressionHooks.AllowSnowBypassTrails))
            {
                _wheelAnchors.Remove(wid); // dry grid or non-surface entity
                return;
            }

            Vector3 upRef = snap.PlanetUp.LengthSquared() > 0.25f ? snap.PlanetUp : Vector3.Up;
            if (hitVox == null && !ImprintSuppressionHooks.IsGridSpotSkyExposed(contactPos, upRef, _skyRayHits, chassisTop, wheelTop))
            {
                _wheelAnchors.Remove(wid); // sheltered deck (garage/hangar): no snow prints
                return;
            }

            bool isSnowGrid = hitVox == null;
            MyEntity surface = hitVox != null ? (MyEntity)hitVox : hitGrid;
            ImprintSuppressionHooks.WheelDecalSpec spec = ImprintSuppressionHooks.ResolveWheelDecalSpec(wheelSource, physHash, voxHash, isSnowGrid);
            if (!spec.Valid)
            {
                _wheelAnchors.Remove(wid); // e.g. dry bare rock / ice blacklist
                return;
            }

            double stepM = TrailStampingMath.ComputeWheelStepDistance(spec.MinSize, spec.Spacing);
            Vector3 wheelDown = (Vector3)wheel.WorldMatrix.Down;
            Vector3D treadFwdD = TreadForward(wheelDown, normal, (Vector3D)forward);

            WheelTrailAnchor anchor;
            if (!_wheelAnchors.TryGetValue(wid, out anchor))
            {
                if (speed > 0.15f)
                    ImprintSuppressionHooks.TryStampNativeWheelDecal(surface, contactPos, normal, (Vector3)treadFwdD, spec.TargetMaterial, wheelSource, voxHash, isSnowGrid);
                if (_wheelAnchors.Count < MaxWheelAnchors)
                    _wheelAnchors[wid] = new WheelTrailAnchor { LastPos = contactPos, LastNormal = normal, LastSeenSec = nowSec };
                return;
            }

            Vector3D delta = contactPos - anchor.LastPos;
            double dist = delta.Length();
            int count = TrailStampingMath.ComputeWheelStampCount(dist, stepM, 16);
            if (count < 0)
            {
                // teleport / airborne gap: re-anchor without back-fill
                anchor.LastPos = contactPos;
                anchor.LastNormal = normal;
                anchor.LastSeenSec = nowSec;
                _wheelAnchors[wid] = anchor;
                return;
            }

            if (count == 0)
            {
                anchor.LastSeenSec = nowSec;
                _wheelAnchors[wid] = anchor;
                return;
            }

            Vector3D dir = delta / dist;
            Vector3D n3D = (Vector3D)normal;
            for (int k = 1; k <= count; k++)
            {
                Vector3D pt = anchor.LastPos + dir * (stepM * k);

                // Fallback metadata if sub-ray hits a non-voxel/non-grid entity; misses skip below
                Vector3D stampPos = pt - n3D * Vector3D.Dot(pt - contactPos, n3D);
                Vector3 stampNorm = normal;
                MyEntity stampEnt = surface;
                MyStringHash stampVox = voxHash;
                bool stampSnow = isSnowGrid;
                ImprintSuppressionHooks.WheelDecalSpec stampSpec = spec;

                Vector3D subPos;
                Vector3 subNorm;
                MyEntity subEnt;
                if (!TryCastSurfaceRay(pt + n3D * 0.90, pt - n3D * 0.90, _subRayHits, chassisTop, wheelTop, wheel, grid, out subPos, out subNorm, out subEnt))
                    continue; // unverified air gap / cliff edge: never project onto the contact plane

                MyVoxelBase subVox = subEnt as MyVoxelBase;
                if (subVox != null)
                {
                    MyStringHash subVoxHash;
                    MyStringHash subPhysHash;
                    if (!ImprintSuppressionHooks.TryResolveVoxelMaterialAt(subVox, subPos, subNorm, out subVoxHash, out subPhysHash))
                    {
                        if (subVox == hitVox && voxHash != MyStringHash.NullOrEmpty)
                        {
                            subVoxHash = voxHash;
                            subPhysHash = physHash;
                        }
                        else if (!ImprintSuppressionHooks.AllowSnowBypassTrails)
                        {
                            continue; // dry unverified voxel: fail closed
                        }
                    }
                    ImprintSuppressionHooks.WheelDecalSpec subSpec = ImprintSuppressionHooks.ResolveWheelDecalSpec(wheelSource, subPhysHash, subVoxHash, false);
                    if (!subSpec.Valid)
                        continue; // rolled across a dry blacklisted strip
                    stampPos = subPos;
                    stampNorm = subNorm;
                    stampEnt = subVox;
                    stampVox = subVoxHash;
                    stampSnow = false;
                    stampSpec = subSpec;
                }
                else
                {
                    MyCubeGrid subGrid = AsGrid(subEnt);
                    if (subGrid != null)
                    {
                        if (!ImprintSuppressionHooks.AllowSnowBypassTrails
                            || !ImprintSuppressionHooks.IsGridSpotSkyExposed(subPos, upRef, _skyRayHits, chassisTop, wheelTop))
                            continue; // dry or sheltered grid deck — do not stamp through bridge/ramp
                        ImprintSuppressionHooks.WheelDecalSpec subSpec = ImprintSuppressionHooks.ResolveWheelDecalSpec(wheelSource, MyStringHash.NullOrEmpty, MyStringHash.NullOrEmpty, true);
                        if (!subSpec.Valid)
                            continue;
                        stampPos = subPos;
                        stampNorm = subNorm;
                        stampEnt = subGrid;
                        stampVox = MyStringHash.NullOrEmpty;
                        stampSnow = true;
                        stampSpec = subSpec;
                    }
                }

                Vector3D stepFwd = TreadForward(wheelDown, stampNorm, treadFwdD);
                ImprintSuppressionHooks.TryStampNativeWheelDecal(stampEnt, stampPos, stampNorm, (Vector3)stepFwd, stampSpec.TargetMaterial, wheelSource, stampVox, stampSnow);
            }

            anchor.LastPos = anchor.LastPos + dir * (stepM * count);
            anchor.LastNormal = normal;
            anchor.LastSeenSec = nowSec;
            _wheelAnchors[wid] = anchor;
        }

        /// <summary>
        /// Safety net for the local player: plants a native footprint every stride when vanilla IK footstep
        /// events are sparse, and fires kick dust with it.
        /// </summary>
        void PollLocalCharacterFallbackFootsteps(WeatherFrameSnapshot snap, float kickIntensity, bool enableKick)
        {
            MyCharacter ch = MySession.Static != null ? MySession.Static.LocalCharacter : null;
            if (ch == null)
                return;
            if (ch.Closed || ch.MarkedForClose || ch.IsDead || ch.JetpackRunning || ch.IsOnLadder || ch.Parent != null || ch.PositionComp == null)
            {
                ImprintSuppressionHooks.ClearCharacterFootStamp(ch.EntityId);
                return;
            }

            // Require actual player locomotion input (prevents phantom footprints when standing still on a moving rover/ship deck)
            if (ch.GetCurrentMovementState().GetDirection() == 0)
                return;

            Vector3 up = snap.PlanetUp.LengthSquared() > 0.25f ? snap.PlanetUp : (Vector3)ch.WorldMatrix.Up;
            if (up.LengthSquared() < 1e-8f)
                up = Vector3.Up;
            else
                up.Normalize();

            // Ground first: the surface decides everything below (carrier velocity, shelter, material).
            float minY = ch.PositionComp.LocalAABB.Min.Y;
            Vector3D curFoot = Vector3D.Transform(new Vector3D(0.0, minY + 0.02, 0.0), ch.WorldMatrix);

            Vector3D groundPos;
            Vector3 groundNormal;
            MyEntity groundEnt;
            if (!TryCastSurfaceRay(
                    curFoot + (Vector3D)up * 0.45,
                    curFoot - (Vector3D)up * 0.55,
                    _rayHits, ch, ch, ch, ch,
                    out groundPos, out groundNormal, out groundEnt)
                || Vector3D.Dot(curFoot - groundPos, (Vector3D)up) > 0.22)
            {
                ImprintSuppressionHooks.ClearCharacterFootStamp(ch.EntityId);
                return;
            }

            MyCubeGrid groundGrid = AsGrid(groundEnt);
            Vector3 groundVel = Vector3.Zero;
            if (groundGrid != null)
            {
                if (groundGrid.Physics != null)
                {
                    groundVel = groundGrid.Physics.LinearVelocity;
                    if (groundVel.LengthSquared() > 0.25f)
                        return; // moving carrier/rover deck: native IK handles it without world-space drift
                }
                if (!ImprintSuppressionHooks.AllowSnowBypassTrails
                    || !ImprintSuppressionHooks.IsGridSpotSkyExposed(groundPos, up, _skyRayHits, ch, null))
                {
                    ImprintSuppressionHooks.ClearCharacterFootStamp(ch.EntityId);
                    return;
                }
            }

            Vector3 velRel = (ch.Physics != null ? ch.Physics.LinearVelocity : Vector3.Zero) - groundVel;
            Vector3 velH = velRel - up * Vector3.Dot(velRel, up);
            float horizSpeed = velH.Length();
            if (horizSpeed <= 0.35f)
                return;

            double timeSec = MySandboxGame.TotalGamePlayTimeInMilliseconds * 0.001;
            ImprintSuppressionHooks.CharacterFootStampState st;
            bool hasStamp = ImprintSuppressionHooks.TryGetCharacterFootStamp(ch.EntityId, out st) && st.HasStamp;
            if (!hasStamp)
            {
                // Seed only: let native IK fire first; if it never does, the next stride triggers cleanly.
                ImprintSuppressionHooks.RecordCharacterFootStamp(ch.EntityId, groundPos, false, timeSec);
                return;
            }

            double sinceLast = timeSec - st.LastTimeSec;
            if (sinceLast < 0.0)
            {
                ImprintSuppressionHooks.ClearCharacterFootStamp(ch.EntityId); // clock went backwards (session reset)
                return;
            }
            if (TrailStampingMath.ShouldSkipFallbackFootstepForCooldown(sinceLast, 0.35))
                return; // normal IK cadence wins

            double d = Vector3D.Distance(curFoot, st.LastPos);
            if (d >= 6.0)
            {
                // stale anchor (teleport / long airborne): re-seed on the next grounded step
                ImprintSuppressionHooks.ClearCharacterFootStamp(ch.EntityId);
                return;
            }
            if (!TrailStampingMath.ShouldTriggerFallbackFootstep(d, horizSpeed, ch.IsCrouching))
                return;
            bool nextLeft = !st.LastWasLeft;

            Vector3D footPos = Vector3D.Transform(new Vector3D(nextLeft ? -0.14 : 0.14, minY + 0.02, 0.0), ch.WorldMatrix);
            if (ch.AnimationController != null && ch.Definition != null)
            {
                int boneIdx;
                string boneName = nextLeft ? ch.Definition.LeftAnkleBoneName : ch.Definition.RightAnkleBoneName;
                var bone = ch.AnimationController.FindBone(boneName, out boneIdx);
                if (bone != null)
                {
                    Vector3 bt = bone.AbsoluteTransform.Translation;
                    footPos = Vector3D.Transform(new Vector3D(bt.X, minY + 0.02, bt.Z), ch.WorldMatrix);
                }
            }
            // Project the ankle onto the verified ground plane (one ray, no floating prints).
            Vector3D normalD = (Vector3D)groundNormal;
            groundPos = footPos - normalD * Vector3D.Dot(footPos - groundPos, normalD);

            MyStringHash voxHash = MyStringHash.NullOrEmpty;
            MyStringHash physHash = MyStringHash.NullOrEmpty;
            MyVoxelBase groundVox = groundEnt as MyVoxelBase;
            if (groundVox != null)
                ImprintSuppressionHooks.TryResolveVoxelMaterialAt(groundVox, groundPos, groundNormal, out voxHash, out physHash);

            Vector3 forward = (Vector3)ch.WorldMatrix.Forward;
            MyEntity stampEnt = groundVox != null ? (MyEntity)groundVox : groundGrid;
            bool dryUnknownVoxel = groundVox != null && voxHash == MyStringHash.NullOrEmpty && !ImprintSuppressionHooks.AllowSnowBypassTrails;
            bool stamped = stampEnt != null && !dryUnknownVoxel
                && ImprintSuppressionHooks.TryStampNativeFootprint(ch, stampEnt, groundPos, groundNormal, forward, nextLeft, voxHash, physHash, timeSec);
            if (!stamped)
                ImprintSuppressionHooks.RecordCharacterFootStamp(ch.EntityId, groundPos, nextLeft, timeSec); // throttle on non-printable surfaces

            float kickScale = kickIntensity;
            if (enableKick && kickScale > 0.01f)
            {
                bool isTerrain = groundVox != null;
                string vox = voxHash != MyStringHash.NullOrEmpty ? voxHash.String : (isTerrain ? "Soil" : string.Empty);
                string phys = physHash != MyStringHash.NullOrEmpty ? physHash.String : (isTerrain ? string.Empty : "Metal");
                var mat = SurfaceMaterialClassifier.Classify(vox, phys, snap.SnowLevel, snap.Wetness, isTerrain);
                _kickSim.EmitFootKick(groundPos, forward, up, horizSpeed > 5f, mat, snap.Wetness, snap.SnowLevel);
            }
        }

        static void EnsureThrustReflection()
        {
            if (_thrustReflectReady)
                return;
            try
            {
                FieldInfo field = typeof(MyThrust).GetField("m_lastHitInfo", BindingFlags.Instance | BindingFlags.NonPublic);
                if (field != null && field.FieldType == typeof(MyPhysics.HitInfo?))
                {
                    ParameterExpression p = Expression.Parameter(typeof(MyThrust), "t");
                    _thrustLastHitGetter = Expression.Lambda<Func<MyThrust, MyPhysics.HitInfo?>>(Expression.Field(p, field), p).Compile();
                }
            }
            catch
            {
                _thrustLastHitGetter = null;
            }
            _thrustReflectReady = true;
        }

        static bool ResolveGridMatrix(long gridId, out MatrixD worldMatrix)
        {
            worldMatrix = MatrixD.Identity;
            if (gridId == 0L)
                return false;
            MyEntity ent;
            if (!MyEntities.TryGetEntityById(gridId, out ent) || ent == null || ent.Closed || ent.MarkedForClose || !ent.InScene)
                return false;
            MyCubeGrid grid = ent as MyCubeGrid;
            if (grid == null)
                grid = ent.GetTopMostParent() as MyCubeGrid;
            if (grid == null || grid.PositionComp == null)
                return false;
            worldMatrix = grid.PositionComp.WorldMatrixRef;
            return true;
        }

        int CountActiveWearDecals()
        {
            return PackedWearDecalCount;
        }

        static float Clamp01(float v)
        {
            if (v <= 0f) return 0f;
            if (v >= 1f) return 1f;
            return v;
        }
    }
}
#endif