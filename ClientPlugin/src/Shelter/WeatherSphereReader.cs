using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using VRageMath;

#if !WEATHER_NO_GAME
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using Sandbox.Definitions;
using Sandbox.Game.Entities;
using Sandbox.Game.Entities.Planet;
using Sandbox.Game.GameSystems;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.SessionComponents;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.Game;
#endif

namespace Revale.Weather
{
    /// <summary>
    /// Reads live Space Engineers 1.211 storm spheres, lightning strikes, planet atmosphere
    /// bounds, helmet visor state, and clamped camera velocity cleanly (returning idle on
    /// dedicated servers or headless hosts). Also houses pure shelter/packing helpers.
    /// </summary>
    public sealed class WeatherSphereReader
    {
        public const int MaxPackedStormSpheres = 8;
        public const double MaxStormSphereEdgeDistanceMeters = 12000.0;
        public const float MinStormSphereIntensity = 0.05f;
        public const int MaxPackedCloudFronts = 8;
        public const double MaxCloudFrontDistanceMeters = 45000.0;
        public const float MinCloudFrontIntensity = 0.04f;
        const int TrackedStrikeCapacity = 32;

        [ThreadStatic]
        static double[] _scratchEdgeDists;
        [ThreadStatic]
        static double[] _scratchFrontDists;

        readonly AirtightRoomScanner _roomScanner = new AirtightRoomScanner();
        readonly RoofHeightScanner _roofScanner = new RoofHeightScanner();

#if !WEATHER_NO_GAME
        long _nextShelterSpikeLog;
        struct TrackedStrike
        {
            public Vector3D Position;
            public double LastSeenSec;
            public int CreationTick;
            public bool Active;
        }

        readonly StormSphereData[] _packedSpheres = new StormSphereData[MaxPackedStormSpheres];
        readonly List<StormSphereData> _rawStormSpheres = new List<StormSphereData>(32);
        readonly List<StormSphereData> _packedSphereList = new List<StormSphereData>(MaxPackedStormSpheres);
        readonly CloudFrontData[] _packedFronts = new CloudFrontData[MaxPackedCloudFronts];
        readonly List<CloudFrontData> _rawCloudFronts = new List<CloudFrontData>(32);
        readonly List<CloudFrontData> _packedFrontList = new List<CloudFrontData>(MaxPackedCloudFronts);
        readonly List<ActiveStrikeInput> _activeStrikes = new List<ActiveStrikeInput>(16);
        readonly TrackedStrike[] _trackedStrikes = new TrackedStrike[TrackedStrikeCapacity];
        readonly LocalWeatherCellData[] _localCellBuffer = new LocalWeatherCellData[16];
        int _localCellCount;

        readonly Action<string> _log;

        bool _reflectionInitialized;
        Func<MySectorWeatherComponent, List<MyObjectBuilder_WeatherPlanetData>> _getWeatherPlanetData;
        Func<MySectorWeatherComponent, IList> _getLightnings;
        Func<MySectorWeatherComponent, MyWeatherEffectDefinition> _getCurrentWeather;
        Func<MySectorWeatherComponent, float> _getWeatherIntensity;
        Func<MySectorWeatherComponent, bool> _getInsideClosedCockpit;
        Func<MySectorWeatherComponent, MyPlanet> _getClosestPlanet;
        Func<object, MyObjectBuilder_WeatherLightning> _getLightningOb;
        FieldInfo _planetAtmoRenderIdxField;

        // Zero-hard-dependency cached HopelessWater reflection (re-probed at most every 5s until found)
        bool _hwTypesFound;
        double _hwLastProbeSec = -10.0;
        PropertyInfo _hwFftLakeProp;
        PropertyInfo _hwWaterAllProp;
        FieldInfo _hwLakeCentreField;
        FieldInfo _hwLakeBodyField;
        FieldInfo _hwLakeSaltField;
        FieldInfo _hwLakeSheetField;
        FieldInfo _hwSheetGridField;
        FieldInfo _hwSheetLevelField;
        FieldInfo _hwGridR0Field;
        Func<object> _hwGetFftLake;
        Func<object> _hwGetAllLakes;
        Func<object, int> _hwGetBody;
        Func<object, bool> _hwGetSalt;
        Func<object, Vector3D> _hwGetCentre;
        Func<object, object> _hwGetSheet;
        Func<object, object> _hwGetGrid;
        Func<object, double> _hwGetR0;
        Func<object, double> _hwGetLevel;
        double _hwSeaCacheValue;
        double _hwSeaCacheSec = double.NegativeInfinity;
        long _hwSeaCachePlanetId;
        readonly float[] _shoreBusScratch = new float[OceanShoreState.SwashMetaLength];
        bool _shoreBusValid;
        float _shoreBusAmp;
        float _shoreBusSea;
        bool _shoreBusHasSwash;
        float _shoreBusSwashPhase01;
        // 2026-12-26: Tidewright publishes from the render thread, this reads on the game thread. One late frame used to turn the wet sand to the
        // wind's own wider band, or off altogether, for a single tick: the last good row is held for a moment, its waves running on.
        long _shoreHoldPlanetId;
        double _shoreHoldSec = double.NegativeInfinity;
        float _shoreHoldSeaR, _shoreHoldAmp, _shoreHoldSea, _shoreHoldPhase01, _shoreHoldOmega;
        bool _shoreHoldHasSwash;
        double _hwSeaGoodSec = double.NegativeInfinity;
        long _loggedSeaPlanetId;
        Func<object, int> _planetAtmoRenderIdxGetter;
        FieldInfo _planetAtmoRenderIdxGetterField;

        // Wave 1 orographic elevation cube (once per cloud-planet change, game thread)
        readonly OrographicTerrainMap _terrainMap = new OrographicTerrainMap();

        object _lastSession;
        Vector3D _prevCamPos;
        bool _hasPrevCamPos;
        double _totalReadSec;
        int _nextStrikeSequence = 1;
        Vector3 _basisUp = Vector3.Up;
        Vector3 _basisE1 = Vector3.Right;
        Vector3 _basisE2 = Vector3.Backward;

        public WeatherSphereReader(Action<string> log = null)
        {
            _log = log;
        }
#else
        public WeatherSphereReader(Action<string> log = null)
        {
        }
#endif

        public AirtightRoomScanner RoomScanner { get { return _roomScanner; } }
        public RoofHeightScanner RoofScanner { get { return _roofScanner; } }
        public RoomMaskSnapshot CurrentRoomMask { get { return _roomScanner.Snapshot; } }
        public RoofHeightSnapshot CurrentRoof { get { return _roofScanner.Snapshot; } }
#if !WEATHER_NO_GAME
        /// <summary>Orographic elevation cube of the current cloud planet (null = flat fallback).</summary>
        public OrographicTerrainData CurrentTerrain { get { return _terrainMap.Current; } }
#else
        public OrographicTerrainData CurrentTerrain { get { return null; } }
#endif

        public void Dispose()
        {
            _roomScanner.Dispose();
            Reset();
        }

        public void Reset()
        {
            _roomScanner.Reset();
            DiscoverseWeatherFrontPublisher.Clear();
            _roofScanner.Reset();
#if !WEATHER_NO_GAME
            _localCellCount = 0;
            _lastSession = null;
            _hasPrevCamPos = false;
            _prevCamPos = Vector3D.Zero;
            _rawStormSpheres.Clear();
            _packedSphereList.Clear();
            _rawCloudFronts.Clear();
            _packedFrontList.Clear();
            _activeStrikes.Clear();
            Array.Clear(_trackedStrikes, 0, _trackedStrikes.Length);
            _loggedSeaPlanetId = 0L;
            _hwSeaCacheValue = 0.0;
            _hwSeaCacheSec = double.NegativeInfinity;
            _hwSeaCachePlanetId = 0L;
            _hwSeaGoodSec = double.NegativeInfinity;
            _shoreHoldPlanetId = 0L;
            _shoreHoldSec = double.NegativeInfinity;
            _shoreHoldSeaR = 0f;
            _shoreHoldAmp = 0f;
            _shoreHoldSea = 0f;
            _shoreHoldPhase01 = 0f;
            _shoreHoldOmega = 0f;
            _shoreHoldHasSwash = false;
            _terrainMap.Reset();
#endif
        }

        /// <summary>
        /// Returns true only for storm spheres that carry real weather fog (filtering out
        /// Clear, WindOnly, and thin/faint definitions so sunny clear skies never pick up a fog filter).
        /// </summary>
        public static bool IsFoggyStormSphere(WeatherArchetype archetype, float fogDensity, float fogMultiplier)
        {
            if (archetype == WeatherArchetype.Clear || archetype == WeatherArchetype.WindOnly)
                return false;
            if (float.IsNaN(fogDensity) || float.IsInfinity(fogDensity) || fogDensity <= 0.001f)
                return false;
            if (float.IsNaN(fogMultiplier) || float.IsInfinity(fogMultiplier) || fogMultiplier <= 0.05f)
                return false;
            return true;
        }

        /// <summary>
        /// Pure filter verifying a candidate weather sphere belongs to the current planet,
        /// carries non-trivial intensity and real fog density/multiplier, and lies within
        /// 12 km edge distance of the camera.
        /// </summary>
        public static bool ShouldIncludeStormSphere(
            long spherePlanetId,
            long currentPlanetEntityId,
            WeatherArchetype archetype,
            float intensity,
            float fogDensity,
            float fogMultiplier,
            Vector3D center,
            float radius,
            Vector3D cameraPos,
            double maxEdgeDistanceMeters = MaxStormSphereEdgeDistanceMeters)
        {
            if (currentPlanetEntityId == 0L || spherePlanetId != currentPlanetEntityId)
                return false;
            if (float.IsNaN(radius) || float.IsInfinity(radius) || radius <= 0f)
                return false;
            if (float.IsNaN(intensity) || float.IsInfinity(intensity) || intensity <= MinStormSphereIntensity)
                return false;
            if (!IsFoggyStormSphere(archetype, fogDensity, fogMultiplier))
                return false;
            if (!ShelterEvaluator.IsFiniteVec3D(center) || !ShelterEvaluator.IsFiniteVec3D(cameraPos))
                return false;
            double edgeDist = Vector3D.Distance(center, cameraPos) - radius;
            if (double.IsNaN(edgeDist) || double.IsInfinity(edgeDist) || edgeDist > maxEdgeDistanceMeters)
                return false;
            return true;
        }

