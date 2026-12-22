using System.Collections.Generic;
using VRageMath;

namespace Revale.Weather
{
    public enum QualityPreset
    {
        Low = 0,
        Balanced = 1,
        High = 2,
    }

    public enum DebugOverlayMode
    {
        Off = 0,
        Shelter = 1,
        Room = 2,
        Roof = 3,
        Puddle = 4,
        Wet = 5,
        Snow = 6,
        Normal = 7,
        Fog = 8,
        Precip = 9,
        Clouds = 10,
        Glass = 11,
        Lights = 12,
        Imprints = 13,
    }

    /// <summary>
    /// Shelter classification for the camera position, shared across Core/, Shelter/, and Audio/.
    /// </summary>
    public enum CameraShelterState
    {
        OpenOutdoors = 0,
        UnderRoof = 1,
        SealedInterior = 2,
        ClosedCockpit = 3,
    }

    /// <summary>Identity of the signed-depth source feeding the surfacing tracker (0 = none).</summary>
    public static class UnderwaterDepthSources
    {
        public const byte None = 0;
        public const byte Contract = 1;   // HopelessWorlds.Underwater/1 (wave-aware)
        public const byte Swim = 2;       // HopelessWorlds.Swim/1/Water bridge
        public const byte FlatOcean = 3;  // flat sea-sphere depth
        public const byte SwimHydro = 4;  // HopelessWorlds.Swim/1/Hydro bridge
    }

    public struct StormSphereData
    {
        public Vector3D Center;
        public float Radius;
        public float Intensity;
        public WeatherArchetype Archetype;
        public Vector3 FogColor;
        public float FogDensity;
    }

    public struct LocalWeatherCellData
    {
        public Vector3D Center;
        public float Radius;
        public float Intensity;
        public WeatherArchetype Archetype;
    }

    public struct CoatingZoneData
    {
        public Vector3D Center;
        public float Radius;
        public float Wet, Puddle, Ripple, Wall;
        public float Snow, Dust, Ash;
        public bool Active;
    }

    public struct ActiveStrikeInput
    {
        public long StrikeId;
        public Vector3D Position;
        public Vector3 Color;
        public float BoltLength;
        public float BoltVariation;
        public float BoltRadius;
        public int CreationTick;
        public string SoundCue;
    }

    public struct LightningSegment
    {
        public Vector3 StartLocal;
        public Vector3 EndLocal;
        public float Width;
        public float Brightness;
        public int BranchTier; // 0 = trunk, 1 = primary fork, 2 = secondary sub-fork, 3 = tertiary hairline
        public Vector3 Color;
    }

    public struct LightningLightData
    {
        public Vector3 PosLocal;
        public float Intensity;
        public Vector3 Color;
        public float Pad;
    }

    /// <summary>
    /// Pure game-state input fed into WeatherDriver.Step each frame.
    /// </summary>
    public struct WeatherInput
    {
        public string LiveWeatherName;
        public WeatherDefHints LiveHints;
        public WeatherArchetype LiveArchetype;
        public float LiveIntensity;

        public Vector3D Gravity;
        public Vector3D CameraPos;
        public Vector3 CameraForward;
        public Vector3 CameraRight;
        public Vector3 CameraUp;
        public Vector3D CameraVelocity;
        public Vector3D PlanetCenter;
        public double PlanetRefRadius;
        public double PlanetAtmoRadius;
        public float PlanetSeaRadius;
        /// <summary>Local water surface radius from HopelessUnderwaterContract [4] (inland lake OR ocean camera-side); 0 when absent. Never used as the global sea sphere.</summary>
        public float LocalWaterSurfaceRadius;
        /// <summary>True when a validated "RevaleTidewright/OceanShoreState" row supplied ShoreAmpProxyM / ShoreSeaState01.</summary>
        public bool HasShoreBus;
        public float ShoreAmpProxyM;
        public float ShoreSeaState01;
        /// <summary>True when the 9-float Tidewright bus row supplied a live swash phase (v0.5.24).</summary>
        public bool HasShoreSwashPhase;
        /// <summary>Swash phase 0..1 from Tidewright's coastal wave solver; frac-wrapped on read (v0.5.24).</summary>
        public float ShoreSwashPhase01;
        public bool CameraUnderwater;
        /// <summary>True when UnderwaterFactor / UnderwaterEyeDepthM were measured (else derived from CameraUnderwater).</summary>
        public bool HasUnderwaterFactor;
        public float UnderwaterFactor;
        public float UnderwaterEyeDepthM;
        /// <summary>Where UnderwaterEyeDepthM came from (UnderwaterDepthSources): the surfacing tracker resets when it changes.</summary>
        public byte UnderwaterDepthSource;
        /// <summary>Entity id of the local character (0 = none); keys the strict surfacing tracker.</summary>
        public long LocalCharacterEntityId;
        public bool HasPlanet;
        /// <summary>True when HasPlanet was granted by the visual-atmosphere shell (weak gravity) instead of the gravity well.</summary>
        public bool InVisualAtmosphereShell;
        public long PlanetEntityId;

        public Vector3 SunDirection;
        public Vector3 SunColor;

        public Vector3 FogColor;
        public float FogDensity;
        public float FogMultiplier;

