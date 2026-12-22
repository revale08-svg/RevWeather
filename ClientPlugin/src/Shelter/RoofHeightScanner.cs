using System;
using System.Collections.Generic;
using VRageMath;

#if !WEATHER_NO_GAME
using Sandbox;
using Sandbox.Engine.Physics;
using Sandbox.ModAPI;
using VRage.Game.Entity;
using VRage.Game.ModAPI;
using VRage.ModAPI;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Layer 2 shelter scanner (game thread, amortized &amp; zero-alloc): sweeps 64 downward
    /// MyPhysics.CastRay columns per tick across a 128x128 (160m x 160m) gravity-aligned
    /// grid so open-door hangars, canopies, overhangs, and caves stay dry.
    /// Pass 1 uses NoVoxelCollisionLayer across the 160m grid so moving over planet terrain
    /// never triggers synchronous MyVoxelPhysicsBody.RequestShapeBatchBlockingInternal stalls
    /// on the game thread. Pass 2 runs a separate, decoupled inner-spiral cave/overhang check
    /// (at most 6 rays/tick within 16 m at <= 12 m/s, skipped on reset ticks, probing the
    /// camera's own cell first on every eligible tick using CharacterCollisionLayer and ending
    /// 0.25 m below eye level so open ground is not hit). Separate grid and voxel height layers
    /// ensure Pass 1 never wipes cached cave ceilings during brief > 12 m/s hops.
    /// Uses struct-based MyPhysics.HitInfo (no IHitInfo boxing) and a 4-slot pre-allocated
    /// height ring buffer (no 64 KB/tick float[] allocation). Filters strictly to grids (and
    /// grid subparts such as closed airtight doors) &amp; voxels so players/characters never cast
    /// a dry shadow underneath themselves.
    /// </summary>
    public sealed class RoofHeightScanner
    {
        public const int ColumnsPerTick = 64;
        public const int InnerGridColumnsPerTick = 48;
        public const int OuterGridColumnsPerTick = ColumnsPerTick - InnerGridColumnsPerTick;
        public const double InnerGridRadiusMeters = 15.0;
        public const int BurstColumnsOnReset = 256;
        public const int MaxVoxelRaysPerTick = 6;
        public const int RingSlots = 4;
        public const double MaxVoxelOverhangRadiusMeters = 16.0;
        public const double MaxVoxelOverhangCamSpeedMps = 12.0;
        public const double VoxelRayTopOffsetMeters = 45.0;
        public const double VoxelRayBottomOffsetMeters = 0.25;
        public const double MinMovingGridSpeedMps = 0.5;
        public const double MaxRidingRelativeSpeedMps = 6.0;
        const int RidingHoldMaxTicks = 12;
        /// <summary>Reject upward terrain slopes and vertical cliff walls; accept downward-facing ceiling/overhang hits only.</summary>
        public const float CeilingNormalMaxUpDot = -0.25f;
        const double RayTopOffsetMeters = 120.0;
        const double RayBottomOffsetMeters = 45.0;

        static readonly int InnerVoxelSpiralCellLimit =
            RoofGridState.CountSpiralCellsWithinRadius(MaxVoxelOverhangRadiusMeters + RoofGridState.CellSize);
        static readonly int InnerGridSpiralCellLimit =
            RoofGridState.CountSpiralCellsWithinRadius(InnerGridRadiusMeters + RoofGridState.CellSize);

        /// <summary>
        /// Pure test deciding whether the camera is riding inside/on a moving dynamic grid
        /// (boat, rover, carrier) so inner roof cells stay ship-locked instead of scrolling out the stern.
        /// </summary>
        public static bool IsRidingMovingGrid(Vector3D camVel, Vector3D gridVel)
        {
            if (!ShelterEvaluator.IsFiniteVec3D(camVel) || !ShelterEvaluator.IsFiniteVec3D(gridVel))
                return false;
            double gridSpdSq = gridVel.LengthSquared();
            if (gridSpdSq < MinMovingGridSpeedMps * MinMovingGridSpeedMps)
                return false;
            double relSq = (camVel - gridVel).LengthSquared();
            if (relSq > MaxRidingRelativeSpeedMps * MaxRidingRelativeSpeedMps)
                return false;
            return Vector3D.Dot(camVel, gridVel) > 0.0;
        }

        public static bool IsCeilingNormal(Vector3 hitNormal, Vector3D latchedUp)
        {
            if (float.IsNaN(hitNormal.X) || float.IsInfinity(hitNormal.X)
                || float.IsNaN(hitNormal.Y) || float.IsInfinity(hitNormal.Y)
                || float.IsNaN(hitNormal.Z) || float.IsInfinity(hitNormal.Z)
                || double.IsNaN(latchedUp.X) || double.IsInfinity(latchedUp.X)
                || double.IsNaN(latchedUp.Y) || double.IsInfinity(latchedUp.Y)
                || double.IsNaN(latchedUp.Z) || double.IsInfinity(latchedUp.Z))
                return false;
            float nLenSq = hitNormal.LengthSquared();
            double upLenSq = latchedUp.LengthSquared();
            if (nLenSq < 1e-6f || upLenSq < 1e-6)
                return false;
            Vector3 n = Vector3.Normalize(hitNormal);
            Vector3D up = Vector3D.Normalize(latchedUp);
            return (float)Vector3D.Dot(new Vector3D(n.X, n.Y, n.Z), up) < CeilingNormalMaxUpDot;
        }

        public readonly RoofGridState Grid = new RoofGridState();
        readonly int[] _batch = new int[BurstColumnsOnReset];
        readonly int[] _voxelBatch = new int[MaxVoxelRaysPerTick];
        readonly float[][] _heightRing = new float[RingSlots][];
        // G10: snapshot wrappers paired 1:1 with the height ring slots (re-initialized in place, 0 B per publish)
        readonly RoofHeightSnapshot[] _snapRing = new RoofHeightSnapshot[RingSlots];

#if !WEATHER_NO_GAME
        readonly List<MyPhysics.HitInfo> _rawHits = new List<MyPhysics.HitInfo>(8);
#endif

        // Double/ring-buffered immutable snapshot for render-thread upload
        public volatile RoofHeightSnapshot Snapshot;

        int _version;
        bool _errorLogged;
        int _ridingHoldTicks;
        Vector3D _lastRidingGridVel;

        public RoofHeightScanner()
        {
            for (int i = 0; i < RingSlots; i++)
                _heightRing[i] = new float[RoofGridState.TotalCells];
        }

        public void Reset()
        {
            Grid.Reset();
            Snapshot = null;
            _ridingHoldTicks = 0;
            _lastRidingGridVel = Vector3D.Zero;
        }

        /// <summary>
        /// Pure guard limiting voxel-colliding overhang rays to the close, slow-moving
        /// physics bubble around a walking/hovering player, preventing outer 160m grid sweeps,
        /// flight, teleports, or unknown frame-1 velocity (+Infinity) from triggering synchronous
        /// MyVoxelPhysicsBody.RequestShapeBatchBlockingInternal stalls on Thread 1.
        /// </summary>
        public static bool ShouldCastVoxelOverhangRay(double horizontalDistSqFromEye, double camSpeedMps)
        {
            if (double.IsNaN(horizontalDistSqFromEye) || double.IsInfinity(horizontalDistSqFromEye) || horizontalDistSqFromEye < 0.0)
                return false;
            if (double.IsNaN(camSpeedMps) || double.IsInfinity(camSpeedMps) || camSpeedMps < 0.0)
                return false;
            return horizontalDistSqFromEye <= MaxVoxelOverhangRadiusMeters * MaxVoxelOverhangRadiusMeters
                && camSpeedMps <= MaxVoxelOverhangCamSpeedMps;
        }

        public void Update(
            Vector3D eyePos,
            Vector3D planetUp,
            Vector3D planetE1,
            Vector3D planetE2,
            Vector3D planetCenter,
            double refRadius,
            bool active,
            Action<string> log)
        {
            Update(eyePos, planetUp, planetE1, planetE2, planetCenter, refRadius, active, camSpeedMps: 0.0, log: log);
        }

        public void Update(
            Vector3D eyePos,
            Vector3D planetUp,
            Vector3D planetE1,
            Vector3D planetE2,
            Vector3D planetCenter,
            double refRadius,
            bool active,
            double camSpeedMps,
            Action<string> log,
            Vector3D camVelocity = default(Vector3D),
            double dtSeconds = 0.0)
        {
            if (!active)
            {
                if (Grid.Initialized || Snapshot != null)
                    Reset();
                return;
            }

#if !WEATHER_NO_GAME
            if (MyAPIGateway.Physics == null)
                return;
            UpdateInternal(
                eyePos,
                planetUp,
                planetE1,
                planetE2,
                planetCenter,
                refRadius,
                camSpeedMps,
                camVelocity,
                dtSeconds,
                isPaused: MySandboxGame.IsPaused,
                singleSampler: null,
                gridSampler: null,
                voxelSampler: null,
                ridingGridVelOverride: null,
                log: log);
#endif
        }

        /// <summary>
        /// Pure single-pass simulation/testing entry point allowing deterministic ray hit
        /// injection without an active Space Engineers physics world.
        /// </summary>
        public void UpdateWithRaySampler(
            Vector3D eyePos,
            Vector3D planetUp,
            Vector3D planetE1,
            Vector3D planetE2,
            Vector3D planetCenter,
            double refRadius,
            bool active,
            Func<Vector3D, Vector3D, Vector3D?> customSampler,
            Action<string> log = null)
        {
            if (!active)
            {
                if (Grid.Initialized || Snapshot != null)
                    Reset();
                return;
            }

            UpdateInternal(
                eyePos,
                planetUp,
                planetE1,
                planetE2,
                planetCenter,
                refRadius,
                camSpeedMps: 0.0,
                camVelocity: Vector3D.Zero,
                dtSeconds: 0.0,
                isPaused: false,
                singleSampler: customSampler,
                gridSampler: null,
                voxelSampler: null,
                ridingGridVelOverride: null,
                log: log);
        }

        /// <summary>
        /// Pure dual-pass simulation/testing entry point exercising the exact Pass 1 (dual-ring
        /// grid sweep + moving-grid inner lock) + Pass 2 (bounded camera-first inner cave voxel
        /// sweep, reset skip, speed gate, pause gate, and composite layer merge) without a live physics world.
        /// </summary>
        public void UpdateWithDualRaySamplers(
            Vector3D eyePos,
            Vector3D planetUp,
            Vector3D planetE1,
            Vector3D planetE2,
            Vector3D planetCenter,
            double refRadius,
            bool active,
            double camSpeedMps,
            Func<Vector3D, Vector3D, Vector3D?> gridSampler,
            Func<Vector3D, Vector3D, Vector3D?> voxelSampler,
            bool isPaused = false,
            Action<string> log = null,
            Vector3D camVelocity = default(Vector3D),
            double dtSeconds = 0.0,
            Vector3D? ridingGridVelOverride = null)
        {
            if (!active)
            {
                if (Grid.Initialized || Snapshot != null)
                    Reset();
                return;
            }

            UpdateInternal(
                eyePos,
                planetUp,
                planetE1,
                planetE2,
                planetCenter,
                refRadius,
                camSpeedMps,
                camVelocity,
                dtSeconds,
                isPaused,
                singleSampler: null,
                gridSampler: gridSampler,
                voxelSampler: voxelSampler,
                ridingGridVelOverride: ridingGridVelOverride,
                log: log);
        }

        void UpdateInternal(
            Vector3D eyePos,
            Vector3D planetUp,
            Vector3D planetE1,
            Vector3D planetE2,
            Vector3D planetCenter,
            double refRadius,
            double camSpeedMps,
            Vector3D camVelocity,
            double dtSeconds,
            bool isPaused,
            Func<Vector3D, Vector3D, Vector3D?> singleSampler,
            Func<Vector3D, Vector3D, Vector3D?> gridSampler,
            Func<Vector3D, Vector3D, Vector3D?> voxelSampler,
            Vector3D? ridingGridVelOverride,
            Action<string> log)
        {
            try
            {
                if (isPaused && Snapshot != null)
                    return;

                if (!ShelterEvaluator.IsFiniteVec3D(eyePos)
                    || !ShelterEvaluator.IsFiniteVec3D(planetCenter)
                    || !ShelterEvaluator.IsFiniteVec3D(planetUp)
                    || planetUp.LengthSquared() < 0.25
                    || double.IsNaN(refRadius) || double.IsInfinity(refRadius) || refRadius < 0.0)
                {
                    if (Grid.Initialized || Snapshot != null)
                        Reset();
                    return;
                }

                // Determine whether camera is currently riding a moving dynamic grid BEFORE shifting so
                // inner roof cells stay ship-locked rather than scrolling out behind the moving hull.
                bool useDualPass = singleSampler == null;
                Vector3D activeRidingVel = Vector3D.Zero;
                bool ridingNow = false;
                if (useDualPass)
                {
                    if (ridingGridVelOverride.HasValue)
                    {
                        ridingNow = IsRidingMovingGrid(camVelocity, ridingGridVelOverride.Value);
                        if (ridingNow)
                            activeRidingVel = ridingGridVelOverride.Value;
                    }
#if !WEATHER_NO_GAME
                    else if (TryGetControlledMovingGridVelocity(camVelocity, out activeRidingVel))
                    {
                        ridingNow = true;
                    }
#endif
                    if (ridingNow)
                    {
                        _ridingHoldTicks = RidingHoldMaxTicks;
                        _lastRidingGridVel = activeRidingVel;
                    }
                    else if (_ridingHoldTicks > 0)
                    {
                        // Preserve ship-lock briefly while walking past a window/skylight if camera velocity
                        // still matches the ship's velocity; drop immediately if player jumped off.
                        if (IsRidingMovingGrid(camVelocity, _lastRidingGridVel))
                        {
                            activeRidingVel = _lastRidingGridVel;
                            _ridingHoldTicks--;
                        }
                        else
                        {
                            _ridingHoldTicks = 0;
                            _lastRidingGridVel = Vector3D.Zero;
                        }
                    }
                }

                bool lockInnerGrid = useDualPass && (_ridingHoldTicks > 0 || ridingNow);
                float verticalGridDelta = 0f;
                if (lockInnerGrid && Grid.Initialized && dtSeconds > 0.0 && dtSeconds < 0.5)
                {
                    double dz = Vector3D.Dot(activeRidingVel, Grid.PlanetUp) * dtSeconds;
                    if (!double.IsNaN(dz) && !double.IsInfinity(dz))
                    {
                        if (dz > 5.0) dz = 5.0;
                        else if (dz < -5.0) dz = -5.0;
                        verticalGridDelta = (float)dz;
                    }
                }

                bool didReset = Grid.ResetOrShift(
                    eyePos, planetUp, planetE1, planetE2, planetCenter, refRadius,
                    lockInnerGridToCamera: lockInnerGrid,
                    innerLockRadiusMeters: InnerGridRadiusMeters,
                    verticalGridDelta: verticalGridDelta);
                if (!Grid.Initialized)
                {
                    Snapshot = null;
                    return;
                }

                // Always cast rays using the Grid's latched tangent frame so columns align 1:1 with EvalRoofShelter
                Vector3D latchedUp = Grid.PlanetUp;
                Vector3D latchedCenter = Grid.PlanetCenter;
                double latchedRefR = Grid.RefRadius;
                Vector3D eyeFromCenter = eyePos - latchedCenter;
                double eyeAltRel = Vector3D.Dot(eyeFromCenter, latchedUp) - latchedRefR;
                double camU = Vector3D.Dot(eyeFromCenter, Grid.PlanetE1);
                double camV = Vector3D.Dot(eyeFromCenter, Grid.PlanetE2);
                double topAlt = eyeAltRel + RayTopOffsetMeters;
                double botAlt = eyeAltRel - RayBottomOffsetMeters;

                int n;
                int camGridCellIdx = -1;
                if (!useDualPass || didReset)
                {
                    int count = didReset ? BurstColumnsOnReset : ColumnsPerTick;
                    n = Grid.DequeueNextBatch(_batch, count);
                }
                else
                {
                    // Dual-pass steady tick: 64 grid rays total (zero extra physics load):
                    //   - Slot 0: camera's own column every tick (instant 1-tick roof detection + moving-grid lock)
                    //   - Slots 1..47: fast inner 15 m grid ring (~452 cells -> ~9-tick / 0.15 s full cabin refresh)
                    //   - Slots 48..63: outer 15..80 m static base/hangar sweep
                    int written = 0;
                    int gx, gy;
                    if (Grid.TryWorldToCell(eyePos, out gx, out gy))
                    {
                        camGridCellIdx = gy * RoofGridState.GridSize + gx;
                        _batch[written++] = camGridCellIdx;
                    }
                    int innerBudget = InnerGridColumnsPerTick - written;
                    if (innerBudget > 0)
                    {
                        int guard = 0;
                        while (written < InnerGridColumnsPerTick && guard < InnerGridColumnsPerTick + 4)
                        {
                            guard++;
                            int before = written;
                            int idx = Grid.DequeueInnerGridSingle(InnerGridSpiralCellLimit);
                            if (idx == camGridCellIdx)
                                continue;
                            _batch[written++] = idx;
                            if (written == before)
                                break;
                        }
                    }
                    int outerCount = Grid.DequeueOuterGridBatch(_batch, written, ColumnsPerTick - written, InnerGridSpiralCellLimit);
                    n = written + outerCount;
                }

                // Pass 1: 160x160 m grid-only sweep (NoVoxelCollisionLayer in dual-pass mode)
                for (int i = 0; i < n; i++)
                {
                    int idx = _batch[i];
                    double u, v;
                    Vector3D basePt;
                    Grid.CellToWorldColumn(idx, out u, out v, out basePt);

                    Vector3D from = basePt + latchedUp * topAlt;
                    Vector3D to = basePt + latchedUp * botAlt;

                    if (!useDualPass)
                    {
                        float alt = SampleCustomRay(singleSampler, from, to, latchedCenter, latchedUp, latchedRefR);
                        Grid.SetCellAltitudeByIndex(idx, alt);
                    }
                    else
                    {
                        float gridAlt = RoofGridState.SkySentinel;
                        if (gridSampler != null)
                        {
                            gridAlt = SampleCustomRay(gridSampler, from, to, latchedCenter, latchedUp, latchedRefR);
                        }
#if !WEATHER_NO_GAME
                        else
                        {
                            Vector3D hitGridVel;
                            bool hitHasVel;
                            gridAlt = CastGridPhysicsRay(from, to, latchedCenter, latchedUp, latchedRefR, out hitGridVel, out hitHasVel);
                            if (idx == camGridCellIdx && hitHasVel && IsRidingMovingGrid(camVelocity, hitGridVel))
                            {
                                _ridingHoldTicks = RidingHoldMaxTicks;
                                _lastRidingGridVel = hitGridVel;
                            }
                        }
#endif
                        Grid.SetGridAltitudeByIndex(idx, gridAlt);
                    }
                }

                // Pass 2: Decoupled, bounded close-range cave / rock overhang sweep.
                // Skipped completely on didReset ticks (no 256-ray synchronous voxel burst on rain
                // onset or teleport) and when moving faster than 12 m/s (or unknown speed +Inf).
                if (useDualPass && !didReset && ShouldCastVoxelOverhangRay(0.0, camSpeedMps))
                {
                    double voxTopAlt = eyeAltRel + VoxelRayTopOffsetMeters;
                    double voxBotAlt = eyeAltRel - VoxelRayBottomOffsetMeters;
                    int budgetRemaining = MaxVoxelRaysPerTick;
                    int camCellIdx = -1;

                    // Priority slot 0: always probe the camera's own cell first for 1-tick cave entry detection
                    int camCx, camCy;
                    if (budgetRemaining > 0 && Grid.TryWorldToCell(eyePos, out camCx, out camCy))
                    {
                        camCellIdx = camCy * RoofGridState.GridSize + camCx;
                        double cu, cv;
                        Vector3D cBasePt;
                        Grid.CellToWorldColumn(camCellIdx, out cu, out cv, out cBasePt);
                        double cdu = cu - camU;
                        double cdv = cv - camV;
                        if (ShouldCastVoxelOverhangRay(cdu * cdu + cdv * cdv, camSpeedMps))
                        {
                            float voxAlt = SampleVoxelColumn(
                                cBasePt, latchedUp, latchedCenter, latchedRefR, voxTopAlt, voxBotAlt, voxelSampler);
                            Grid.SetVoxelAltitudeByIndex(camCellIdx, voxAlt);
                            budgetRemaining--;
                        }
                    }

                    // Remaining slots: sweep dedicated inner spiral across the 16 m overhang dome
                    if (budgetRemaining > 0)
                    {
                        int vn = Grid.DequeueInnerSpiralBatch(_voxelBatch, budgetRemaining, InnerVoxelSpiralCellLimit);
                        for (int i = 0; i < vn && budgetRemaining > 0; i++)
                        {
                            int idx = _voxelBatch[i];
                            if (idx == camCellIdx)
                                continue;

                            double u, v;
                            Vector3D basePt;
                            Grid.CellToWorldColumn(idx, out u, out v, out basePt);
                            double du = u - camU;
                            double dv = v - camV;
                            if (!ShouldCastVoxelOverhangRay(du * du + dv * dv, camSpeedMps))
                                continue;

                            float voxAlt = SampleVoxelColumn(
                                basePt, latchedUp, latchedCenter, latchedRefR, voxTopAlt, voxBotAlt, voxelSampler);
                            Grid.SetVoxelAltitudeByIndex(idx, voxAlt);
                            budgetRemaining--;
                        }
                    }
                }

                _version++;
                int ringSlot = _version % RingSlots;
                float[] dst = _heightRing[ringSlot];
                Buffer.BlockCopy(Grid.Heights, 0, dst, 0, RoofGridState.TotalCells * sizeof(float));
                RoofHeightSnapshot published = RoofHeightSnapshot.FromGridState(Grid, eyePos, (float)eyeAltRel, _version, dst, _snapRing[ringSlot]);
                _snapRing[ringSlot] = published;
                Snapshot = published;
            }
            catch (Exception ex)
            {
                if (!_errorLogged && log != null)
                {
                    _errorLogged = true;
                    log("RoofHeightScanner error: " + ex.Message);
                }
            }
        }

        static float SampleCustomRay(
            Func<Vector3D, Vector3D, Vector3D?> sampler,
            Vector3D from,
            Vector3D to,
            Vector3D latchedCenter,
            Vector3D latchedUp,
            double latchedRefR)
        {
            if (sampler == null)
                return RoofGridState.SkySentinel;
            Vector3D? hitPos = sampler(from, to);
            if (!hitPos.HasValue || !ShelterEvaluator.IsFiniteVec3D(hitPos.Value))
                return RoofGridState.SkySentinel;
            float altRel = (float)(Vector3D.Dot(hitPos.Value - latchedCenter, latchedUp) - latchedRefR);
            return (float.IsNaN(altRel) || float.IsInfinity(altRel)) ? RoofGridState.SkySentinel : altRel;
        }

        float SampleVoxelColumn(
            Vector3D basePt,
            Vector3D latchedUp,
            Vector3D latchedCenter,
            double latchedRefR,
            double voxTopAlt,
            double voxBotAlt,
            Func<Vector3D, Vector3D, Vector3D?> voxelSampler)
        {
            Vector3D voxFrom = basePt + latchedUp * voxTopAlt;
            Vector3D voxTo = basePt + latchedUp * voxBotAlt;
            if (voxelSampler != null)
                return SampleCustomRay(voxelSampler, voxFrom, voxTo, latchedCenter, latchedUp, latchedRefR);
#if !WEATHER_NO_GAME
            return CastVoxelPhysicsRay(voxFrom, voxTo, latchedCenter, latchedUp, latchedRefR);
#else
            return RoofGridState.SkySentinel;
#endif
        }

#if !WEATHER_NO_GAME
        static bool TryGetControlledMovingGridVelocity(Vector3D camVelocity, out Vector3D gridVel)
        {
            gridVel = Vector3D.Zero;
            try
            {
                var session = MyAPIGateway.Session;
                if (session == null) return false;
                IMyCubeGrid grid = null;
                var ctrl = session.ControlledObject != null ? session.ControlledObject.Entity : null;
                if (ctrl != null)
                {
                    IMyEntity top = ctrl.GetTopMostParent();
                    grid = top as IMyCubeGrid;
                    if (grid == null && ctrl.Parent != null)
                        grid = ctrl.Parent.GetTopMostParent() as IMyCubeGrid;
                }
                if (grid == null)
                {
                    var ch = session.Player != null ? session.Player.Character : null;
                    if (ch != null && ch.Parent != null)
                        grid = ch.Parent.GetTopMostParent() as IMyCubeGrid;
                }
                if (grid != null && !grid.IsStatic && grid.Physics != null)
                {
                    Vector3 lv = grid.Physics.LinearVelocity;
                    var gv = new Vector3D(lv.X, lv.Y, lv.Z);
                    if (IsRidingMovingGrid(camVelocity, gv))
                    {
                        gridVel = gv;
                        return true;
                    }
                }
            }
            catch { }
            return false;
        }

        static IMyCubeGrid ResolveHitCubeGrid(IMyEntity ent)
        {
            var grid = ent as IMyCubeGrid;
            if (grid != null) return grid;
            var subpart = ent as MyEntitySubpart;
            if (subpart != null) return subpart.GetTopMostParent() as IMyCubeGrid;
            return null;
        }

        float CastGridPhysicsRay(
            Vector3D from,
            Vector3D to,
            Vector3D latchedCenter,
            Vector3D latchedUp,
            double latchedRefR,
            out Vector3D hitGridVel,
            out bool hitHasVel)
        {
            // Pass 1: Grids-only raycast (NoVoxelCollisionLayer disables VoxelCollisionLayer 28 and
            // VoxelLod1CollisionLayer 11 while colliding with all static/dynamic grids and grid subparts
            // such as closed airtight doors), so scanning 160x160 m around a moving player never
            // triggers blocking voxel physics mesh generation.
            hitGridVel = Vector3D.Zero;
            hitHasVel = false;
            _rawHits.Clear();
            MyPhysics.CastRay(from, to, _rawHits, MyPhysics.CollisionLayers.NoVoxelCollisionLayer);

            float bestAlt = RoofGridState.SkySentinel;
            for (int h = 0; h < _rawHits.Count; h++)
            {
                MyPhysics.HitInfo hit = _rawHits[h];
                IMyEntity ent = hit.HkHitInfo.GetHitEntity();
                IMyCubeGrid grid = ResolveHitCubeGrid(ent);
                if (grid == null || !ShelterEvaluator.IsFiniteVec3D(hit.Position))
                    continue;
                float altRel = (float)(Vector3D.Dot(hit.Position - latchedCenter, latchedUp) - latchedRefR);
                if (!float.IsNaN(altRel) && !float.IsInfinity(altRel) && altRel > bestAlt)
                {
                    bestAlt = altRel;
                    if (!grid.IsStatic && grid.Physics != null)
                    {
                        Vector3 lv = grid.Physics.LinearVelocity;
                        hitGridVel = new Vector3D(lv.X, lv.Y, lv.Z);
                        hitHasVel = true;
                    }
                    else
                    {
                        hitGridVel = Vector3D.Zero;
                        hitHasVel = false;
                    }
                }
            }

            return bestAlt;
        }

        float CastVoxelPhysicsRay(
            Vector3D voxFrom,
            Vector3D voxTo,
            Vector3D latchedCenter,
            Vector3D latchedUp,
            double latchedRefR)
        {
            // Pass 2: CharacterCollisionLayer (18) disables VoxelLod1CollisionLayer (11) while
            // colliding with LOD0 voxels (layer 28), and stops 0.25 m below eye level so open
            // flat ground is never hit while cave ceilings and rock overhangs above the player are.
            _rawHits.Clear();
            MyPhysics.CastRay(voxTo, voxFrom, _rawHits, MyPhysics.CollisionLayers.CharacterCollisionLayer);

            float bestAlt = RoofGridState.SkySentinel;
            for (int h = 0; h < _rawHits.Count; h++)
            {
                MyPhysics.HitInfo hit = _rawHits[h];
                IMyEntity ent = hit.HkHitInfo.GetHitEntity();
                if (!(ent is IMyVoxelBase) || !ShelterEvaluator.IsFiniteVec3D(hit.Position)
                    || !IsCeilingNormal(hit.HkHitInfo.Normal, latchedUp))
                    continue;
                float altRel = (float)(Vector3D.Dot(hit.Position - latchedCenter, latchedUp) - latchedRefR);
                if (!float.IsNaN(altRel) && !float.IsInfinity(altRel) && altRel > bestAlt)
                    bestAlt = altRel;
            }

            return bestAlt;
        }
#endif
    }
}
