using System;
using System.Collections.Generic;

namespace Revale.Weather
{
    /// <summary>
    /// Route 7B: publishes the nearest live weather fronts / storm spheres as an immutable BCL-only
    /// object[4] packet under AppDomain key "Rev.Weather.Fronts.v1":
    /// [0] long[3] { planetEntityId, revision, updatedUtcTicks };
    /// [1] double[count*4] { centerX, centerY, centerZ, radiusMeters };
    /// [2] float[count*4] { intensity01, tintR, tintG, tintB };
    /// [3] int[count*2] { archetypeInt, formationKindInt }.  0 &lt;= count &lt;= 8.
    /// Game thread only. Allocation-free unless a packet is actually published.
    /// Readers are lock-free and may retain any previous packet indefinitely. Only unchanged
    /// or throttled ticks can be allocation-free; never recycle the arrays of a published revision.
    /// </summary>
    public static class DiscoverseWeatherFrontPublisher
    {
        public const string AppDomainKey = "Rev.Weather.Fronts.v1";
        public const int MaxFronts = 8;

        const long MinIntervalTicks = TimeSpan.TicksPerMillisecond * 500;   // ~2 Hz
        const double CenterEpsilonMeters = 25.0;
        const double RadiusEpsilonMeters = 25.0;
        const float IntensityEpsilon = 0.02f;

        static readonly object PublishLock = string.Intern(AppDomainKey);
        static readonly double[] _geo = new double[MaxFronts * 4];
        static readonly float[] _vis = new float[MaxFronts * 4];
        static readonly int[] _kind = new int[MaxFronts * 2];

        static readonly double[] _pubGeo = new double[MaxFronts * 4];
        static readonly float[] _pubVis = new float[MaxFronts * 4];
        static readonly int[] _pubKind = new int[MaxFronts * 2];

        static bool _hasPublished;
        static long _pubPlanet;
        static int _pubCount;
        static long _pubTicks;
        static long _revision;

        public static long Revision { get { return _revision; } }

        public static void Publish(long planetEntityId, List<CloudFrontData> packedFronts, List<StormSphereData> packedSpheres)
        {
            PublishAt(planetEntityId, packedFronts, packedSpheres, DateTime.UtcNow.Ticks);
        }

        public static void PublishAt(long planetEntityId, List<CloudFrontData> packedFronts, List<StormSphereData> packedSpheres, long nowUtcTicks)
        {
            if (planetEntityId == 0L)
            {
                Clear();
                return;
            }

            int count = 0;
            if (packedFronts != null && packedFronts.Count > 0)
            {
                for (int i = 0; i < packedFronts.Count && count < MaxFronts; i++)
                {
                    CloudFrontData f = packedFronts[i];
                    if (TryFill(count, f.Center.X, f.Center.Y, f.Center.Z, f.Radius, f.Intensity,
                        f.Tint.X, f.Tint.Y, f.Tint.Z, (int)f.Archetype, (int)f.FormationKind))
                    {
                        count++;
                    }
                }
            }
            else if (packedSpheres != null && packedSpheres.Count > 0)
            {
                for (int i = 0; i < packedSpheres.Count && count < MaxFronts; i++)
                {
                    StormSphereData s = packedSpheres[i];
                    if (TryFill(count, s.Center.X, s.Center.Y, s.Center.Z, s.Radius, s.Intensity,
                        s.FogColor.X, s.FogColor.Y, s.FogColor.Z, (int)s.Archetype,
                        (int)CloudField.GetFormationKind(s.Archetype)))
                    {
                        count++;
                    }
                }
            }

            if (_hasPublished)
            {
                long elapsed = nowUtcTicks - _pubTicks;
                bool structural = planetEntityId != _pubPlanet || count != _pubCount;
                if (!structural)
                {
                    if (!Differs(count))
                        return;
                    if (elapsed >= 0 && elapsed < MinIntervalTicks)
                        return;
                }
            }

            var geo = count == 0 ? Array.Empty<double>() : new double[count * 4];
            var vis = count == 0 ? Array.Empty<float>() : new float[count * 4];
            var kind = count == 0 ? Array.Empty<int>() : new int[count * 2];
            Array.Copy(_geo, geo, geo.Length);
            Array.Copy(_vis, vis, vis.Length);
            Array.Copy(_kind, kind, kind.Length);

            _revision++;
            var packet = new object[]
            {
                new long[] { planetEntityId, _revision, nowUtcTicks },
                geo,
                vis,
                kind,
            };
            lock (PublishLock)
                AppDomain.CurrentDomain.SetData(AppDomainKey, packet);

            Array.Copy(_geo, _pubGeo, geo.Length);
            Array.Copy(_vis, _pubVis, vis.Length);
            Array.Copy(_kind, _pubKind, kind.Length);
            _hasPublished = true;
            _pubPlanet = planetEntityId;
            _pubCount = count;
            _pubTicks = nowUtcTicks;
        }

        public static void Clear()
        {
            if (_hasPublished)
            {
                lock (PublishLock)
                    AppDomain.CurrentDomain.SetData(AppDomainKey, null);
            }
            _hasPublished = false;
            _pubPlanet = 0L;
            _pubCount = 0;
            _pubTicks = 0L;
        }

        static bool TryFill(int i, double cx, double cy, double cz, float radius, float intensity,
            float tr, float tg, float tb, int archetype, int formation)
        {
            if (double.IsNaN(cx) || double.IsInfinity(cx) ||
                double.IsNaN(cy) || double.IsInfinity(cy) ||
                double.IsNaN(cz) || double.IsInfinity(cz) ||
                float.IsNaN(radius) || float.IsInfinity(radius) || radius <= 0f)
            {
                return false;
            }

            int g = i * 4;
            _geo[g] = cx;
            _geo[g + 1] = cy;
            _geo[g + 2] = cz;
            _geo[g + 3] = radius;
            _vis[g] = ClampUnit(intensity);
            _vis[g + 1] = ClampUnit(tr);
            _vis[g + 2] = ClampUnit(tg);
            _vis[g + 3] = ClampUnit(tb);
            _kind[i * 2] = archetype < 0 ? 0 : (archetype > 12 ? 12 : archetype);
            _kind[i * 2 + 1] = formation < 0 ? 0 : (formation > 7 ? 7 : formation);
            return true;
        }

        static float ClampUnit(float v)
        {
            if (float.IsNaN(v) || float.IsInfinity(v) || v <= 0f)
                return 0f;
            return v >= 1f ? 1f : v;
        }

        static bool Differs(int count)
        {
            for (int i = 0; i < count; i++)
            {
                int g = i * 4;
                if (Math.Abs(_geo[g] - _pubGeo[g]) > CenterEpsilonMeters ||
                    Math.Abs(_geo[g + 1] - _pubGeo[g + 1]) > CenterEpsilonMeters ||
                    Math.Abs(_geo[g + 2] - _pubGeo[g + 2]) > CenterEpsilonMeters ||
                    Math.Abs(_geo[g + 3] - _pubGeo[g + 3]) > RadiusEpsilonMeters ||
                    Math.Abs(_vis[g] - _pubVis[g]) > IntensityEpsilon ||
                    _kind[i * 2] != _pubKind[i * 2] ||
                    _kind[i * 2 + 1] != _pubKind[i * 2 + 1])
                    return true;
            }
            return false;
        }
    }
}