        public CameraShelterState ShelterState;
        public bool HelmetEnabled;
        public bool IsFirstPerson;
        public bool IsSpectatorOrRemoteCamera;
        public bool IsSpectatorOrExternalCamera;
        public bool InClosedCockpit;
        public bool HasCockpitFrame;
        public Vector3 CockpitForward;
        public Vector3 CockpitUp;
        public Vector3 CockpitEyeCamRel;
        public bool RealisticSound;

        public IReadOnlyList<StormSphereData> StormSpheres;
        public IReadOnlyList<ActiveStrikeInput> ActiveStrikes;
        public IReadOnlyList<CloudFrontData> CloudFronts;

        public double SyncedWorldTimeSec;

        // Optional Phase 4 unified SynopticWindField override (when false, WeatherDriver uses ComputeWindField fallback)
        public bool HasSynopticWind;
        public Vector3 SynopticWindDir;
        public float SynopticWindSpeedMps;

        // Volumetric cloud planet metadata (valid from surface through low orbit)
        public bool HasCloudPlanet;
        public uint CloudAtmosphereId;
        public long CloudPlanetEntityId;
        public Vector3D CloudPlanetCenter;
        public double CloudPlanetAvgRadius;
        public double CloudPlanetMaxRadius;
        public double CloudPlanetAtmoRadius;
        public double CloudPlanetAtmoAltitude;
        public int CloudLayerCount;
        public Vector3 CloudLayerTint;
        public bool CloudPlanetHasAtmosphere;
        // Atmospheric planet nearest the camera, independent of gravity and cloud decks.
        public bool HasAuroraPlanet;
        public long AuroraPlanetEntityId;
        public Vector3D AuroraPlanetCenter;
        public double AuroraPlanetAvgRadius;
        public double AuroraPlanetAtmoRadius;
        public Vector3 AuroraPlanetPoleAxis;
        public float AuroraPlanetDensityFactor;
        public Matrix CameraViewProjAt0;
        public float CameraFovRad;
        public float CameraAspect;
        /// <summary>Optional live atmospheric meteor / bolide simulation (null = none). Camera-relative outputs are merged into lightning slots.</summary>
        public MeteorBolideCore Meteors;
        /// <summary>True when the planet's generator defines GlobalWeather (uniform planet-wide weather); false = localized spherical cells.</summary>
        public bool IsGlobalWeather;
        /// <summary>Borrowed game-thread buffer of live cells. Null selects legacy behavior for synthetic inputs; an empty buffer selects local weather with no live cells.</summary>
        public IReadOnlyList<LocalWeatherCellData> LocalWeatherCells;
        public int LocalWeatherCellCount;
    }

    /// <summary>
    /// Per-frame snapshot swapped lock-free from game thread to render &amp; audio layers.
    /// Read-only to consumers; WeatherDriver re-initializes instances in place from a preallocated
    /// 3-slot ring (G2) so a consumer may safely hold a snapshot across up to 2 later publishes.
    /// Pure C# + VRageMath only (server-compatible).
    /// </summary>
    public sealed class WeatherFrameSnapshot
    {
        public static readonly StormSphereData[] EmptyStormSpheres = new StormSphereData[0];
        public static readonly LightningSegment[] EmptyLightningSegments = new LightningSegment[0];
        public static readonly LightningLightData[] EmptyLightningLights = new LightningLightData[0];
        public static readonly CloudFrontData[] EmptyCloudFronts = new CloudFrontData[0];
        public static readonly VisorDropGpu[] EmptyVisorDrops = new VisorDropGpu[0];
        public static readonly uint[] EmptyVisorTiles = new uint[0];
        public static readonly CoatingZoneData[] EmptyCoatingZones = new CoatingZoneData[0];
        public static readonly LocalWeatherCellData[] EmptyLocalWeatherCells = new LocalWeatherCellData[0];

        // Surface coating channels (0..1)
        public float Wetness { get; private set; }
        public float PuddleLevel { get; private set; }
        public float RippleIntensity { get; private set; }
        public float WallStreakIntensity { get; private set; }
        public float SnowLevel { get; private set; }
        public float DustLevel { get; private set; }
        public float AshLevel { get; private set; }

        // Smoothed weather & deterministic wind
        public float TimeSeconds { get; private set; }
        public double SyncedWorldTimeSec { get; private set; }
        public float SmoothedIntensity { get; private set; }
        public Vector3 WindDir { get; private set; }
        public float WindGust { get; private set; }
        public float WindDispE1 { get; private set; }
        public float WindDispE2 { get; private set; }
        public float ExtraDownFallMeters { get; private set; }

        // Planetary coordinate frame & camera
        public Vector3 PlanetUp { get; private set; }
        public Vector3 PlanetE1 { get; private set; }
        public Vector3 PlanetE2 { get; private set; }
        public Vector3D CameraPos { get; private set; }
        public Vector3 CameraVelocity { get; private set; }
        public Vector3D WorldAnchor { get; private set; }
        public Vector3D PlanetCenter { get; private set; }
        public double PlanetRefRadius { get; private set; }
        public double PlanetAtmoRadius { get; private set; }
        public float PlanetSeaRadius { get; private set; }
        /// <summary>Local water surface radius (m) from HopelessUnderwaterContract when the camera is in/on a lake or ocean. 0 when absent. Never the global sea sphere.</summary>
        public float LocalWaterSurfaceRadius { get; private set; }
        public bool CameraUnderwater { get; private set; }

        /// <summary>Smooth 0..1 camera immersion (0 = dry, 1 = fully submerged) for seamless waterline handoff.</summary>
        public float UnderwaterFactor { get; private set; }

