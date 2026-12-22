using System;
using System.Runtime.InteropServices;
using VRageMath;

namespace Revale.Weather
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SkyCloudOctaCbData
    {
        public const int CbByteSize = 8 * 16;
        public CbFloat4 PlanetUp, SunDir, SunIrradiance, PlanetCtrCamRel, CloudShellParams;
        public float CloudCoverage, CloudDriftTheta, InAtmo, HasSkyboxCube;
        public float HasWeatherMap, DayWeight, HorizonGlow, Padding;
        public CbFloat4 CloudTint;
    }

    public static class SkyCloudOctaMath
    {
        public const int Width = 256;
        public const int Height = 256;
        public const int MipLevels = 4;   // 256→128→64→32; hardware mip chain for rough-water reflection sampling (v0.5.24)
        public const int MetadataFloatCount = 8;

        static float SignNotZero(float x) { return x < 0f ? -1f : 1f; }

        public static Vector2 OctaEncode(Vector3 dir)
        {
            float l1 = Math.Abs(dir.X) + Math.Abs(dir.Y) + Math.Abs(dir.Z);
            if (!(l1 > 0f)) return new Vector2(0.5f, 0.5f);
            float x = dir.X / l1, z = dir.Z / l1;
            if (dir.Y < 0f)
            {
                float foldedX = (1f - Math.Abs(z)) * SignNotZero(x);
                z = (1f - Math.Abs(x)) * SignNotZero(z);
                x = foldedX;
            }
            return new Vector2(x * 0.5f + 0.5f, z * 0.5f + 0.5f);
        }

        public static Vector3 OctaDecode(Vector2 uv)
        {
            float x = uv.X * 2f - 1f, z = uv.Y * 2f - 1f;
            float y = 1f - Math.Abs(x) - Math.Abs(z);
            if (y < 0f)
            {
                float foldedX = (1f - Math.Abs(z)) * SignNotZero(x);
                z = (1f - Math.Abs(x)) * SignNotZero(z);
                x = foldedX;
            }
            return SafeNormal(new Vector3(x, y, z), Vector3.Up);
        }

        internal static Vector3 SafeNormal(Vector3 v, Vector3 fallback)
        {
            float lenSq = v.LengthSquared();
            return lenSq > 1e-6f && !float.IsInfinity(lenSq) ? v * (1f / (float)Math.Sqrt(lenSq)) : fallback;
        }

        internal static float SmoothStep(float lo, float hi, float x)
        {
            float t = Math.Max(0f, Math.Min(1f, (x - lo) / (hi - lo)));
            return t * t * (3f - 2f * t);
        }

        static float SanitizeFinite(float v, float fallback)
        {
            return (float.IsNaN(v) || float.IsInfinity(v)) ? fallback : v;
        }

        public static float ComputeEffectiveOctaCoverage(WeatherFrameSnapshot snap, float bias, bool cloudsEnabled)
        {
            if (snap == null || !snap.HasPlanet || !cloudsEnabled)
                return 0f;
            float cov = Math.Max(0f, SanitizeFinite(snap.CloudBaseCoverage, 0f) + SanitizeFinite(bias, 0f));
            if (snap.EffectiveArchetype != WeatherArchetype.Clear
                && snap.EffectiveArchetype != WeatherArchetype.WindOnly && snap.SmoothedIntensity > 0.01f)
            {
                bool heavy = snap.EffectiveArchetype == WeatherArchetype.Thunderstorm
                    || snap.EffectiveArchetype == WeatherArchetype.Blizzard
                    || snap.EffectiveArchetype == WeatherArchetype.Sandstorm
                    || snap.EffectiveArchetype == WeatherArchetype.ElectricStorm;
                cov = Math.Max(cov, Math.Min(1f, SanitizeFinite(snap.SmoothedIntensity, 0f)) * (heavy ? 0.88f : 0.72f));
            }
            if (snap.StormSpheres != null)
            {
                int count = Math.Min(snap.StormSphereCount, snap.StormSpheres.Length);
                for (int i = 0; i < count; i++)
                {
                    StormSphereData storm = snap.StormSpheres[i];
                    if (storm.Radius <= 0f || float.IsNaN(storm.Radius) || float.IsInfinity(storm.Radius))
                        continue;
                    double distance = Vector3D.Distance(snap.CameraPos, storm.Center);
                    if (distance < storm.Radius)
                        cov = Math.Max(cov, 0.88f * Math.Min(1f, SanitizeFinite(storm.Intensity, 0f))
                            * (float)(1.0 - distance / storm.Radius));
                }
            }
            return Math.Min(1f, cov);
        }
    }
}