        /// <summary>
        /// Filters invalid/expired/distant spheres and packs up to min(8, dst8.Length) nearest
        /// spheres sorted ascending by edge distance (distance - radius). Zero allocations.
        /// </summary>
        public static int PackNearestStormSpheres(
            IReadOnlyList<StormSphereData> all,
            Vector3D cameraPos,
            StormSphereData[] dst8,
            double maxEdgeDistanceMeters = MaxStormSphereEdgeDistanceMeters)
        {
            if (all == null || all.Count == 0 || dst8 == null || dst8.Length == 0)
                return 0;
            if (!ShelterEvaluator.IsFiniteVec3D(cameraPos))
                return 0;

            int cap = Math.Min(MaxPackedStormSpheres, dst8.Length);
            if (_scratchEdgeDists == null)
                _scratchEdgeDists = new double[MaxPackedStormSpheres];

            int count = 0;
            int n = all.Count;
            for (int i = 0; i < n; i++)
            {
                StormSphereData s = all[i];
                if (!ShelterEvaluator.IsFiniteVec3D(s.Center))
                    continue;
                if (float.IsNaN(s.Radius) || float.IsInfinity(s.Radius) || s.Radius <= 0f)
                    continue;
                if (float.IsNaN(s.Intensity) || float.IsInfinity(s.Intensity) || s.Intensity <= 0f)
                    continue;

                s.FogDensity = SanitizeNonNeg(s.FogDensity);
                s.FogColor = new Vector3(
                    SanitizeNonNeg(s.FogColor.X),
                    SanitizeNonNeg(s.FogColor.Y),
                    SanitizeNonNeg(s.FogColor.Z));

                double edgeDist = Vector3D.Distance(s.Center, cameraPos) - s.Radius;
                if (double.IsNaN(edgeDist) || double.IsInfinity(edgeDist) || edgeDist > maxEdgeDistanceMeters)
                    continue;

                // Insert into sorted top-cap buffer
                int insertPos = count;
                while (insertPos > 0 && edgeDist < _scratchEdgeDists[insertPos - 1])
                    insertPos--;

                if (insertPos >= cap)
                    continue;

                int limit = count < cap ? count : cap - 1;
                for (int k = limit; k > insertPos; k--)
                {
                    _scratchEdgeDists[k] = _scratchEdgeDists[k - 1];
                    dst8[k] = dst8[k - 1];
                }

                _scratchEdgeDists[insertPos] = edgeDist;
                dst8[insertPos] = s;
                if (count < cap)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Candidate metadata for pure orbital cloud-planet selection outside voxel AABB bounds.
        /// </summary>
        public struct CloudPlanetCandidate
        {
            public double CamDistFromCenter;
            public double AvgRadius;
            public double AtmoRadius;
            public bool HasAtmosphere;
            public int CloudLayerCount;
        }

        /// <summary>
        /// Computes the effective cloud-front inclusion radius from camera altitude.
        /// Keeps the strict 45 km horizon cap on/near the surface (camDist <= 1.15 * avgR)
        /// and scales smoothly in orbit so active storm fronts across the visible hemisphere
        /// never pop out when pulling away from the planet.
        /// </summary>
        public static double ComputeEffectiveCloudFrontMaxDistance(double camDistFromCenter, double planetAvgRadius)
        {
            if (double.IsNaN(camDistFromCenter) || double.IsInfinity(camDistFromCenter)
                || double.IsNaN(planetAvgRadius) || double.IsInfinity(planetAvgRadius)
                || planetAvgRadius <= 100.0 || camDistFromCenter <= planetAvgRadius * 1.15)
            {
                return MaxCloudFrontDistanceMeters;
            }

            double orbitalMax = camDistFromCenter + planetAvgRadius * 0.25;
            return orbitalMax > MaxCloudFrontDistanceMeters ? orbitalMax : MaxCloudFrontDistanceMeters;
        }

        /// <summary>
        /// Pure selector picking the nearest valid cloud-bearing planet within CloudField.OrbitFadeEndMultiplier
        /// by normalized atmosphere distance (camDist / atmoRadius), eliminating MyGamePruningStructure's
        /// voxel AABB cutoff around ~78-80 km above EarthLike.
        /// </summary>
        public static int SelectClosestCloudPlanetIndex(IReadOnlyList<CloudPlanetCandidate> candidates)
        {
            if (candidates == null || candidates.Count == 0)
                return -1;

            int bestIdx = -1;
            double bestNormDist = double.PositiveInfinity;
            for (int i = 0; i < candidates.Count; i++)
            {
                CloudPlanetCandidate c = candidates[i];
                if (!c.HasAtmosphere || c.CloudLayerCount <= 0)
                    continue;
                if (double.IsNaN(c.CamDistFromCenter) || double.IsInfinity(c.CamDistFromCenter) || c.CamDistFromCenter < 0.0)
                    continue;
                if (double.IsNaN(c.AvgRadius) || double.IsInfinity(c.AvgRadius) || c.AvgRadius < 1000.0)
                    continue;
                if (double.IsNaN(c.AtmoRadius) || double.IsInfinity(c.AtmoRadius) || c.AtmoRadius <= c.AvgRadius + 200.0)
                    continue;

                double normDist = c.CamDistFromCenter / c.AtmoRadius;
                if (normDist > CloudField.OrbitFadeEndMultiplier)
                    continue;

                if (normDist < bestNormDist)
                {
                    bestNormDist = normDist;
                    bestIdx = i;
                }
            }

            return bestIdx;
        }

        /// <summary>
        /// Pure filter verifying a candidate weather sphere is a valid distant cloud front
        /// on cloudPlanetEntityId (any non-Clear archetype, Intensity > 0.04, within maxDistanceMeters).
        /// Separate from ShouldIncludeStormSphere so AtmosphericFog's 12 km local fog filter stays untouched.
        /// </summary>
        public static bool ShouldIncludeCloudFront(
            long spherePlanetId,
            long cloudPlanetEntityId,
            WeatherArchetype archetype,
            float intensity,
            Vector3D center,
            float radius,
            Vector3D cameraPos,
            double maxDistanceMeters = MaxCloudFrontDistanceMeters)
        {
            if (cloudPlanetEntityId == 0L || spherePlanetId != cloudPlanetEntityId)
                return false;
            if (archetype == WeatherArchetype.Clear)
                return false;
            if (float.IsNaN(radius) || float.IsInfinity(radius) || radius <= 0f)
                return false;
            if (float.IsNaN(intensity) || float.IsInfinity(intensity) || intensity <= MinCloudFrontIntensity)
                return false;
            if (!ShelterEvaluator.IsFiniteVec3D(center) || !ShelterEvaluator.IsFiniteVec3D(cameraPos))
                return false;
            double edgeDist = Vector3D.Distance(center, cameraPos) - radius;
            if (double.IsNaN(edgeDist) || double.IsInfinity(edgeDist) || edgeDist > maxDistanceMeters)
                return false;
            return true;
        }

        /// <summary>
        /// Packs up to min(8, dst8.Length) nearest non-Clear distant weather fronts within 45 km
        /// sorted ascending by edge distance (distance - radius). Zero heap allocations.
        /// </summary>
        public static int PackNearestCloudFronts(
            IReadOnlyList<CloudFrontData> all,
            Vector3D cameraPos,
            CloudFrontData[] dst8,
            double maxDistanceMeters = MaxCloudFrontDistanceMeters)
        {
            if (all == null || all.Count == 0 || dst8 == null || dst8.Length == 0)
                return 0;
            if (!ShelterEvaluator.IsFiniteVec3D(cameraPos))
                return 0;

            int cap = Math.Min(MaxPackedCloudFronts, dst8.Length);
            if (_scratchFrontDists == null)
                _scratchFrontDists = new double[MaxPackedCloudFronts];

            int count = 0;
            int n = all.Count;
            for (int i = 0; i < n; i++)
            {
                CloudFrontData f = all[i];
                if (f.Archetype == WeatherArchetype.Clear)
                    continue;
                if (!ShelterEvaluator.IsFiniteVec3D(f.Center))
                    continue;
                if (float.IsNaN(f.Radius) || float.IsInfinity(f.Radius) || f.Radius <= 0f)
                    continue;
                if (float.IsNaN(f.Intensity) || float.IsInfinity(f.Intensity) || f.Intensity <= MinCloudFrontIntensity)
                    continue;

                double edgeDist = Vector3D.Distance(f.Center, cameraPos) - f.Radius;
                if (double.IsNaN(edgeDist) || double.IsInfinity(edgeDist) || edgeDist > maxDistanceMeters)
                    continue;

                int insertPos = count;
                while (insertPos > 0 && edgeDist < _scratchFrontDists[insertPos - 1])
                    insertPos--;

                if (insertPos >= cap)
                    continue;

                int limit = count < cap ? count : cap - 1;
                for (int k = limit; k > insertPos; k--)
                {
                    _scratchFrontDists[k] = _scratchFrontDists[k - 1];
                    dst8[k] = dst8[k - 1];
                }

                _scratchFrontDists[insertPos] = edgeDist;
                dst8[insertPos] = f;
                if (count < cap)
                    count++;
            }

            return count;
        }

        /// <summary>
        /// Builds the camera-centered (translation-zeroed) ViewProjection matrix matching
        /// Keen's MyRender11.cs:1851-1873. MyCamera.ViewMatrixAtZero is actually a ViewProj
        /// matrix (NOT a View matrix), so multiplying it by ProjectionMatrix would double-project!
        /// </summary>
        public static Matrix BuildCameraViewProjAt0(
            MatrixD viewMatrix,
            Matrix fallbackProjection,
            float fovWithZoom,
            float fallbackFov,
            float aspectRatio,
            float nearPlane,
            out float outFovRad)
        {
            MatrixD viewAt0 = viewMatrix;
            viewAt0.M14 = 0.0;
            viewAt0.M24 = 0.0;
            viewAt0.M34 = 0.0;
            viewAt0.M41 = 0.0;
            viewAt0.M42 = 0.0;
            viewAt0.M43 = 0.0;
            viewAt0.M44 = 1.0;

            float fov = (CloudField.IsFiniteFloat(fovWithZoom) && fovWithZoom > 0f)
                ? fovWithZoom
                : (CloudField.IsFiniteFloat(fallbackFov) && fallbackFov > 0f ? fallbackFov : 0f);
            outFovRad = fov;

            Matrix proj = (fov > 0f
                && CloudField.IsFiniteFloat(aspectRatio) && aspectRatio > 0f
                && CloudField.IsFiniteFloat(nearPlane) && nearPlane > 0f)
                ? Matrix.CreatePerspectiveFovRhInfiniteComplementary(fov, aspectRatio, nearPlane)
                : fallbackProjection;

            return ((Matrix)viewAt0) * proj;
        }

        public static CameraShelterState SampleCameraShelter(
            Vector3D camPos,
            Vector3 planetUp,
            bool inClosedCockpit,
            RoomGpuBox[] rooms,
            int roomCount,
            RoofHeightSnapshot roof)
        {
            return ShelterEvaluator.ClassifyCameraShelter(camPos, planetUp, inClosedCockpit, rooms, roomCount, roof);
        }

        static bool IsShelterDebugMode(DebugOverlayMode debugMode)
        {
            return (debugMode >= DebugOverlayMode.Shelter && debugMode <= DebugOverlayMode.Precip)
                || debugMode == DebugOverlayMode.Glass;
        }

        /// <summary>
        /// Pure eligibility gate for Layer 1 AirtightRoomScanner (4 Hz): stays active for any
        /// local weather OR distant storm spheres so interior room surfaces stay fog-free when
        /// viewing approaching storm walls through windows. Also true while planetary aurora ground light is active.
        /// </summary>
        public static bool ShouldRunRoomShelterScan(
            bool shelterConsumersEnabled,
            bool isManualOverride,
            DebugOverlayMode debugMode,
            WeatherFrameSnapshot lastSnapshot,
            bool auroraGroundShelterActive = false)
        {
            if (!shelterConsumersEnabled)
                return false;
            if (isManualOverride || IsShelterDebugMode(debugMode))
                return true;
            if (auroraGroundShelterActive)
                return true;
            if (lastSnapshot == null)
                return false;
            return lastSnapshot.HasAnyActiveWeather
                || lastSnapshot.LiveWeatherIntensity > 0.001f
                || lastSnapshot.StormSphereCount > 0;
        }

        /// <summary>
        /// Pure eligibility gate for Layer 2 RoofHeightScanner: strictly requires LOCAL weather
        /// (coating, precipitation, local fog at camera, visor, manual override, or shelter/coating/
        /// fog/precip/glass debug) so distant storm spheres (7-12 km away, LiveWeatherIntensity == 0)
        /// never run 64 physics raycasts/tick over sunny ground.
        /// </summary>
        public static bool ShouldRunRoofShelterScan(
            bool shelterConsumersEnabled,
            bool isManualOverride,
            DebugOverlayMode debugMode,
            WeatherFrameSnapshot lastSnapshot,
            bool auroraGroundShelterActive = false)
        {
            if (!shelterConsumersEnabled)
                return false;
            if (isManualOverride || IsShelterDebugMode(debugMode))
                return true;
            if (auroraGroundShelterActive)
                return true;
            if (lastSnapshot == null)
                return false;
            return lastSnapshot.HasLocalCoatingAtCamera
                || lastSnapshot.HasActivePrecipitation
                || lastSnapshot.HasActiveWeatherFogAtCamera
                || lastSnapshot.HasActiveVisor
                || lastSnapshot.LiveWeatherIntensity > 0.001f;
        }

        /// <summary>
        /// Computes raw unclamped camera speed (m/s) for RoofHeightScanner's voxel overhang gate.
        /// Unlike ComputeClampedCameraVelocity (which returns Zero on frame 1 or teleports so rain
        /// streaks don't stretch), this returns PositiveInfinity on unknown/discontinuous motion
        /// (!hasPrev, non-finite inputs, dt <= 1e-5, or step > teleportThresholdMeters) so
        /// session load, teleports, and lag jumps NEVER masquerade as stationary 0 m/s.
        /// </summary>
        public static double ComputeRawCameraSpeedForShelter(
            Vector3D prevPos,
            Vector3D curPos,
            double dt,
            bool hasPrev,
            double teleportThresholdMeters = 50.0)
        {
            if (!hasPrev || double.IsNaN(dt) || double.IsInfinity(dt) || dt <= 1e-5)
                return double.PositiveInfinity;
            if (!ShelterEvaluator.IsFiniteVec3D(prevPos) || !ShelterEvaluator.IsFiniteVec3D(curPos))
                return double.PositiveInfinity;
            if (double.IsNaN(teleportThresholdMeters) || double.IsInfinity(teleportThresholdMeters) || teleportThresholdMeters <= 0.0)
                return double.PositiveInfinity;

            Vector3D delta = curPos - prevPos;
            double distSq = delta.LengthSquared();
            if (double.IsNaN(distSq) || double.IsInfinity(distSq))
                return double.PositiveInfinity;
            if (distSq > teleportThresholdMeters * teleportThresholdMeters)
                return double.PositiveInfinity;

            double speed = Math.Sqrt(distSq) / dt;
            return (double.IsNaN(speed) || double.IsInfinity(speed)) ? double.PositiveInfinity : speed;
        }

        public static Vector3 ComputeClampedCameraVelocity(
            Vector3D prevPos,
            Vector3D curPos,
            double dt,
            bool hasPrev,
            double teleportThresholdMeters = 50.0,
            float maxSpeedMps = 200f)
        {
            if (!hasPrev || double.IsNaN(dt) || double.IsInfinity(dt) || dt <= 1e-5)
                return Vector3.Zero;
            if (!ShelterEvaluator.IsFiniteVec3D(prevPos) || !ShelterEvaluator.IsFiniteVec3D(curPos))
                return Vector3.Zero;
            if (double.IsNaN(teleportThresholdMeters) || double.IsInfinity(teleportThresholdMeters) || teleportThresholdMeters <= 0.0)
                return Vector3.Zero;
            if (float.IsNaN(maxSpeedMps) || float.IsInfinity(maxSpeedMps) || maxSpeedMps <= 0f)
                return Vector3.Zero;

            Vector3D delta = curPos - prevPos;
            double distSq = delta.LengthSquared();
            if (double.IsNaN(distSq) || double.IsInfinity(distSq))
                return Vector3.Zero;
            if (distSq > teleportThresholdMeters * teleportThresholdMeters)
                return Vector3.Zero;

            Vector3D vel = delta / dt;
            double speedSq = vel.LengthSquared();
            if (double.IsNaN(speedSq) || double.IsInfinity(speedSq))
                return Vector3.Zero;

            double maxSq = (double)maxSpeedMps * maxSpeedMps;
            if (speedSq > maxSq)
                vel *= (double)maxSpeedMps / Math.Sqrt(speedSq);

            return new Vector3((float)vel.X, (float)vel.Y, (float)vel.Z);
        }

        /// <summary>
        /// Validates a candidate planetary sea radius (e.g. from HopelessWater) against planet
        /// bounds, returning a finite positive radius (> 100 m and <= planetAtmoRadius) or 0f.
        /// </summary>
        public static float ResolveEffectiveSeaRadius(
            double candidateSeaRadius,
            double planetRefRadius,
            double planetAtmoRadius)
        {
            if (double.IsNaN(candidateSeaRadius) || double.IsInfinity(candidateSeaRadius) || candidateSeaRadius <= 100.0)
                return 0f;
            if (double.IsNaN(planetAtmoRadius) || double.IsInfinity(planetAtmoRadius) || planetAtmoRadius <= 100.0)
                return 0f;
            if (candidateSeaRadius > planetAtmoRadius)
                return 0f;
            if (!double.IsNaN(planetRefRadius) && !double.IsInfinity(planetRefRadius) && planetRefRadius > 100.0)
            {
                if (candidateSeaRadius < planetRefRadius * 0.5)
                    return 0f;
            }
            return (float)candidateSeaRadius;
        }

        /// <summary>
        /// Visual atmosphere radius that matches SE's rendered atmosphere shell. Prefers the true AtmosphereRadius whenever it
        /// clears the average radius by &gt; 200 m; only custom planets that omitted it fall back to avg + altitude. Airless
        /// bodies return their minimum radius.
        /// </summary>
        public static float ResolveVisualAtmosphereRadius(bool hasAtmosphere, float minRadius, float avgRadius, float atmoRadius, float atmoAltitude)
        {
            if (!hasAtmosphere)
                return minRadius;
            if (!float.IsNaN(atmoRadius) && !float.IsInfinity(atmoRadius) && atmoRadius > avgRadius + 200f)
                return atmoRadius;
            float alt = (float.IsNaN(atmoAltitude) || float.IsInfinity(atmoAltitude) || atmoAltitude < 0f) ? 0f : atmoAltitude;
            return Math.Max(avgRadius + alt, minRadius);
        }

        /// <summary>
        /// True when the camera is NOT looking out from the local player's eyes (either on foot or seated
        /// in an occupied cockpit/rover seat): e.g. dead/missing character, spectator, remote control, camera block, or turret.
        /// </summary>
        public static bool IsSpectatorOrExternalCameraForLensDirt(
            bool hasLiveLocalChar,
            bool isCameraUserAnySpectator,
            bool cameraIsLocalChar,
            bool cameraIsOccupiedCockpit)
        {
            return !hasLiveLocalChar
                || isCameraUserAnySpectator
                || (!cameraIsLocalChar && !cameraIsOccupiedCockpit);
        }

        /// <summary>Slack above the visual atmosphere radius where the planet is already published (inAtmo is exactly 0 there).</summary>
        public const double VisualAtmosphereShellSlack = 1.05;

        /// <summary>
        /// Surface-body presence gate: gravity well (&gt;= 0.05 g) OR inside the visual atmosphere shell + 5 % slack. The shell term
        /// publishes the planet while the camera is still above the atmosphere (atmoFrac == 0), so the shader ramp that starts at
        /// the atmosphere radius has no one-frame discontinuity even on weak-gravity or AABB-edge approaches.
        /// </summary>
        public static bool ResolveHasSurfaceBody(bool hasPlanetObject, double gravG, bool hasAtmosphere, double distToCenter, double visualAtmoRadius, out bool viaVisualAtmosphere)
        {
            viaVisualAtmosphere = false;
            if (!hasPlanetObject)
                return false;
            if (gravG >= 0.05)
                return true;
            if (hasAtmosphere
                && !double.IsNaN(distToCenter) && !double.IsInfinity(distToCenter)
                && visualAtmoRadius > 100.0
                && distToCenter <= visualAtmoRadius * VisualAtmosphereShellSlack)
            {
                viaVisualAtmosphere = true;
                return true;
            }
            return false;
        }

        static float SanitizeNonNeg(float v)
        {
            return (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) ? 0f : v;
        }

        /// <summary>
        /// Legacy character-body swim bridges ("HopelessWorlds.Swim/1/*") track the local character's head,
        /// NOT a detached spectator/remote camera or a zoomed-out 3P camera above the water surface.
        /// Only allow them when attached to a living local character with the camera within 4 m of the body.
        /// </summary>
        public static bool ShouldAllowCharacterSwimFallback(
            bool isSpectatorOrRemote,
            bool hasLocalCharacter,
            Vector3D camPos,
            Vector3D charPos)
        {
            if (isSpectatorOrRemote || !hasLocalCharacter)
                return false;
            double dx = camPos.X - charPos.X;
            double dy = camPos.Y - charPos.Y;
            double dz = camPos.Z - charPos.Z;
            double distSq = dx * dx + dy * dy + dz * dz;
            return !double.IsNaN(distSq) && !double.IsInfinity(distSq) && distSq <= 16.0;
        }

        /// <summary>
        /// Pure fallback resolver used when HopelessUnderwaterContract.TryReadEx did not return an active
        /// MovingSurface water hit. When <paramref name="contractConfirmedDry"/> is true (MovingSurface confirmed
        /// no ocean/lake hit at the camera), the Water swim bridge is skipped, while attached 1P/close-3P Hydro
        /// river/shallows swim bridges and camera-position flatDepth (Planet B / out-of-tile sea) remain active.
        /// Detached spectator / &gt;4 m 3P cameras always block both character-body swim bridges.
        /// </summary>
        public static void ResolveFallbackUnderwaterState(
            bool allowCharacterSwimFallback,
            bool contractConfirmedDry,
            bool hasWaterSwim,
            float waterSwimDepth,
            bool hasHydroSwim,
            float hydroSwimDepth,
            float seaRadius,
            double camDistFromCenter,
            out bool underwater,
            out float eyeDepthM,
            out float underwaterFactor,
            out byte depthSource)
        {
            underwater = false;
            float bridgeDepth = -1000f;
            byte bridgeSource = UnderwaterDepthSources.None;

            if (allowCharacterSwimFallback)
            {
                if (!contractConfirmedDry && hasWaterSwim && waterSwimDepth > bridgeDepth)
                {
                    bridgeDepth = waterSwimDepth;
                    bridgeSource = UnderwaterDepthSources.Swim;
                }
                if (hasHydroSwim && hydroSwimDepth > bridgeDepth)
                {
                    bridgeDepth = hydroSwimDepth;
                    bridgeSource = UnderwaterDepthSources.SwimHydro;
                }
                if (bridgeDepth > 0.05f)
                    underwater = true;
            }

            float flatDepth = -1000f;
            if (seaRadius > 100f && !double.IsNaN(camDistFromCenter) && !double.IsInfinity(camDistFromCenter))
            {
                flatDepth = (float)((double)seaRadius - camDistFromCenter);
                if (!underwater && camDistFromCenter <= (double)seaRadius + 0.10)
                    underwater = true;
            }

            eyeDepthM = Math.Max(bridgeDepth, flatDepth);
            depthSource = (bridgeSource != UnderwaterDepthSources.None && bridgeDepth >= flatDepth) ? bridgeSource
                : (flatDepth > -999f ? UnderwaterDepthSources.FlatOcean : UnderwaterDepthSources.None);
            underwaterFactor = HopelessUnderwaterContract.ComputeFactor(eyeDepthM, -1f);
            if (underwater && underwaterFactor < 0.001f)
                underwaterFactor = 0.001f;
        }

#if !WEATHER_NO_GAME
        public void ReadLiveFrame(
            double dt,
            out WeatherInput input,
            out bool isDedicated,
            out bool isFirstPerson,
            out bool helmetClosed,
            out bool realisticSound)
        {
            ReadLiveFrame(dt, enableShelterScan: true, useSynopticWind: false, out input, out isDedicated, out isFirstPerson, out helmetClosed, out realisticSound);
        }

        public void ReadLiveFrame(
            double dt,
            bool enableShelterScan,
            out WeatherInput input,
            out bool isDedicated,
            out bool isFirstPerson,
            out bool helmetClosed,
            out bool realisticSound)
        {
            ReadLiveFrame(dt, enableShelterScan, useSynopticWind: false, out input, out isDedicated, out isFirstPerson, out helmetClosed, out realisticSound);
        }

        public void ReadLiveFrame(
            double dt,
            bool enableShelterScan,
            bool useSynopticWind,
            out WeatherInput input,
            out bool isDedicated,
            out bool isFirstPerson,
            out bool helmetClosed,
            out bool realisticSound)
        {
            ReadLiveFrame(
                dt,
                enableRoomScan: enableShelterScan,
                enableRoofScan: enableShelterScan,
                allowLiveWeatherAutoWake: enableShelterScan,
                useSynopticWind: useSynopticWind,
                out input,
                out isDedicated,
                out isFirstPerson,
                out helmetClosed,
                out realisticSound);
        }

        public void ReadLiveFrame(
            double dt,
            bool enableRoomScan,
            bool enableRoofScan,
            bool allowLiveWeatherAutoWake,
            bool useSynopticWind,
            out WeatherInput input,
            out bool isDedicated,
            out bool isFirstPerson,
            out bool helmetClosed,
            out bool realisticSound,
            bool externalRoomMaskDemand = false)
        {
            input = new WeatherInput
            {
                LiveWeatherName = "Clear",
                StormSpheres = WeatherFrameSnapshot.EmptyStormSpheres,
                ActiveStrikes = Array.Empty<ActiveStrikeInput>(),
                CloudFronts = WeatherFrameSnapshot.EmptyCloudFronts,
                SunDirection = Vector3.Up,
                SunColor = Vector3.One,
                CloudAtmosphereId = uint.MaxValue,
                CameraViewProjAt0 = Matrix.Identity,
                CameraFovRad = 0f,
            };
            isDedicated = false;
            isFirstPerson = false;
            helmetClosed = false;
            realisticSound = false;

            if (Sync.IsDedicated)
            {
                isDedicated = true;
                if (_lastSession != null || _hasPrevCamPos)
                    Reset();
                return;
            }

            var session = MySession.Static;
            if (session == null || MyAPIGateway.Session == null)
            {
                if (_lastSession != null || _hasPrevCamPos)
                    Reset();
                return;
            }

            if (!ReferenceEquals(session, _lastSession))
            {
                Reset();
                _lastSession = session;
            }

            double safeDt = (double.IsNaN(dt) || double.IsInfinity(dt) || dt < 0.0) ? 0.0 : Math.Min(dt, 10.0);
            _totalReadSec += safeDt;

            var mainCam = MySector.MainCamera;
            var cam = MyAPIGateway.Session.Camera;
            Vector3D camPos;
            if (mainCam != null)
                camPos = mainCam.Position;
            else if (cam != null)
                camPos = cam.Position;
            else
            {
                _hasPrevCamPos = false;
                return;
            }

            if (!ShelterEvaluator.IsFiniteVec3D(camPos))
            {
                _hasPrevCamPos = false;
                return;
            }

            Vector3 camVel = ComputeClampedCameraVelocity(_prevCamPos, camPos, safeDt, _hasPrevCamPos);
            double rawShelterCamSpeed = ComputeRawCameraSpeedForShelter(_prevCamPos, camPos, safeDt, _hasPrevCamPos);
            _prevCamPos = camPos;
            _hasPrevCamPos = true;

            realisticSound = session.Settings != null && session.Settings.RealisticSound;
            isFirstPerson = session.CameraController != null && session.CameraController.IsInFirstPersonView;
            var localChar = session.LocalCharacter;
            helmetClosed = localChar != null && localChar.OxygenComponent != null && localChar.OxygenComponent.HelmetEnabled;
            bool isSpectatorOrRemote = localChar == null
                || localChar.IsDead
                || !(session.CameraController is Sandbox.Game.Entities.Character.MyCharacter)
                || !ReferenceEquals(session.CameraController, localChar)
                || session.IsCameraUserAnySpectator();

            bool cameraIsLocalChar = localChar != null && ReferenceEquals(session.CameraController, localChar);
            bool cameraIsOccupiedCockpit = false;
            if (localChar != null && !cameraIsLocalChar)
            {
                var camCockpit = session.CameraController as Sandbox.Game.Entities.MyCockpit;
                if (camCockpit != null)
                {
                    cameraIsOccupiedCockpit = ReferenceEquals(camCockpit, localChar.Parent)
                        || (session.ControlledEntity != null && ReferenceEquals(session.ControlledEntity.Entity, camCockpit));
                }
            }

            bool isSpectatorOrExternal = IsSpectatorOrExternalCameraForLensDirt(
                localChar != null && !localChar.IsDead,
                session.IsCameraUserAnySpectator(),
                cameraIsLocalChar,
                cameraIsOccupiedCockpit);

            float naturalInterference;
            Vector3D gravity = MyGravityProviderSystem.CalculateNaturalGravityInPoint(camPos, out naturalInterference);

            var weatherComp = session.GetComponent<MySectorWeatherComponent>();
            EnsureReflectionInitialized();

            // Query live spatial pruning first (avoids 61-tick m_closestPlanet lag on inter-planet teleports)
            MyPlanet planet = null;
            try { planet = MyGamePruningStructure.GetClosestPlanet(camPos); }
            catch { planet = null; }
            if (planet == null && weatherComp != null && _getClosestPlanet != null)
            {
                try { planet = _getClosestPlanet(weatherComp); }
                catch { planet = null; }
            }
            if (planet != null && (planet.Closed || planet.MarkedForClose))
                planet = null;
            // The planet voxel WorldAABB ends well inside the visual atmosphere shell: when pruning/weather-comp
            // return nothing, scan every loaded planet so the AABB edge can never create a binary space<->atmosphere pop.
            if (planet == null)
                planet = FindNearestLoadedPlanet(camPos);

            double gravG = ShelterEvaluator.IsFiniteVec3D(gravity) ? gravity.Length() / 9.81 : 0.0;

            Vector3D planetCenter = Vector3D.Zero;
            double refRadius = 0.0;
            double atmoRadius = 0.0;
            long planetId = 0L;
            bool hasPlanet = false;
            bool inVisualAtmoShell = false;
            if (planet != null)
            {
                Vector3D pCenter = planet.PositionComp != null ? planet.PositionComp.GetPosition() : Vector3D.Zero;
                double visualAtmoR = ResolveVisualAtmosphereRadius(
                    planet.HasAtmosphere, planet.MinimumRadius, planet.AverageRadius, planet.AtmosphereRadius, planet.AtmosphereAltitude);
                hasPlanet = ResolveHasSurfaceBody(
                    true, gravG, planet.HasAtmosphere, (camPos - pCenter).Length(), visualAtmoR, out inVisualAtmoShell);
                if (hasPlanet)
                {
                    planetCenter = pCenter;
                    refRadius = planet.MinimumRadius;
                    atmoRadius = visualAtmoR;
                    planetId = planet.EntityId;
                }
            }

            Vector3 cockpitFwd, cockpitUp, cockpitEyeCamRel;
            bool hasCockpitFrame;
            bool hasUnpressurizedSeatFrame;
            bool inClosedCockpit = ReadInsideClosedCockpit(
                weatherComp,
                session,
                localChar,
                camPos,
                out hasCockpitFrame,
                out hasUnpressurizedSeatFrame,
                out cockpitFwd,
                out cockpitUp,
                out cockpitEyeCamRel);

            string liveWeatherName = "Clear";
            float liveIntensity = 0f;
            WeatherDefHints hints = default(WeatherDefHints);
            WeatherArchetype liveArchetype = WeatherArchetype.Clear;
            Vector3D liveWeatherVelocity = Vector3D.Zero;
            float liveWindOutputModifier = 0f;

            _packedSphereList.Clear();
            _packedFrontList.Clear();
            _activeStrikes.Clear();

            _localCellCount = 0;
            bool isGlobalWeather = hasPlanet && planet.Generator != null
                && (planet.Generator.GlobalWeather || !string.IsNullOrEmpty(planet.Generator.PersistentWeather));

            if (hasPlanet && weatherComp != null)
            {
                ReadCurrentWeather(
                    weatherComp,
                    camPos,
                    out liveWeatherName,
                    out liveIntensity,
                    out hints,
                    out liveArchetype,
                    out liveWeatherVelocity,
                    out liveWindOutputModifier);
                ReadStormSpheres(weatherComp, camPos, planetId);
                ReadActiveStrikes(weatherComp, camPos);
                if (!isGlobalWeather)
                    ReadLocalWeatherCells(weatherComp, camPos, planetId);
            }

            bool liveLocalWeather = allowLiveWeatherAutoWake && liveIntensity > 0.001f;
            bool runRoomScan = externalRoomMaskDemand || (hasPlanet && (enableRoomScan || liveLocalWeather));
            bool runRoofScan = hasPlanet && (enableRoofScan || liveLocalWeather);

            CameraShelterState shelterState;
            if (runRoomScan || runRoofScan)
            {
                float unusedGrav;
                WeatherDriver.BuildGravityBasis(gravity, ref _basisUp, ref _basisE1, ref _basisE2, out unusedGrav);

                if (runRoomScan)
                {
                    long startRoom = Stopwatch.GetTimestamp();
                    _roomScanner.Update(camPos, _totalReadSec, _log);
                    LogSlowShelterScan("airtight room", startRoom);
                }
                else if (_roomScanner.ActiveGridCount > 0 || _roomScanner.IsSubscribedToEnclosureBus || !ReferenceEquals(_roomScanner.Snapshot, RoomMaskSnapshot.Empty))
                {
                    _roomScanner.Reset();
                }

                if (runRoofScan)
                {
                    var upD = new Vector3D(_basisUp.X, _basisUp.Y, _basisUp.Z);
                    var e1D = new Vector3D(_basisE1.X, _basisE1.Y, _basisE1.Z);
                    var e2D = new Vector3D(_basisE2.X, _basisE2.Y, _basisE2.Z);
                    long startRoof = Stopwatch.GetTimestamp();
                    _roofScanner.Update(camPos, upD, e1D, e2D, planetCenter, refRadius, active: true, camSpeedMps: rawShelterCamSpeed, log: _log, camVelocity: new Vector3D(camVel.X, camVel.Y, camVel.Z), dtSeconds: safeDt);
                    LogSlowShelterScan("roof", startRoof);
                }
                else if (_roofScanner.Grid.Initialized || _roofScanner.Snapshot != null)
                {
                    _roofScanner.Reset();
                }

                shelterState = ShelterEvaluator.ClassifyCameraShelter(
                    camPos, _basisUp, inClosedCockpit, _roomScanner.Snapshot, _roofScanner.Snapshot);
            }
            else
            {
                if (_roomScanner.ActiveGridCount > 0 || _roomScanner.IsSubscribedToEnclosureBus || !ReferenceEquals(_roomScanner.Snapshot, RoomMaskSnapshot.Empty))
                    _roomScanner.Reset();
                if (_roofScanner.Grid.Initialized || _roofScanner.Snapshot != null)
                    _roofScanner.Reset();

                shelterState = inClosedCockpit ? CameraShelterState.ClosedCockpit : CameraShelterState.OpenOutdoors;
            }

            // A3: seated in a non-pressurized seat/helm (OpenCockpitSmall, Cockpit Open, passenger seats) that the
            // airtight RoomMask confirms is inside a sealed player-built bridge -> publish the seat-anchored cockpit
            // frame and raise inClosedCockpit so the heated-windshield driver-sightline defroster runs on custom
            // canopies exactly as it does inside monolithic cockpit blocks. ShelterState stays SealedInterior.
            if (ShelterEvaluator.PromoteUnpressurizedSeatToClosedCockpit(inClosedCockpit, hasUnpressurizedSeatFrame, shelterState))
            {
                inClosedCockpit = true;
                hasCockpitFrame = true;
            }

            Vector3 fogColor = Vector3.Zero;
            float fogDensity = 0f;
            float fogMultiplier = 0f;
            if (hasPlanet)
            {
                // External IMyWeatherEffects fog overrides (e.g. RevaleTidewright underwater FogTag/EncodeMult)
                // belong to the water renderer, never to weather fog — read curWeather.FogProperties instead.
                bool hasExternalFogOverride = weatherComp != null
                    && (weatherComp.FogDensityOverride.HasValue
                        || weatherComp.FogMultiplierOverride.HasValue
                        || weatherComp.FogColorOverride.HasValue);
                if (!hasExternalFogOverride)
                {
                    fogColor = MySector.FogProperties.FogColor;
                    fogDensity = MySector.FogProperties.FogDensity;
                    fogMultiplier = MySector.FogProperties.FogMultiplier;
                }

                if ((hasExternalFogOverride || (fogDensity <= 1e-6f && fogMultiplier <= 1e-6f))
                    && liveIntensity > 0f && weatherComp != null && _getCurrentWeather != null)
                {
                    try
                    {
                        var curWeather = _getCurrentWeather(weatherComp);
                        if (curWeather != null)
                        {
                            fogColor = curWeather.FogProperties.FogColor;
                            fogDensity = curWeather.FogProperties.FogDensity;
                            fogMultiplier = curWeather.FogProperties.FogMultiplier;
                        }
                    }
                    catch { }
                }
            }

            Vector3 camFwd = Vector3.Forward;
            Vector3 camRight = Vector3.Right;
            Vector3 camUp = Vector3.Up;
            Matrix camViewProjAt0 = Matrix.Identity;
            float camFovRad = 0f;
            float camAspect = 16.0f / 9.0f;
            if (mainCam != null)
            {
                camFwd = mainCam.ForwardVector;
                camRight = (Vector3)mainCam.WorldMatrix.Right;
                camUp = (Vector3)mainCam.WorldMatrix.Up;
                if (CloudField.IsFiniteFloat(mainCam.AspectRatio) && mainCam.AspectRatio >= 0.5f && mainCam.AspectRatio <= 4.0f)
                    camAspect = mainCam.AspectRatio;
                camViewProjAt0 = BuildCameraViewProjAt0(
                    mainCam.ViewMatrix,
                    (Matrix)mainCam.ProjectionMatrix,
                    mainCam.FovWithZoom,
                    mainCam.FieldOfView,
                    mainCam.AspectRatio,
                    mainCam.NearPlaneDistance,
                    out camFovRad);
            }
            else if (cam != null)
            {
                camFwd = (Vector3)cam.WorldMatrix.Forward;
                camRight = (Vector3)cam.WorldMatrix.Right;
                camUp = (Vector3)cam.WorldMatrix.Up;
            }

            // Cloud-bearing planet detection works seamlessly from surface through high orbit
            // (dist <= atmoRadius * OrbitFadeEndMultiplier), scanning MyPlanets.GetPlanets() so
            // exiting a planet's voxel WorldAABB (~78-80 km above EarthLike) never causes a pop-in cliff.
            bool hasCloudPlanet = false;
            uint cloudAtmoId = uint.MaxValue;
            long cloudPlanetId = 0L;
            Vector3D cloudPlanetCenter = Vector3D.Zero;
            double cloudAvgRadius = 0.0;
            double cloudMaxRadius = 0.0;
            double cloudAtmoRadius = 0.0;
            double cloudAtmoAltitude = 0.0;
            bool cloudHasAtmo = false;
            int cloudLayerCount = 0;
            Vector3 cloudLayerTint = CloudField.DefaultCloudTint;
            MyPlanet cloudPlanet = FindClosestCloudPlanet(planet, camPos);
            if (cloudPlanet != null)
            {
                _terrainMap.Update(cloudPlanet, _log);
                ReadCloudPlanetInfo(
                    cloudPlanet,
                    camPos,
                    out hasCloudPlanet,
                    out cloudAtmoId,
                    out cloudPlanetId,
                    out cloudPlanetCenter,
                    out cloudAvgRadius,
                    out cloudMaxRadius,
                    out cloudAtmoRadius,
                    out cloudAtmoAltitude,
                    out cloudHasAtmo,
                    out cloudLayerCount,
                    out cloudLayerTint);
            }

            // Aurora uses the nearest atmospheric planet even without clouds or gravity.
            bool hasAuroraPlanet = false;
            long auroraPlanetId = 0L;
            Vector3D auroraCenter = Vector3D.Zero;
            double auroraAvgRadius = 0.0;
            double auroraAtmoRadius = 0.0;
            Vector3 auroraPole = Vector3.Up;
            float auroraDensity = 0f;
            if (MyPlanets.Static != null)
            {
                try
                {
                    List<MyPlanet> planets = MyPlanets.GetPlanets();
                    MyPlanet nearest = null;
                    double nearestDistance = double.MaxValue;
                    if (planets != null)
                        for (int i = 0; i < planets.Count; i++)
                        {
                            MyPlanet candidate = planets[i];
                            if (candidate == null || !candidate.InScene || candidate.Closed || candidate.MarkedForClose
                                || candidate.PositionComp == null || !candidate.HasAtmosphere || candidate.AtmosphereRadius <= 0f)
                                continue;
                            double distance = (camPos - candidate.PositionComp.GetPosition()).Length();
                            if (distance < nearestDistance)
                            {
                                nearest = candidate;
                                nearestDistance = distance;
                            }
                        }
                    if (nearest != null && nearestDistance <= nearest.AtmosphereRadius * 18.0)
                    {
                        Vector3 rawPole = (Vector3)nearest.WorldMatrix.Up;
                        Vector3 pole = rawPole.LengthSquared() > 1e-6f ? Vector3.Normalize(rawPole) : Vector3.Up;
                        Vector3D center = nearest.PositionComp.GetPosition();
                        float density = nearest.GetAirDensity(center + pole * nearest.AverageRadius);
                        if (density > 0f)
                        {
                            hasAuroraPlanet = true;
                            auroraPlanetId = nearest.EntityId;
                            auroraCenter = center;
                            auroraAvgRadius = nearest.AverageRadius;
                            auroraAtmoRadius = nearest.AtmosphereRadius;
                            auroraPole = pole;
                            auroraDensity = density / 1.0f;
                        }
                    }
                }
                catch { }
            }

            if (hasCloudPlanet && weatherComp != null)
            {
                ReadCloudFronts(weatherComp, camPos, cloudPlanetId, cloudPlanetCenter, cloudAvgRadius);
            }

            // Route 7B: hand the nearest fronts (else storm spheres) to Discoverse via BCL-only AppDomain wire
            {
                long frontPlanetId = _packedFrontList.Count > 0 ? cloudPlanetId : planetId;
                if (frontPlanetId == 0L)
                    frontPlanetId = hasCloudPlanet ? cloudPlanetId : planetId;
                DiscoverseWeatherFrontPublisher.Publish(frontPlanetId, _packedFrontList, _packedSphereList);
            }

            float planetSeaRadius = 0f;
            bool cameraUnderwater = false;
            float underwaterEyeDepthM = -1000f;
            float underwaterFactor = 0f;
            byte underwaterDepthSource = UnderwaterDepthSources.None;
            float localWaterSurfaceRadius = 0f;
            if (hasPlanet)
            {
                long localCharId = localChar != null ? localChar.EntityId : 0L;
                bool hasLivingChar = localChar != null && !localChar.IsDead && localChar.PositionComp != null;
                Vector3D charPos = hasLivingChar ? localChar.PositionComp.GetPosition() : Vector3D.Zero;
                bool allowCharSwimFallback = ShouldAllowCharacterSwimFallback(isSpectatorOrRemote, hasLivingChar, camPos, charPos);
                ReadHopelessWaterState(
                    camPos,
                    planetCenter,
                    refRadius,
                    atmoRadius,
                    planetId,
                    localCharId,
                    allowCharSwimFallback,
                    out planetSeaRadius,
                    out cameraUnderwater,
                    out underwaterEyeDepthM,
                    out underwaterFactor,
                    out localWaterSurfaceRadius,
                    out underwaterDepthSource);
            }

            // Decouple cloud & wind clock from MySession.ElapsedGameTime so Admin Menu Time-of-Day
            // sun scrubbing never hurls clouds across the sky! GameplayFrameCounter stays synced in MP.
            double syncedWorldTimeSec = WeatherDriver.ResolveSyncedSimSeconds(session.GameplayFrameCounter, _totalReadSec);

            bool hasSynopticWind = false;
            Vector3 synopticWindDir = Vector3.Zero;
            float synopticWindSpeedMps = 0f;
            if (useSynopticWind && hasPlanet && planet != null && planet.HasAtmosphere)
            {
                Vector3D synWind = SynopticWindField.EvaluateWind(new SynopticWindQuery
                {
                    PlanetCenter = planetCenter,
                    WorldPos = camPos,
                    PlanetAvgRadius = planet.AverageRadius,
                    SyncedSimSec = syncedWorldTimeSec,
                    SimulateWindEnabled = true,
                    GlobalWindSpeedMultiplier = 1.0f,
                    BasePlanetWindSpeed = SynopticWindField.DefaultBasePlanetWindSpeed,
                    HasActiveWeather = liveIntensity > 0.001f,
                    ActiveStormVelocity = liveWeatherVelocity,
                    ActiveWeatherWindOutputModifier = liveWindOutputModifier,
                    ActiveWeatherIntensity = liveIntensity,
                    HeadingOverrideDeg = float.NaN,
                });

                double windLen = CloudField.IsFiniteVec3D(synWind) ? synWind.Length() : 0.0;
                if (CloudField.IsFiniteDouble(windLen) && windLen > 1e-4)
                {
                    hasSynopticWind = true;
                    synopticWindDir = new Vector3(
                        (float)(synWind.X / windLen),
                        (float)(synWind.Y / windLen),
                        (float)(synWind.Z / windLen));
                    synopticWindSpeedMps = (float)windLen;
                }
            }

            input = new WeatherInput
            {
                LiveWeatherName = liveWeatherName,
                LiveHints = hints,
                LiveArchetype = liveArchetype,
                LiveIntensity = liveIntensity,
                Gravity = gravity,
                CameraPos = camPos,
                CameraForward = camFwd,
                CameraRight = camRight,
                CameraUp = camUp,
                CameraVelocity = new Vector3D(camVel.X, camVel.Y, camVel.Z),
                PlanetCenter = planetCenter,
                PlanetRefRadius = refRadius,
                PlanetAtmoRadius = atmoRadius,
                PlanetSeaRadius = planetSeaRadius,
                LocalWaterSurfaceRadius = localWaterSurfaceRadius,
                HasShoreBus = hasPlanet && _shoreBusValid,
                ShoreAmpProxyM = _shoreBusAmp,
                ShoreSeaState01 = _shoreBusSea,
                HasShoreSwashPhase = hasPlanet && _shoreBusValid && _shoreBusHasSwash,
                ShoreSwashPhase01 = _shoreBusSwashPhase01,
                CameraUnderwater = cameraUnderwater,
                HasUnderwaterFactor = hasPlanet,
                LocalCharacterEntityId = localChar != null ? localChar.EntityId : 0L,
                UnderwaterFactor = underwaterFactor,
                UnderwaterEyeDepthM = underwaterEyeDepthM,
                UnderwaterDepthSource = underwaterDepthSource,
                HasPlanet = hasPlanet,
                InVisualAtmosphereShell = inVisualAtmoShell,
                PlanetEntityId = planetId,
                SunDirection = MySector.SunProperties.SunDirectionNormalized,
                SunColor = MySector.SunProperties.EnvironmentLight.SunColorRaw,
                FogColor = fogColor,
                FogDensity = fogDensity,
                FogMultiplier = fogMultiplier,
                ShelterState = shelterState,
                HelmetEnabled = helmetClosed,
                IsFirstPerson = isFirstPerson,
                IsSpectatorOrRemoteCamera = isSpectatorOrRemote,
                IsSpectatorOrExternalCamera = isSpectatorOrExternal,
                InClosedCockpit = inClosedCockpit,
                HasCockpitFrame = hasCockpitFrame,
                CockpitForward = cockpitFwd,
                CockpitUp = cockpitUp,
                CockpitEyeCamRel = cockpitEyeCamRel,
                RealisticSound = realisticSound,
                StormSpheres = _packedSphereList.Count > 0 ? (IReadOnlyList<StormSphereData>)_packedSphereList : WeatherFrameSnapshot.EmptyStormSpheres,
                ActiveStrikes = _activeStrikes.Count > 0 ? (IReadOnlyList<ActiveStrikeInput>)_activeStrikes : Array.Empty<ActiveStrikeInput>(),
                CloudFronts = _packedFrontList.Count > 0 ? (IReadOnlyList<CloudFrontData>)_packedFrontList : WeatherFrameSnapshot.EmptyCloudFronts,
                SyncedWorldTimeSec = syncedWorldTimeSec,
                HasSynopticWind = hasSynopticWind,
                SynopticWindDir = synopticWindDir,
                SynopticWindSpeedMps = synopticWindSpeedMps,
                HasCloudPlanet = hasCloudPlanet,
                CloudAtmosphereId = cloudAtmoId,
                CloudPlanetEntityId = cloudPlanetId,
                CloudPlanetCenter = cloudPlanetCenter,
                CloudPlanetAvgRadius = cloudAvgRadius,
                CloudPlanetMaxRadius = cloudMaxRadius,
                CloudPlanetAtmoRadius = cloudAtmoRadius,
                HasAuroraPlanet = hasAuroraPlanet,
                AuroraPlanetEntityId = auroraPlanetId,
                AuroraPlanetCenter = auroraCenter,
                AuroraPlanetAvgRadius = auroraAvgRadius,
                AuroraPlanetAtmoRadius = auroraAtmoRadius,
                AuroraPlanetPoleAxis = auroraPole,
                AuroraPlanetDensityFactor = auroraDensity,
                CloudPlanetAtmoAltitude = cloudAtmoAltitude,
                CloudLayerCount = cloudLayerCount,
                CloudLayerTint = cloudLayerTint,
                CloudPlanetHasAtmosphere = cloudHasAtmo,
                CameraViewProjAt0 = camViewProjAt0,
                CameraFovRad = camFovRad,
                CameraAspect = camAspect,
                IsGlobalWeather = isGlobalWeather,
                LocalWeatherCells = _localCellBuffer, // Borrowed until the next ReadLiveFrame; consumed on this thread.
                LocalWeatherCellCount = _localCellCount,
            };
        }

        static Func<MySectorWeatherComponent, TField> CompileFieldGetter<TField>(Type ownerType, string fieldName)
        {
            try
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                FieldInfo fi = ownerType.GetField(fieldName, flags);
                if (fi == null || !typeof(TField).IsAssignableFrom(fi.FieldType))
                    return null;

                ParameterExpression param = Expression.Parameter(ownerType, "c");
                Expression access = fi.FieldType == typeof(TField)
                    ? (Expression)Expression.Field(param, fi)
                    : Expression.Convert(Expression.Field(param, fi), typeof(TField));
                return Expression.Lambda<Func<MySectorWeatherComponent, TField>>(access, param).Compile();
            }
            catch
            {
                return null;
            }
        }

        void EnsureReflectionInitialized()
        {
            if (_reflectionInitialized)
                return;
            _reflectionInitialized = true;

            Type t = typeof(MySectorWeatherComponent);
            _getWeatherPlanetData = CompileFieldGetter<List<MyObjectBuilder_WeatherPlanetData>>(t, "m_weatherPlanetData");
            _getLightnings = CompileFieldGetter<IList>(t, "m_lightnings");
            _getCurrentWeather = CompileFieldGetter<MyWeatherEffectDefinition>(t, "m_currentWeather");
            _getWeatherIntensity = CompileFieldGetter<float>(t, "m_weatherIntensity");
            _getInsideClosedCockpit = CompileFieldGetter<bool>(t, "m_insideClosedCockpit");
            _getClosestPlanet = CompileFieldGetter<MyPlanet>(t, "m_closestPlanet");

            Type lightningType = t.GetNestedType("EffectLightning", BindingFlags.NonPublic | BindingFlags.Public);
            if (lightningType != null)
            {
                try
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
                    FieldInfo obField = lightningType.GetField("ObjectBuilder", flags);
                    if (obField != null && typeof(MyObjectBuilder_WeatherLightning).IsAssignableFrom(obField.FieldType))
                    {
                        ParameterExpression itemParam = Expression.Parameter(typeof(object), "item");
                        Expression access = Expression.Field(Expression.Convert(itemParam, lightningType), obField);
                        _getLightningOb = Expression.Lambda<Func<object, MyObjectBuilder_WeatherLightning>>(access, itemParam).Compile();
                    }
                }
                catch
                {
                    _getLightningOb = null;
                }
            }

            try
            {
                Type renderPlanetType = typeof(MyPlanet).Assembly.GetType("Sandbox.Game.Components.MyRenderComponentPlanet", throwOnError: false);
                if (renderPlanetType != null)
                {
                    _planetAtmoRenderIdxField = renderPlanetType.GetField(
                        "m_atmosphereRenderIndex",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                }
            }
            catch
            {
                _planetAtmoRenderIdxField = null;
            }
        }

        /// <summary>Nearest non-closed loaded planet by altitude above its average radius (zero-alloc scan of MyPlanets.GetPlanets()).</summary>
        static MyPlanet FindNearestLoadedPlanet(Vector3D camPos)
        {
            MyPlanet best = null;
            double bestAlt = double.PositiveInfinity;
            try
            {
                List<MyPlanet> all = MyPlanets.GetPlanets();
                if (all == null)
                    return null;
                for (int i = 0; i < all.Count; i++)
                {
                    MyPlanet p = all[i];
                    if (p == null || p.Closed || p.MarkedForClose || p.PositionComp == null)
                        continue;
                    Vector3D center = p.PositionComp.GetPosition();
                    if (!ShelterEvaluator.IsFiniteVec3D(center))
                        continue;
                    double alt = (camPos - center).Length() - p.AverageRadius;
                    if (!CloudField.IsFiniteDouble(alt))
                        continue;
                    if (alt < bestAlt)
                    {
                        bestAlt = alt;
                        best = p;
                    }
                }
            }
            catch
            {
                return null;
            }
            return best;
        }

        static MyPlanet FindClosestCloudPlanet(MyPlanet primaryPlanet, Vector3D camPos)
        {
            MyPlanet best = null;
            double bestNormDist = double.PositiveInfinity;

            try
            {
                List<MyPlanet> allPlanets = MyPlanets.GetPlanets();
                if (allPlanets != null && allPlanets.Count > 0)
                {
                    for (int i = 0; i < allPlanets.Count; i++)
                    {
                        ConsiderCloudPlanetCandidate(allPlanets[i], camPos, ref best, ref bestNormDist);
                    }
                }
            }
            catch
            {
            }

            if (best == null && primaryPlanet != null)
            {
                ConsiderCloudPlanetCandidate(primaryPlanet, camPos, ref best, ref bestNormDist);
            }

            return best;
        }

        static void ConsiderCloudPlanetCandidate(MyPlanet p, Vector3D camPos, ref MyPlanet best, ref double bestNormDist)
        {
            if (p == null || p.Closed || p.MarkedForClose || !p.HasAtmosphere)
                return;

            var gen = p.Generator;
            var layers = gen != null ? gen.CloudLayers : null;
            if (layers == null || layers.Count <= 0)
                return;

            Vector3D center = p.PositionComp != null ? p.PositionComp.GetPosition() : Vector3D.Zero;
            if (!ShelterEvaluator.IsFiniteVec3D(center))
                return;

            double avgR = p.AverageRadius;
            double atmoAlt = p.AtmosphereAltitude;
            double atmoR = Math.Max(p.AtmosphereRadius, avgR + atmoAlt);
            if (!CloudField.IsFiniteDouble(avgR) || !CloudField.IsFiniteDouble(atmoR) || avgR < 1000.0 || atmoR <= avgR + 200.0)
                return;

            double camDist = (camPos - center).Length();
            if (!CloudField.IsFiniteDouble(camDist))
                return;

            double normDist = camDist / atmoR;
            if (normDist > CloudField.OrbitFadeEndMultiplier)
                return;

            if (normDist < bestNormDist)
            {
                bestNormDist = normDist;
                best = p;
            }
        }

        void ReadCloudPlanetInfo(
            MyPlanet planet,
            Vector3D camPos,
            out bool hasCloudPlanet,
            out uint cloudAtmoId,
            out long cloudPlanetId,
            out Vector3D cloudPlanetCenter,
            out double cloudAvgRadius,
            out double cloudMaxRadius,
            out double cloudAtmoRadius,
            out double cloudAtmoAltitude,
            out bool cloudHasAtmo,
            out int cloudLayerCount,
            out Vector3 cloudLayerTint)
        {
            hasCloudPlanet = false;
            cloudAtmoId = uint.MaxValue;
            cloudPlanetId = 0L;
            cloudPlanetCenter = Vector3D.Zero;
            cloudAvgRadius = 0.0;
            cloudMaxRadius = 0.0;
            cloudAtmoRadius = 0.0;
            cloudAtmoAltitude = 0.0;
            cloudHasAtmo = false;
            cloudLayerCount = 0;
            cloudLayerTint = CloudField.DefaultCloudTint;

            if (planet == null || !planet.HasAtmosphere)
                return;

            Vector3D center = planet.PositionComp != null ? planet.PositionComp.GetPosition() : Vector3D.Zero;
            if (!ShelterEvaluator.IsFiniteVec3D(center))
                return;

            double avgR = planet.AverageRadius;
            double maxR = planet.MaximumRadius;
            double atmoAlt = planet.AtmosphereAltitude;
            double atmoR = Math.Max(planet.AtmosphereRadius, avgR + atmoAlt);
            if (!CloudField.IsFiniteDouble(avgR) || !CloudField.IsFiniteDouble(atmoR) || atmoR <= avgR + 200.0)
                return;

            double camDist = (camPos - center).Length();
            if (!CloudField.IsFiniteDouble(camDist) || camDist > atmoR * CloudField.OrbitFadeEndMultiplier)
                return;

            var gen = planet.Generator;
            var layers = gen != null ? gen.CloudLayers : null;
            if (layers == null || layers.Count <= 0)
                return;

            Vector3 sumTint = Vector3.Zero;
            int tintCount = 0;
            for (int i = 0; i < layers.Count; i++)
            {
                var layer = layers[i];
                if (layer == null) continue;
                Vector4 lin = layer.Color.ToLinearRGB();
                if (CloudField.IsFiniteFloat(lin.X) && CloudField.IsFiniteFloat(lin.Y) && CloudField.IsFiniteFloat(lin.Z))
                {
                    sumTint += new Vector3(lin.X, lin.Y, lin.Z);
                    tintCount++;
                }
            }

            hasCloudPlanet = true;
            cloudAtmoId = ReadPlanetAtmosphereRenderId(planet);
            cloudPlanetId = planet.EntityId;
            cloudPlanetCenter = center;
            cloudAvgRadius = avgR;
            cloudMaxRadius = maxR;
            cloudAtmoRadius = atmoR;
            cloudAtmoAltitude = CloudField.IsFiniteDouble(atmoAlt) && atmoAlt > 0.0 ? atmoAlt : 0.0;
            cloudHasAtmo = true;
            cloudLayerCount = layers.Count;
            cloudLayerTint = tintCount > 0 ? (sumTint / tintCount) : CloudField.DefaultCloudTint;
        }

        uint ReadPlanetAtmosphereRenderId(MyPlanet planet)
        {
            if (planet == null || planet.Render == null)
                return uint.MaxValue;

            try
            {
                var render = planet.Render;
                FieldInfo field = _planetAtmoRenderIdxField;
                if (field == null)
                {
                    field = render.GetType().GetField(
                        "m_atmosphereRenderIndex",
                        BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                    if (field != null)
                        _planetAtmoRenderIdxField = field;
                }
                if (field == null || !field.DeclaringType.IsInstanceOfType(render))
                    return uint.MaxValue;

                // G5: compiled typed getter (no boxed int per frame)
                Func<object, int> getIdx = _planetAtmoRenderIdxGetter;
                if (getIdx == null || !ReferenceEquals(_planetAtmoRenderIdxGetterField, field))
                {
                    getIdx = field.FieldType == typeof(int) ? CompileInstanceFieldGetter<int>(field) : null;
                    _planetAtmoRenderIdxGetter = getIdx;
                    _planetAtmoRenderIdxGetterField = field;
                }
                if (getIdx == null)
                    return uint.MaxValue;

                int idx = getIdx(render);
                uint[] ids = render.RenderObjectIDs;
                if (ids == null || idx < 0 || idx >= ids.Length)
                    return uint.MaxValue;

                return ids[idx];
            }
            catch
            {
                return uint.MaxValue;
            }
        }

        bool ReadInsideClosedCockpit(
            MySectorWeatherComponent weatherComp,
            MySession session,
            Sandbox.Game.Entities.Character.MyCharacter localChar,
            Vector3D camPos,
            out bool hasCockpitFrame,
            out bool hasUnpressurizedSeatFrame,
            out Vector3 cockpitFwd,
            out Vector3 cockpitUp,
            out Vector3 cockpitEyeCamRel)
        {
            hasCockpitFrame = false;
            hasUnpressurizedSeatFrame = false;
            cockpitFwd = Vector3.Forward;
            cockpitUp = Vector3.Up;
            cockpitEyeCamRel = Vector3.Zero;

            // Evaluate live ControlledEntity / seated character parent first so cockpit enter/exit is instantaneous
            // (no 61-tick UpdateLocalData lag) AND extract the cockpit block's fixed 3D frame so 1P glass frost
            // stays physically locked to the glass panes when the pilot pans or turns their head!
            MyCockpit cockpit = null;
            var controlled = session.ControlledEntity;
            if (controlled != null)
                cockpit = controlled.Entity as MyCockpit;
            if (cockpit == null && localChar != null)
                cockpit = localChar.Parent as MyCockpit;

            if (cockpit != null)
            {
                bool isPressurized = cockpit.BlockDefinition != null && cockpit.BlockDefinition.IsPressurized;

                // A3: the seat frame is extracted for UNPRESSURIZED seats/helms too (OpenCockpitSmall & friends).
                // The caller promotes it to a closed cockpit once the airtight RoomMask confirms SealedInterior,
                // so custom-built bridges get the same heated-windshield sightline clearance as cockpit blocks.
                bool frameValid = false;
                try
                {
                    MatrixD wm = cockpit.PositionComp != null ? cockpit.PositionComp.WorldMatrixRef : cockpit.WorldMatrix;
                    Vector3 fwd = (Vector3)wm.Forward;
                    Vector3 up = (Vector3)wm.Up;
                    if (fwd.LengthSquared() > 0.25f && up.LengthSquared() > 0.25f)
                    {
                        fwd.Normalize();
                        up.Normalize();

                        Vector3D neutralEye = wm.Translation;
                        try
                        {
                            MatrixD headMat = cockpit.GetHeadMatrix(includeY: false, includeX: false, forceHeadAnim: false, forceHeadBone: false);
                            if (ShelterEvaluator.IsFiniteVec3D(headMat.Translation))
                                neutralEye = headMat.Translation;
                        }
                        catch
                        {
                        }

                        Vector3D eyeRel = neutralEye - camPos;
                        if (ShelterEvaluator.IsFiniteVec3D(eyeRel))
                        {
                            cockpitFwd = fwd;
                            cockpitUp = up;
                            cockpitEyeCamRel = new Vector3((float)eyeRel.X, (float)eyeRel.Y, (float)eyeRel.Z);
                            frameValid = true;
                        }
                    }
                }
                catch
                {
                }

                hasCockpitFrame = frameValid && isPressurized;
                hasUnpressurizedSeatFrame = frameValid && !isPressurized;
                return isPressurized;
            }

            if (weatherComp != null && _getInsideClosedCockpit != null)
            {
                try { return _getInsideClosedCockpit(weatherComp); }
                catch { }
            }
            return false;
        }

        void LogSlowShelterScan(string scanner, long start)
        {
            long end = Stopwatch.GetTimestamp();
            if (_log == null || end < _nextShelterSpikeLog || end - start < Stopwatch.Frequency / 125)
                return;
            _nextShelterSpikeLog = end + Stopwatch.Frequency * 5;
            _log("Slow " + scanner + " scan: " + ((end - start) * 1000.0 / Stopwatch.Frequency).ToString("F2") + " ms");
        }

        void ReadCurrentWeather(
            MySectorWeatherComponent weatherComp,
            Vector3D camPos,
            out string weatherName,
            out float intensity,
            out WeatherDefHints hints,
            out WeatherArchetype archetype,
            out Vector3D weatherVelocity,
            out float windOutputModifier)
        {
            weatherName = "Clear";
            intensity = 0f;
            hints = default(WeatherDefHints);
            archetype = WeatherArchetype.Clear;
            weatherVelocity = Vector3D.Zero;
            windOutputModifier = 0f;

            MyObjectBuilder_WeatherEffect activeEffect;
            if (!weatherComp.GetWeather(camPos, out activeEffect) || activeEffect == null || string.IsNullOrEmpty(activeEffect.Weather))
                return;

            weatherName = activeEffect.Weather;
            weatherVelocity = activeEffect.Velocity;
            try
            {
                intensity = weatherComp.WeatherIntensityOverride ?? weatherComp.GetWeatherIntensity(camPos, activeEffect);
            }
            catch
            {
                intensity = _getWeatherIntensity != null ? _getWeatherIntensity(weatherComp) : 0f;
            }

            if (float.IsNaN(intensity) || float.IsInfinity(intensity) || intensity < 0f)
                intensity = 0f;
            else if (intensity > 1f)
                intensity = 1f;

            MyWeatherEffectDefinition def = null;
            if (MyDefinitionManager.Static != null)
                def = MyDefinitionManager.Static.GetWeatherEffect(weatherName);
            if (def == null && _getCurrentWeather != null)
            {
                try { def = _getCurrentWeather(weatherComp); }
                catch { def = null; }
            }

            if (def != null)
            {
                windOutputModifier = def.WindOutputModifier;
                hints = new WeatherDefHints
                {
                    FogColor = def.FogProperties.FogColor,
                    FogDensity = def.FogProperties.FogDensity,
                    FogMultiplier = def.FogProperties.FogMultiplier,
                    EffectName = def.EffectName ?? string.Empty,
                    HasLightning = def.Lightning != null,
                };
            }

            archetype = WeatherArchetypes.Classify(weatherName, hints);
        }

        void ReadStormSpheres(MySectorWeatherComponent weatherComp, Vector3D camPos, long currentPlanetEntityId)
        {
            _rawStormSpheres.Clear();
            if (currentPlanetEntityId == 0L)
                return;

            List<MyObjectBuilder_WeatherPlanetData> planetDataList = weatherComp.GetWeatherPlanetData();
            if (planetDataList == null && _getWeatherPlanetData != null)
            {
                try { planetDataList = _getWeatherPlanetData(weatherComp); }
                catch { planetDataList = null; }
            }

            if (planetDataList == null)
                return;

            for (int p = 0; p < planetDataList.Count; p++)
            {
                MyObjectBuilder_WeatherPlanetData pData = planetDataList[p];
                if (pData == null || pData.Weathers == null || pData.PlanetId != currentPlanetEntityId)
                    continue;

                for (int w = 0; w < pData.Weathers.Count; w++)
                {
                    MyObjectBuilder_WeatherEffect effect = pData.Weathers[w];
                    if (effect == null || effect.Radius <= 0f || effect.Intensity <= MinStormSphereIntensity)
                        continue;

                    MyWeatherEffectDefinition def = MyDefinitionManager.Static != null && !string.IsNullOrEmpty(effect.Weather)
                        ? MyDefinitionManager.Static.GetWeatherEffect(effect.Weather)
                        : null;

                    WeatherDefHints hints = def == null ? default(WeatherDefHints) : new WeatherDefHints
                    {
                        FogColor = def.FogProperties.FogColor,
                        FogDensity = def.FogProperties.FogDensity,
                        FogMultiplier = def.FogProperties.FogMultiplier,
                        EffectName = def.EffectName ?? string.Empty,
                        HasLightning = def.Lightning != null,
                    };

                    WeatherArchetype arch = WeatherArchetypes.Classify(effect.Weather, hints);
                    if (!ShouldIncludeStormSphere(
                        pData.PlanetId,
                        currentPlanetEntityId,
                        arch,
                        effect.Intensity,
                        hints.FogDensity,
                        hints.FogMultiplier,
                        effect.Position,
                        effect.Radius,
                        camPos))
                    {
                        continue;
                    }

                    _rawStormSpheres.Add(new StormSphereData
                    {
                        Center = effect.Position,
                        Radius = effect.Radius,
                        Intensity = effect.Intensity,
                        Archetype = arch,
                        FogColor = hints.FogColor,
                        FogDensity = hints.FogDensity,
                    });
                }
            }

            int packed = PackNearestStormSpheres(_rawStormSpheres, camPos, _packedSpheres);
            for (int i = 0; i < packed; i++)
                _packedSphereList.Add(_packedSpheres[i]);
        }

        /// <summary>
        /// Reads coating cells independently of fog density, retaining the closest footprints on overflow.
        /// </summary>
        void ReadLocalWeatherCells(MySectorWeatherComponent weatherComp, Vector3D camPos, long currentPlanetEntityId)
        {
            if (currentPlanetEntityId == 0L) return;
            List<MyObjectBuilder_WeatherPlanetData> planetDataList = weatherComp.GetWeatherPlanetData();
            if (planetDataList == null && _getWeatherPlanetData != null)
            {
                try { planetDataList = _getWeatherPlanetData(weatherComp); }
                catch { planetDataList = null; }
            }

            if (planetDataList == null)
                return;

            for (int p = 0; p < planetDataList.Count; p++)
            {
                MyObjectBuilder_WeatherPlanetData pData = planetDataList[p];
                if (pData == null || pData.Weathers == null || pData.PlanetId != currentPlanetEntityId)
                    continue;

                for (int w = 0; w < pData.Weathers.Count; w++)
                {
                    MyObjectBuilder_WeatherEffect effect = pData.Weathers[w];
                    if (effect == null || !(effect.Radius > 1f) || !(effect.Intensity > 0.02f))
                        continue;
                    if (!ShelterEvaluator.IsFiniteVec3D(effect.Position))
                        continue;
                    if (float.IsInfinity(effect.Radius) || float.IsInfinity(effect.Intensity))
                        continue;

                    string weatherName = effect.Weather;
                    if (string.IsNullOrEmpty(weatherName))
                        continue;

                    MyWeatherEffectDefinition def = MyDefinitionManager.Static?.GetWeatherEffect(weatherName);
                    WeatherDefHints hints = def == null ? default(WeatherDefHints) : new WeatherDefHints
                    {
                        FogColor = def.FogProperties.FogColor,
                        FogDensity = def.FogProperties.FogDensity,
                        FogMultiplier = def.FogProperties.FogMultiplier,
                        EffectName = def.EffectName ?? string.Empty,
                        HasLightning = def.Lightning != null,
                    };
                    WeatherArchetype arch = WeatherArchetypes.Classify(weatherName, hints);
                    if (WeatherArchetypes.ToCoatingKind(arch) == CoatingKind.None)
                        continue;

                    int slot = _localCellCount;
                    if (slot == _localCellBuffer.Length)
                    {
                        double farthest = (effect.Position - camPos).Length() - effect.Radius * 1.16;
                        for (int i = 0; i < _localCellCount; i++)
                        {
                            ref LocalWeatherCellData cell = ref _localCellBuffer[i];
                            double distance = (cell.Center - camPos).Length() - cell.Radius * 1.16;
                            if (distance > farthest)
                            {
                                farthest = distance;
                                slot = i;
                            }
                        }
                        if (slot == _localCellCount)
                            continue;
                    }
                    else
                    {
                        _localCellCount++;
                    }
                    _localCellBuffer[slot] = new LocalWeatherCellData
                    {
                        Center = effect.Position,
                        Radius = effect.Radius,
                        Intensity = effect.Intensity,
                        Archetype = arch,
                    };
                }
            }
        }

        void ReadCloudFronts(
            MySectorWeatherComponent weatherComp,
            Vector3D camPos,
            long cloudPlanetId,
            Vector3D cloudPlanetCenter,
            double cloudPlanetAvgRadius)
        {
            _rawCloudFronts.Clear();
            if (cloudPlanetId == 0L)
                return;

            double camDistFromCenter = ShelterEvaluator.IsFiniteVec3D(cloudPlanetCenter)
                ? (camPos - cloudPlanetCenter).Length()
                : 0.0;
            double effectiveMaxDist = ComputeEffectiveCloudFrontMaxDistance(camDistFromCenter, cloudPlanetAvgRadius);

            List<MyObjectBuilder_WeatherPlanetData> planetDataList = weatherComp.GetWeatherPlanetData();
            if (planetDataList == null && _getWeatherPlanetData != null)
            {
                try { planetDataList = _getWeatherPlanetData(weatherComp); }
                catch { planetDataList = null; }
            }

            if (planetDataList == null)
                return;

            for (int p = 0; p < planetDataList.Count; p++)
            {
                MyObjectBuilder_WeatherPlanetData pData = planetDataList[p];
                if (pData == null || pData.Weathers == null || pData.PlanetId != cloudPlanetId)
                    continue;

                for (int w = 0; w < pData.Weathers.Count; w++)
                {
                    MyObjectBuilder_WeatherEffect effect = pData.Weathers[w];
                    if (effect == null || effect.Radius <= 0f || effect.Intensity <= MinCloudFrontIntensity)
                        continue;

                    MyWeatherEffectDefinition def = MyDefinitionManager.Static != null && !string.IsNullOrEmpty(effect.Weather)
                        ? MyDefinitionManager.Static.GetWeatherEffect(effect.Weather)
                        : null;

                    WeatherDefHints hints = def == null ? default(WeatherDefHints) : new WeatherDefHints
                    {
                        FogColor = def.FogProperties.FogColor,
                        FogDensity = def.FogProperties.FogDensity,
                        FogMultiplier = def.FogProperties.FogMultiplier,
                        EffectName = def.EffectName ?? string.Empty,
                        HasLightning = def.Lightning != null,
                    };

                    WeatherArchetype arch = WeatherArchetypes.Classify(effect.Weather, hints);
                    if (!ShouldIncludeCloudFront(
                        pData.PlanetId,
                        cloudPlanetId,
                        arch,
                        effect.Intensity,
                        effect.Position,
                        effect.Radius,
                        camPos,
                        effectiveMaxDist))
                    {
                        continue;
                    }

                    _rawCloudFronts.Add(new CloudFrontData
                    {
                        Center = effect.Position,
                        Radius = effect.Radius,
                        Intensity = effect.Intensity,
                        Archetype = arch,
                        FormationKind = CloudField.GetFormationKind(arch),
                        Tint = CloudField.GetDefaultFrontTint(arch, hints.FogColor),
                    });
                }
            }

            int packed = PackNearestCloudFronts(_rawCloudFronts, camPos, _packedFronts, effectiveMaxDist);
            for (int i = 0; i < packed; i++)
                _packedFrontList.Add(_packedFronts[i]);
        }

        const double MaxActiveStrikeDistanceSq = 35000.0 * 35000.0;

        void ReadActiveStrikes(MySectorWeatherComponent weatherComp, Vector3D camPos)
        {
            // Expire tracked strikes even when list.Count == 0 so rapid back-to-back strikes
            // on the same lightning rod still receive fresh creation ticks.
            for (int i = 0; i < _trackedStrikes.Length; i++)
            {
                if (_trackedStrikes[i].Active && _totalReadSec - _trackedStrikes[i].LastSeenSec > 0.5)
                    _trackedStrikes[i].Active = false;
            }

            if (_getLightnings == null || _getLightningOb == null)
                return;

            IList list;
            try { list = _getLightnings(weatherComp); }
            catch { return; }
            if (list == null || list.Count == 0)
                return;

            for (int i = 0; i < list.Count; i++)
            {
                object item = list[i];
                if (item == null) continue;

                MyObjectBuilder_WeatherLightning ob;
                try { ob = _getLightningOb(item); }
                catch { continue; }
                if (ob == null || !ShelterEvaluator.IsFiniteVec3D(ob.Position)) continue;

                // Ignore off-planet / beyond-horizon strikes (> 35 km) so storms on other planets
                // or the far side of the globe never consume local lightning slots or flash local clouds.
                if (Vector3D.DistanceSquared(ob.Position, camPos) > MaxActiveStrikeDistanceSq)
                    continue;

                int creationTick = ResolveStableStrikeTick(ob.Position);
                _activeStrikes.Add(new ActiveStrikeInput
                {
                    StrikeId = 0L,
                    Position = ob.Position,
                    Color = new Vector3(ob.Color.X, ob.Color.Y, ob.Color.Z),
                    BoltLength = ob.BoltLength,
                    BoltVariation = ob.BoltVariation,
                    BoltRadius = ob.BoltRadius,
                    CreationTick = creationTick,
                    SoundCue = ob.Sound,
                });
            }
        }

        void ReadHopelessWaterState(
            Vector3D camPos,
            Vector3D planetCenter,
            double refRadius,
            double atmoRadius,
            long planetId,
            long localCharacterEntityId,
            bool allowCharacterSwimFallback,
            out float seaRadius,
            out bool underwater,
            out float eyeDepthM,
            out float underwaterFactor,
            out float localWaterSurfaceRadius,
            out byte depthSource)
        {
            depthSource = UnderwaterDepthSources.None;
            seaRadius = 0f;
            underwater = false;
            eyeDepthM = -1000f;
            underwaterFactor = 0f;
            localWaterSurfaceRadius = 0f;
            _shoreBusValid = false;
            _shoreBusHasSwash = false;
            _shoreBusSwashPhase01 = 0f;

            try
            {
                EnsureHopelessWaterReflection();

                // 1 Hz sea-radius cache (G6): the HopelessWater sea level is static per planet, so the
                // reflection walk runs at most once per second or on planet change.
                double candidateSeaR = _hwSeaCacheValue;
                if (_hwTypesFound && (planetId != _hwSeaCachePlanetId || _totalReadSec - _hwSeaCacheSec >= 1.0 || _totalReadSec < _hwSeaCacheSec))
                {
                    candidateSeaR = 0.0;
                    if (_hwGetFftLake != null)
                        TryExtractSeaRadius(_hwGetFftLake(), planetCenter, out candidateSeaR);

                    if (candidateSeaR <= 100.0 && _hwGetAllLakes != null)
                    {
                        // G7: index IList directly (no boxed IEnumerable enumerator)
                        var allLakes = _hwGetAllLakes() as IList;
                        if (allLakes != null)
                        {
                            for (int li = 0; li < allLakes.Count; li++)
                            {
                                if (TryExtractSeaRadius(allLakes[li], planetCenter, out candidateSeaR))
                                    break;
                            }
                        }
                    }

                    // a walk that finds nothing while the lists are being rebuilt is not a sea that dried up: keep the level for a few seconds
                    if (candidateSeaR > 100.0)
                        _hwSeaGoodSec = _totalReadSec;
                    else if (planetId == _hwSeaCachePlanetId && _hwSeaCacheValue > 100.0 && _totalReadSec >= _hwSeaGoodSec && _totalReadSec - _hwSeaGoodSec < 5.0)
                        candidateSeaR = _hwSeaCacheValue;
                    _hwSeaCacheValue = candidateSeaR;
                    _hwSeaCachePlanetId = planetId;
                    _hwSeaCacheSec = _totalReadSec;
                }
                else if (!_hwTypesFound)
                {
                    candidateSeaR = 0.0;
                }

                seaRadius = ResolveEffectiveSeaRadius(candidateSeaR, refRadius, atmoRadius);

                // Wave 4E: Tidewright's validated OceanShoreState row (matched by planetId) supplies the still-sea radius and
                // wave energy. Absent/invalid/foreign rows leave the reflected radius + wind fallback untouched, and an
                // inland-lake radius can never arrive here (the row only ever carries the global ocean).
                // v0.5.24: 5-out TryRead (float[9] scratch) captures live swash phase when Tidewright publishes it.
                float busSeaR, busAmp, busSea, busSwashPhase;
                bool busHasSwash;
                if (OceanShoreState.TryRead(planetId, _shoreBusScratch, out busSeaR, out busAmp, out busSea, out busSwashPhase, out busHasSwash))
                {
                    float busResolved = ResolveEffectiveSeaRadius(busSeaR, refRadius, atmoRadius);
                    if (busResolved > 100f)
                    {
                        seaRadius = busResolved;
                        _shoreBusValid = true;
                        _shoreBusAmp = busAmp;
                        _shoreBusSea = busSea;
                        _shoreBusHasSwash = busHasSwash;
                        _shoreBusSwashPhase01 = busSwashPhase;
                        _shoreHoldPlanetId = planetId; _shoreHoldSec = _totalReadSec;
                        _shoreHoldSeaR = busResolved; _shoreHoldAmp = busAmp; _shoreHoldSea = busSea;
                        _shoreHoldHasSwash = busHasSwash; _shoreHoldPhase01 = busSwashPhase; _shoreHoldOmega = busHasSwash ? _shoreBusScratch[8] : 0f;
                    }
                }
                if (!_shoreBusValid && planetId == _shoreHoldPlanetId && _totalReadSec >= _shoreHoldSec && _totalReadSec - _shoreHoldSec < OceanShoreState.ShoreHoldSeconds)
                {
                    seaRadius = _shoreHoldSeaR;
                    _shoreBusValid = true;
                    _shoreBusAmp = _shoreHoldAmp;
                    _shoreBusSea = _shoreHoldSea;
                    _shoreBusHasSwash = _shoreHoldHasSwash;
                    _shoreBusSwashPhase01 = OceanShoreState.AdvancePhase01(_shoreHoldPhase01, _shoreHoldOmega, _totalReadSec - _shoreHoldSec);
                }
                if (seaRadius > 100f && _loggedSeaPlanetId != planetId)
                {
                    _loggedSeaPlanetId = planetId;
                    if (_log != null)
                        _log(string.Format(CultureInfo.InvariantCulture, "Detected HopelessWater sea radius={0:0.0}m", seaRadius));
                }

                double nowSec = HopelessUnderwaterContract.MonoSeconds();
                float cDepth, cAmp, cImmersion, cSurfaceR;
                bool contractConfirmedDry;
                if (HopelessUnderwaterContract.TryReadEx(nowSec, planetId, out cDepth, out cAmp, out cImmersion, out cSurfaceR, out contractConfirmedDry))
                {
                    // Wave-aware shared contract wins whenever fresh (signed depth, + = submerged).
                    eyeDepthM = cDepth;
                    depthSource = UnderwaterDepthSources.Contract;
                    underwater = cDepth > 0f;
                    underwaterFactor = HopelessUnderwaterContract.ComputeFactor(cDepth, cImmersion);
                    // cSurfaceR may belong to an inland lake: it is NEVER promoted to the global PlanetSeaRadius,
                    // but IS exported as LocalWaterSurfaceRadius for lightning strike clamping and GPU water clip.
                    if (cSurfaceR > 100f)
                        localWaterSurfaceRadius = cSurfaceR;
                    return;
                }

                bool hasWaterSwim = false;
                float waterSwimDepth = -1000f;
                bool hasHydroSwim = false;
                float hydroSwimDepth = -1000f;
                if (allowCharacterSwimFallback && localCharacterEntityId != 0L)
                {
                    double nowMs = nowSec * 1000.0;
                    if (!contractConfirmedDry)
                        hasWaterSwim = TryGetBridgeEyeDepth("HopelessWorlds.Swim/1/Water", localCharacterEntityId, nowMs, out waterSwimDepth);
                    // HydroSession (rivers/streams/shallows) does not publish HopelessWorlds.Underwater/1,
                    // so attached 1P/close-3P cameras still check Swim/1/Hydro even when MovingSurface is dry.
                    hasHydroSwim = TryGetBridgeEyeDepth("HopelessWorlds.Swim/1/Hydro", localCharacterEntityId, nowMs, out hydroSwimDepth);
                }

                double camDistFromCenter = (seaRadius > 100f) ? (camPos - planetCenter).Length() : double.NaN;
                ResolveFallbackUnderwaterState(
                    allowCharacterSwimFallback,
                    contractConfirmedDry,
                    hasWaterSwim,
                    waterSwimDepth,
                    hasHydroSwim,
                    hydroSwimDepth,
                    seaRadius,
                    camDistFromCenter,
                    out underwater,
                    out eyeDepthM,
                    out underwaterFactor,
                    out depthSource);
            }
            catch
            {
                seaRadius = 0f;
                localWaterSurfaceRadius = 0f;
                underwater = false;
                eyeDepthM = -1000f;
                underwaterFactor = 0f;
                depthSource = UnderwaterDepthSources.None;
            }
        }

        void EnsureHopelessWaterReflection()
        {
            if (_hwTypesFound)
                return;
            if (_totalReadSec - _hwLastProbeSec < 5.0)
                return;
            _hwLastProbeSec = _totalReadSec;

            const BindingFlags StaticFlags = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags InstFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            Type fftType = null;
            Type waterBodyType = null;
            for (int i = 0; i < assemblies.Length; i++)
            {
                Assembly asm = assemblies[i];
                if (asm == null) continue;
                try
                {
                    if (fftType == null)
                        fftType = asm.GetType("HopelessWater.FftSeaDrive", throwOnError: false);
                    if (waterBodyType == null)
                        waterBodyType = asm.GetType("HopelessWater.WaterBody", throwOnError: false);
                    if (fftType != null && waterBodyType != null)
                        break;
                }
                catch
                {
                }
            }

            if (fftType == null && waterBodyType == null)
                return;

            _hwFftLakeProp = fftType != null ? fftType.GetProperty("Lake", StaticFlags) : null;
            _hwWaterAllProp = waterBodyType != null ? waterBodyType.GetProperty("All", StaticFlags) : null;
            _hwGetFftLake = CompileStaticPropertyGetter(_hwFftLakeProp);
            _hwGetAllLakes = CompileStaticPropertyGetter(_hwWaterAllProp);

            Type lakeType = null;
            if (_hwFftLakeProp != null)
                lakeType = _hwFftLakeProp.PropertyType;
            else if (_hwWaterAllProp != null && _hwWaterAllProp.PropertyType.IsArray)
                lakeType = _hwWaterAllProp.PropertyType.GetElementType();

            if (lakeType != null)
            {
                _hwLakeCentreField = lakeType.GetField("Centre", InstFlags);
                _hwLakeBodyField = lakeType.GetField("Body", InstFlags);
                _hwLakeSaltField = lakeType.GetField("Salt", InstFlags);
                _hwLakeSheetField = lakeType.GetField("Sheet", InstFlags);

                if (_hwLakeSheetField != null)
                {
                    Type sheetType = _hwLakeSheetField.FieldType;
                    _hwSheetGridField = sheetType.GetField("Grid", InstFlags);
                    _hwSheetLevelField = sheetType.GetField("Level", InstFlags);
                    if (_hwSheetGridField != null)
                    {
                        _hwGridR0Field = _hwSheetGridField.FieldType.GetField("R0", InstFlags);
                    }
                }
            }

            _hwTypesFound = _hwLakeCentreField != null
                && _hwLakeSheetField != null
                && _hwSheetGridField != null
                && _hwSheetLevelField != null
                && _hwGridR0Field != null;

            if (_hwTypesFound)
            {
                _hwGetBody = (_hwLakeBodyField != null && _hwLakeBodyField.FieldType == typeof(int)) ? CompileInstanceFieldGetter<int>(_hwLakeBodyField) : null;
                _hwGetSalt = (_hwLakeSaltField != null && _hwLakeSaltField.FieldType == typeof(bool)) ? CompileInstanceFieldGetter<bool>(_hwLakeSaltField) : null;
                _hwGetCentre = _hwLakeCentreField.FieldType == typeof(Vector3D) ? CompileInstanceFieldGetter<Vector3D>(_hwLakeCentreField) : null;
                _hwGetSheet = _hwLakeSheetField.FieldType.IsValueType ? null : CompileInstanceFieldGetter<object>(_hwLakeSheetField);
                _hwGetGrid = _hwSheetGridField.FieldType.IsValueType ? null : CompileInstanceFieldGetter<object>(_hwSheetGridField);
                _hwGetR0 = CompileInstanceFieldGetter<double>(_hwGridR0Field);
                _hwGetLevel = CompileInstanceFieldGetter<double>(_hwSheetLevelField);
            }
        }

        bool TryExtractSeaRadius(object lakeObj, Vector3D planetCenter, out double seaRadius)
        {
            seaRadius = 0.0;
            if (lakeObj == null || !_hwTypesFound || _hwGetCentre == null || _hwGetSheet == null
                || _hwGetGrid == null || _hwGetR0 == null || _hwGetLevel == null)
                return false;

            // G8/G9: compiled typed getters (zero boxing of int/bool/Vector3D/double per frame)
            bool isSea = _hwGetBody != null && _hwGetBody(lakeObj) == -1;
            if (!isSea && _hwGetSalt != null && _hwGetSalt(lakeObj))
                isSea = true;
            if (!isSea)
                return false;

            Vector3D centre = _hwGetCentre(lakeObj);
            if (!ShelterEvaluator.IsFiniteVec3D(centre) || (centre - planetCenter).LengthSquared() > 500.0 * 500.0)
                return false;

            object sheetObj = _hwGetSheet(lakeObj);
            if (sheetObj == null)
                return false;
            object gridObj = _hwGetGrid(sheetObj);
            if (gridObj == null)
                return false;

            double r = _hwGetR0(gridObj) + _hwGetLevel(sheetObj);
            if (double.IsNaN(r) || double.IsInfinity(r) || r <= 100.0)
                return false;

            seaRadius = r;
            return true;
        }

        static Func<object> CompileStaticPropertyGetter(PropertyInfo prop)
        {
            if (prop == null || prop.GetGetMethod(true) == null || prop.PropertyType.IsValueType)
                return null;
            try
            {
                Expression body = Expression.Property(null, prop);
                return Expression.Lambda<Func<object>>(Expression.Convert(body, typeof(object))).Compile();
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Compiled instance field getter converting the field value to <typeparamref name="TOut"/> (null if incompatible).</summary>
        static Func<object, TOut> CompileInstanceFieldGetter<TOut>(FieldInfo field)
        {
            if (field == null || field.IsStatic || field.DeclaringType == null)
                return null;
            try
            {
                ParameterExpression pObj = Expression.Parameter(typeof(object), "o");
                Expression read = Expression.Field(Expression.Convert(pObj, field.DeclaringType), field);
                Expression body = field.FieldType == typeof(TOut) ? read : Expression.Convert(read, typeof(TOut));
                return Expression.Lambda<Func<object, TOut>>(body, pObj).Compile();
            }
            catch
            {
                return null;
            }
        }

        static bool TryGetBridgeEyeDepth(string key, long entityId, double nowMs, out float eyeDepth)
        {
            eyeDepth = -1000f;
            var dict = AppDomain.CurrentDomain.GetData(key) as ConcurrentDictionary<long, double[]>;
            if (dict == null)
                return false;
            double[] row;
            if (!dict.TryGetValue(entityId, out row) || row == null || row.Length < 5)
                return false;
            double ts = row[0];
            double depth = row[4];
            if (double.IsNaN(ts) || double.IsInfinity(ts) || double.IsNaN(depth) || double.IsInfinity(depth))
                return false;
            double ageMs = nowMs - ts;
            if (ageMs < -1000.0 || ageMs > 1000.0)
                return false;
            eyeDepth = (float)depth;
            return true;
        }

        int ResolveStableStrikeTick(Vector3D pos)
        {
            int freeSlot = -1;
            int oldestSlot = 0;
            double oldestTime = double.MaxValue;

            for (int i = 0; i < _trackedStrikes.Length; i++)
            {
                if (_trackedStrikes[i].Active)
                {
                    if ((_trackedStrikes[i].Position - pos).LengthSquared() < 0.01
                        && _totalReadSec - _trackedStrikes[i].LastSeenSec < 0.35)
                    {
                        _trackedStrikes[i].LastSeenSec = _totalReadSec;
                        return _trackedStrikes[i].CreationTick;
                    }
                    if (_trackedStrikes[i].LastSeenSec < oldestTime)
                    {
                        oldestTime = _trackedStrikes[i].LastSeenSec;
                        oldestSlot = i;
                    }
                }
                else if (freeSlot < 0)
                {
                    freeSlot = i;
                }
            }

            int slot = freeSlot >= 0 ? freeSlot : oldestSlot;
            int assigned = _nextStrikeSequence++;
            _trackedStrikes[slot] = new TrackedStrike
            {
                Position = pos,
                LastSeenSec = _totalReadSec,
                CreationTick = assigned,
                Active = true,
            };
            return assigned;
        }
#endif
    }
}