        /// <summary>Passes skip entirely at or above this immersion (exact underwater GPU savings).</summary>
        public const float UnderwaterSkipFactor = 0.995f;

        /// <summary>1 - UnderwaterFactor: smooth multiplier for fog, precipitation, spotlights and clouds.</summary>
        public float DryFade { get { return 1f - UnderwaterFactor; } }

        public bool SkipWhenSubmerged { get { return UnderwaterFactor >= UnderwaterSkipFactor; } }

        /// <summary>Signed eye depth in metres (+ submerged, - above water); -1000 when no ocean is known.</summary>
        public float UnderwaterEyeDepthM { get; private set; }

        /// <summary>Signed depth below the GLOBAL ocean sea sphere (+ below); -1000 without an ocean. Never a lake depth.</summary>
        public float OceanEyeDepthM { get; private set; }
        /// <summary>Shore wave amplitude proxy (m, 0.05..2): OceanShoreState bus row when valid, else wind-derived.</summary>
        public float ShoreAmpProxyM { get; private set; }
        /// <summary>Shore sea state 0..1: OceanShoreState bus row when valid, else wind-derived.</summary>
        public float ShoreSeaState01 { get; private set; }
        /// <summary>True when Tidewright published a 9-float bus row with a live swash phase (v0.5.24).</summary>
        public bool HasShoreSwashPhase { get; private set; }
        /// <summary>Swash phase 0..1 from Tidewright's coastal wave solver; 0 when absent (v0.5.24).</summary>
        public float ShoreSwashPhase01 { get; private set; }

        /// <summary>Liquid-only rainbow moisture 0..1 (rain / thunderstorm / hail / post-rain mist); packed into WeatherDynamicCB CockpitEyeCamRel.w.</summary>
        public float RainbowMoisture { get; private set; }
        public bool HasPlanet { get; private set; }
        public long PlanetEntityId { get; private set; }
        public float CamAltRel { get; private set; }
        public float GravityG { get; private set; }

        // Sun & atmosphere
        public Vector3 SunDirection { get; private set; }
        public Vector3 SunColor { get; private set; }

        // Classification & fog properties
        public WeatherArchetype LiveArchetype { get; private set; }
        public WeatherArchetype EffectiveArchetype { get; private set; }
        public float LiveWeatherIntensity { get; private set; }
        public string LiveWeatherName { get; private set; }
        public Vector3 FogColor { get; private set; }
        public float FogDensity { get; private set; }
        public float FogMultiplier { get; private set; }
        public bool IsManualOverride { get; private set; }
        public DebugOverlayMode DebugMode { get; private set; }

        // Shelter & player suit/cockpit state
        public CameraShelterState ShelterState { get; private set; }
        public bool HelmetEnabled { get; private set; }
        public bool IsFirstPerson { get; private set; }
        public bool IsSpectatorOrRemoteCamera { get; private set; }
        public bool InClosedCockpit { get; private set; }
        public bool HasCockpitFrame { get; private set; }
        public Vector3 CockpitForward { get; private set; }
        public Vector3 CockpitUp { get; private set; }
        public Vector3 CockpitEyeCamRel { get; private set; }
        public bool RealisticSound { get; private set; }

        // Layer 5a dedicated glass rain (~5s dry) & glass frost (~10s build / 12s defrost) channels
        public float GlassRainLevel { get; private set; }
        public float GlassSnowLevel { get; private set; }

        // Layer 5b first-person closed-helmet visor channels, raw screen gravity & stateful droplet buffers
        public float VisorRain { get; private set; }
        public float VisorFrost { get; private set; }
        public float VisorGrit { get; private set; }
        public float VisorScreenGravX { get; private set; }
        public float VisorScreenGravY { get; private set; }
        public float VisorWindX { get; private set; }
        public float VisorWindY { get; private set; }
        public VisorDropGpu[] VisorDrops { get; private set; }
        public int VisorDropCount { get; private set; }
        public uint[] VisorTiles { get; private set; }

        // Packed storm spheres (max 8) & persistent lightning (max 4 lights)
        public StormSphereData[] StormSpheres { get; private set; }
        public int StormSphereCount { get; private set; }
        public LightningSegment[] LightningSegments { get; private set; }
        public int LightningSegmentCount { get; private set; }
        public LightningLightData[] LightningLights { get; private set; }
        public int LightningLightCount { get; private set; }
        public float LightningFlashIntensity { get; private set; }

        // Quality & fade/tuning scalars
        public QualityPreset Quality { get; private set; }
        public float DetailFadeStart { get; private set; }
        public float DetailFadeEnd { get; private set; }
        public float ShelterFadeStart { get; private set; }
        public float ShelterFadeEnd { get; private set; }
        public float FarFadeStart { get; private set; }
        public float MaxDistance { get; private set; }
        public float FogDensityScale { get; private set; }
        public float PrecipIntensityScale { get; private set; }
        public float CloudCoverageBias { get; private set; }
        public float VisorIntensity { get; private set; }

        /// <summary>BT-11 Part 2: local controlled-grid reentry plasma level 0..1 (cockpit/visor rim glow).</summary>
        public float LocalCockpitPlasma01 { get; private set; }
        /// <summary>BT-11 Part 2: local controlled grid is in reentry plasma radio blackout.</summary>
        public bool LocalPlasmaBlackout { get; private set; }

