#if !WEATHER_NO_GAME
using System;
using System.Collections.Generic;
using Sandbox;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Game-thread 10 Hz pruning discovery + 60 Hz per-frame kinematics polling for client-only
    /// BT-11 Part 1 sonic booms and transonic condensation collars. Zero steady-state allocations;
    /// completely disabled on dedicated servers.
    /// </summary>
    public sealed class AeroAcousticsController : IDisposable
    {
        /// <summary>Workshop 3834249837 parity: 5 km craft scan radius (matches the VeryFar boom bank reach).</summary>
        public const double ScanRadiusM = SonicBoomCore.MaxAcousticRangeM;
        /// <summary>Tiny debris (fewer blocks) is never tracked unless the local observer is aboard it.</summary>
        public const int MinTrackedBlocks = 5;

        struct MutedThrust
        {
            public long GridId;
            public MyThrust Thrust;
            public float OriginalVolume;
        }

        readonly SonicBoomCore _core = new SonicBoomCore();
        readonly List<MyEntity> _entityScratch = new List<MyEntity>(64);
        readonly MyCubeGrid[] _trackedGrids = new MyCubeGrid[SonicBoomCore.MaxTrackedCrafts];
        readonly bool[] _trackedOnboard = new bool[SonicBoomCore.MaxTrackedCrafts];
        readonly float[] _trackedMass = new float[SonicBoomCore.MaxTrackedCrafts];
        readonly CraftKinematicsSample[] _samples = new CraftKinematicsSample[SonicBoomCore.MaxTrackedCrafts];
        readonly List<MutedThrust> _muted = new List<MutedThrust>(64);
        readonly HashSet<MyThrust> _mutedSet = new HashSet<MyThrust>();
        int _trackedCount;
        int _sampleCount;
        double _scanAge = 0.1;
        bool _disposed;

        public SonicBoomCore Core { get { return _core; } }
        static bool IsDedicated { get { return Sync.IsDedicated || MySandboxGame.IsDedicated; } }

        public SonicBoomCore Update(double dt, Vector3D cameraPos, Vector3 cameraVel, Vector3 planetUp,
            float refMach1Mps, float moistureBoost01, bool enableSonic, bool enablePlasma, bool enableApproachSilence = false)
        {
            if (_disposed || IsDedicated || !(enableSonic || enablePlasma))
            {
                if (_core.CollarCount != 0 || _core.AudioEventCount != 0 || _trackedCount != 0 || _sampleCount != 0
                    || _core.PreviewActive || _core.PlasmaPreviewActive || _muted.Count != 0)
                    ResetSession();
                return _core;
            }

            bool scanTick = false;
            _scanAge += Math.Max(0.0, Math.Min(0.2, dt));
            if (_scanAge >= 0.1)
            {
                _scanAge = 0.0;
                scanTick = true;
                DiscoverFastGrids(cameraPos, refMach1Mps);
            }

            PollTrackedKinematics();
            _core.ApproachSilenceEnabled = enableApproachSilence && enableSonic;
            _core.Update(dt, cameraPos, cameraVel, refMach1Mps, moistureBoost01, _samples, _sampleCount, enableSonic, enablePlasma);
            ApplyApproachSilence(_core.ApproachSilenceEnabled, scanTick);
            return _core;
        }

        static MyCubeGrid ResolveControlledGrid()
        {
            try
            {
                MySession session = MySession.Static;
                if (session == null) return null;
                var ctrl = session.ControlledEntity;
                if (ctrl == null) return null;
                MyCubeBlock block = ctrl as MyCubeBlock;
                if (block != null && block.CubeGrid != null)
                    return block.CubeGrid;
                MyEntity ent = ctrl.Entity as MyEntity;
                if (ent != null)
                {
                    MyCubeBlock entBlock = ent as MyCubeBlock;
                    if (entBlock != null && entBlock.CubeGrid != null)
                        return entBlock.CubeGrid;
                    return ent.GetTopMostParent() as MyCubeGrid;
                }
            }
            catch
            {
            }
            return null;
        }

        static long ResolveControlledGridId()
        {
            MyCubeGrid grid = ResolveControlledGrid();
            return grid != null ? grid.EntityId : 0L;
        }

        void DiscoverFastGrids(Vector3D cameraPos, float refMach1Mps)
        {
            _trackedCount = 0;
            try
            {
                float clampedMach1 = Math.Max(SonicBoomCore.MinMach1Mps, Math.Min(SonicBoomCore.MaxMach1Mps,
                    float.IsNaN(refMach1Mps) ? SonicBoomCore.DefaultMach1Mps : refMach1Mps));
                float ownMin = Math.Min(45f, clampedMach1 * 0.45f);
                float extMin = Math.Min(65f, clampedMach1 * 0.55f);
                float ownMinSq = ownMin * ownMin;
                float extMinSq = extMin * extMin;

                MyCubeGrid controlled = ResolveControlledGrid();
                long controlledId = controlled != null ? controlled.EntityId : 0L;
                var groups = MyCubeGridGroups.Static != null ? MyCubeGridGroups.Static.Physical : null;
                var controlledGroup = (groups != null && controlled != null) ? groups.GetGroup(controlled) : null;

                var sphere = new BoundingSphereD(cameraPos, ScanRadiusM);
                _entityScratch.Clear();
                MyGamePruningStructure.GetAllTopMostEntitiesInSphere(ref sphere, _entityScratch, MyEntityQueryType.Dynamic);
                for (int i = 0; i < _entityScratch.Count && _trackedCount < _trackedGrids.Length; i++)
                {
                    MyCubeGrid grid = _entityScratch[i] as MyCubeGrid;
                    if (grid == null || !grid.InScene || grid.IsStatic || grid.Closed || grid.MarkedForClose
                        || grid.Physics == null || grid.PositionComp == null) continue;
                    Vector3 velocity = grid.Physics.LinearVelocity;
                    bool own = grid.EntityId == controlledId;
                    var group = groups != null ? groups.GetGroup(grid) : null;
                    // Connected physical group: pilots on docked/sub-grid cockpits are onboard the whole ship.
                    bool onboard = own || (controlledGroup != null && ReferenceEquals(group, controlledGroup));
                    if (!onboard && grid.BlocksCount < MinTrackedBlocks) continue;
                    // Scale discovery speed floor with SonicMach1Mps so /rw mach 60..73 still tracks fast ships cleanly.
                    if (velocity.LengthSquared() < (onboard ? ownMinSq : extMinSq)) continue;

                    float mass = 0f;
                    if (group != null)
                    {
                        foreach (var node in group.Nodes)
                        {
                            MyCubeGrid member = node.NodeData;
                            if (member != null && member.Physics != null) mass += member.Physics.Mass;
                        }
                    }
                    else mass = grid.Physics.Mass;

                    _trackedOnboard[_trackedCount] = onboard;
                    _trackedMass[_trackedCount] = mass;
                    _trackedGrids[_trackedCount++] = grid;
                }
            }
            catch
            {
                _trackedCount = 0;
            }
            finally
            {
                _entityScratch.Clear();
            }
        }

        void PollTrackedKinematics()
        {
            _sampleCount = 0;
            if (_trackedCount <= 0)
                return;

            long controlledId = ResolveControlledGridId();
            float smallMax = 0f, largeMax = 0f;
            try
            {
                MyEnvironmentDefinition env = MyDefinitionManager.Static != null ? MyDefinitionManager.Static.EnvironmentDefinition : null;
                if (env != null)
                {
                    smallMax = env.SmallShipMaxSpeed;
                    largeMax = env.LargeShipMaxSpeed;
                }
            }
            catch
            {
            }
            for (int i = 0; i < _trackedCount && _sampleCount < _samples.Length; i++)
            {
                MyCubeGrid grid = _trackedGrids[i];
                if (grid == null || !grid.InScene || grid.IsStatic || grid.Closed || grid.MarkedForClose
                    || grid.Physics == null || grid.PositionComp == null)
                {
                    _trackedGrids[i] = null;
                    continue;
                }

                BoundingSphereD worldVol = grid.PositionComp.WorldVolume;
                Vector3D position = worldVol.Radius > 0.1 ? worldVol.Center : grid.PositionComp.GetPosition();
                Vector3 velocity = grid.Physics.LinearVelocity;
                float density, altitude, atmoThickness;
                Vector3 planetUp;
                SamplePlanet(position, out density, out altitude, out planetUp, out atmoThickness);
                bool isLarge = grid.GridSizeEnum == VRage.Game.MyCubeSize.Large;
                _samples[_sampleCount++] = new CraftKinematicsSample
                {
                    EntityId = grid.EntityId,
                    Position = position,
                    Velocity = velocity,
                    RadiusM = (float)worldVol.Radius,
                    AirDensity = density,
                    AltitudeAboveGroundM = altitude,
                    IsControlledByLocalPlayer = (grid.EntityId == controlledId),
                    IsLargeGrid = isLarge,
                    MaxSpeedMps = isLarge ? largeMax : smallMax,
                    PlanetUp = planetUp,
                    AtmoThicknessM = atmoThickness,
                    MassKg = _trackedMass[i],
                    IsOnboard = _trackedOnboard[i]
                };
            }
        }

        static void SamplePlanet(Vector3D position, out float density, out float altitude, out Vector3 planetUp, out float atmoThicknessM)
        {
            density = 0f;
            altitude = 0f;
            planetUp = Vector3.Zero;
            atmoThicknessM = 2000f;
            List<MyPlanet> planets = MyPlanets.GetPlanets();
            if (planets == null) return;
            MyPlanet nearest = null;
            double closest = double.PositiveInfinity;
            for (int i = 0; i < planets.Count; i++)
            {
                MyPlanet p = planets[i];
                if (p == null || !p.InScene || p.Closed || p.MarkedForClose || p.PositionComp == null) continue;
                double height = (position - p.PositionComp.GetPosition()).Length() - p.AverageRadius;
                if (height < closest) { closest = height; nearest = p; }
            }
            if (nearest == null) return;
            altitude = (float)Math.Max(0.0, closest);
            density = nearest.GetAirDensity(position);
            Vector3D fromCenter = position - nearest.PositionComp.GetPosition();
            double len = fromCenter.Length();
            if (len > 1.0) planetUp = new Vector3((float)(fromCenter.X / len), (float)(fromCenter.Y / len), (float)(fromCenter.Z / len));
            atmoThicknessM = Math.Max(2000f, nearest.AtmosphereRadius - nearest.AverageRadius);
        }

        // ---- Supersonic approach silence (reversible, fail-closed) ----------------------------------------------------------------

        void ApplyApproachSilence(bool enabled, bool scanTick)
        {
            if (!enabled || _core.SilencedCount == 0)
            {
                RestoreAllMuted();
                return;
            }

            // Restore thrusters of grids that are no longer silenced (boom arrived, slowed subsonic, left range) or closed.
            for (int i = _muted.Count - 1; i >= 0; i--)
            {
                MutedThrust m = _muted[i];
                bool keep = m.Thrust != null && !m.Thrust.Closed && !m.Thrust.MarkedForClose && IsSilencedId(m.GridId);
                if (!keep) RestoreAt(i);
            }

            if (scanTick)
            {
                for (int k = 0; k < _core.SilencedCount; k++)
                {
                    long id = _core.SilencedEntityIds[k];
                    for (int g = 0; g < _trackedCount; g++)
                    {
                        MyCubeGrid grid = _trackedGrids[g];
                        if (grid != null && grid.EntityId == id) MuteGridThrusters(grid);
                    }
                }
            }

            // Re-assert silence every frame so other emitter fade logic cannot lift it.
            for (int i = 0; i < _muted.Count; i++)
            {
                try
                {
                    MyEntity3DSoundEmitter emitter = _muted[i].Thrust.SoundEmitter;
                    if (emitter != null && emitter.VolumeMultiplier != 0f) emitter.VolumeMultiplier = 0f;
                }
                catch
                {
                }
            }
        }

        bool IsSilencedId(long id)
        {
            for (int k = 0; k < _core.SilencedCount; k++)
                if (_core.SilencedEntityIds[k] == id) return true;
            return false;
        }

        void MuteGridThrusters(MyCubeGrid grid)
        {
            try
            {
                foreach (MyThrust thrust in grid.GetFatBlocks<MyThrust>())
                {
                    if (thrust == null || thrust.Closed || thrust.MarkedForClose || _mutedSet.Contains(thrust)) continue;
                    MyEntity3DSoundEmitter emitter = thrust.SoundEmitter;
                    if (emitter == null) continue;
                    float original = emitter.VolumeMultiplier;
                    // An emitter already at 0 belongs to another silencing system; never touch (and later "restore") it.
                    if (!(original > 0.0001f)) continue;
                    emitter.VolumeMultiplier = 0f;
                    _muted.Add(new MutedThrust { GridId = grid.EntityId, Thrust = thrust, OriginalVolume = original });
                    _mutedSet.Add(thrust);
                }
            }
            catch
            {
            }
        }

        void RestoreAt(int index)
        {
            MutedThrust m = _muted[index];
            int last = _muted.Count - 1;
            _muted[index] = _muted[last];
            _muted.RemoveAt(last);
            if (m.Thrust == null) return;
            _mutedSet.Remove(m.Thrust);
            try
            {
                if (m.Thrust.Closed || m.Thrust.MarkedForClose) return;
                MyEntity3DSoundEmitter emitter = m.Thrust.SoundEmitter;
                if (emitter != null) emitter.VolumeMultiplier = m.OriginalVolume;
            }
            catch
            {
            }
        }

        void RestoreAllMuted()
        {
            for (int i = _muted.Count - 1; i >= 0; i--)
                RestoreAt(i);
            _mutedSet.Clear();
        }

        // ---------------------------------------------------------------------------------------------------------------------------

        public void TriggerPreview(Vector3D cameraPos, Vector3 cameraForward, Vector3 planetUp,
            float airDensity, float refMach1Mps)
        {
            if (_disposed || IsDedicated) return;
            _core.TriggerPreview(cameraPos, cameraForward, planetUp, airDensity, refMach1Mps);
        }

        public void TriggerPlasmaPreview(Vector3D cameraPos, Vector3 cameraForward, Vector3 planetUp, float airDensity)
        {
            if (_disposed || IsDedicated) return;
            _core.TriggerPlasmaPreview(cameraPos, cameraForward, planetUp, airDensity);
        }

        public void ResetSession()
        {
            RestoreAllMuted();
            _core.Clear();
            Array.Clear(_trackedGrids, 0, _trackedGrids.Length);
            _trackedCount = 0;
            _sampleCount = 0;
            _scanAge = 0.1;
            _entityScratch.Clear();
        }

        public void Dispose()
        {
            if (_disposed) return;
            ResetSession();
            _disposed = true;
        }
    }
}
#endif
