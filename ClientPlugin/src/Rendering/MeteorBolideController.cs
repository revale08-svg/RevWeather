#if !WEATHER_NO_GAME
using System;
using System.Collections.Generic;
using Sandbox;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.Lights;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using VRage.Game.Entity;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Live bridge between SE 1.211 falling <see cref="MyMeteor"/> entities and <see cref="MeteorBolideCore"/>:
    /// tracks meteors via MyEntities.OnEntityAdd / OnEntityRemove (thread-safe list, one-time scan on attach), samples
    /// planetary air density (zero-alloc MyPlanets.GetPlanets() scan) and drives a small pool of real MyLight instances
    /// ("RevaleMeteorBolide") that illuminate the landscape. Disabled on dedicated servers. Game thread only except the
    /// two entity event handlers (guarded by a lock).
    /// </summary>
    public sealed class MeteorBolideController : IDisposable
    {
        public const int MaxActiveLights = 6;
        internal const string LightDebugName = "RevaleMeteorBolide";

        readonly MeteorBolideCore _core = new MeteorBolideCore();
        readonly object _gate = new object();
        readonly List<MyMeteor> _meteors = new List<MyMeteor>(16);
        readonly MeteorSampleInput[] _samples = new MeteorSampleInput[MeteorBolideCore.MaxTrackedMeteors];
        readonly MyLight[] _lights = new MyLight[MaxActiveLights];

        bool _attached;
        bool _disposed;
        bool _coreIdle = true;

        public MeteorBolideCore Core { get { return _core; } }

        public static bool IsDedicatedHost
        {
            get { return Sync.IsDedicated || MySandboxGame.IsDedicated; }
        }

        /// <summary>One-time scan of live entities, then subscribe to add/remove events.</summary>
        public void AttachSession()
        {
            if (_disposed || _attached || IsDedicatedHost)
                return;

            try
            {
                lock (_gate)
                {
                    _meteors.Clear();
                    var all = MyEntities.GetEntities();
                    if (all != null)
                    {
                        foreach (MyEntity e in all)
                        {
                            var m = e as MyMeteor;
                            if (m != null && !m.Closed)
                                _meteors.Add(m);
                        }
                    }
                }
                MyEntities.OnEntityAdd += OnEntityAdd;
                MyEntities.OnEntityRemove += OnEntityRemove;
                _attached = true;
            }
            catch
            {
                _attached = false;
            }
        }

        public void DetachSession()
        {
            if (_attached)
            {
                try { MyEntities.OnEntityAdd -= OnEntityAdd; } catch { }
                try { MyEntities.OnEntityRemove -= OnEntityRemove; } catch { }
                _attached = false;
            }
            lock (_gate)
            {
                _meteors.Clear();
            }
            ReleaseAllLights();
            _core.Clear();
            _coreIdle = true;
        }

        void OnEntityAdd(MyEntity entity)
        {
            var m = entity as MyMeteor;
            if (m == null)
                return;
            lock (_gate)
            {
                if (!_meteors.Contains(m))
                    _meteors.Add(m);
            }
        }

        void OnEntityRemove(MyEntity entity)
        {
            var m = entity as MyMeteor;
            if (m == null)
                return;
            lock (_gate)
            {
                _meteors.Remove(m);
            }
        }

        /// <summary>
        /// Advances the simulation and syncs the MyLight pool. Returns the core (always non-null); when disabled or on a
        /// dedicated server the core is idle/cleared and every pooled light is released.
        /// </summary>
        public MeteorBolideCore Update(double dt, Vector3D cameraPos, Vector3 planetUp, bool enabled)
        {
            if (_disposed || !enabled || IsDedicatedHost)
            {
                if (!_coreIdle)
                {
                    ReleaseAllLights();
                    _core.Clear();
                    _coreIdle = true;
                }
                return _core;
            }

            _coreIdle = false;
            int n = SampleMeteors();
            _core.Update(dt, cameraPos, planetUp, _samples, n);
            SyncLights();
            return _core;
        }

        /// <summary>Visual-only descending bolide ~1.4 km ahead of the camera (no MyMeteor entity, no damage).</summary>
        public void TriggerPreviewBolide(Vector3D cameraPos, Vector3 cameraForward, Vector3 planetUp, float airDensity)
        {
            if (_disposed || IsDedicatedHost)
                return;
            _core.TriggerPreview(cameraPos, cameraForward, planetUp, airDensity);
        }

        /// <summary>Air density 0..1+ at a world position from the nearest loaded planet (0 in space).</summary>
        public static float SampleAirDensity(Vector3D pos)
        {
            float density;
            float alt;
            NearestPlanetDensity(pos, out density, out alt);
            return density;
        }

        static void NearestPlanetDensity(Vector3D pos, out float airDensity, out float altitudeM)
        {
            airDensity = 0f;
            altitudeM = 0f;
            try
            {
                List<MyPlanet> planets = MyPlanets.GetPlanets();
                if (planets == null)
                    return;
                MyPlanet best = null;
                double bestAlt = double.PositiveInfinity;
                for (int i = 0; i < planets.Count; i++)
                {
                    MyPlanet p = planets[i];
                    if (p == null || p.Closed || p.MarkedForClose || p.PositionComp == null)
                        continue;
                    double alt = (pos - p.PositionComp.GetPosition()).Length() - p.AverageRadius;
                    if (alt < bestAlt)
                    {
                        bestAlt = alt;
                        best = p;
                    }
                }
                if (best == null || double.IsNaN(bestAlt) || double.IsInfinity(bestAlt))
                    return;
                altitudeM = (float)Math.Max(0.0, bestAlt);
                airDensity = best.GetAirDensity(pos);
            }
            catch
            {
                airDensity = 0f;
                altitudeM = 0f;
            }
        }

        int SampleMeteors()
        {
            int n = 0;
            lock (_gate)
            {
                for (int i = 0; i < _meteors.Count && n < _samples.Length; i++)
                {
                    MyMeteor m = _meteors[i];
                    if (m == null || m.Closed || m.MarkedForClose || m.PositionComp == null)
                        continue;

                    Vector3D pos = m.PositionComp.GetPosition();
                    float density;
                    float alt;
                    NearestPlanetDensity(pos, out density, out alt);

                    Vector3 vel = Vector3.Zero;
                    if (m.Physics != null)
                        vel = m.Physics.LinearVelocity;

                    _samples[n].EntityId = m.EntityId;
                    _samples[n].Position = pos;
                    _samples[n].Velocity = vel;
                    _samples[n].AirDensity = density;
                    _samples[n].RadiusM = (float)m.PositionComp.WorldVolume.Radius;
                    _samples[n].AltitudeAboveGroundM = alt;
                    n++;
                }
            }
            return n;
        }

        void SyncLights()
        {
            MySession session = MySession.Static;
            if (session == null || !session.Ready)
            {
                ReleaseAllLights();
                return;
            }

            int want = Math.Min(_core.LightCount, MaxActiveLights);
            for (int i = 0; i < MaxActiveLights; i++)
            {
                if (i >= want)
                {
                    ReleaseLight(i);
                    continue;
                }

                MeteorLightOutput o = _core.Lights[i];
                MyLight light = _lights[i];
                if (light == null)
                {
                    MyLight created = null;
                    try
                    {
                        created = MyLights.AddLight();
                        if (created == null)
                            continue;
                        created.Start(o.WorldPos, new Vector4(o.ColorRgb.X, o.ColorRgb.Y, o.ColorRgb.Z, 1f), o.Range, LightDebugName);
                        created.CastShadows = false;
                        created.ReflectorOn = false;
                        created.GlareOn = false;
                        created.LightOn = true;
                        created.DiffuseFactor = 3.14f;
                        created.GlossFactor = 0.85f;
                        _lights[i] = created;
                        light = created;
                    }
                    catch
                    {
                        if (created != null)
                        {
                            try { MyLights.RemoveLight(created); } catch { }
                        }
                        _lights[i] = null;
                        continue;
                    }
                }

                try
                {
                    light.Position = o.WorldPos;
                    light.Color = new Color(o.ColorRgb.X, o.ColorRgb.Y, o.ColorRgb.Z);
                    light.Range = o.Range;
                    light.Falloff = o.Falloff;
                    light.Intensity = o.Intensity;
                    light.LightOn = true;
                    light.UpdateLight();
                }
                catch
                {
                    ReleaseLight(i);
                }
            }
        }

        void ReleaseLight(int i)
        {
            MyLight light = _lights[i];
            if (light == null)
                return;
            _lights[i] = null;
            try
            {
                MyLights.RemoveLight(light);
            }
            catch
            {
            }
        }

        void ReleaseAllLights()
        {
            for (int i = 0; i < _lights.Length; i++)
                ReleaseLight(i);
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            DetachSession();
            _disposed = true;
        }
    }
}
#endif