        /// <summary>Game-thread publish of the local reentry plasma state before the snapshot is handed to the render thread.</summary>
        public void SetLocalPlasma(float plasma01, bool blackout)
        {
            LocalCockpitPlasma01 = (float.IsNaN(plasma01) || float.IsInfinity(plasma01)) ? 0f : (plasma01 < 0f ? 0f : (plasma01 > 1f ? 1f : plasma01));
            LocalPlasmaBlackout = blackout;
        }
        public float WorldGlassIntensity { get; private set; }
        public float ThunderVolumeScale { get; private set; }

        // Volumetric cloud deck & temporal reprojection state (Layer 2)
        public bool HasCloudPlanet { get; private set; }
        public uint CloudAtmosphereId { get; private set; }
        public long CloudPlanetEntityId { get; private set; }
        public Vector3D CloudPlanetCenter { get; private set; }
        public float CloudBaseRadius { get; private set; }
        public float CloudTopRadius { get; private set; }
        public float CloudAnvilTopRadius { get; private set; }
        public float CloudBaseCoverage { get; private set; }
        public Vector3 CloudTint { get; private set; }
        public float CloudOrbitFade { get; private set; }
        public double CloudPlanetAtmoRadius { get; private set; }
        public bool HasAuroraPlanet { get; private set; }
        public long AuroraPlanetEntityId { get; private set; }
        public Vector3D AuroraPlanetCenter { get; private set; }
        public double AuroraPlanetAvgRadius { get; private set; }
        public double AuroraPlanetAtmoRadius { get; private set; }
        public Vector3 AuroraPlanetPoleAxis { get; private set; }
        public float AuroraPlanetDensityFactor { get; private set; }
        public Matrix CameraViewProjAt0 { get; private set; }
        public float CameraFovRad { get; private set; }
        public CloudFormationKind CloudFormationKind { get; private set; }
        public float CloudFormationStrength { get; private set; }
        public float CloudWindShear { get; private set; }
        public float CloudVirgaBoost { get; private set; }
        public CloudFrontData[] CloudFronts { get; private set; }
        public int CloudFrontCount { get; private set; }

        // Localized coating zones (v0.5.18)
        public CoatingZoneData[] CoatingZones { get; private set; }
        public int CoatingZoneCount { get; private set; }
        public bool LocalizedCoatingActive { get; private set; }

        // E0 synoptic sky regime (CloudRegimeBlend < 0 = legacy/unset: shader applies no Clear damping)
        public SynopticRegime CloudRegime { get; private set; }
        public float CloudRegimeBlend { get; private set; }
        public float CloudRegimeClearWeight { get; private set; }

        /// <summary>Monotonic publish sequence (ring reuse safe change detection for render consumers).</summary>
        public long Sequence { get; internal set; }

        public bool HasActiveCoating
        {
            get
            {
                return (DebugMode >= DebugOverlayMode.Shelter && DebugMode <= DebugOverlayMode.Normal)
                    || Wetness > 0.001f
                    || PuddleLevel > 0.001f
                    || SnowLevel > 0.001f
                    || GlassSnowLevel > 0.001f
                    || DustLevel > 0.001f
                    || AshLevel > 0.001f
                    || (LocalizedCoatingActive && CoatingZoneCount > 0);
            }
        }

        /// <summary>Only local coating can require camera shelter or nearby glass resources.</summary>
        public bool HasLocalCoatingAtCamera
        {
            get
            {
                if ((DebugMode >= DebugOverlayMode.Shelter && DebugMode <= DebugOverlayMode.Normal)
                    || Wetness > 0.001f || PuddleLevel > 0.001f || RippleIntensity > 0.001f
                    || WallStreakIntensity > 0.001f || SnowLevel > 0.001f
                    || GlassSnowLevel > 0.001f || DustLevel > 0.001f || AshLevel > 0.001f)
                    return true;
                if (!LocalizedCoatingActive || CoatingZones == null) return false;
                int count = System.Math.Min(CoatingZoneCount, CoatingZones.Length);
                for (int i = 0; i < count; i++)
                {
                    CoatingZoneData zone = CoatingZones[i];
                    double reach = zone.Radius * 1.16 + 140.0;
                    if ((zone.Center - CameraPos).LengthSquared() <= reach * reach)
                        return true;
                }
                return false;
            }
        }

        public bool HasActiveWeatherFogAtCamera
        {
            get
            {
                if (!HasPlanet) return false;
                if (FogDensity > 1e-5f) return true;
                return EffectiveArchetype != WeatherArchetype.Clear
                    && EffectiveArchetype != WeatherArchetype.WindOnly
                    && SmoothedIntensity > 0.01f;
            }
        }

        public bool HasActiveFog
        {
            get
            {
                if (!HasPlanet) return false;
                if (DebugMode == DebugOverlayMode.Fog) return true;
                bool weatherFogAtCamera = HasActiveWeatherFogAtCamera && FogDensity > 1e-5f;
                return weatherFogAtCamera || StormSphereCount > 0;
            }
        }

        public bool HasActivePrecipitation
        {
            get
            {
                if (!HasPlanet) return false;
                if (DebugMode == DebugOverlayMode.Precip) return true;
                return EffectiveArchetype != WeatherArchetype.Clear
                    && EffectiveArchetype != WeatherArchetype.Fog
                    && EffectiveArchetype != WeatherArchetype.WindOnly
                    && SmoothedIntensity > 0.001f;
            }
        }

