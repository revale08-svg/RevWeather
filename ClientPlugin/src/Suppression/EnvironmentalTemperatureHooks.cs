using System;

#if !WEATHER_NO_GAME
using System.Reflection;
using Sandbox.Definitions;
using Sandbox.Engine.Voxels;
using VRage.Voxels;
using HarmonyLib;
using Sandbox.Game.Entities;
using Sandbox.Game.SessionComponents;
using VRageMath;
#endif

namespace Revale.Weather
{
    /// <summary>Server- and client-safe outside-air temperature adjustment; no render or camera dependency.</summary>
    public static class EnvironmentalTemperatureHooks
    {
        public static volatile bool Enabled;
#if !WEATHER_NO_GAME
        static MethodInfo _target;
        static MethodInfo _postfix;
        static Harmony _owner;
        [ThreadStatic] static MyStorageData _materialScratch;
        [ThreadStatic] static float[] _seaScratch;

        public static void SetEnabled(bool enabled) { Enabled = enabled && _owner != null; }

        public static void Install(Harmony harmony, Action<string> log)
        {
            if (harmony == null || _owner != null) return;
            MethodInfo target = typeof(MySectorWeatherComponent).GetMethod("GetTemperatureInPoint",
                BindingFlags.Public | BindingFlags.Static, null, new[] { typeof(Vector3D) }, null);
            MethodInfo postfix = typeof(EnvironmentalTemperatureHooks).GetMethod(nameof(Postfix),
                BindingFlags.Static | BindingFlags.NonPublic);
            if (target == null || postfix == null || target.ReturnType != typeof(float)
                || target.GetParameters()[0].Name != "worldPoint")
            {
                if (log != null) log("[EnvironmentalTemperatureHooks] SE 1.211 temperature signature mismatch; vanilla retained.");
                return;
            }
            try
            {
                harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                _target = target;
                _postfix = postfix;
                _owner = harmony;
            }
            catch (Exception ex)
            {
                if (log != null) log("[EnvironmentalTemperatureHooks] Patch failed: " + ex.Message);
            }
        }

        public static void Uninstall()
        {
            Enabled = false;
            if (_owner != null && _target != null && _postfix != null)
                try { _owner.Unpatch(_target, _postfix); } catch { }
            _owner = null;
            _target = null;
            _postfix = null;
        }

        static void Postfix(Vector3D worldPoint, ref float __result)
        {
            if (!Enabled || !(__result > 0f)) return;
            try
            {
                MyPlanet planet = MyGamePruningStructure.GetClosestPlanet(worldPoint);
                if (planet == null || !planet.InScene || planet.Closed || planet.MarkedForClose) return;
                Vector3D rel = worldPoint - planet.PositionComp.GetPosition();
                double dist = rel.Length();
                if (dist < 100.0) return;
                double refRadius = planet.AverageRadius;
                bool hasOcean = false;
                float seaRadius, amp, sea;
                float[] scratch = OceanShoreState.MetaReader == null ? null
                    : (_seaScratch ?? (_seaScratch = new float[OceanShoreState.MetaLength]));
                if (OceanShoreState.TryRead(planet.EntityId, scratch, out seaRadius, out amp, out sea))
                {
                    float valid = WeatherSphereReader.ResolveEffectiveSeaRadius(seaRadius, refRadius, planet.AtmosphereRadius);
                    if (valid > 100f) { refRadius = valid; hasOcean = true; }
                }
                float depth = hasOcean ? (float)Math.Max(0.0, refRadius - dist) : 0f;
                if (dist < planet.MinimumRadius - 15.0 && !hasOcean) return;
                float alt = (float)(dist - refRadius);
                float hill = (float)Math.Max(1000.0, planet.MaximumRadius - planet.MinimumRadius);
                float lat = (float)Math.Abs(Vector3D.Dot(rel / dist, planet.WorldMatrix.Up));
                bool snow = false;
                try
                {
                    Vector3D surface = planet.GetClosestSurfacePointGlobal(worldPoint);
                    if (Vector3D.DistanceSquared(worldPoint, surface) <= 625.0
                        && planet.Storage != null && MyDefinitionManager.Static != null)
                    {
                        MyStorageData sample = _materialScratch;
                        if (sample == null)
                        {
                            sample = new MyStorageData();
                            sample.Resize(Vector3I.One);
                            _materialScratch = sample;
                        }
                        byte index = ReadVoxelMaterialAt(planet, sample, surface);
                        if (index == byte.MaxValue)
                            index = ReadVoxelMaterialAt(planet, sample, surface - (rel / dist));
                        if (index != byte.MaxValue)
                        {
                            var material = MyDefinitionManager.Static.GetVoxelMaterialDefinition(index);
                            snow = material != null && EnvironmentalTemperatureCore.IsSnowOrIceMaterialName(material.Id.SubtypeName);
                        }
                    }
                }
                catch { /* Unloaded voxels: no surface bonus. */ }
                __result = EnvironmentalTemperatureCore.ComputeAdjustedTemperature(__result, alt, hill,
                    planet.GetAirDensity(worldPoint), lat, snow, depth, Enabled);
            }
            catch { /* Never interrupt Keen's weather/character update. */ }
        }

        static byte ReadVoxelMaterialAt(MyPlanet planet, MyStorageData sample, Vector3D worldPos)
        {
            Vector3 local;
            MyVoxelCoordSystems.WorldPositionToLocalPosition(worldPos,
                planet.PositionComp.WorldMatrixRef, planet.PositionComp.WorldMatrixInvScaled,
                planet.SizeInMetresHalf, out local);
            Vector3I coords = Vector3D.Floor((Vector3D)local) + planet.StorageMin;
            planet.Storage.ReadRange(sample, MyStorageDataTypeFlags.Material, 0, coords, coords);
            return sample.Material(0);
        }
#else
        public static void SetEnabled(bool enabled) { Enabled = enabled; }
#endif
    }
}
