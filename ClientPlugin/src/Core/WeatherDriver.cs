using System;
using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    /// <summary>
    /// Advances physical coating inertia, deterministic multi-frequency wind waves,
    /// storm transitions, and persistent forked lightning bolts to produce an immutable
    /// WeatherFrameSnapshot each tick. Pure C# + VRageMath (zero SharpDX/Render11/Audio/UI).
    /// </summary>
    public sealed class WeatherDriver
    {
        const double EarthG = 9.81;
        const double MinPlanetGravityG = 0.05;

        // Proven coating exponential time constants (seconds)
        const double WetBuildTau = 18.0;
        const double WetDryTau = 320.0;
        const double PuddleBuildTau = 35.0;
        const double PuddleEvapTau = 260.0;
        const double RippleRiseTau = 1.5;
        const double RippleFallTau = 2.0;
        const double SnowBuildTau = 60.0;
        const double SnowMeltTau = 380.0;
        const double DustBuildTau = 45.0;
        const double DustClearTau = 420.0;
        const double RainWashTau = 18.0;

        const double IntensityRiseTau = 0.5;
        const double IntensityFallTau = 1.5;
        const double FogRiseTau = 0.5;
        const double FogFallTau = 1.5;
        const float FogActiveEpsilon = 1e-5f;
        const double RegionAnchorRadiusSq = 2048.0 * 2048.0;
        public const double WindDispWrapPeriod = 2880.0;

        /// <summary>
        /// G2/G3/G1: preallocated publish ring. Each slot owns its snapshot plus fixed storm, lightning,
        /// front and visor buffers, so steady-state Step() allocates 0 B. The game thread writes slot
        /// (seq+1) % 3 while render/audio may still read the latest or previous publish.
        /// </summary>
        public const int SnapshotRingSize = 3;

        sealed class SnapshotSlot
        {
            public readonly WeatherFrameSnapshot Snap = new WeatherFrameSnapshot();
            public readonly StormSphereData[] StormSpheres = new StormSphereData[8];
            public readonly CoatingZoneData[] CoatingZones = new CoatingZoneData[CoatingZoneTracker.Capacity];
            public readonly CloudFrontData[] Fronts = new CloudFrontData[8];
            public readonly LightningLightData[] Lights = new LightningLightData[LightningBoltSim.MaxActiveLights];
            public LightningSegment[] Segments = new LightningSegment[2048];
            public readonly VisorDropGpu[] VisorDrops = new VisorDropGpu[VisorDropletSim.MaxGpuDrops];
            public readonly uint[] VisorTiles = new uint[VisorDropletSim.TileBufferInts];
        }

        readonly LightningBoltSim _lightningSim = new LightningBoltSim();
        readonly VisorWeatherState _visorState = new VisorWeatherState();
        readonly VisorDropletSim _visorDropSim = new VisorDropletSim();
        readonly CoatingZoneTracker _coatingZones = new CoatingZoneTracker();
        // Strict surfacing tracker (visor runoff): continuous signed-depth crossing by the same eligible 1P character.
        const double SurfacingMaxDepthStepM = 2.0;
        const double SurfacingMaxJumpM = 50.0;
        bool _hasPrevDepth;
        float _prevSignedDepthM;
        long _prevCharacterId;
        byte _prevDepthSource;
        long _prevPlanetId;
        Vector3D _prevTrackEye;
        readonly SnapshotSlot[] _ring = new SnapshotSlot[SnapshotRingSize];
        int _ringIdx;
        long _publishSeq;
        readonly List<ActiveStrikeInput> _combinedStrikesScratch = new List<ActiveStrikeInput>(16);

        public WeatherDriver()
        {
            for (int i = 0; i < SnapshotRingSize; i++)
                _ring[i] = new SnapshotSlot();
        }

        float _wet;
        float _puddle;
        float _ripple;
        float _glassRain;
        float _glassSnow;
        float _snow;
        float _dust;
        float _ash;
        float _smoothedIntensity;
        float _latchedFogDensity;
        float _latchedFogMultiplier;
        Vector3 _latchedFogColor;
        long _latchedFogPlanetId;
        bool _fogWasFalling;
        double _time;
        double _windDispE1;
        double _windDispE2;
        double _extraDownFallMeters;
        double _nextPreviewStrikeSec = -1.0;
        int _previewStrikeSeq;
        uint _previewRng = 0x517CC1B7u;
        ActiveStrikeInput? _newPreviewStrike;

        // Rainbow anchor: tracks where rain last occurred for spatial gating
        Vector3D _rainbowAnchorPos;
        float _rainbowAnchorRadius;
        long _rainbowAnchorPlanetId;
        bool _hasRainbowAnchor;

        // Manual override state
        bool _manualActive;
        WeatherArchetype _manualArchetype;
        float _manualIntensity;
        bool _manualAnchorPending;
        Vector3D _manualAnchorDir;
        long _manualAnchorPlanetId;
        double _manualAnchorSurfaceRadius;
        float _manualRadius;
        float? _overrideWet;
        float? _overridePuddle;
        float? _overrideRipple;
        float? _overrideWall;
        DebugOverlayMode _debugMode = DebugOverlayMode.Off;

        // Latched orthonormal gravity basis
        Vector3 _lastUp = Vector3.Up;
        Vector3 _lastE1 = Vector3.Right;
        Vector3 _lastE2 = Vector3.Backward;

        // Sticky regional UV anchor (re-anchors only on >2048 m travel)
        bool _hasRegionAnchor;
        Vector3D _regionAnchor;
        Vector3D _lastPlanetCenter;

        public DebugOverlayMode DebugMode
        {
            get { return _debugMode; }
            set { _debugMode = value; }
        }

        public bool IsManualOverride
        {
            get { return _manualActive || _overrideWet.HasValue || _overridePuddle.HasValue || _overrideRipple.HasValue || _overrideWall.HasValue; }
        }

        public LightningBoltSim LightningSim
        {
            get { return _lightningSim; }
        }

        public VisorDropletSim VisorDropSim
        {
            get { return _visorDropSim; }
        }

        public ActiveStrikeInput? NewPreviewStrike
        {
            get { return _newPreviewStrike; }
        }

        public void SetManualOverride(WeatherArchetype archetype, float intensity)
        {
            if (_manualActive && _manualArchetype != archetype)
                _coatingZones.ClearManual();
            _manualActive = true;
            _manualArchetype = archetype;
            _manualIntensity = Clamp01(intensity);
            _manualAnchorPending = archetype != WeatherArchetype.Clear;
            _manualRadius = 0f;
            _overrideWet = null;
            _overridePuddle = null;
            _overrideRipple = null;
            _overrideWall = null;
            _nextPreviewStrikeSec = -1.0;
            _newPreviewStrike = null;
        }

        public void SetManualOverride(CoatingKind kind, float intensity)
        {
            WeatherArchetype arch;
            switch (kind)
            {
                case CoatingKind.Rain: arch = WeatherArchetype.Rain; break;
                case CoatingKind.Snow: arch = WeatherArchetype.Snow; break;
                case CoatingKind.Dust: arch = WeatherArchetype.Dust; break;
                case CoatingKind.Ash: arch = WeatherArchetype.VolcanicAsh; break;
                default: arch = WeatherArchetype.Clear; break;
            }
            SetManualOverride(arch, intensity);
        }

        public void SetChannelOverrides(float? wet, float? puddle, float? ripple, float? wall = null)
        {
            if (wet.HasValue) { _overrideWet = Clamp01(wet.Value); _wet = _overrideWet.Value; }
            if (puddle.HasValue) { _overridePuddle = Clamp01(puddle.Value); _puddle = _overridePuddle.Value; }
            if (ripple.HasValue) { _overrideRipple = Clamp01(ripple.Value); _ripple = _overrideRipple.Value; }
            if (wall.HasValue) _overrideWall = Clamp01(wall.Value);
        }

        public void ClearOverride()
        {
            _manualActive = false;
            _manualArchetype = WeatherArchetype.Clear;
            _manualIntensity = 0f;
            _manualAnchorPending = false;
            _manualRadius = 0f;
            _overrideWet = null;
            _overridePuddle = null;
            _overrideRipple = null;
            _overrideWall = null;
            _nextPreviewStrikeSec = -1.0;
            _newPreviewStrike = null;
        }

        /// <summary>
        /// True only on the frame the signed eye depth continuously crosses from submerged (&gt; 0) to surfaced (&lt;= 0)
        /// (|step| &lt; 2 m, no camera jump) for the SAME eligible 1P helmeted character on the same planet with a
        /// measured water sample. Any eligibility loss (spectator, third person, dead/respawned = new character id,
        /// teleport, lost water sample, planet change) drops the tracking so nothing can fire from stale state.
        /// </summary>
        bool TrackSurfacing(WeatherInput input, bool hasPlanet, bool visorBaseOk, Vector3D eyePos, float signedDepthM)
        {
            bool sampleOk = input.HasUnderwaterFactor
                && !float.IsNaN(signedDepthM) && !float.IsInfinity(signedDepthM)
                && signedDepthM > -500f && signedDepthM < 500f
                && input.UnderwaterDepthSource != UnderwaterDepthSources.None;
            bool eligible = hasPlanet && visorBaseOk && sampleOk
                && input.LocalCharacterEntityId != 0L
                && !input.IsSpectatorOrRemoteCamera;
            if (!eligible)
            {
                _hasPrevDepth = false;
                return false;
            }

            bool fired = false;
            if (_hasPrevDepth
                && _prevCharacterId == input.LocalCharacterEntityId
                && _prevDepthSource == input.UnderwaterDepthSource
                && _prevPlanetId == input.PlanetEntityId
                && (eyePos - _prevTrackEye).LengthSquared() <= SurfacingMaxJumpM * SurfacingMaxJumpM
                && _prevSignedDepthM > 0f
                && signedDepthM <= 0f
                && Math.Abs(signedDepthM - _prevSignedDepthM) < SurfacingMaxDepthStepM)
            {
                fired = true;
            }

            _hasPrevDepth = true;
            _prevSignedDepthM = signedDepthM;
            _prevCharacterId = input.LocalCharacterEntityId;
            _prevDepthSource = input.UnderwaterDepthSource;
            _prevPlanetId = input.PlanetEntityId;
            _prevTrackEye = eyePos;
            return fired;
        }

        public void ResetAccumulation()
        {
            _wet = 0f;
            _puddle = 0f;
            _ripple = 0f;
            _glassRain = 0f;
            _glassSnow = 0f;
            _snow = 0f;
            _dust = 0f;
            _ash = 0f;
            _smoothedIntensity = 0f;
            _latchedFogDensity = 0f;
            _latchedFogMultiplier = 0f;
            _latchedFogColor = Vector3.Zero;
            _latchedFogPlanetId = 0L;
            _fogWasFalling = false;
            _windDispE1 = 0.0;
            _windDispE2 = 0.0;
            _extraDownFallMeters = 0.0;
            _nextPreviewStrikeSec = -1.0;
            _newPreviewStrike = null;
            _lightningSim.Clear();
            _visorState.Reset();
            _visorDropSim.Reset();
            _hasPrevDepth = false;
            _hasRainbowAnchor = false;
            _rainbowAnchorPlanetId = 0;
            _coatingZones.Reset();
        }

        void ApplyManualCoatingChannels(CoatingKind kind, float intensity)
        {
            _wet = kind == CoatingKind.Rain ? intensity : 0f;
            _puddle = kind == CoatingKind.Rain ? intensity * 0.90f : 0f;
            _ripple = kind == CoatingKind.Rain ? intensity : 0f;
            _glassRain = kind == CoatingKind.Rain ? intensity : 0f;
            _glassSnow = kind == CoatingKind.Snow ? intensity : 0f;
            _snow = kind == CoatingKind.Snow ? intensity : 0f;
            _dust = kind == CoatingKind.Dust ? intensity : 0f;
            _ash = kind == CoatingKind.Ash ? intensity : 0f;
        }

        bool _meteorPreviewRequested;
        bool _sonicPreviewRequested;
        bool _plasmaPreviewRequested;
        bool _imprintPreviewRequested;
        bool _imprintsClearRequested;

        /// <summary>Queues a purely visual meteor bolide preview (/rw meteorpreview); the client plugin consumes it next frame.</summary>
        public void RequestMeteorPreview()
        {
            _meteorPreviewRequested = true;
        }

        /// <summary>Returns true exactly once per RequestMeteorPreview().</summary>
        public bool ConsumeMeteorPreviewRequest()
        {
            bool r = _meteorPreviewRequested;
            _meteorPreviewRequested = false;
            return r;
        }

        /// <summary>Queues a 4-second transonic condensation &amp; retarded sonic boom preview (/rw sonicpreview).</summary>
        public void RequestSonicPreview()
        {
            _sonicPreviewRequested = true;
        }

        /// <summary>Returns true exactly once per RequestSonicPreview().</summary>
        public bool ConsumeSonicPreviewRequest()
        {
            bool r = _sonicPreviewRequested;
            _sonicPreviewRequested = false;
            return r;
        }

        /// <summary>Queues a 4-second hypersonic reentry plasma flyby preview (/rw plasmapreview).</summary>
        public void RequestPlasmaPreview()
        {
            _plasmaPreviewRequested = true;
        }

        /// <summary>Returns true exactly once per RequestPlasmaPreview().</summary>
        public bool ConsumePlasmaPreviewRequest()
        {
            bool r = _plasmaPreviewRequested;
            _plasmaPreviewRequested = false;
            return r;
        }

        /// <summary>Queues BT-3 live imprint/wear/kick preview in front of the camera (/rw imprintpreview).</summary>
        public void RequestImprintPreview()
        {
            _imprintPreviewRequested = true;
        }

        /// <summary>Returns true exactly once per RequestImprintPreview().</summary>
        public bool ConsumeImprintPreviewRequest()
        {
            bool r = _imprintPreviewRequested;
            _imprintPreviewRequested = false;
            return r;
        }

        /// <summary>Queues a wipe of the toroidal atlas, grid battle wear, and active kick particles (/rw imprints clear).</summary>
        public void RequestImprintsClear()
        {
            _imprintsClearRequested = true;
        }

        /// <summary>Returns true exactly once per RequestImprintsClear().</summary>
        public bool ConsumeImprintsClearRequest()
        {
            bool r = _imprintsClearRequested;
            _imprintsClearRequested = false;
            return r;
        }

        /// <summary>Mirrors LightningPass.MaxSegments (Core cannot reference the SharpDX pass).</summary>
        public const int MaxPublishedSegments = 1024;

        /// <summary>
        /// Liquid-only rainbow moisture 0..1. Rain / Thunderstorm / Hail: max(localIntensity, 0.85 * wetness); post-rain mist
        /// (Clear with wetness &gt; 0.05): 0.85 * wetness; always scaled by dryFade. Exactly 0 without a planet, when disabled,
        /// underwater (dryFade ~ 0) and for every non-liquid archetype (Snow, Blizzard, Dust, Sandstorm, VolcanicAsh,
        /// AlienSpores, Fog, ElectricStorm, WindOnly).
        /// </summary>
        public static float ComputeRainbowMoisture(bool hasPlanet, bool enableRainbow, WeatherArchetype effArchetype, float localIntensity, float wetness, float dryFade)
        {
            return ComputeRainbowMoisture(hasPlanet, enableRainbow, effArchetype, localIntensity, wetness, dryFade,
                0f, 99999f, 1f, true, false, 0f, 1f);
        }

        /// <summary>
        /// Extended rainbow moisture with tropospheric altitude, atmosphere fraction and spatial gating.
        /// </summary>
        public static float ComputeRainbowMoisture(
            bool hasPlanet, bool enableRainbow, WeatherArchetype effArchetype,
            float localIntensity, float wetness, float dryFade,
            float camAltM, float cloudBaseAlt, float atmoFrac,
            bool isGlobalWeather,
            bool hasRainbowAnchor, float horizDistFromAnchor, float anchorRadius)
        {
            if (!hasPlanet || !enableRainbow || float.IsNaN(dryFade) || dryFade <= 1e-4f
                || float.IsNaN(localIntensity) || float.IsNaN(wetness)
                || float.IsNaN(camAltM) || float.IsNaN(cloudBaseAlt) || float.IsNaN(atmoFrac)
                || float.IsNaN(horizDistFromAnchor) || cloudBaseAlt <= 0f
                || (!isGlobalWeather && hasRainbowAnchor && anchorRadius <= 0f))
                return 0f;

            float m;
            switch (effArchetype)
            {
                case WeatherArchetype.Rain:
                case WeatherArchetype.Thunderstorm:
                case WeatherArchetype.Hail:
                    m = Math.Max(localIntensity, wetness * 0.85f);
                    break;
                case WeatherArchetype.Clear:
                    m = wetness > 0.05f ? wetness * 0.85f : 0f;
                    break;
                default:
                    return 0f;
            }
            m = m * (dryFade > 1f ? 1f : dryFade);
            m = m < 0f ? 0f : (m > 1f ? 1f : m);
            if (m <= 0f) return 0f;

            // Altitude gate: raindrops only below cloud base
            float altEdge0 = cloudBaseAlt * 0.65f;
            float altEdge1 = cloudBaseAlt * 1.05f;
            float tAlt = Clamp01((camAltM - altEdge0) / (altEdge1 - altEdge0));
            float altGate = 1f - tAlt * tAlt * (3f - 2f * tAlt);

            // Atmosphere gate: fade out as atmosphere thins
            float tAtmo = Clamp01((atmoFrac - 0.55f) / (0.80f - 0.55f));
            float atmoGate = tAtmo * tAtmo * (3f - 2f * tAtmo);

            // Spatial gate: localize to rain area on local-weather planets
            float horizGate = 1f;
            if (!isGlobalWeather && hasRainbowAnchor)
            {
                float hEdge0 = anchorRadius * 0.85f;
                float hEdge1 = anchorRadius * 1.45f;
                float tH = Clamp01((horizDistFromAnchor - hEdge0) / (hEdge1 - hEdge0));
                horizGate = 1f - tH * tH * (3f - 2f * tH);
            }

            return m * altGate * atmoGate * horizGate;
        }

        public static void BuildGravityBasis(Vector3D gravity, ref Vector3 up, ref Vector3 e1, ref Vector3 e2, out float gravG)
        {
            double mag = IsFiniteVec3D(gravity) ? gravity.Length() : 0.0;
            gravG = (float)(mag / EarthG);
            if (mag > 0.05)
            {
                Vector3D uD = -gravity / mag;
                up = new Vector3((float)uD.X, (float)uD.Y, (float)uD.Z);
                up.Normalize();
            }

            if (float.IsNaN(up.X) || float.IsNaN(up.Y) || float.IsNaN(up.Z) || up.LengthSquared() < 0.5f)
                up = Vector3.Up;

            Vector3 refAxis = Math.Abs(up.Y) < 0.92f ? Vector3.Up : Vector3.Right;
            e1 = Vector3.Cross(refAxis, up);
            float e1Len = e1.Length();
            if (e1Len < 1e-4f)
                e1 = Vector3.Right;
            else
                e1 /= e1Len;

            e2 = Vector3.Cross(up, e1);
            e2.Normalize();
        }

        /// <summary>
        /// Converts SE's 60 Hz multiplayer-synchronized GameplayFrameCounter to monotonic
        /// simulation seconds, completely decoupled from MySession.ElapsedGameTime (which SE's
        /// Admin Menu Time-of-Day slider overwrites by thousands of seconds when scrubbing the sun!).
        /// </summary>
        public static double ResolveSyncedSimSeconds(int gameplayFrameCounter, double fallbackSec)
        {
            if (gameplayFrameCounter >= 0 && gameplayFrameCounter < int.MaxValue - 1000)
                return gameplayFrameCounter / 60.0;
            return (!double.IsNaN(fallbackSec) && !double.IsInfinity(fallbackSec) && fallbackSec >= 0.0)
                ? fallbackSec
                : 0.0;
        }

        /// <summary>
        /// Deterministic synoptic wind direction and multi-frequency gust scalar seeded solely
        /// by (syncedWorldTimeSec, planetEntityId) so all clients and a server agree bit-for-bit.
        /// </summary>
        public static void ComputeWindField(
            double syncedWorldTimeSec,
            long planetEntityId,
            Vector3 e1,
            Vector3 e2,
            float stormIntensity,
            out Vector3 windDir,
            out float windGust)
        {
            double t = (double.IsNaN(syncedWorldTimeSec) || double.IsInfinity(syncedWorldTimeSec)) ? 0.0 : syncedWorldTimeSec;
            float intensity = Clamp01(stormIntensity);

            Vector3 safeE1 = IsFiniteVec3(e1) && e1.LengthSquared() > 0.25f ? Vector3.Normalize(e1) : Vector3.Right;
            Vector3 safeE2 = IsFiniteVec3(e2) && e2.LengthSquared() > 0.25f ? Vector3.Normalize(e2) : Vector3.Backward;

            ulong h = Hash64((ulong)planetEntityId);
            double baseAzimuth = ((h & 0xFFFFFFFFu) / 4294967296.0) * (2.0 * Math.PI);
            double phaseA = (((h >> 32) & 0xFFFFu) / 65536.0) * (2.0 * Math.PI);
            double phaseB = (((h >> 48) & 0xFFFFu) / 65536.0) * (2.0 * Math.PI);

            double angle = baseAzimuth
                + t * 0.008
                + 0.28 * Math.Sin(t * 0.071 + phaseA)
                + 0.14 * Math.Sin(t * 0.193 + phaseB);

            float ca = (float)Math.Cos(angle);
            float sa = (float)Math.Sin(angle);
            windDir = safeE1 * ca + safeE2 * sa;
            float lenSq = windDir.LengthSquared();
            if (float.IsNaN(lenSq) || lenSq < 1e-6f)
                windDir = safeE1;
            else
                windDir /= (float)Math.Sqrt(lenSq);

            double w1 = 0.5 + 0.5 * Math.Sin(t * 0.17 + phaseA);
            double w2 = 0.5 + 0.5 * Math.Sin(t * 0.43 + phaseB * 1.37);
            double w3 = 0.5 + 0.5 * Math.Sin(t * 1.13 + phaseA * 0.73 + phaseB);
            double gustWave = 0.50 * w1 + 0.32 * w2 + 0.18 * w3;

            float amplitude = 0.15f + 0.85f * intensity;
            windGust = Clamp01((float)(gustWave * amplitude));
        }

        public WeatherFrameSnapshot Step(
            double dtSeconds,
            WeatherInput input,
            double syncedWorldTimeSec,
            long planetEntityId,
            WeatherConfig config = null)
        {
            input.SyncedWorldTimeSec = syncedWorldTimeSec;
            input.PlanetEntityId = planetEntityId;
            return Step(dtSeconds, input, config);
        }

        public WeatherFrameSnapshot Step(double dtSeconds, WeatherInput input, WeatherConfig config)
        {
            if (config == null) config = WeatherConfig.CreateDefault();
            double dt = (double.IsNaN(dtSeconds) || double.IsInfinity(dtSeconds) || dtSeconds < 0.0)
                ? 0.0
                : Math.Min(dtSeconds, 10.0);
            _time += dt;
            _newPreviewStrike = null;
            SnapshotSlot slot = _ring[(_ringIdx + 1) % SnapshotRingSize];

            Vector3D eyePos = IsFiniteVec3D(input.CameraPos) ? input.CameraPos : Vector3D.Zero;
            Vector3D planetCenter = IsFiniteVec3D(input.PlanetCenter) ? input.PlanetCenter : Vector3D.Zero;
            double refRadius = (double.IsNaN(input.PlanetRefRadius) || double.IsInfinity(input.PlanetRefRadius) || input.PlanetRefRadius < 0.0)
                ? 0.0 : input.PlanetRefRadius;
            double atmoRadius = (double.IsNaN(input.PlanetAtmoRadius) || double.IsInfinity(input.PlanetAtmoRadius) || input.PlanetAtmoRadius < refRadius)
                ? refRadius : input.PlanetAtmoRadius;

            float gravG;
            BuildGravityBasis(input.Gravity, ref _lastUp, ref _lastE1, ref _lastE2, out gravG);

            bool hasPlanet = (gravG >= MinPlanetGravityG || input.InVisualAtmosphereShell) && (input.HasPlanet || refRadius > 1.0);
            Vector3D fromCenter = eyePos - planetCenter;
            double camDist = hasPlanet ? fromCenter.Length() : 0.0;
            if (hasPlanet && input.InVisualAtmosphereShell && gravG < MinPlanetGravityG && camDist > 1.0)
            {
                float unusedRadialG;
                BuildGravityBasis((-fromCenter / camDist) * EarthG, ref _lastUp, ref _lastE1, ref _lastE2, out unusedRadialG);
            }
            // Compute cloud deck profile BEFORE lightning simulation so every bolt origin is strictly
            // clamped inside the lower-middle storm cloud belly (never originating above/outside the cloud!).
            CloudPlanetProfile cloudProfile = default(CloudPlanetProfile);
            bool hasCloudPlanet = false;
            uint cloudAtmoId = uint.MaxValue;
            long cloudPlanetEntityId = 0L;
            Vector3D cloudPlanetCenter = Vector3D.Zero;
            if (input.HasCloudPlanet && IsFiniteVec3D(input.CloudPlanetCenter))
            {
                double camDistFromCloudCenter = (eyePos - input.CloudPlanetCenter).Length();
                cloudProfile = CloudField.ComputePlanetProfile(
                    input.CloudPlanetAvgRadius,
                    input.CloudPlanetMaxRadius,
                    input.CloudPlanetAtmoRadius,
                    input.CloudPlanetHasAtmosphere,
                    input.CloudLayerCount,
                    input.CloudLayerTint,
                    camDistFromCloudCenter,
                    input.CloudPlanetAtmoAltitude,
                    input.CloudPlanetEntityId,
                    input.SyncedWorldTimeSec,
                    config.CloudRegimeOverride);
                if (cloudProfile.HasClouds)
                {
                    hasCloudPlanet = true;
                    cloudAtmoId = input.CloudAtmosphereId;
                    cloudPlanetEntityId = input.CloudPlanetEntityId;
                    cloudPlanetCenter = input.CloudPlanetCenter;
                }
            }

            WeatherArchetype liveArchetype = (!string.IsNullOrWhiteSpace(input.LiveWeatherName) && input.LiveArchetype == WeatherArchetype.Clear)
                ? WeatherArchetypes.Classify(input.LiveWeatherName, input.LiveHints)
                : input.LiveArchetype;
            float liveIntensity = Clamp01(input.LiveIntensity);

            bool localCloudDeck = hasPlanet && hasCloudPlanet && cloudPlanetEntityId == input.PlanetEntityId;
            double cloudCamDist = localCloudDeck ? (eyePos - cloudPlanetCenter).Length() : camDist;
            bool belowCloudTop = !localCloudDeck || cloudCamDist < cloudProfile.CloudTopRadius;
            float manualHorizWeight = 0f;
            if (_manualActive && (hasPlanet || hasCloudPlanet))
            {
                long planetId = hasPlanet ? input.PlanetEntityId : cloudPlanetEntityId;
                if (_manualRadius > 0f && _manualAnchorPlanetId != planetId)
                    _manualRadius = 0f;

                bool useCloudRadius = hasCloudPlanet && (!hasPlanet || localCloudDeck);
                Vector3D radial = hasPlanet ? fromCenter : eyePos - cloudPlanetCenter;
                double dist = hasPlanet ? camDist : radial.Length();
                double surfaceRadius = useCloudRadius ? input.CloudPlanetAvgRadius : refRadius;
                if (_manualAnchorPending && dist > 0.0 && !double.IsInfinity(dist))
                {
                    _manualAnchorPending = false;
                    _manualAnchorDir = radial / dist;
                    _manualAnchorPlanetId = planetId;
                    _manualAnchorSurfaceRadius = surfaceRadius;
                    _manualRadius = Math.Max(3500f, Math.Min(11000f, 0.16f * (float)surfaceRadius));
                }

                if (hasPlanet && _manualRadius > 0f && dist > 0.0 && !double.IsInfinity(dist))
                {
                    double cosAngle = Vector3D.Dot(radial / dist, _manualAnchorDir);
                    double arcDist = _manualAnchorSurfaceRadius * Math.Acos(Math.Max(-1.0, Math.Min(1.0, cosAngle)));
                    manualHorizWeight = FadeOut(_manualRadius * 0.72f, _manualRadius * 1.18f, arcDist);
                }
                else if (hasPlanet && eyePos == Vector3D.Zero && planetCenter == Vector3D.Zero)
                    manualHorizWeight = 1f; // Synthetic origin inputs have no radial direction.
            }

            WeatherArchetype siteArchetype = _manualActive ? _manualArchetype : liveArchetype;
            float precipAltitudeWeight = hasPlanet
                ? GetPrecipAltitudeWeight(siteArchetype, localCloudDeck, cloudProfile, cloudCamDist, camDist - refRadius, atmoRadius - refRadius)
                : 0f;
            double atmoHeight = atmoRadius - refRadius;
            float fogAltitudeWeight = localCloudDeck
                ? FadeOut(cloudProfile.CloudTopRadius, cloudProfile.CloudTopRadius + 2000.0, cloudCamDist)
                : (refRadius <= 1.0 ? 1f
                    : (atmoHeight > 1.0 ? FadeOut(atmoHeight * 0.55, atmoHeight * 0.85, camDist - refRadius)
                        : FadeOut(1200.0, 2800.0, camDist - refRadius)));

            WeatherArchetype effArchetype;
            float effIntensity;
            if (!hasPlanet)
            {
                effArchetype = WeatherArchetype.Clear;
                effIntensity = 0f;
                ResetAccumulation();
            }
            else if (_manualActive)
            {
                effArchetype = manualHorizWeight > 0f ? _manualArchetype : WeatherArchetype.Clear;
                effIntensity = _manualArchetype == WeatherArchetype.Clear ? 0f : _manualIntensity * manualHorizWeight;
                _smoothedIntensity = effIntensity;
                ApplyManualCoatingChannels(WeatherArchetypes.ToCoatingKind(effArchetype),
                    belowCloudTop ? effIntensity * precipAltitudeWeight : 0f);
            }
            else
            {
                effArchetype = liveArchetype;
                effIntensity = liveIntensity;
                _smoothedIntensity = Approach(_smoothedIntensity, effIntensity, dt,
                    effIntensity > _smoothedIntensity ? IntensityRiseTau : IntensityFallTau);

                CoatingKind coatingKind = WeatherArchetypes.ToCoatingKind(effArchetype);
                float deposition = effIntensity * precipAltitudeWeight;
                float targetRain = coatingKind == CoatingKind.Rain ? deposition : 0f;
                float targetSnow = coatingKind == CoatingKind.Snow ? deposition : 0f;
                float targetDust = coatingKind == CoatingKind.Dust ? deposition : 0f;
                float targetAsh = coatingKind == CoatingKind.Ash ? deposition : 0f;

                double dScale = config.DissipationScale > 0.05f ? config.DissipationScale : 1.0;
                float prevSnow = _snow;
                _snow = Approach(_snow, targetSnow, dt, targetSnow > _snow ? SnowBuildTau : (targetRain > 0.1f ? RainWashTau : SnowMeltTau * dScale));
                float snowMeltDamp = prevSnow > _snow ? Clamp01((prevSnow - _snow) * 18.0f) * 0.35f : 0f;

                float targetWet = Math.Max(targetRain, snowMeltDamp);
                _wet = Approach(_wet, targetWet, dt, targetWet > _wet ? WetBuildTau : WetDryTau * dScale);

                float targetPuddle = targetRain * 0.92f;
                _puddle = Approach(_puddle, targetPuddle, dt, targetPuddle > _puddle ? PuddleBuildTau : PuddleEvapTau * dScale);

                _ripple = Approach(_ripple, targetRain, dt, targetRain > _ripple ? RippleRiseTau : RippleFallTau);

                // Dedicated cockpit/window glass rain timer: builds quickly when rain starts and dries
                // completely in ~5.0 seconds after rain stops (independent of slow 320s ground wetness!).
                if (targetRain > _glassRain)
                {
                    _glassRain = Approach(_glassRain, targetRain, dt, 1.6);
                }
                else if (dt > 0.0)
                {
                    _glassRain = Math.Max(targetRain, _glassRain - (float)(dt / 5.0));
                }

                // Dedicated cockpit/window glass frost timer: freezes crisply in ~10s during Snow/Blizzard
                // and defrosts smoothly in ~12s when clear or sheltered (decoupled from slow 60s/380s ground snow!).
                if (targetSnow > _glassSnow)
                {
                    _glassSnow = Approach(_glassSnow, targetSnow, dt, 10.0);
                }
                else if (dt > 0.0)
                {
                    _glassSnow = Math.Max(targetSnow, _glassSnow - (float)(dt / 12.0));
                }

                double dustTau = targetDust > _dust ? DustBuildTau : (targetRain > 0.15f ? RainWashTau : DustClearTau * dScale);
                double ashTau = targetAsh > _ash ? DustBuildTau : (targetRain > 0.15f ? RainWashTau : DustClearTau * dScale);
                _dust = Approach(_dust, targetDust, dt, dustTau);
                _ash = Approach(_ash, targetAsh, dt, ashTau);
            }

            if (hasPlanet)
            {
                float channelWeight = !belowCloudTop ? 0f
                    : _manualActive && _manualArchetype != WeatherArchetype.Clear ? manualHorizWeight * precipAltitudeWeight
                    : 1f;
                if (_overrideWet.HasValue) _wet = _overrideWet.Value * channelWeight;
                if (_overridePuddle.HasValue) _puddle = _overridePuddle.Value * channelWeight;
                if (_overrideRipple.HasValue) _ripple = _overrideRipple.Value * channelWeight;
                if (_overrideWet.HasValue || _overrideRipple.HasValue)
                    _glassRain = Math.Max(_overrideRipple ?? 0f, _overrideWet ?? 0f) * channelWeight;
            }

            // Snap tiny residuals to exact 0 so idle bypass activates cleanly
            if (_wet < 0.0005f) _wet = 0f;
            if (_puddle < 0.0005f) _puddle = 0f;
            if (_ripple < 0.0005f) _ripple = 0f;
            if (_glassRain < 0.0005f) _glassRain = 0f;
            if (_glassSnow < 0.0005f) _glassSnow = 0f;
            if (_snow < 0.0005f) _snow = 0f;
            if (_dust < 0.0005f) _dust = 0f;
            if (_ash < 0.0005f) _ash = 0f;
            if (_smoothedIntensity < 0.0005f) _smoothedIntensity = 0f;
            float localWeight = siteArchetype == WeatherArchetype.Fog ? fogAltitudeWeight : precipAltitudeWeight;
            float localIntensity = _smoothedIntensity * localWeight;

            bool localizedCoating = hasPlanet && !input.IsGlobalWeather && input.LocalWeatherCells != null;
            int coatingZoneCount = 0;
            if (localizedCoating)
            {
                _coatingZones.BeginFrame(input.PlanetEntityId);
                bool hasManualZone = _manualActive && _manualRadius > 1f && _manualAnchorPlanetId == input.PlanetEntityId;
                CoatingKind manualKind = WeatherArchetypes.ToCoatingKind(_manualArchetype);
                if (hasManualZone && manualKind != CoatingKind.None)
                {
                    _coatingZones.Upsert(planetCenter + _manualAnchorDir * _manualAnchorSurfaceRadius,
                        _manualRadius, manualKind, _manualIntensity, eyePos, isManual: true);
                }

                CoatingKind siteKind = WeatherArchetypes.ToCoatingKind(effArchetype);
                bool matched = hasManualZone;
                int cellCount = Math.Min(input.LocalWeatherCellCount, input.LocalWeatherCells.Count);
                for (int i = 0; i < cellCount; i++)
                {
                    LocalWeatherCellData cell = input.LocalWeatherCells[i];
                    CoatingKind kind = WeatherArchetypes.ToCoatingKind(cell.Archetype);
                    if (kind == CoatingKind.None)
                        continue;
                    if (!_coatingZones.Upsert(cell.Center, cell.Radius, kind, cell.Intensity, eyePos))
                        continue;
                    matched |= kind == siteKind && (cell.Center - eyePos).LengthSquared() <= (double)cell.Radius * cell.Radius;
                }

                // Script-injected weather has no live footprint. Keep a fixed center while the camera remains nearby.
                if (!matched && siteKind != CoatingKind.None && effIntensity > 0.01f && belowCloudTop && precipAltitudeWeight > 0f)
                    _coatingZones.Upsert(eyePos, 2500f, siteKind, effIntensity * precipAltitudeWeight, eyePos, 0.60f, trackMovement: false);

                // Individual /rw channels also need a footprint on a clear local-weather planet when no active zone covers the eye.
                bool hasActiveZoneAtEye = (hasManualZone && manualKind != CoatingKind.None) || matched;
                if (!hasActiveZoneAtEye && belowCloudTop && Math.Max(_overrideWet ?? 0f, Math.Max(_overridePuddle ?? 0f,
                    Math.Max(_overrideRipple ?? 0f, _overrideWall ?? 0f))) > 0f)
                {
                    Vector3D center = hasManualZone ? planetCenter + _manualAnchorDir * _manualAnchorSurfaceRadius : eyePos;
                    _coatingZones.Upsert(center, hasManualZone ? _manualRadius : 2500f,
                        CoatingKind.None, 1f, eyePos, 0.60f, isManual: _manualActive);
                }
                coatingZoneCount = _coatingZones.AdvanceAndPack(dt, config, eyePos, slot.CoatingZones,
                    _manualActive, _overrideWet, _overridePuddle, _overrideRipple, _overrideWall);
            }
            else
            {
                _coatingZones.Reset();
            }

            // Deterministic wind field + CPU-integrated tangent wind & camera-descent fall displacement (wrapped modulo 2880m)
            Vector3 camVel = SanitizeCameraVelocity(input.CameraVelocity);
            Vector3 windDir;
            float windGust;
            ComputeWindField(input.SyncedWorldTimeSec, input.PlanetEntityId, _lastE1, _lastE2, localIntensity, out windDir, out windGust);
            if (input.HasSynopticWind && IsFiniteVec3(input.SynopticWindDir))
            {
                Vector3 synTan = input.SynopticWindDir - _lastUp * Vector3.Dot(input.SynopticWindDir, _lastUp);
                float synLenSq = synTan.LengthSquared();
                if (!float.IsNaN(synLenSq) && !float.IsInfinity(synLenSq) && synLenSq > 1e-6f)
                {
                    windDir = synTan / (float)Math.Sqrt(synLenSq);
                    if (!float.IsNaN(input.SynopticWindSpeedMps) && !float.IsInfinity(input.SynopticWindSpeedMps) && input.SynopticWindSpeedMps > 0f)
                    {
                        float speedNorm = Clamp01(input.SynopticWindSpeedMps / 25.0f);
                        windGust = Clamp01(0.25f * windGust + 0.75f * speedNorm);
                    }
                }
            }
            if (hasPlanet && dt > 0.0)
            {
                float gustScale = 0.55f + 0.90f * Clamp01(windGust);
                double windU = Vector3.Dot(windDir, _lastE1);
                double windV = Vector3.Dot(windDir, _lastE2);
                _windDispE1 = WrapPositive(_windDispE1 + windU * gustScale * dt, WindDispWrapPeriod);
                _windDispE2 = WrapPositive(_windDispE2 + windV * gustScale * dt, WindDispWrapPeriod);
            }

            if (localIntensity == 0f || effArchetype == WeatherArchetype.Clear)
            {
                _extraDownFallMeters = 0.0;
            }
            else if (dt > 0.0)
            {
                double camDownSpeed = Math.Max(0.0, -Vector3.Dot(camVel, _lastUp));
                _extraDownFallMeters = WrapPositive(_extraDownFallMeters + camDownSpeed * 1.15 * dt, WindDispWrapPeriod);
            }

            // Planet-relative altitude & sticky 2048 m regional anchor
            Vector3D upD = new Vector3D(_lastUp.X, _lastUp.Y, _lastUp.Z);
            float camAltRel = (float)(Vector3D.Dot(fromCenter, upD) - refRadius);
            if (float.IsNaN(camAltRel) || float.IsInfinity(camAltRel))
                camAltRel = 0f;

            if (!_hasRegionAnchor
                || (planetCenter - _lastPlanetCenter).LengthSquared() > 1.0
                || (eyePos - _regionAnchor).LengthSquared() > RegionAnchorRadiusSq)
            {
                _regionAnchor = eyePos;
                _lastPlanetCenter = planetCenter;
                _hasRegionAnchor = true;
            }

            // Fog has its own altitude envelope: cloud-falling precipitation can stop before fog does.
            // Smooth AUTO fade-out & recovery prevents 1-frame binary fog snaps when GetWeather() transiently
            // reads Clear at a storm edge/seam, while preserving instant manual previews, exact zero on fresh
            // Clear/WindOnly (ignoring baseline planet fog), and exact altitude cutoffs above the cloud deck.
            Vector3 fogColor;
            float fogDensity;
            float fogMultiplier;
            bool hasWeatherFogAtCam = (effArchetype != WeatherArchetype.Clear
                && effArchetype != WeatherArchetype.WindOnly
                && _smoothedIntensity > 0.01f);

            if (!hasPlanet || fogAltitudeWeight == 0f)
            {
                fogColor = Vector3.Zero;
                fogDensity = 0f;
                fogMultiplier = 0f;
                _latchedFogDensity = 0f;
                _latchedFogMultiplier = 0f;
                _latchedFogColor = Vector3.Zero;
                _latchedFogPlanetId = hasPlanet ? input.PlanetEntityId : 0L;
                _fogWasFalling = false;
            }
            else if (_manualActive)
            {
                if (!hasWeatherFogAtCam)
                {
                    fogColor = Vector3.Zero;
                    fogDensity = 0f;
                    fogMultiplier = 0f;
                }
                else
                {
                    WeatherArchetypes.GetDefaultFogProperties(effArchetype, effIntensity, out fogColor, out fogDensity, out fogMultiplier);
                }
                _latchedFogDensity = fogDensity;
                _latchedFogMultiplier = fogMultiplier;
                _latchedFogColor = fogColor;
                _latchedFogPlanetId = input.PlanetEntityId;
                _fogWasFalling = false;
            }
            else
            {
                if (_latchedFogPlanetId != input.PlanetEntityId)
                {
                    _latchedFogDensity = 0f;
                    _latchedFogMultiplier = 0f;
                    _latchedFogColor = Vector3.Zero;
                    _latchedFogPlanetId = input.PlanetEntityId;
                    _fogWasFalling = false;
                }

                if (hasWeatherFogAtCam)
                {
                    float rawDensity = SanitizeNonNeg(input.FogDensity);
                    float rawMult = SanitizeNonNeg(input.FogMultiplier);
                    Vector3 rawColor = SanitizeColor(input.FogColor);
                    float targetMult = rawMult > 0f ? rawMult : (rawDensity > 0f ? 1.0f : 0f);

                    if (_fogWasFalling && _latchedFogDensity > FogActiveEpsilon && rawDensity > _latchedFogDensity)
                    {
                        _latchedFogDensity = ApproachExp(_latchedFogDensity, rawDensity, dt, FogRiseTau);
                        _latchedFogMultiplier = ApproachExp(_latchedFogMultiplier, targetMult, dt, FogRiseTau);
                        _latchedFogColor = new Vector3(
                            ApproachExp(_latchedFogColor.X, rawColor.X, dt, FogRiseTau),
                            ApproachExp(_latchedFogColor.Y, rawColor.Y, dt, FogRiseTau),
                            ApproachExp(_latchedFogColor.Z, rawColor.Z, dt, FogRiseTau));
                        if (Math.Abs(rawDensity - _latchedFogDensity) <= rawDensity * 0.01f + FogActiveEpsilon)
                            _fogWasFalling = false;
                    }
                    else
                    {
                        _latchedFogDensity = rawDensity;
                        _latchedFogMultiplier = targetMult;
                        _latchedFogColor = rawColor;
                        _fogWasFalling = false;
                    }
                }
                else if (_latchedFogDensity > FogActiveEpsilon)
                {
                    _fogWasFalling = true;
                    _latchedFogDensity = ApproachExp(_latchedFogDensity, 0f, dt, FogFallTau);
                    if (_latchedFogDensity <= FogActiveEpsilon)
                    {
                        _latchedFogDensity = 0f;
                        _latchedFogMultiplier = 0f;
                        _latchedFogColor = Vector3.Zero;
                        _fogWasFalling = false;
                    }
                }
                else
                {
                    _latchedFogDensity = 0f;
                    _latchedFogMultiplier = 0f;
                    _latchedFogColor = Vector3.Zero;
                    _fogWasFalling = false;
                }

                fogColor = _latchedFogColor;
                fogDensity = _latchedFogDensity;
                fogMultiplier = _latchedFogMultiplier;
            }
            fogDensity *= fogAltitudeWeight;

            // Storm spheres (max 8) packed into the slot's fixed buffer (zero-alloc, G3)
            int stormSphereCount = 0;
            CloudFormationKind manualFormation = CloudField.GetFormationKind(_manualArchetype);
            bool manualCell = _manualRadius > 0f && _manualIntensity > 0f && manualFormation >= CloudFormationKind.StratusFog;
            if (manualCell && hasPlanet && input.PlanetEntityId == _manualAnchorPlanetId && fogAltitudeWeight > 0f)
            {
                WeatherArchetypes.GetDefaultFogProperties(_manualArchetype, 1f, out Vector3 cellFogColor, out float cellFogDensity, out _);
                slot.StormSpheres[stormSphereCount++] = new StormSphereData
                {
                    Center = planetCenter + _manualAnchorDir * _manualAnchorSurfaceRadius,
                    Radius = _manualRadius,
                    Intensity = _manualIntensity * fogAltitudeWeight,
                    Archetype = _manualArchetype,
                    FogColor = cellFogColor,
                    FogDensity = cellFogDensity,
                };
            }
            if (hasPlanet && fogAltitudeWeight > 0f && input.StormSpheres != null)
            {
                for (int i = 0; i < input.StormSpheres.Count && stormSphereCount < slot.StormSpheres.Length; i++)
                {
                    StormSphereData sp = input.StormSpheres[i];
                    sp.Intensity *= fogAltitudeWeight;
                    slot.StormSpheres[stormSphereCount++] = sp;
                }
            }
            StormSphereData[] stormSpheres = stormSphereCount > 0 ? slot.StormSpheres : WeatherFrameSnapshot.EmptyStormSpheres;
            // Strike water-surface clamping radius (zero-alloc, computed once per frame before lightning section).
            // Uses input.PlanetSeaRadius (global ocean) everywhere, plus input.LocalWaterSurfaceRadius (local lake)
            // on lake-only planets or nearby (<= 2.5 km) when submerged in an elevated lake.
            double seaWaterR = 0.0;
            double localLakeWaterR = 0.0;
            if (hasPlanet)
            {
                float rawSeaR = (!float.IsNaN(input.PlanetSeaRadius) && !float.IsInfinity(input.PlanetSeaRadius))
                    ? input.PlanetSeaRadius : 0f;
                float rawLakeR = (!float.IsNaN(input.LocalWaterSurfaceRadius) && !float.IsInfinity(input.LocalWaterSurfaceRadius))
                    ? input.LocalWaterSurfaceRadius : 0f;
                if (rawSeaR > 1f)
                    seaWaterR = (double)rawSeaR;
                bool camSubmerged = input.CameraUnderwater
                    || (input.HasUnderwaterFactor && !float.IsNaN(input.UnderwaterFactor)
                        && !float.IsInfinity(input.UnderwaterFactor) && input.UnderwaterFactor > 0.01f);
                if (rawLakeR > 100f && (seaWaterR <= 1.0 || (camSubmerged && rawLakeR > seaWaterR)))
                    localLakeWaterR = (double)rawLakeR;
            }
            double strikeWaterR = localLakeWaterR > seaWaterR ? localLakeWaterR : seaWaterR;


            // Persistent forked lightning update (manual /rw thunder|storm AND natural/admin AUTO thunderstorms)
            LightningSegment[] segments = WeatherFrameSnapshot.EmptyLightningSegments;
            int segmentCount = 0;
            LightningLightData[] lights = WeatherFrameSnapshot.EmptyLightningLights;
            int lightCount = 0;
            float flashIntensity = 0f;

            bool isLightningArchetype = effArchetype == WeatherArchetype.Thunderstorm
                || effArchetype == WeatherArchetype.ElectricStorm
                || (!_manualActive && effArchetype == WeatherArchetype.Sandstorm && input.LiveHints.HasLightning);
            float previewIntensity = config.EnableLightning && hasPlanet && belowCloudTop && isLightningArchetype
                ? localIntensity : 0f;
            float minLightningIntensity = _manualActive ? 0.10f : 0.12f;
            bool wantPreviewLightning = previewIntensity > minLightningIntensity;

            // Detect newly observed vanilla/mod strikes via LightningBoltSim's active+retired tables (zero-alloc,
            // exact upper-32-bit prefix check, handles concurrent strikes and position-hashed StrikeId==0 strikes).
            // Evaluate against the same water-clamped strike position passed to _lightningSim.Update so StrikeId==0
            // position hashes match across consecutive ticks!
            bool sawNewVanillaStrike = false;
            if (hasPlanet && config.EnableLightning && input.ActiveStrikes != null && input.ActiveStrikes.Count > 0)
            {
                for (int i = 0; i < input.ActiveStrikes.Count; i++)
                {
                    ActiveStrikeInput candidate = input.ActiveStrikes[i];
                    double candR = (localLakeWaterR > seaWaterR && Vector3D.DistanceSquared(candidate.Position, eyePos) <= 2500.0 * 2500.0)
                        ? localLakeWaterR : seaWaterR;
                    if (candR > 1.0)
                        ClampStrikeToWaterSurface(ref candidate, planetCenter, candR);
                    if (_lightningSim.IsUnseenNonPreviewStrike(candidate))
                    {
                        sawNewVanillaStrike = true;
                        break;
                    }
                }
            }

            IReadOnlyList<ActiveStrikeInput> strikesForSim = input.ActiveStrikes;
            if (!wantPreviewLightning)
            {
                _nextPreviewStrikeSec = -1.0;
            }
            else
            {
                if (_nextPreviewStrikeSec < 0.0)
                {
                    _nextPreviewStrikeSec = _manualActive
                        ? _time + 0.40
                        : _time + (0.65 + NextPreviewFloat() * 0.70);
                }

                if (sawNewVanillaStrike)
                {
                    double backoff = _time + 2.50;
                    if (_nextPreviewStrikeSec < backoff)
                        _nextPreviewStrikeSec = backoff;
                }

                if (_time >= _nextPreviewStrikeSec)
                {
                    if (_manualActive)
                    {
                        _nextPreviewStrikeSec = _time + (2.0 + NextPreviewFloat() * 2.5);
                    }
                    else
                    {
                        float strength = Clamp01((previewIntensity - 0.12f) / 0.88f);
                        double minGap = 7.5 - 4.9 * strength;
                        double jitterSpan = 5.5 - 2.3 * strength;
                        _nextPreviewStrikeSec = _time + (minGap + NextPreviewFloat() * jitterSpan);
                    }
                    ActiveStrikeInput preview = SpawnPreviewStrike(
                        effArchetype, eyePos, input.CameraForward,
                        _manualActive ? null : stormSpheres, _manualActive ? 0 : stormSphereCount);
                    // Clamp preview origin to water surface so underwater players never see bolts anchored below water.
                    double prevR = (localLakeWaterR > seaWaterR && Vector3D.DistanceSquared(preview.Position, eyePos) <= 2500.0 * 2500.0)
                        ? localLakeWaterR : seaWaterR;
                    ClampStrikeToWaterSurface(ref preview, planetCenter, prevR);
                    _newPreviewStrike = preview;

                    _combinedStrikesScratch.Clear();
                    if (input.ActiveStrikes != null)
                    {
                        for (int i = 0; i < input.ActiveStrikes.Count; i++)
                            _combinedStrikesScratch.Add(input.ActiveStrikes[i]);
                    }
                    _combinedStrikesScratch.Add(preview);
                    strikesForSim = _combinedStrikesScratch;
                }
            }
            // Clamp ALL strikes (vanilla, admin, preview) above the water surface — zero-alloc, reuses _combinedStrikesScratch.
            if (strikeWaterR > 1.0 && strikesForSim != null && strikesForSim.Count > 0)
            {
                if (!ReferenceEquals(strikesForSim, _combinedStrikesScratch))
                {
                    _combinedStrikesScratch.Clear();
                    for (int i = 0; i < strikesForSim.Count; i++)
                        _combinedStrikesScratch.Add(strikesForSim[i]);
                    strikesForSim = _combinedStrikesScratch;
                }
                for (int i = 0; i < _combinedStrikesScratch.Count; i++)
                {
                    ActiveStrikeInput s = _combinedStrikesScratch[i];
                    double rClamp = (localLakeWaterR > seaWaterR && Vector3D.DistanceSquared(s.Position, eyePos) <= 2500.0 * 2500.0)
                        ? localLakeWaterR : seaWaterR;
                    if (rClamp > 1.0)
                        ClampStrikeToWaterSurface(ref s, planetCenter, rClamp);
                    _combinedStrikesScratch[i] = s;
                }
            }


            if (hasPlanet && config.EnableLightning)
            {
                _lightningSim.Update(
                    dt,
                    strikesForSim,
                    eyePos,
                    _lastUp,
                    cloudPlanetCenter,
                    localCloudDeck ? cloudProfile.CloudBaseRadius : 0f,
                    localCloudDeck ? cloudProfile.CloudTopRadius : 0f,
                    localCloudDeck,
                    previewIntensity);
                int simSegCount = _lightningSim.Segments.Count;
                if (simSegCount > 0)
                {
                    if (slot.Segments.Length < simSegCount)
                        slot.Segments = new LightningSegment[Math.Max(simSegCount, slot.Segments.Length * 2)];
                    segments = slot.Segments;
                    for (int i = 0; i < simSegCount; i++)
                        segments[i] = _lightningSim.Segments[i];
                    segmentCount = simSegCount;
                }
                if (_lightningSim.ActiveLights.Count > 0)
                {
                    lightCount = Math.Min(_lightningSim.ActiveLights.Count, slot.Lights.Length);
                    lights = slot.Lights;
                    for (int i = 0; i < lightCount; i++)
                        lights[i] = _lightningSim.ActiveLights[i];
                }
                flashIntensity = _lightningSim.MaxFlashIntensity;
            }
            else
            {
                _lightningSim.Clear();
            }

            // Atmospheric meteors / bolides: plasma ribbons are appended after lightning (reserving room under the GPU segment cap)
            // and the strongest meteor lights fill spare lightning-light slots so clouds and fog glow with the fireball.
            MeteorBolideCore meteors = input.Meteors;
            if (meteors != null && config.EnableMeteorFx)
            {
                int mSeg = meteors.SegmentCount;
                if (mSeg > 0)
                {
                    int keep = Math.Min(segmentCount, Math.Max(0, MaxPublishedSegments - mSeg));
                    int total = keep + mSeg;
                    if (slot.Segments.Length < total)
                    {
                        var grown = new LightningSegment[Math.Max(total, slot.Segments.Length * 2)];
                        Array.Copy(slot.Segments, grown, Math.Min(keep, slot.Segments.Length));
                        slot.Segments = grown;
                    }
                    else if (keep > 0 && !ReferenceEquals(segments, slot.Segments))
                    {
                        Array.Copy(segments, slot.Segments, keep);
                    }
                    segments = slot.Segments;
                    Array.Copy(meteors.Segments, 0, segments, keep, mSeg);
                    segmentCount = total;
                }

                int spare = slot.Lights.Length - lightCount;
                int take = Math.Min(spare, meteors.SnapshotLightCount);
                if (take > 0)
                {
                    lights = slot.Lights;
                    for (int i = 0; i < take; i++)
                        lights[lightCount + i] = meteors.SnapshotLights[i];
                    lightCount += take;
                }
            }

            Vector3 sunDir = SanitizeSunDirection(input.SunDirection, _lastUp);
            Vector3 sunCol = SanitizeSunColor(input.SunColor);

            float outWet = Clamp01(_wet * config.WetStrength);
            float outPuddle = Clamp01(_puddle * config.PuddleStrength);
            float outRipple = Clamp01(_ripple * config.RippleStrength);
            float outWall = Clamp01((_overrideWall ?? Math.Max(_ripple, _wet * 0.65f)) * config.WallStreakStrength);
            float outSnow = Clamp01(_snow * config.SnowStrength);
            float outDust = Clamp01(_dust * config.DustStrength);
            float outAsh = Clamp01(_ash * config.AshStrength);

            float planetSeaRadius = (hasPlanet
                && !float.IsNaN(input.PlanetSeaRadius)
                && !float.IsInfinity(input.PlanetSeaRadius)
                && input.PlanetSeaRadius > 0f)
                ? input.PlanetSeaRadius
                : 0f;
            bool cameraUnderwater = hasPlanet && input.CameraUnderwater;
            float underwaterFactor = 0f;
            float underwaterEyeDepthM = -1000f;
            if (hasPlanet)
            {
                if (input.HasUnderwaterFactor
                    && !float.IsNaN(input.UnderwaterFactor) && !float.IsInfinity(input.UnderwaterFactor)
                    && !float.IsNaN(input.UnderwaterEyeDepthM) && !float.IsInfinity(input.UnderwaterEyeDepthM))
                {
                    underwaterFactor = Clamp01(input.UnderwaterFactor);
                    underwaterEyeDepthM = input.UnderwaterEyeDepthM;
                }
                else if (cameraUnderwater)
                {
                    // Legacy callers that only know the boolean: treat as fully (deeply) submerged.
                    underwaterFactor = 1f;
                    underwaterEyeDepthM = 1000f;
                }
            }

            // Global-ocean eye depth (flat sea sphere only): drives the coating-pass skip. Never derived from a local lake.
            float oceanEyeDepthM = -1000f;
            if (hasPlanet && planetSeaRadius > 1f)
                oceanEyeDepthM = (float)((double)planetSeaRadius - (eyePos - planetCenter).Length());

            // Shoreline wetness energy: validated OceanShoreState bus row, else a wind-derived proxy (never a lake value).
            float shoreAmpProxyM, shoreSeaState01;
            bool hasShoreSwashPhase = false;
            float shoreSwashPhase01 = 0f;
            if (input.HasShoreBus && !float.IsNaN(input.ShoreAmpProxyM) && !float.IsNaN(input.ShoreSeaState01))
            {
                shoreAmpProxyM = input.ShoreAmpProxyM;
                shoreSeaState01 = input.ShoreSeaState01;
                if (input.HasShoreSwashPhase && !float.IsNaN(input.ShoreSwashPhase01) && !float.IsInfinity(input.ShoreSwashPhase01))
                {
                    hasShoreSwashPhase = true;
                    shoreSwashPhase01 = input.ShoreSwashPhase01;
                }
            }
            else
            {
                OceanShoreState.FallbackFromWind(input.HasSynopticWind ? input.SynopticWindSpeedMps : 4f, out shoreAmpProxyM, out shoreSeaState01);
            }

            float cloudBaseCoverage = hasCloudPlanet ? cloudProfile.BaseCoverage : 0f;

            int cloudFrontCount = 0;
            if (manualCell && hasCloudPlanet && cloudPlanetEntityId == _manualAnchorPlanetId)
            {
                slot.Fronts[cloudFrontCount++] = new CloudFrontData
                {
                    Center = cloudPlanetCenter + _manualAnchorDir * _manualAnchorSurfaceRadius,
                    Radius = _manualRadius,
                    Intensity = _manualIntensity,
                    Archetype = _manualArchetype,
                    FormationKind = manualFormation,
                    Tint = CloudField.GetDefaultFrontTint(_manualArchetype, Vector3.Zero),
                };
            }
            if (hasCloudPlanet && input.CloudFronts != null)
            {
                for (int i = 0; i < input.CloudFronts.Count && cloudFrontCount < slot.Fronts.Length; i++)
                    slot.Fronts[cloudFrontCount++] = input.CloudFronts[i];
            }
            CloudFrontData[] cloudFronts = cloudFrontCount > 0 ? slot.Fronts : WeatherFrameSnapshot.EmptyCloudFronts;

            Matrix camViewProjAt0 = CloudField.IsFiniteMatrix(input.CameraViewProjAt0)
                ? input.CameraViewProjAt0
                : Matrix.Identity;
            float camFovRad = (float.IsNaN(input.CameraFovRad) || float.IsInfinity(input.CameraFovRad) || input.CameraFovRad <= 0f)
                ? 0f
                : input.CameraFovRad;

            CloudFormationKind cloudFormationKind = CloudField.GetFormationKind(effArchetype);
            bool hasMatchingFront = false;
            for (int i = 0; i < cloudFrontCount; i++)
            {
                if (slot.Fronts[i].FormationKind == cloudFormationKind || slot.Fronts[i].Archetype == effArchetype)
                {
                    hasMatchingFront = true;
                    break;
                }
            }
            if (!hasMatchingFront)
            {
                for (int i = 0; i < stormSphereCount; i++)
                {
                    if (slot.StormSpheres[i].Archetype == effArchetype || CloudField.GetFormationKind(slot.StormSpheres[i].Archetype) == cloudFormationKind)
                    {
                        hasMatchingFront = true;
                        break;
                    }
                }
            }
            bool stormAlreadyLocalized = cloudFormationKind >= CloudFormationKind.StratusFog && hasMatchingFront;
            float cloudFormationStrength = cloudFormationKind == CloudFormationKind.CumulusFair || stormAlreadyLocalized
                ? 0f : Clamp01(_smoothedIntensity);
            float unusedAnvilScale;
            float unusedShelfStrength;
            float cloudVirgaBoost;
            float cloudWindShear;
            CloudField.GetFormationProfile(
                cloudFormationKind,
                cloudFormationStrength,
                out unusedAnvilScale,
                out unusedShelfStrength,
                out cloudVirgaBoost,
                out cloudWindShear);

            bool visorBaseOk = VisorWeatherState.CanRenderVisor(
                hasPlanet,
                false,
                input.IsFirstPerson,
                input.IsSpectatorOrRemoteCamera,
                input.InClosedCockpit,
                input.HelmetEnabled,
                config.EnableVisor && (!_manualActive || (belowCloudTop && manualHorizWeight > 0f && precipAltitudeWeight > 0f)),
                config.VisorIntensity);
            // Diving with the visor otherwise active HOLDS visor state (no wipe); surfacing seeds a runoff burst.
            bool visorHoldUnderwater = cameraUnderwater && visorBaseOk;
            bool visorCanRender = visorBaseOk && !cameraUnderwater;
            bool surfacedThisFrame = TrackSurfacing(input, hasPlanet, visorBaseOk, eyePos, underwaterEyeDepthM);
            if (!visorHoldUnderwater)
                _visorState.Step(dt, effArchetype, localIntensity, input.ShelterState, visorCanRender);

            float visorGravX, visorGravY, visorWindX, visorWindY;
            VisorWeatherState.ProjectScreenGravityAndWind(
                _lastUp,
                input.CameraRight,
                input.CameraUp,
                camVel,
                windDir,
                windGust,
                out visorGravX,
                out visorGravY,
                out visorWindX,
                out visorWindY);

            float rawVisorGravX, rawVisorGravY;
            VisorWeatherState.ProjectRawScreenGravity(
                _lastUp,
                input.CameraRight,
                input.CameraUp,
                out rawVisorGravX,
                out rawVisorGravY);

            bool visorIsLiquidPrecip = (effArchetype == WeatherArchetype.Rain
                || effArchetype == WeatherArchetype.Thunderstorm
                || effArchetype == WeatherArchetype.Hail);
            float visorRainRate = (visorCanRender && input.ShelterState == CameraShelterState.OpenOutdoors && visorIsLiquidPrecip)
                ? localIntensity
                : 0f;
            float camAspect = (!float.IsNaN(input.CameraAspect) && !float.IsInfinity(input.CameraAspect) && input.CameraAspect >= 0.5f && input.CameraAspect <= 4.0f)
                ? input.CameraAspect
                : (16.0f / 9.0f);

            if (!visorHoldUnderwater)
            {
                _visorDropSim.Step(
                    dt,
                    visorRainRate,
                    rawVisorGravX,
                    rawVisorGravY,
                    visorWindX,
                    visorWindY,
                    camAspect,
                    visorCanRender);
                if (surfacedThisFrame)
                    _visorDropSim.SeedSurfacingRunoff(camAspect, rawVisorGravX, rawVisorGravY);
            }

            // G1: pack visor drops/tiles straight into the slot's preallocated buffers (no per-frame arrays)
            VisorDropGpu[] visorDrops = WeatherFrameSnapshot.EmptyVisorDrops;
            uint[] visorTiles = WeatherFrameSnapshot.EmptyVisorTiles;
            int visorDropCount = 0;
            bool visorPackDrops = visorBaseOk && (visorCanRender || _visorDropSim.HasAnyDrops);
            if (visorPackDrops && _visorDropSim.HasAnyDrops)
            {
                int packedDrops = _visorDropSim.PackGpuBuffers(slot.VisorDrops, slot.VisorTiles, camAspect);
                if (packedDrops > 0)
                {
                    visorDrops = slot.VisorDrops;
                    visorTiles = slot.VisorTiles;
                    visorDropCount = packedDrops;
                }
            }

            bool hasCockpitFrame = input.InClosedCockpit
                && input.HasCockpitFrame
                && IsFiniteVec3(input.CockpitForward)
                && IsFiniteVec3(input.CockpitUp)
                && IsFiniteVec3(input.CockpitEyeCamRel)
                && input.CockpitForward.LengthSquared() > 0.25f
                && input.CockpitUp.LengthSquared() > 0.25f;
            Vector3 cockpitFwd = hasCockpitFrame ? Vector3.Normalize(input.CockpitForward) : Vector3.Forward;
            Vector3 cockpitUp = hasCockpitFrame ? Vector3.Normalize(input.CockpitUp) : Vector3.Up;
            Vector3 cockpitEyeCamRel = hasCockpitFrame ? input.CockpitEyeCamRel : Vector3.Zero;

            // Rainbow anchor: track where rain last occurred for spatial gating
            bool isLiquidRain = (effArchetype == WeatherArchetype.Rain || effArchetype == WeatherArchetype.Thunderstorm || effArchetype == WeatherArchetype.Hail) && effIntensity > 0.04f;
            if (isLiquidRain && hasPlanet)
            {
                if (_manualActive && _manualRadius > 0f)
                {
                    _rainbowAnchorPos = eyePos; // manual cell center approximation
                    _rainbowAnchorRadius = _manualRadius;
                }
                else
                {
                    _rainbowAnchorPos = eyePos;
                    _rainbowAnchorRadius = 2500f;
                }
                _rainbowAnchorPlanetId = input.PlanetEntityId;
                _hasRainbowAnchor = true;
            }
            if (_hasRainbowAnchor && (input.PlanetEntityId != _rainbowAnchorPlanetId || _wet < 0.02f))
            {
                _hasRainbowAnchor = false;
            }

            float rbCamAltM = hasPlanet ? (float)(camDist - refRadius) : 0f;
            float rbCloudBaseAlt;
            if (localCloudDeck)
                rbCloudBaseAlt = (float)(cloudProfile.CloudBaseRadius - refRadius);
            else
                rbCloudBaseAlt = (float)((atmoRadius - refRadius) * 0.35);
            rbCloudBaseAlt = rbCloudBaseAlt < 800f ? 800f : (rbCloudBaseAlt > 3500f ? 3500f : rbCloudBaseAlt);
            float rbAtmoFrac = hasPlanet ? Clamp01((float)((atmoRadius - camDist) / Math.Max(atmoRadius - refRadius, 1.0))) : 0f;
            float rbHorizDist = _hasRainbowAnchor ? (float)(eyePos - _rainbowAnchorPos).Length() : 0f;

            WeatherFrameSnapshot snap = slot.Snap;
            snap.Set(
                outWet, outPuddle, outRipple, outWall, outSnow, outDust, outAsh,
                (float)(_time % 3600.0),
                double.IsNaN(input.SyncedWorldTimeSec) ? 0.0 : input.SyncedWorldTimeSec,
                localIntensity,
                windDir,
                windGust,
                _lastUp, _lastE1, _lastE2,
                eyePos, camVel, _regionAnchor, planetCenter, refRadius, atmoRadius, hasPlanet, input.PlanetEntityId,
                camAltRel, gravG,
                sunDir, sunCol,
                liveArchetype, effArchetype, liveIntensity, input.LiveWeatherName,
                fogColor, fogDensity, fogMultiplier,
                IsManualOverride, _debugMode,
                input.ShelterState, input.HelmetEnabled, input.IsFirstPerson, input.InClosedCockpit, input.RealisticSound,
                stormSpheres, stormSphereCount,
                segments, lights, lightCount, flashIntensity,
                config.Quality,
                config.DetailFadeStart, config.DetailFadeEnd,
                config.ShelterFadeStart, config.ShelterFadeEnd,
                config.FarFadeStart, config.MaxDistance,
                config.FogDensityScale, config.PrecipIntensityScale, config.CloudCoverageBias,
                config.VisorIntensity, config.WorldGlassIntensity, config.ThunderVolumeScale,
                (float)_windDispE1, (float)_windDispE2, (float)_extraDownFallMeters,
                planetSeaRadius,
                (!float.IsNaN(input.LocalWaterSurfaceRadius) && !float.IsInfinity(input.LocalWaterSurfaceRadius) && input.LocalWaterSurfaceRadius >= 0f) ? input.LocalWaterSurfaceRadius : 0f,
                cameraUnderwater,
                hasCloudPlanet,
                cloudAtmoId,
                cloudPlanetEntityId,
                cloudPlanetCenter,
                hasCloudPlanet ? cloudProfile.CloudBaseRadius : 0f,
                hasCloudPlanet ? cloudProfile.CloudTopRadius : 0f,
                hasCloudPlanet ? cloudProfile.AnvilTopRadius : 0f,
                cloudBaseCoverage,
                hasCloudPlanet ? cloudProfile.CloudTint : CloudField.DefaultCloudTint,
                hasCloudPlanet ? cloudProfile.OrbitFade : 0f,
                camViewProjAt0,
                camFovRad,
                cloudFormationKind,
                cloudFormationStrength,
                cloudWindShear,
                cloudVirgaBoost,
                cloudFronts,
                cloudFrontCount,
                input.IsSpectatorOrRemoteCamera,
                visorHoldUnderwater ? 0f : _visorState.Rain,
                visorHoldUnderwater ? 0f : _visorState.Frost,
                visorHoldUnderwater ? 0f : _visorState.Grit,
                visorGravX,
                visorGravY,
                visorWindX,
                visorWindY,
                Clamp01(_glassRain),
                visorDrops,
                visorDropCount,
                visorTiles,
                Clamp01(_glassSnow),
                hasCockpitFrame,
                cockpitFwd,
                cockpitUp,
                cockpitEyeCamRel,
                segmentCount,
                hasCloudPlanet ? cloudProfile.Regime : SynopticRegime.Clear,
                hasCloudPlanet ? cloudProfile.RegimeBlend : -1f,
                hasCloudPlanet ? cloudProfile.RegimeClearWeight : 0f,
                underwaterFactor,
                underwaterEyeDepthM,
                oceanEyeDepthM,
                ComputeRainbowMoisture(hasPlanet, config.EnableRainbow, effArchetype, localIntensity, outWet, 1f - underwaterFactor,
                    rbCamAltM, rbCloudBaseAlt, rbAtmoFrac, !localizedCoating, _hasRainbowAnchor, rbHorizDist, _rainbowAnchorRadius),
                shoreAmpProxyM,
                shoreSeaState01,
                hasShoreSwashPhase,
                shoreSwashPhase01,
                input.HasAuroraPlanet,
                input.AuroraPlanetEntityId,
                input.AuroraPlanetCenter,
                input.AuroraPlanetAvgRadius,
                input.AuroraPlanetAtmoRadius,
                input.AuroraPlanetPoleAxis,
                input.AuroraPlanetDensityFactor,
                input.CloudPlanetAtmoRadius,
                localizedCoating ? slot.CoatingZones : WeatherFrameSnapshot.EmptyCoatingZones,
                coatingZoneCount,
                localizedCoating);

            snap.Sequence = ++_publishSeq;
            _ringIdx = (_ringIdx + 1) % SnapshotRingSize;
            return snap;
        }

        // Owns raw, world-space accumulation. Render snapshots receive separate, config-scaled copies.
        sealed class CoatingZoneTracker
        {
            public const int Capacity = 8;
            const float VisibleStrength = 0.005f;
            readonly CoatingZoneData[] _zones = new CoatingZoneData[Capacity];
            readonly CoatingKind[] _kinds = new CoatingKind[Capacity];
            readonly float[] _targets = new float[Capacity];
            readonly bool[] _liveTracked = new bool[Capacity];
            readonly bool[] _manualOwned = new bool[Capacity];
            readonly Vector3D[] _lastWake = new Vector3D[Capacity];
            long _planetId;
            bool _tracking;

            public void Reset()
            {
                if (!_tracking) return;
                Array.Clear(_zones, 0, Capacity);
                Array.Clear(_liveTracked, 0, Capacity);
                Array.Clear(_manualOwned, 0, Capacity);
                _tracking = false;
            }

            public void ClearManual()
            {
                for (int i = 0; i < Capacity; i++)
                    if (_manualOwned[i])
                    {
                        _zones[i] = default;
                        _liveTracked[i] = false;
                        _manualOwned[i] = false;
                    }
            }

            public void BeginFrame(long planetId)
            {
                if (_planetId != planetId)
                    Reset();
                _planetId = planetId;
                _tracking = true;
                for (int i = 0; i < Capacity; i++)
                    _zones[i].Active = false;
            }

            // Live cells follow their moving SE centers; seeded stationary wakes retain old deposits.
            public bool Upsert(Vector3D center, float radius, CoatingKind kind, float intensity, Vector3D eye,
                float anchorFraction = 0.08f, bool isManual = false, bool trackMovement = true)
            {
                if (!(radius > 1f) || float.IsInfinity(radius)
                    || !(intensity > 0f) || float.IsInfinity(intensity) || !IsFiniteVec3D(center))
                    return false;

                int empty = -1, match = -1;
                double nearest = Math.Max(radius * (trackMovement && !isManual ? 0.45f : anchorFraction),
                    trackMovement && !isManual ? 500f : 0f);
                nearest *= nearest;
                for (int i = 0; i < Capacity; i++)
                {
                    ref CoatingZoneData zone = ref _zones[i];
                    if (zone.Radius == 0f)
                    {
                        if (empty < 0) empty = i;
                        continue;
                    }
                    if (_manualOwned[i] != isManual || _kinds[i] != kind
                        || Math.Abs(zone.Radius - radius) > radius * 0.08f
                        || (!isManual && _liveTracked[i] != trackMovement))
                        continue;
                    double distance = (zone.Center - center).LengthSquared();
                    if (distance <= nearest)
                    {
                        nearest = distance;
                        match = i;
                    }
                }

                if (match < 0)
                {
                    match = empty;
                    if (match < 0)
                    {
                        double weakest = double.MaxValue, farthestInactive = double.MinValue;
                        for (int i = 0; i < Capacity; i++)
                        {
                            if (_zones[i].Active || _liveTracked[i]) continue;
                            double strength = Peak(in _zones[i]);
                            double edge = DistanceToEdge(_zones[i].Center, _zones[i].Radius, eye);
                            if (strength < weakest || (strength == weakest && edge > farthestInactive))
                            {
                                weakest = strength;
                                farthestInactive = edge;
                                match = i;
                            }
                        }
                        if (match < 0)
                        {
                            double farthest = DistanceToEdge(center, radius, eye);
                            for (int i = 0; i < Capacity; i++)
                            {
                                double edge = DistanceToEdge(_zones[i].Center, _zones[i].Radius, eye);
                                if (edge > farthest)
                                {
                                    farthest = edge;
                                    match = i;
                                }
                            }
                            if (match < 0) return true;
                        }
                    }
                    _zones[match] = new CoatingZoneData { Center = center, Radius = radius };
                    _kinds[match] = kind;
                    _manualOwned[match] = isManual;
                    _lastWake[match] = center;
                }
                else if (trackMovement && !isManual)
                {
                    double wakeDistance = Math.Max(radius * 0.45f, 350f);
                    if ((center - _lastWake[match]).LengthSquared() >= wakeDistance * wakeDistance
                        && Peak(in _zones[match]) > VisibleStrength)
                    {
                        DropWake(match, eye);
                        _lastWake[match] = center;
                    }
                    _zones[match].Center = center;
                    _zones[match].Radius = radius;
                }
                intensity = Clamp01(intensity);
                _targets[match] = _zones[match].Active ? Math.Max(_targets[match], intensity) : intensity;
                _zones[match].Active = true;
                _liveTracked[match] = trackMovement && !isManual;
                return true;
            }

            void DropWake(int source, Vector3D eye)
            {
                int slot = -1;
                double weakest = double.MaxValue, farthest = double.MinValue;
                for (int i = 0; i < Capacity; i++)
                {
                    if (i == source || _zones[i].Active || _liveTracked[i]) continue;
                    if (_zones[i].Radius == 0f) { slot = i; break; }
                    double strength = Peak(in _zones[i]);
                    double edge = DistanceToEdge(_zones[i].Center, _zones[i].Radius, eye);
                    if (strength < weakest || (strength == weakest && edge > farthest))
                    {
                        weakest = strength;
                        farthest = edge;
                        slot = i;
                    }
                }
                if (slot < 0) return;
                _zones[slot] = _zones[source];
                _zones[slot].Center = _lastWake[source];
                _zones[slot].Active = false;
                _zones[slot].Ripple = 0f;
                _zones[slot].Wall = 0f;
                _kinds[slot] = _kinds[source];
                _targets[slot] = 0f;
                _liveTracked[slot] = false;
                _manualOwned[slot] = false;
            }

            static double DistanceToEdge(Vector3D center, float radius, Vector3D eye)
            {
                return (center - eye).Length() - radius * 1.16; // 1.08 fade-out + up to 0.08 inward noise.
            }

            static float Peak(in CoatingZoneData z)
            {
                return Math.Max(Math.Max(Math.Max(z.Wet, z.Puddle), Math.Max(z.Ripple, z.Wall)),
                    Math.Max(z.Snow, Math.Max(z.Dust, z.Ash)));
            }

            static float AdvanceChannel(float current, float target, double dt, double buildTau, double decayTau)
            {
                return current == target ? target : Approach(current, target, dt, target > current ? buildTau : decayTau);
            }

            public int AdvanceAndPack(double dt, WeatherConfig cfg, Vector3D eye, CoatingZoneData[] packed,
                bool manualActive, float? overrideWet, float? overridePuddle, float? overrideRipple, float? overrideWall)
            {
                int count = 0;
                double dScale = cfg.DissipationScale > 0.05f ? cfg.DissipationScale : 1.0;
                for (int i = 0; i < Capacity; i++)
                {
                    ref CoatingZoneData z = ref _zones[i];
                    if (z.Radius == 0f) continue;
                    if (!z.Active) _liveTracked[i] = false;
                    if (_manualOwned[i] && !manualActive) _manualOwned[i] = false;
                    float target = z.Active ? _targets[i] : 0f;
                    CoatingKind kind = _kinds[i];
                    if (kind == CoatingKind.None && z.Active)
                    {
                        z.Wet = overrideWet ?? 0f;
                        z.Puddle = overridePuddle ?? 0f;
                        z.Ripple = overrideRipple ?? 0f;
                    }
                    else
                    {
                        float rain = kind == CoatingKind.Rain ? target : 0f;
                        float prevSnow = z.Snow;
                        z.Snow = AdvanceChannel(z.Snow, kind == CoatingKind.Snow ? target : 0f, dt, SnowBuildTau, SnowMeltTau * dScale);
                        float meltDamp = prevSnow > z.Snow ? Clamp01((prevSnow - z.Snow) * 18f) * 0.35f : 0f;
                        z.Wet = AdvanceChannel(z.Wet, Math.Max(rain, meltDamp), dt, WetBuildTau, WetDryTau * dScale);
                        z.Puddle = AdvanceChannel(z.Puddle, rain * 0.92f, dt, PuddleBuildTau, PuddleEvapTau * dScale);
                        z.Ripple = AdvanceChannel(z.Ripple, rain, dt, RippleRiseTau, RippleFallTau);
                        z.Dust = AdvanceChannel(z.Dust, kind == CoatingKind.Dust ? target : 0f, dt, DustBuildTau, DustClearTau * dScale);
                        z.Ash = AdvanceChannel(z.Ash, kind == CoatingKind.Ash ? target : 0f, dt, DustBuildTau, DustClearTau * dScale);
                    }
                    z.Wall = Math.Max(z.Ripple, z.Wet * 0.65f);
                    if (_manualOwned[i] && z.Active)
                    {
                        z.Wet = kind == CoatingKind.Rain ? target : 0f;
                        z.Puddle = kind == CoatingKind.Rain ? target * 0.92f : 0f;
                        z.Ripple = kind == CoatingKind.Rain ? target : 0f;
                        z.Snow = kind == CoatingKind.Snow ? target : 0f;
                        z.Dust = kind == CoatingKind.Dust ? target : 0f;
                        z.Ash = kind == CoatingKind.Ash ? target : 0f;
                        z.Wall = Math.Max(z.Ripple, z.Wet * 0.65f);
                    }
                    bool hasChannelOverride = overrideWet.HasValue || overridePuddle.HasValue
                        || overrideRipple.HasValue || overrideWall.HasValue;
                    if (hasChannelOverride && z.Active && (z.Center - eye).LengthSquared() <= (double)z.Radius * z.Radius)
                    {
                        if (overrideWet.HasValue) z.Wet = overrideWet.Value;
                        if (overridePuddle.HasValue) z.Puddle = overridePuddle.Value;
                        if (overrideRipple.HasValue) z.Ripple = overrideRipple.Value;
                        if (overrideWet.HasValue || overrideRipple.HasValue)
                            z.Wall = Math.Max(z.Ripple, z.Wet * 0.65f);
                        if (overrideWall.HasValue) z.Wall = overrideWall.Value;
                    }
                    if (!z.Active && Peak(in z) < 0.0005f)
                    {
                        z = default;
                        continue;
                    }

                    double reach = cfg.MaxDistance + z.Radius * 1.16;
                    if ((z.Center - eye).LengthSquared() >= reach * reach) continue;
                    var scaled = z;
                    scaled.Wet = Clamp01(z.Wet * cfg.WetStrength);
                    scaled.Puddle = Clamp01(z.Puddle * cfg.PuddleStrength);
                    scaled.Ripple = Clamp01(z.Ripple * cfg.RippleStrength);
                    scaled.Wall = Clamp01(z.Wall * cfg.WallStreakStrength);
                    scaled.Snow = Clamp01(z.Snow * cfg.SnowStrength);
                    scaled.Dust = Clamp01(z.Dust * cfg.DustStrength);
                    scaled.Ash = Clamp01(z.Ash * cfg.AshStrength);
                    if (Peak(in scaled) > VisibleStrength)
                        packed[count++] = scaled;
                }
                return count;
            }
        }

        static float GetPrecipAltitudeWeight(WeatherArchetype archetype, bool hasCloudDeck,
            CloudPlanetProfile deck, double cloudCamDist, double altitude, double atmoHeight)
        {
            switch (archetype)
            {
                case WeatherArchetype.Dust:
                case WeatherArchetype.Sandstorm:
                case WeatherArchetype.VolcanicAsh:
                    return FadeOut(1200.0, 2800.0, altitude);
                case WeatherArchetype.Rain:
                case WeatherArchetype.Thunderstorm:
                case WeatherArchetype.ElectricStorm:
                case WeatherArchetype.Snow:
                case WeatherArchetype.Blizzard:
                case WeatherArchetype.Hail:
                case WeatherArchetype.AlienSpores:
                    return hasCloudDeck
                        ? FadeOut(deck.CloudBaseRadius + 0.35 * (deck.CloudTopRadius - deck.CloudBaseRadius), deck.CloudTopRadius, cloudCamDist)
                        : FadeOut(atmoHeight * 0.55, atmoHeight * 0.85, altitude);
                default:
                    return 1f;
            }
        }

        static float FadeOut(double start, double end, double distance)
        {
            if (distance <= start) return 1f;
            if (distance >= end) return 0f;
            float t = (float)((end - distance) / (end - start));
            return t * t * (3f - 2f * t);
        }

        /// <summary>
        /// Pure: clamps a strike position to the water surface sphere when it would otherwise anchor below water.
        /// NaN/Inf-safe; no-op when waterSurfaceRadius &lt;= 1 or the strike is already above the surface.
        /// Zero heap allocations — operates on the struct by reference.
        /// </summary>
        internal static void ClampStrikeToWaterSurface(ref ActiveStrikeInput strike, Vector3D planetCenter, double waterSurfaceRadius)
        {
            if (double.IsNaN(waterSurfaceRadius) || double.IsInfinity(waterSurfaceRadius) || waterSurfaceRadius <= 1.0)
                return;
            Vector3D rel = strike.Position - planetCenter;
            double r = rel.Length();
            if (r > 10.0 && r < waterSurfaceRadius)
                strike.Position = planetCenter + (rel / r) * waterSurfaceRadius;
        }


        ActiveStrikeInput SpawnPreviewStrike(
            WeatherArchetype archetype,
            Vector3D eyePos,
            Vector3 rawCamForward,
            StormSphereData[] stormSpheres,
            int stormSphereCount)
        {
            Vector3 camFwd = (IsFiniteVec3(rawCamForward) && rawCamForward.LengthSquared() > 1e-6f)
                ? rawCamForward
                : Vector3.Forward;

            float fwdE1 = Vector3.Dot(camFwd, _lastE1);
            float fwdE2 = Vector3.Dot(camFwd, _lastE2);
            float fwdLenSq = fwdE1 * fwdE1 + fwdE2 * fwdE2;
            Vector3 horizFwd;
            if (fwdLenSq > 1e-5f)
            {
                float invLen = 1f / (float)Math.Sqrt(fwdLenSq);
                horizFwd = _lastE1 * (fwdE1 * invLen) + _lastE2 * (fwdE2 * invLen);
            }
            else
            {
                horizFwd = _lastE2;
            }

            bool biasedToStormCell = false;
            float distMin = 160f;
            float distSpan = 490f;
            float azHalf = 0.96f; // [-55 deg, +55 deg] of camera forward

            // In natural/admin AUTO mode, when near the rim or outside a localized storm cell,
            // bias strikes toward that storm cell's direction while keeping them visibly close.
            if (stormSpheres != null && stormSphereCount > 0)
            {
                double bestDistSq = double.MaxValue;
                Vector3 bestDirH = Vector3.Zero;
                double bestHorizDist = 0.0;
                float bestRadius = 0f;
                for (int i = 0; i < stormSphereCount && i < stormSpheres.Length; i++)
                {
                    StormSphereData sp = stormSpheres[i];
                    if (!(sp.Radius > 1f) || float.IsInfinity(sp.Radius)
                        || !(sp.Intensity > 0.05f) || float.IsInfinity(sp.Intensity)
                        || !IsFiniteVec3D(sp.Center))
                        continue;
                    if (sp.Archetype != WeatherArchetype.Thunderstorm
                        && sp.Archetype != WeatherArchetype.ElectricStorm
                        && sp.Archetype != WeatherArchetype.Sandstorm)
                        continue;
                    Vector3D delta = sp.Center - eyePos;
                    double upProj = delta.X * _lastUp.X + delta.Y * _lastUp.Y + delta.Z * _lastUp.Z;
                    double hx = delta.X - _lastUp.X * upProj;
                    double hy = delta.Y - _lastUp.Y * upProj;
                    double hz = delta.Z - _lastUp.Z * upProj;
                    double dSq = hx * hx + hy * hy + hz * hz;
                    if (dSq < bestDistSq)
                    {
                        bestDistSq = dSq;
                        bestHorizDist = Math.Sqrt(dSq);
                        bestRadius = sp.Radius;
                        if (bestHorizDist > 1e-3)
                            bestDirH = new Vector3((float)(hx / bestHorizDist), (float)(hy / bestHorizDist), (float)(hz / bestHorizDist));
                    }
                }
                if (bestRadius > 1f && bestHorizDist > bestRadius * 0.70 && bestHorizDist < bestRadius + 2500.0 && bestDirH.LengthSquared() > 0.5f)
                {
                    horizFwd = bestDirH;
                    azHalf = 0.61f; // [-35 deg, +35 deg] toward storm cell
                    distMin = 220f;
                    distSpan = (float)Math.Min(560.0, Math.Max(220.0, bestHorizDist - 180.0));
                    biasedToStormCell = true;
                }
            }

            Vector3 horizRight = Vector3.Cross(horizFwd, _lastUp);
            if (horizRight.LengthSquared() < 1e-6f)
                horizRight = _lastE1;
            else
                horizRight.Normalize();

            float az = (NextPreviewFloat() * 2f - 1f) * azHalf;
            float dist = distMin + NextPreviewFloat() * distSpan;
            Vector3 dirH = horizFwd * (float)Math.Cos(az) + horizRight * (float)Math.Sin(az);
            Vector3D strikePos = eyePos
                + new Vector3D(dirH.X, dirH.Y, dirH.Z) * dist
                - new Vector3D(_lastUp.X, _lastUp.Y, _lastUp.Z) * (biasedToStormCell ? 20.0 : 25.0);

            Vector3 color = archetype == WeatherArchetype.ElectricStorm
                ? new Vector3(0.85f, 0.65f, 1.0f)
                : new Vector3(0.78f, 0.88f, 1.0f);

            int seq = ++_previewStrikeSeq;
            return new ActiveStrikeInput
            {
                StrikeId = LightningBoltSim.PreviewStrikePrefix | (uint)seq,
                Position = strikePos,
                Color = color,
                BoltLength = 1400f,
                BoltVariation = 55f,
                BoltRadius = 4.5f,
                CreationTick = seq,
            };
        }

        float NextPreviewFloat()
        {
            uint s = _previewRng;
            if (s == 0u) s = 0x517CC1B7u;
            s ^= s << 13;
            s ^= s >> 17;
            s ^= s << 5;
            _previewRng = s;
            return (s & 0x00FFFFFFu) / 16777216.0f;
        }

        static double WrapPositive(double val, double period)
        {
            if (double.IsNaN(val) || double.IsInfinity(val))
                return 0.0;
            double m = val % period;
            return m < 0.0 ? m + period : m;
        }

        static ulong Hash64(ulong x)
        {
            x += 0x9E3779B97F4A7C15UL;
            x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
            x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
            return x ^ (x >> 31);
        }

        static float Approach(float current, float target, double dt, double tau)
        {
            if (dt <= 0.0 || tau <= 1e-4) return target;
            float alpha = 1.0f - (float)Math.Exp(-dt / tau);
            float next = current + (target - current) * alpha;
            if (target == 0f && next > 0f)
            {
                float floorStep = (float)(dt * (0.20 / tau));
                next = Math.Max(0f, next - floorStep);
            }
            return next;
        }

        static float ApproachExp(float current, float target, double dt, double tau)
        {
            if (dt <= 0.0 || tau <= 1e-4) return target;
            float alpha = 1.0f - (float)Math.Exp(-dt / tau);
            return current + (target - current) * alpha;
        }

        static Vector3 SanitizeCameraVelocity(Vector3D vel)
        {
            if (!IsFiniteVec3D(vel)) return Vector3.Zero;
            double lenSq = vel.LengthSquared();
            if (lenSq > 500.0 * 500.0)
                vel = vel * (500.0 / Math.Sqrt(lenSq));
            return new Vector3((float)vel.X, (float)vel.Y, (float)vel.Z);
        }

        static Vector3 SanitizeSunDirection(Vector3 dir, Vector3 fallback)
        {
            if (!IsFiniteVec3(dir) || dir.LengthSquared() < 1e-6f)
                return fallback;
            return Vector3.Normalize(dir);
        }

        static Vector3 SanitizeSunColor(Vector3 c)
        {
            if (!IsFiniteVec3(c) || c.LengthSquared() < 1e-6f)
                return Vector3.One;
            return new Vector3(Math.Max(0f, c.X), Math.Max(0f, c.Y), Math.Max(0f, c.Z));
        }

        static Vector3 SanitizeColor(Vector3 c)
        {
            return new Vector3(SanitizeNonNeg(c.X), SanitizeNonNeg(c.Y), SanitizeNonNeg(c.Z));
        }

        static float SanitizeNonNeg(float v)
        {
            return (float.IsNaN(v) || float.IsInfinity(v) || v < 0f) ? 0f : v;
        }

        static float Clamp01(float v)
        {
            if (float.IsNaN(v) || v < 0f) return 0f;
            return v > 1f ? 1f : v;
        }

        static bool IsFiniteVec3(Vector3 v)
        {
            return !float.IsNaN(v.X) && !float.IsInfinity(v.X)
                && !float.IsNaN(v.Y) && !float.IsInfinity(v.Y)
                && !float.IsNaN(v.Z) && !float.IsInfinity(v.Z);
        }

        static bool IsFiniteVec3D(Vector3D v)
        {
            return !double.IsNaN(v.X) && !double.IsInfinity(v.X)
                && !double.IsNaN(v.Y) && !double.IsInfinity(v.Y)
                && !double.IsNaN(v.Z) && !double.IsInfinity(v.Z);
        }
    }
}