        public bool HasActiveLightning
        {
            get { return LightningSegmentCount > 0 || LightningLightCount > 0; }
        }

        public bool HasActiveVisor
        {
            get { return VisorRain > VisorWeatherState.ActiveThreshold || VisorFrost > VisorWeatherState.ActiveThreshold || VisorGrit > VisorWeatherState.ActiveThreshold || VisorDropCount > 0; }
        }

        public bool HasAnyActiveWeather
        {
            get { return HasActiveCoating || HasActiveFog || HasActivePrecipitation || HasActiveLightning || HasActiveVisor || DebugMode == DebugOverlayMode.Glass || DebugMode == DebugOverlayMode.Lights; }
        }

        internal WeatherFrameSnapshot()
        {
            LiveWeatherName = string.Empty;
            VisorDrops = EmptyVisorDrops;
            VisorTiles = EmptyVisorTiles;
            StormSpheres = EmptyStormSpheres;
            LightningSegments = EmptyLightningSegments;
            LightningLights = EmptyLightningLights;
            CloudFronts = EmptyCloudFronts;
            CoatingZones = EmptyCoatingZones;
            CloudWindShear = 0.35f;
            CloudRegimeBlend = -1f;
            CloudAtmosphereId = uint.MaxValue;
        }

        public WeatherFrameSnapshot(
            float wetness,
            float puddleLevel,
            float rippleIntensity,
            float wallStreakIntensity,
            float snowLevel,
            float dustLevel,
            float ashLevel,
            float timeSeconds,
            double syncedWorldTimeSec,
            float smoothedIntensity,
            Vector3 windDir,
            float windGust,
            Vector3 planetUp,
            Vector3 planetE1,
            Vector3 planetE2,
            Vector3D cameraPos,
            Vector3 cameraVelocity,
            Vector3D worldAnchor,
            Vector3D planetCenter,
            double planetRefRadius,
            double planetAtmoRadius,
            bool hasPlanet,
            long planetEntityId,
            float camAltRel,
            float gravityG,
            Vector3 sunDirection,
            Vector3 sunColor,
            WeatherArchetype liveArchetype,
            WeatherArchetype effectiveArchetype,
            float liveWeatherIntensity,
            string liveWeatherName,
            Vector3 fogColor,
            float fogDensity,
            float fogMultiplier,
            bool isManualOverride,
            DebugOverlayMode debugMode,
            CameraShelterState shelterState,
            bool helmetEnabled,
            bool isFirstPerson,
            bool inClosedCockpit,
            bool realisticSound,
            StormSphereData[] stormSpheres,
            int stormSphereCount,
            LightningSegment[] lightningSegments,
            LightningLightData[] lightningLights,
            int lightningLightCount,
            float lightningFlashIntensity,
            QualityPreset quality,
            float detailFadeStart,
            float detailFadeEnd,
            float shelterFadeStart,
            float shelterFadeEnd,
            float farFadeStart,
            float maxDistance,
            float fogDensityScale,
            float precipIntensityScale,
            float cloudCoverageBias,
            float visorIntensity,
            float worldGlassIntensity,
            float thunderVolumeScale,
            float windDispE1 = 0f,
            float windDispE2 = 0f,
            float extraDownFallMeters = 0f,
            float planetSeaRadius = 0f,
            float localWaterSurfaceRadius = 0f,
            bool cameraUnderwater = false,
            bool hasCloudPlanet = false,
            uint cloudAtmosphereId = uint.MaxValue,
            long cloudPlanetEntityId = 0L,
            Vector3D cloudPlanetCenter = default(Vector3D),
            float cloudBaseRadius = 0f,
            float cloudTopRadius = 0f,
            float cloudAnvilTopRadius = 0f,
            float cloudBaseCoverage = 0f,
            Vector3 cloudTint = default(Vector3),
            float cloudOrbitFade = 0f,
            Matrix cameraViewProjAt0 = default(Matrix),
            float cameraFovRad = 0f,
            CloudFormationKind cloudFormationKind = CloudFormationKind.CumulusFair,
            float cloudFormationStrength = 0f,
            float cloudWindShear = 0.35f,
            float cloudVirgaBoost = 0f,
            CloudFrontData[] cloudFronts = null,
            int cloudFrontCount = 0,
            bool isSpectatorOrRemoteCamera = false,
            float visorRain = 0f,
            float visorFrost = 0f,
            float visorGrit = 0f,
            float visorScreenGravX = 0f,
            float visorScreenGravY = 1f,
            float visorWindX = 0f,
            float visorWindY = 0f,
            float glassRainLevel = -1f,
            VisorDropGpu[] visorDrops = null,
            int visorDropCount = 0,
            uint[] visorTiles = null,
            float glassSnowLevel = -1f,
            bool hasCockpitFrame = false,
            Vector3 cockpitForward = default(Vector3),
            Vector3 cockpitUp = default(Vector3),
            Vector3 cockpitEyeCamRel = default(Vector3),
            int lightningSegmentCount = -1,
            SynopticRegime cloudRegime = SynopticRegime.Partly,
            float cloudRegimeBlend = -1f,
            float cloudRegimeClearWeight = 0f,
            float underwaterFactor = -1f,
            float underwaterEyeDepthM = -1000f,
            float oceanEyeDepthM = -1000f,
            float rainbowMoisture = 0f,
            float shoreAmpProxyM = 0f,
            float shoreSeaState01 = 0f,
            bool hasShoreSwashPhase = false,
            float shoreSwashPhase01 = 0f,
            bool hasAuroraPlanet = false,
            long auroraPlanetEntityId = 0L,
            Vector3D auroraPlanetCenter = default(Vector3D),
            double auroraPlanetAvgRadius = 0.0,
            double auroraPlanetAtmoRadius = 0.0,
            Vector3 auroraPlanetPoleAxis = default(Vector3),
            float auroraPlanetDensityFactor = 0f,
            double cloudPlanetAtmoRadius = 0.0,
            CoatingZoneData[] coatingZones = null,
            int coatingZoneCount = 0,
            bool localizedCoatingActive = false
            )
        {
            Set(
                wetness,
                puddleLevel,
                rippleIntensity,
                wallStreakIntensity,
                snowLevel,
                dustLevel,
                ashLevel,
                timeSeconds,
                syncedWorldTimeSec,
                smoothedIntensity,
                windDir,
                windGust,
                planetUp,
                planetE1,
                planetE2,
                cameraPos,
                cameraVelocity,
                worldAnchor,
                planetCenter,
                planetRefRadius,
                planetAtmoRadius,
                hasPlanet,
                planetEntityId,
                camAltRel,
                gravityG,
                sunDirection,
                sunColor,
                liveArchetype,
                effectiveArchetype,
                liveWeatherIntensity,
                liveWeatherName,
                fogColor,
                fogDensity,
                fogMultiplier,
                isManualOverride,
                debugMode,
                shelterState,
                helmetEnabled,
                isFirstPerson,
                inClosedCockpit,
                realisticSound,
                stormSpheres,
                stormSphereCount,
                lightningSegments,
                lightningLights,
                lightningLightCount,
                lightningFlashIntensity,
                quality,
                detailFadeStart,
                detailFadeEnd,
                shelterFadeStart,
                shelterFadeEnd,
                farFadeStart,
                maxDistance,
                fogDensityScale,
                precipIntensityScale,
                cloudCoverageBias,
                visorIntensity,
                worldGlassIntensity,
                thunderVolumeScale,
                windDispE1,
                windDispE2,
                extraDownFallMeters,
                planetSeaRadius,
                localWaterSurfaceRadius,
                cameraUnderwater,
                hasCloudPlanet,
                cloudAtmosphereId,
                cloudPlanetEntityId,
                cloudPlanetCenter,
                cloudBaseRadius,
                cloudTopRadius,
                cloudAnvilTopRadius,
                cloudBaseCoverage,
                cloudTint,
                cloudOrbitFade,
                cameraViewProjAt0,
                cameraFovRad,
                cloudFormationKind,
                cloudFormationStrength,
                cloudWindShear,
                cloudVirgaBoost,
                cloudFronts,
                cloudFrontCount,
                isSpectatorOrRemoteCamera,
                visorRain,
                visorFrost,
                visorGrit,
                visorScreenGravX,
                visorScreenGravY,
                visorWindX,
                visorWindY,
                glassRainLevel,
                visorDrops,
                visorDropCount,
                visorTiles,
                glassSnowLevel,
                hasCockpitFrame,
                cockpitForward,
                cockpitUp,
                cockpitEyeCamRel,
                lightningSegmentCount,
                cloudRegime,
                cloudRegimeBlend,
                cloudRegimeClearWeight,
                underwaterFactor,
                underwaterEyeDepthM,
                oceanEyeDepthM,
                rainbowMoisture,
                shoreAmpProxyM,
                shoreSeaState01, hasShoreSwashPhase, shoreSwashPhase01, hasAuroraPlanet, auroraPlanetEntityId, auroraPlanetCenter,
                auroraPlanetAvgRadius, auroraPlanetAtmoRadius, auroraPlanetPoleAxis, auroraPlanetDensityFactor,
                cloudPlanetAtmoRadius,
                coatingZones,
                coatingZoneCount,
                localizedCoatingActive);
        }

        /// <summary>
        /// Re-initializes every field in place (used by WeatherDriver's preallocated 3-slot snapshot ring, G2).
        /// </summary>
        internal void Set(
            float wetness,
            float puddleLevel,
            float rippleIntensity,
            float wallStreakIntensity,
            float snowLevel,
            float dustLevel,
            float ashLevel,
            float timeSeconds,
            double syncedWorldTimeSec,
            float smoothedIntensity,
            Vector3 windDir,
            float windGust,
            Vector3 planetUp,
            Vector3 planetE1,
            Vector3 planetE2,
            Vector3D cameraPos,
            Vector3 cameraVelocity,
            Vector3D worldAnchor,
            Vector3D planetCenter,
            double planetRefRadius,
            double planetAtmoRadius,
            bool hasPlanet,
            long planetEntityId,
            float camAltRel,
            float gravityG,
            Vector3 sunDirection,
            Vector3 sunColor,
            WeatherArchetype liveArchetype,
            WeatherArchetype effectiveArchetype,
            float liveWeatherIntensity,
            string liveWeatherName,
            Vector3 fogColor,
            float fogDensity,
            float fogMultiplier,
            bool isManualOverride,
            DebugOverlayMode debugMode,
            CameraShelterState shelterState,
            bool helmetEnabled,
            bool isFirstPerson,
            bool inClosedCockpit,
            bool realisticSound,
            StormSphereData[] stormSpheres,
            int stormSphereCount,
            LightningSegment[] lightningSegments,
            LightningLightData[] lightningLights,
            int lightningLightCount,
            float lightningFlashIntensity,
            QualityPreset quality,
            float detailFadeStart,
            float detailFadeEnd,
            float shelterFadeStart,
            float shelterFadeEnd,
            float farFadeStart,
            float maxDistance,
            float fogDensityScale,
            float precipIntensityScale,
            float cloudCoverageBias,
            float visorIntensity,
            float worldGlassIntensity,
            float thunderVolumeScale,
            float windDispE1 = 0f,
            float windDispE2 = 0f,
            float extraDownFallMeters = 0f,
            float planetSeaRadius = 0f,
            float localWaterSurfaceRadius = 0f,
            bool cameraUnderwater = false,
            bool hasCloudPlanet = false,
            uint cloudAtmosphereId = uint.MaxValue,
            long cloudPlanetEntityId = 0L,
            Vector3D cloudPlanetCenter = default(Vector3D),
            float cloudBaseRadius = 0f,
            float cloudTopRadius = 0f,
            float cloudAnvilTopRadius = 0f,
            float cloudBaseCoverage = 0f,
            Vector3 cloudTint = default(Vector3),
            float cloudOrbitFade = 0f,
            Matrix cameraViewProjAt0 = default(Matrix),
            float cameraFovRad = 0f,
            CloudFormationKind cloudFormationKind = CloudFormationKind.CumulusFair,
            float cloudFormationStrength = 0f,
            float cloudWindShear = 0.35f,
            float cloudVirgaBoost = 0f,
            CloudFrontData[] cloudFronts = null,
            int cloudFrontCount = 0,
            bool isSpectatorOrRemoteCamera = false,
            float visorRain = 0f,
            float visorFrost = 0f,
            float visorGrit = 0f,
            float visorScreenGravX = 0f,
            float visorScreenGravY = 1f,
            float visorWindX = 0f,
            float visorWindY = 0f,
            float glassRainLevel = -1f,
            VisorDropGpu[] visorDrops = null,
            int visorDropCount = 0,
            uint[] visorTiles = null,
            float glassSnowLevel = -1f,
            bool hasCockpitFrame = false,
            Vector3 cockpitForward = default(Vector3),
            Vector3 cockpitUp = default(Vector3),
            Vector3 cockpitEyeCamRel = default(Vector3),
            int lightningSegmentCount = -1,
            SynopticRegime cloudRegime = SynopticRegime.Partly,
            float cloudRegimeBlend = -1f,
            float cloudRegimeClearWeight = 0f,
            float underwaterFactor = -1f,
            float underwaterEyeDepthM = -1000f,
            float oceanEyeDepthM = -1000f,
            float rainbowMoisture = 0f,
            float shoreAmpProxyM = 0f,
            float shoreSeaState01 = 0f,
            bool hasShoreSwashPhase = false,
            float shoreSwashPhase01 = 0f,
            bool hasAuroraPlanet = false,
            long auroraPlanetEntityId = 0L,
            Vector3D auroraPlanetCenter = default(Vector3D),
            double auroraPlanetAvgRadius = 0.0,
            double auroraPlanetAtmoRadius = 0.0,
            Vector3 auroraPlanetPoleAxis = default(Vector3),
            float auroraPlanetDensityFactor = 0f,
            double cloudPlanetAtmoRadius = 0.0,
            CoatingZoneData[] coatingZones = null,
            int coatingZoneCount = 0,
            bool localizedCoatingActive = false
            )
        {
            Wetness = wetness;
            PuddleLevel = puddleLevel;
            RippleIntensity = rippleIntensity;
            WallStreakIntensity = wallStreakIntensity;
            SnowLevel = snowLevel;
            DustLevel = dustLevel;
            AshLevel = ashLevel;
            GlassRainLevel = glassRainLevel >= 0f ? glassRainLevel : rippleIntensity;
            GlassSnowLevel = glassSnowLevel >= 0f ? glassSnowLevel : snowLevel;

            TimeSeconds = timeSeconds;
            SyncedWorldTimeSec = syncedWorldTimeSec;
            SmoothedIntensity = smoothedIntensity;
            WindDir = windDir;
            WindGust = windGust;
            WindDispE1 = windDispE1;
            WindDispE2 = windDispE2;
            ExtraDownFallMeters = extraDownFallMeters;

            PlanetUp = planetUp;
            PlanetE1 = planetE1;
            PlanetE2 = planetE2;
            CameraPos = cameraPos;
            CameraVelocity = cameraVelocity;
            WorldAnchor = worldAnchor;
            PlanetCenter = planetCenter;
            PlanetRefRadius = planetRefRadius;
            PlanetAtmoRadius = planetAtmoRadius;
            PlanetSeaRadius = planetSeaRadius;
            LocalWaterSurfaceRadius = (!float.IsNaN(localWaterSurfaceRadius) && !float.IsInfinity(localWaterSurfaceRadius) && localWaterSurfaceRadius >= 0f) ? localWaterSurfaceRadius : 0f;
            CameraUnderwater = cameraUnderwater;
            HasPlanet = hasPlanet;
            PlanetEntityId = planetEntityId;
            CamAltRel = camAltRel;
            GravityG = gravityG;

            SunDirection = sunDirection;
            SunColor = sunColor;

            LiveArchetype = liveArchetype;
            EffectiveArchetype = effectiveArchetype;
            LiveWeatherIntensity = liveWeatherIntensity;
            LiveWeatherName = liveWeatherName ?? string.Empty;
            FogColor = fogColor;
            FogDensity = fogDensity;
            FogMultiplier = fogMultiplier;
            IsManualOverride = isManualOverride;
            LocalCockpitPlasma01 = 0f;
            LocalPlasmaBlackout = false;
            DebugMode = debugMode;

            ShelterState = shelterState;
            HelmetEnabled = helmetEnabled;
            IsFirstPerson = isFirstPerson;
            IsSpectatorOrRemoteCamera = isSpectatorOrRemoteCamera;
            InClosedCockpit = inClosedCockpit;
            HasCockpitFrame = hasCockpitFrame;
            CockpitForward = cockpitForward;
            CockpitUp = cockpitUp;
            CockpitEyeCamRel = cockpitEyeCamRel;
            RealisticSound = realisticSound;

            VisorRain = visorRain;
            VisorFrost = visorFrost;
            VisorGrit = visorGrit;
            VisorScreenGravX = visorScreenGravX;
            VisorScreenGravY = visorScreenGravY;
            VisorWindX = visorWindX;
            VisorWindY = visorWindY;
            VisorDrops = visorDrops ?? EmptyVisorDrops;
            VisorDropCount = visorDropCount;
            VisorTiles = visorTiles ?? EmptyVisorTiles;

            StormSpheres = stormSpheres ?? EmptyStormSpheres;
            StormSphereCount = stormSphereCount;
            LightningSegments = lightningSegments ?? EmptyLightningSegments;
            LightningSegmentCount = lightningSegmentCount >= 0
                ? System.Math.Min(lightningSegmentCount, LightningSegments.Length)
                : LightningSegments.Length;
            LightningLights = lightningLights ?? EmptyLightningLights;
            LightningLightCount = lightningLightCount;
            LightningFlashIntensity = lightningFlashIntensity;

            Quality = quality;
            DetailFadeStart = detailFadeStart;
            DetailFadeEnd = detailFadeEnd;
            ShelterFadeStart = shelterFadeStart;
            ShelterFadeEnd = shelterFadeEnd;
            FarFadeStart = farFadeStart;
            MaxDistance = maxDistance;
            FogDensityScale = fogDensityScale;
            PrecipIntensityScale = precipIntensityScale;
            CloudCoverageBias = cloudCoverageBias;
            VisorIntensity = visorIntensity;
            WorldGlassIntensity = worldGlassIntensity;
            ThunderVolumeScale = thunderVolumeScale;

            HasCloudPlanet = hasCloudPlanet;
            CloudAtmosphereId = cloudAtmosphereId;
            CloudPlanetEntityId = cloudPlanetEntityId;
            CloudPlanetCenter = cloudPlanetCenter;
            CloudBaseRadius = cloudBaseRadius;
            CloudTopRadius = cloudTopRadius;
            CloudAnvilTopRadius = cloudAnvilTopRadius;
            CloudBaseCoverage = cloudBaseCoverage;
            CloudTint = cloudTint;
            CloudOrbitFade = cloudOrbitFade;
            HasAuroraPlanet = hasAuroraPlanet;
            AuroraPlanetEntityId = auroraPlanetEntityId;
            AuroraPlanetCenter = auroraPlanetCenter;
            AuroraPlanetAvgRadius = auroraPlanetAvgRadius;
            AuroraPlanetAtmoRadius = auroraPlanetAtmoRadius;
            AuroraPlanetPoleAxis = auroraPlanetPoleAxis;
            AuroraPlanetDensityFactor = auroraPlanetDensityFactor;
            CloudPlanetAtmoRadius = cloudPlanetAtmoRadius;
            CameraViewProjAt0 = cameraViewProjAt0;
            CameraFovRad = cameraFovRad;
            CloudFormationKind = cloudFormationKind;
            CloudFormationStrength = cloudFormationStrength;
            CloudWindShear = cloudWindShear;
            CloudVirgaBoost = cloudVirgaBoost;
            CloudFronts = cloudFronts ?? EmptyCloudFronts;
            CloudFrontCount = cloudFrontCount;
            CloudRegime = cloudRegime;
            CloudRegimeBlend = cloudRegimeBlend;
            CloudRegimeClearWeight = cloudRegimeClearWeight;
            // Negative factor = unspecified (legacy callers): derive from the boolean.
            if (underwaterFactor < 0f || float.IsNaN(underwaterFactor))
            {
                UnderwaterFactor = cameraUnderwater ? 1f : 0f;
                UnderwaterEyeDepthM = cameraUnderwater ? 1000f : underwaterEyeDepthM;
            }
            else
            {
                UnderwaterFactor = underwaterFactor > 1f ? 1f : underwaterFactor;
                UnderwaterEyeDepthM = underwaterEyeDepthM;
            }
            OceanEyeDepthM = oceanEyeDepthM;
            RainbowMoisture = rainbowMoisture;
            ShoreAmpProxyM = shoreAmpProxyM;
            ShoreSeaState01 = shoreSeaState01;
            HasShoreSwashPhase = hasShoreSwashPhase;
            ShoreSwashPhase01 = shoreSwashPhase01;
            CoatingZones = coatingZones ?? EmptyCoatingZones;
            CoatingZoneCount = coatingZoneCount;
            LocalizedCoatingActive = localizedCoatingActive;
        }
    }
}
