using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RevRenderBus;
using Sandbox;
using Sandbox.Game.Multiplayer;
using Sandbox.Game.World;
using Sandbox.ModAPI;
using VRage.FileSystem;
using VRage.Game;
using VRage.Game.ModAPI;
using VRage.Plugins;
using VRage.Utils;
using VRageMath;
using VRageRender;

namespace Revale.Weather
{
    /// <summary>
    /// Pulsar client (and headless DS-safe) plugin entry point for RevaleWeather:
    /// pre-lighting G-Buffer coating, spherical volumetric clouds &amp; physical HDR sun/godrays,
    /// shelter-aware atmospheric fog, two-tier GPU precipitation, persistent forked HDR lightning,
    /// 3D glass &amp; closed-helmet visor optics, speed-of-sound thunder &amp; shelter acoustics,
    /// synoptic weather scheduling / long-term forecasts / Aero wind bridge, shadowed half-res
    /// volumetric ship spotlights, and health-gated vanilla suppression.
    /// </summary>
    public sealed class Plugin : IPlugin
    {
        public const string PluginVersion = "0.5.29";
        const string HarmonyId = "rev.revaleweather.suppression";
        const double LogPeriodicIntervalSec = 30.0;

        readonly WeatherDriver _driver = new WeatherDriver();
        readonly Stopwatch _clock = Stopwatch.StartNew();

        WeatherConfig _config = WeatherConfig.CreateDefault();
        SynopticWeatherScheduler _scheduler;
        WeatherSphereReader _sphereReader;
        WeatherAudioController _audio;
        MeteorBolideController _meteorController;
        AeroAcousticsController _aeroController;
        ImprintController _imprintController;
        ImprintAtlasPass _imprintAtlasPass;
        GridWearPass _gridWearPass;
        TrailDepressionPass _trailDepressionPass;
        ImprintKickPass _imprintKickPass;
        SharedGpuResources _shared;
        SurfaceCoatingPass _coatingPass;
        AtmosphericFogPass _fogPass;
        PrecipitationPass _precipPass;
        PreGlassWeatherSplit _preGlassSplit;
        AuroraPass _auroraPass;
        LightningPass _lightningPass;
        AeroCondensationPass _aeroPass;
        VolumetricCloudPass _cloudPass;
        SkyCloudOctaPass _skyOctaPass;
        WorldGlassPatch _worldGlassPatch;
        VisorGlassPass _visorPass;
        VolumetricSpotlightPass _spotlightPass;
        LightOpticsShaderPatch _lightOpticsShaderPatch;
        Harmony _harmony;

        WeatherFrameSnapshot _lastSnapshot;
        string _storageDir;
        string _configPath;
        string _legacyConfigPath;
        string _logPath;
        double _lastTickSec;
        double _nextPeriodicLogSec = LogPeriodicIntervalSec;

        object _hookedSession;
        bool _chatHooked;
        bool _sessionUnloadingHooked;
        bool _isDedicated;
        bool _clientSubsystemsInitialized;
        bool _externalAuroraDetected;
        bool _disposed;
        VisorWeatherState.BloomLiveState _bloomState;

        public WeatherConfig Config { get { return _config; } }
        public SynopticWeatherScheduler Scheduler { get { return _scheduler; } }
        public string StorageDir { get { return _storageDir; } }

        string _pulsarAssetRoot;

        public void LoadAssets(string folder)
        {
            if (!string.IsNullOrEmpty(folder))
                _pulsarAssetRoot = folder;
        }

        static bool DetectStandaloneAuroraPlugin()
        {
            try
            {
                var selfAsm = typeof(Plugin).Assembly;
                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    var asm = assemblies[i];
                    if (asm == null || ReferenceEquals(asm, selfAsm)) continue;
                    try
                    {
                        if (asm.GetType("ClientPlugin.Aurora.AuroraRenderer", false) != null)
                            return true;
                    }
                    catch { }
                }
            }
            catch { }
            return false;
        }

        public void Init(object gameInstance)
        {
            string userDataRoot = null;
            try
            {
                if (!string.IsNullOrEmpty(MyFileSystem.UserDataPath))
                    userDataRoot = MyFileSystem.UserDataPath;
            }
            catch { }
            if (string.IsNullOrEmpty(userDataRoot))
                userDataRoot = AppDomain.CurrentDomain.BaseDirectory;

            string appDataDir = Path.Combine(userDataRoot, "RevWeather");
            _storageDir = appDataDir;
            _legacyConfigPath = Path.Combine(userDataRoot, "RevaleWeather", "RevaleWeather.cfg");

            try
            {
                Directory.CreateDirectory(appDataDir);
                _configPath = Path.Combine(appDataDir, "RevWeather.cfg");
                _logPath = Path.Combine(appDataDir, "RevWeather.log");
                File.WriteAllText(_logPath, string.Empty);
            }
            catch
            {
            }

            LoadOrMigrateConfig();

            if (Sync.IsDedicated || MySandboxGame.IsDedicated)
            {
                _isDedicated = true;
                InitHeadlessServerSubsystems(appDataDir);
                Log("Init v" + PluginVersion + ": headless dedicated server mode (client visuals, audio, RenderBus, and chat hooks disabled; Synoptic="
                    + (_config.EnableSynopticScheduler ? "ON" : "OFF") + ", AeroBridge=" + (_config.EnableAeroWindBridge ? "ON" : "OFF") + ").");
                _lastTickSec = _clock.Elapsed.TotalSeconds;
                return;
            }

            string dllDir = Path.GetDirectoryName(typeof(Plugin).Assembly.Location) ?? string.Empty;
            string assetRoot = ResolveAssetRoot(_pulsarAssetRoot, dllDir);

            Log("Init v" + PluginVersion + " (assetRoot=" + assetRoot + ", quality=" + _config.Quality + ", gpuCutoff=" + (_config.EnableGpuSafetyCutoff ? "ON" : "OFF") + ")");

            _scheduler = new SynopticWeatherScheduler(_config, appDataDir, Log);
            _scheduler.IsServerConfirmed = () => LightOpticsHooks.HasServerLimitsOverride;
            InitClientSubsystems(assetRoot);

            _lastTickSec = _clock.Elapsed.TotalSeconds;
        }

        void InitHeadlessServerSubsystems(string storageDir)
        {
            try
            {
                _harmony = new Harmony(HarmonyId);
                VanillaWeatherSuppression.InstallServerHooks(_harmony, Log);
                EnvironmentalTemperatureHooks.Install(_harmony, Log);
                EnvironmentalTemperatureHooks.SetEnabled(_config.EnableRealisticTemperature);
                LightOpticsHooks.Install(_harmony, _config, Log);
                Log("VanillaWeatherSuppression serverHooks=" + VanillaWeatherSuppression.IsServerHooksInstalled
                    + ", LightOpticsHooks=" + LightOpticsHooks.IsInstalled);
            }
            catch (Exception ex)
            {
                Log("Server Harmony hook install failed: " + ex.Message);
            }

            _scheduler = new SynopticWeatherScheduler(_config, storageDir, Log);
            _scheduler.IsServerConfirmed = () => LightOpticsHooks.HasServerLimitsOverride;
        }

        /// <summary>Prefer a candidate containing the asset payload, including loose-DLL layouts.</summary>
        internal static string ResolveAssetRoot(string pulsarFolder, string dllDir)
        {
            foreach (string root in new[] { pulsarFolder, dllDir })
            {
                if (string.IsNullOrEmpty(root)) continue;
                foreach (string dir in new[] { root, Path.Combine(root, "RevWeather"), Path.Combine(root, "RevaleWeather") })
                    if (File.Exists(Path.Combine(dir, "assets", "WeatherMacroLUT.bin"))) return dir;
            }

            if (!string.IsNullOrEmpty(pulsarFolder) && Directory.Exists(pulsarFolder))
                return pulsarFolder;
            string nested = Path.Combine(dllDir, "RevWeather");
            return Directory.Exists(nested) ? nested : dllDir;
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void InitClientSubsystems(string assetRoot)
        {
            _clientSubsystemsInitialized = true;
            _sphereReader = new WeatherSphereReader(Log);
            _audio = new WeatherAudioController(null, Log);
            _audio.AssetRoot = assetRoot;
            Log(SonicBoomAudioBank.DescribeAssets(assetRoot));
            _meteorController = new MeteorBolideController();
            _aeroController = new AeroAcousticsController();

            try
            {
                MySession.OnUnloading += OnSessionUnloaded;
                _sessionUnloadingHooked = true;
            }
            catch (Exception ex)
            {
                Log("MySession.OnUnloading subscribe failed: " + ex.Message);
            }

            bool busOk = RenderBus.Init(SharedGpuResources.Owner, Log);
            if (!busOk)
            {
                Log("RevRenderBus failed to initialize - GPU passes will remain inactive and vanilla weather stays active.");
            }

            _shared = new SharedGpuResources(assetRoot, Log, Path.Combine(_storageDir, "ShaderCache"));
            _shared.Timer.SetCutoffEnabled(_config.EnableGpuSafetyCutoff);
            _shared.PendingConfig = _config;

            if (busOk)
            {
                try
                {
                    _shared.ReserveSharedSlots(SharedGpuResources.Owner);
                    _shared.RegisterRenderThreadTick(SharedGpuResources.Owner);
                }
                catch (Exception ex)
                {
                    Log("SharedGpuResources slot/tick registration failed: " + ex.Message);
                }

                // v0.5.2: coarse 10 cm world atlas retired (0 MB VRAM, 0.00 ms clear-day coat);
                // footprints & tire tracks use enhanced native MyScreenDecals PBR stencils,
                // thruster terrain scorch / snow-melt / battle wear use native-res GridWearPass @ order 105.
                _imprintAtlasPass = null;
                _imprintController = new ImprintController();
                _gridWearPass = new GridWearPass(_shared, Log, null);
                _trailDepressionPass = new TrailDepressionPass(_shared, ImprintSuppressionHooks.TrailBatches, Log);
                _imprintKickPass = new ImprintKickPass(_shared, Log, null);
                _coatingPass = new SurfaceCoatingPass(_shared, Log, SharedGpuResources.Owner);
                _coatingPass.ImprintAtlas = null;
                _fogPass = new AtmosphericFogPass(_shared, Log, SharedGpuResources.Owner);
                _precipPass = new PrecipitationPass(_shared, Log, SharedGpuResources.Owner);
                _preGlassSplit = new PreGlassWeatherSplit(_shared, _fogPass, _precipPass, Log, SharedGpuResources.Owner);
                _fogPass.PreGlassSplit = _preGlassSplit;
                _precipPass.PreGlassSplit = _preGlassSplit;
                _externalAuroraDetected = DetectStandaloneAuroraPlugin();
                if (_externalAuroraDetected)
                    Log("Standalone se-aurora plugin detected; yielding built-in AuroraPass to avoid double rendering.");
                _auroraPass = _externalAuroraDetected ? null : new AuroraPass(_shared, Log, SharedGpuResources.Owner);
                _lightningPass = new LightningPass(_shared, Log, SharedGpuResources.Owner);
                _aeroPass = new AeroCondensationPass(_shared, Log, SharedGpuResources.Owner);
                _cloudPass = new VolumetricCloudPass(_shared, Log, SharedGpuResources.Owner);
                _skyOctaPass = new SkyCloudOctaPass(_shared, _cloudPass, Log, SharedGpuResources.Owner, _auroraPass);
                _worldGlassPatch = new WorldGlassPatch(_shared, Log, SharedGpuResources.Owner);
                _visorPass = new VisorGlassPass(_shared, Log, SharedGpuResources.Owner);
                _spotlightPass = new VolumetricSpotlightPass(_shared, Log, SharedGpuResources.Owner);
                _lightOpticsShaderPatch = new LightOpticsShaderPatch(_shared.ShadersRoot, Log, SharedGpuResources.Owner);
                _shared.ExtraImmediateUpload = (dev, ctx, snap, cfg) =>
                {
                    if (_auroraPass != null) _auroraPass.UploadOnImmediate(dev, ctx, snap, cfg);
                    if (_lightningPass != null) _lightningPass.UploadOnImmediate(dev, ctx, snap, cfg);
                    if (_aeroPass != null) _aeroPass.UploadOnImmediate(dev, ctx, cfg);
                    if (_imprintAtlasPass != null) _imprintAtlasPass.UploadOnImmediate(dev, ctx, snap, cfg);
                    if (_gridWearPass != null) _gridWearPass.UploadOnImmediate(dev, ctx, cfg);
                    if (_imprintKickPass != null) _imprintKickPass.UploadOnImmediate(dev, ctx, cfg);
                    if (_fogPass != null) _fogPass.PrewarmShaders();
                    if (_precipPass != null) _precipPass.PrewarmShaders();
                };
                _shared.ExtraImmediateCloudPrepare = (dev, ctx) =>
                {
                    _cloudPass.PrepareOnImmediate(dev, ctx);
                    _skyOctaPass.PrepareOnImmediate(dev, ctx);
                };

                _coatingPass.InitBus();
                if (_gridWearPass != null) _gridWearPass.InitBus();
                if (_trailDepressionPass != null) _trailDepressionPass.InitBus();
                if (_imprintKickPass != null) _imprintKickPass.InitBus();
                _fogPass.InitBus();
                _precipPass.InitBus();
                _preGlassSplit.InitBus();
                if (_auroraPass != null) _auroraPass.InitBus();
                _lightningPass.InitBus();
                _aeroPass.InitBus();
                _cloudPass.InitBus();
                _skyOctaPass.InitBus();
                _worldGlassPatch.InitBus();
                _visorPass.InitBus();
                _spotlightPass.InitBus();
                _lightOpticsShaderPatch.InitBus();
            }

            try
            {
                OceanShoreState.MetaReader = ReadOceanShoreBus;
                TerrainStencilTagHooks.Install(Log);
                _harmony = new Harmony(HarmonyId);
                VanillaWeatherSuppression.Install(_harmony, Log);
                EnvironmentalTemperatureHooks.Install(_harmony, Log);
                EnvironmentalTemperatureHooks.SetEnabled(_config.EnableRealisticTemperature);
                ImprintSuppressionHooks.Install(_harmony, Log);
                LightOpticsHooks.OnLightRenderOpticsUpdated = LightOpticsRenderHooks.SetLightPad;
                LightOpticsHooks.OnLightRenderObjectClosed = LightOpticsRenderHooks.RemoveLightPad;
                LightOpticsHooks.OnEffectiveOpticsStateChanged = _ => LightOpticsRenderHooks.SetServerOpticsAllowed(LightOpticsHooks.IsServerOpticsAllowed);
                LightOpticsHooks.Install(_harmony, _config, Log);
                LightOpticsRenderHooks.Install(_harmony, _config, Log);
                LightOpticsRenderHooks.SetServerOpticsAllowed(LightOpticsHooks.IsServerOpticsAllowed);
                Log("VanillaWeatherSuppression installed=" + VanillaWeatherSuppression.IsInstalled
                    + ", serverHooks=" + VanillaWeatherSuppression.IsServerHooksInstalled
                    + " | LightOptics gameHooks=" + LightOpticsHooks.IsInstalled
                    + ", renderHooks=" + LightOpticsRenderHooks.IsInstalled
                    + ", shaderPatch=" + (_lightOpticsShaderPatch != null && _lightOpticsShaderPatch.IsHealthy));
            }
            catch (Exception ex)
            {
                Log("Harmony install failed: " + ex.Message);
            }
        }

        public void Update()
        {
            if (_disposed)
                return;
            EnvironmentalTemperatureHooks.SetEnabled(_config.EnableRealisticTemperature);

            double nowSec = _clock.Elapsed.TotalSeconds;
            double dt = nowSec - _lastTickSec;
            _lastTickSec = nowSec;

            bool isDed = _isDedicated || Sync.IsDedicated || MySandboxGame.IsDedicated;
            if (isDed)
            {
                if (!_isDedicated)
                    _isDedicated = true;

                MySession dedSession = MySession.Static;
                if (dedSession == null || MyAPIGateway.Session == null)
                {
                    if (_hookedSession != null)
                    {
                        LightOpticsSync.DetachSession();
                        if (_scheduler != null) _scheduler.OnSessionUnloading();
                        _hookedSession = null;
                    }
                    return;
                }

                if (!ReferenceEquals(dedSession, _hookedSession))
                {
                    if (_hookedSession != null)
                    {
                        LightOpticsSync.DetachSession();
                        if (_scheduler != null)
                            _scheduler.OnSessionUnloading();
                    }
                    _hookedSession = dedSession;
                    LightOpticsHooks.UpdateConfig(_config);
                    LightOpticsSync.AttachSession(_config, Log);
                    if (_scheduler != null)
                        _scheduler.OnSessionLoaded();
                }

                if (_scheduler != null)
                    _scheduler.Tick(dt, isServer: Sync.IsServer, isDedicated: true);
                return;
            }

            UpdateClientSubsystems(nowSec, dt);
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void UpdateClientSubsystems(double nowSec, double dt)
        {
            MySession session = MySession.Static;
            if (session == null || MyAPIGateway.Session == null)
            {
                if (_hookedSession != null || _chatHooked)
                {
                    OnSessionUnloaded();
                }
                return;
            }

            if (!ReferenceEquals(session, _hookedSession))
            {
                if (_hookedSession != null || _chatHooked)
                    OnSessionUnloaded();
                _hookedSession = session;
                AttachChat();
                LightOpticsHooks.UpdateConfig(_config);
                LightOpticsRenderHooks.UpdateConfig(_config);
                LightOpticsSync.AttachSession(_config, Log);
                LightOpticsHooks.RefreshAllLoadedLights();
                if (_meteorController != null)
                    _meteorController.AttachSession();
                if (_imprintController != null)
                    _imprintController.AttachSession();
                if (_scheduler != null)
                    _scheduler.OnSessionLoaded();
            }

            if (_scheduler != null)
                _scheduler.Tick(dt, isServer: Sync.IsServer, isDedicated: false);

            bool weatherShelterConsumers = _config.EnableCoating
                || _config.EnableFog
                || _config.EnablePrecipitation
                || _config.EnableAudio
                || _config.EnableWorldGlass
                || _config.EnableVisor
                || _config.EnableSpotlights;
            bool auroraEnabled = _config.EnableAurora && !_externalAuroraDetected;
            bool shelterConsumersEnabled = weatherShelterConsumers || auroraEnabled;

            bool wantAuroraShelter = AuroraCore.NeedsGroundShelter(
                _lastSnapshot,
                auroraEnabled,
                _config.AuroraOverride,
                _config.AuroraLocalPreview);

            bool wantRoomScan = WeatherSphereReader.ShouldRunRoomShelterScan(
                shelterConsumersEnabled,
                _driver.IsManualOverride,
                _driver.DebugMode,
                _lastSnapshot,
                auroraGroundShelterActive: wantAuroraShelter);
            bool externalRoomMaskDemand = SharedGpuResources.HasExternalRoomMaskDemand();
            wantRoomScan |= externalRoomMaskDemand;

            bool wantRoofScan = WeatherSphereReader.ShouldRunRoofShelterScan(
                shelterConsumersEnabled,
                _driver.IsManualOverride,
                _driver.DebugMode,
                _lastSnapshot,
                auroraGroundShelterActive: wantAuroraShelter);

            bool useSynopticWind = _config.EnableSynopticScheduler || _config.EnableAeroWindBridge;

            WeatherInput input;
            bool isDedicated;
            bool isFirstPerson;
            bool helmetClosed;
            bool realisticSound;
            _sphereReader.ReadLiveFrame(
                dt,
                wantRoomScan,
                wantRoofScan,
                weatherShelterConsumers,
                useSynopticWind,
                out input,
                out isDedicated,
                out isFirstPerson,
                out helmetClosed,
                out realisticSound,
                externalRoomMaskDemand);

            if (isDedicated)
            {
                _isDedicated = true;
                VanillaWeatherSuppression.SyncExternalSunInterop(false);
                VanillaWeatherSuppression.ResetAllGates();
                ImprintSuppressionHooks.ResetAllGates();
                return;
            }

            // When vanilla fog is suppressed in AUTO mode, ApplyCurrentWeatherPostfix zeroes MySector.FogProperties
            // right after capturing the smoothed vanilla values into VanillaWeatherSuppression.LastCapturedFog*.
            if (!_driver.IsManualOverride
                && input.HasPlanet
                && VanillaWeatherSuppression.ShouldSuppressFogLive()
                && VanillaWeatherSuppression.HasCapturedFog)
            {
                input.FogColor = VanillaWeatherSuppression.LastCapturedFogColor;
                input.FogDensity = VanillaWeatherSuppression.LastCapturedFogDensity;
                input.FogMultiplier = VanillaWeatherSuppression.LastCapturedFogMultiplier;
            }

            MeteorBolideCore meteorCore = null;
            if (_meteorController != null)
            {
                Vector3 meteorUp = (_lastSnapshot != null && _lastSnapshot.PlanetUp.LengthSquared() > 0.25f)
                    ? _lastSnapshot.PlanetUp
                    : Vector3.Up;
                if (_driver.ConsumeMeteorPreviewRequest())
                {
                    float previewAir = MeteorBolideController.SampleAirDensity(input.CameraPos);
                    if (previewAir <= 0.05f && input.HasPlanet)
                        previewAir = 0.85f;
                    _meteorController.TriggerPreviewBolide(input.CameraPos, input.CameraForward, meteorUp, previewAir);
                }
                meteorCore = _meteorController.Update(dt, input.CameraPos, meteorUp, _config.EnableMeteorFx && session.Ready);
                input.Meteors = meteorCore;
            }

            WeatherFrameSnapshot snap = _driver.Step(dt, input, _config);

            if (_imprintController != null)
            {
                if (_driver.ConsumeImprintsClearRequest())
                    _imprintController.ClearAll();
                if (_driver.ConsumeImprintPreviewRequest())
                    _imprintController.TriggerPreview(snap, input.CameraForward);
                _imprintController.Update(dt, snap, _config, session.Ready);
                PublishImprintGpuBuffers(snap);
            }
            else if (_shared != null)
            {
                _shared.PendingImprintsActive = false;
            }

            // "RevaleWeather.SkyState/1" (double[4], in place, interned lock) for RevaleTidewright's Snell window.
            try { WeatherSkyStatePublisher.PublishSnapshot(snap, _config, HopelessUnderwaterContract.MonoSeconds()); } catch { }
            // "RevaleWeather.SurfacePrecip/1" (double[4]) for RevaleTidewright's physically based rain ripples.
            try { WeatherSurfacePrecipPublisher.PublishSnapshot(snap, HopelessUnderwaterContract.MonoSeconds()); } catch { }

            bool allowDelayedThunder = VanillaWeatherSuppression.CanRunDelayedThunder(
                _config.EnableAudio,
                VanillaWeatherSuppression.IsInstalled,
                _isDedicated);

            if (allowDelayedThunder && input.ActiveStrikes != null && input.ActiveStrikes.Count > 0)
            {
                for (int i = 0; i < input.ActiveStrikes.Count; i++)
                {
                    ActiveStrikeInput strike = input.ActiveStrikes[i];
                    long strikeId = strike.StrikeId != 0L ? strike.StrikeId : (long)strike.CreationTick;
                    if (strikeId == 0L)
                        continue;

                    string cue = !string.IsNullOrEmpty(strike.SoundCue)
                        ? strike.SoundCue
                        : WeatherAudioController.DefaultThunderCue;

                    _audio.QueueThunder(
                        strikeId,
                        strike.Position,
                        snap.CameraPos,
                        cue,
                        baseGain: 1.0f,
                        shelter: snap.ShelterState,
                        helmetClosed: snap.HelmetEnabled,
                        realisticSound: snap.RealisticSound,
                        volumeScale: _config.ThunderVolumeScale,
                        isDedicated: false);
                }
            }

            if (allowDelayedThunder && _driver.NewPreviewStrike.HasValue)
            {
                ActiveStrikeInput preview = _driver.NewPreviewStrike.Value;
                long strikeId = preview.StrikeId != 0L ? preview.StrikeId : (long)preview.CreationTick;
                if (strikeId != 0L)
                {
                    _audio.QueueThunder(
                        strikeId,
                        preview.Position,
                        snap.CameraPos,
                        WeatherAudioController.DefaultThunderCue,
                        baseGain: snap.SmoothedIntensity,
                        shelter: snap.ShelterState,
                        helmetClosed: snap.HelmetEnabled,
                        realisticSound: snap.RealisticSound,
                        volumeScale: _config.ThunderVolumeScale,
                        isDedicated: false);
                }
            }

            bool allowMeteorAudio = _config.EnableAudio && _config.EnableMeteorFx && !_isDedicated;
            if (allowMeteorAudio && meteorCore != null && meteorCore.AudioCueCount > 0)
            {
                for (int i = 0; i < meteorCore.AudioCueCount; i++)
                {
                    MeteorAudioCue mc = meteorCore.AudioCues[i];
                    if (mc.EventId == 0L)
                        continue;
                    _audio.QueueThunder(
                        mc.EventId,
                        mc.WorldPos,
                        snap.CameraPos,
                        MeteorBolideCore.ResolvePlayCue(mc.SoundCue),
                        baseGain: mc.BaseGain,
                        shelter: snap.ShelterState,
                        helmetClosed: snap.HelmetEnabled,
                        realisticSound: snap.RealisticSound,
                        volumeScale: _config.ThunderVolumeScale,
                        isDedicated: false);
                }
            }

            SonicBoomCore sonicCore = null;
            if (_aeroController != null)
            {
                Vector3 aeroUp = snap.PlanetUp.LengthSquared() > 0.25f ? snap.PlanetUp : Vector3.Up;
                if (_driver.ConsumeSonicPreviewRequest())
                {
                    float previewAir = MeteorBolideController.SampleAirDensity(snap.CameraPos);
                    if (previewAir <= 0.08f)
                        previewAir = 0.85f;
                    _aeroController.TriggerPreview(snap.CameraPos, input.CameraForward, aeroUp, previewAir, _config.SonicMach1Mps);
                }
                if (_driver.ConsumePlasmaPreviewRequest())
                {
                    float plasmaAir = MeteorBolideController.SampleAirDensity(snap.CameraPos);
                    if (plasmaAir <= 0.08f)
                        plasmaAir = 0.85f;
                    _aeroController.TriggerPlasmaPreview(snap.CameraPos, input.CameraForward, aeroUp, plasmaAir);
                }
                float moistureBoost = Math.Max(snap.RainbowMoisture, Math.Max(snap.Wetness, snap.CloudBaseCoverage * 0.5f));
                sonicCore = _aeroController.Update(
                    dt,
                    snap.CameraPos,
                    snap.CameraVelocity,
                    aeroUp,
                    _config.SonicMach1Mps,
                    moistureBoost,
                    _config.EnableSonicBooms && session.Ready,
                    _config.EnableReentryPlasma && session.Ready,
                    _config.EnableSonicApproachSilence);
                if (_aeroPass != null)
                    _aeroPass.PublishCollars(sonicCore.Collars, sonicCore.CollarCount);
                snap.SetLocalPlasma(sonicCore.LocalCockpitPlasma01, sonicCore.LocalPlasmaBlackout);
            }
            else
            {
                snap.SetLocalPlasma(0f, false);
            }

            bool allowSonicAudio = _config.EnableAudio && _config.EnableSonicBooms && !_isDedicated;
            if (allowSonicAudio && sonicCore != null && sonicCore.AudioEventCount > 0)
            {
                for (int i = 0; i < sonicCore.AudioEventCount; i++)
                {
                    SonicBoomAudioEvent ev = sonicCore.AudioEvents[i];
                    if (ev.EventId == 0L)
                        continue;
                    _audio.QueueSonicBoom(
                        ev.EventId,
                        ev.EmissionWorldPos,
                        snap.CameraPos,
                        ev.IsOnboard,
                        baseGain: ev.Volume,
                        pitchScale: ev.PitchScale,
                        shelter: snap.ShelterState,
                        helmetClosed: snap.HelmetEnabled,
                        realisticSound: snap.RealisticSound,
                        volumeScale: _config.ThunderVolumeScale,
                        isDedicated: false,
                        isLargeGrid: ev.IsLargeGrid);
                }
            }

            VanillaWeatherSuppression.UpdateAmbientContext(snap);
            if (allowDelayedThunder || allowMeteorAudio || allowSonicAudio)
                _audio.Update(dt, snap.HasPlanet || _audio.PendingThunderCount > 0 || _audio.HasPlayingEmitters, isDedicated: false, snap.UnderwaterFactor, snap.UnderwaterEyeDepthM);
            else
                _audio.Clear();

            if (_shared != null)
            {
                bool wantAero = sonicCore != null && sonicCore.CollarCount > 0 && (_config.EnableSonicBooms || _config.EnableReentryPlasma);
                bool wantAurora = AuroraCore.ShouldDraw(snap, auroraEnabled, _config.AuroraOverride, _config.AuroraLocalPreview);
                _shared.PendingConfig = _config;
                _shared.PendingExternalRoomMaskDemand = externalRoomMaskDemand;
                _shared.PendingAeroActive = wantAero;
                _shared.PendingRooms = _sphereReader.CurrentRoomMask;
                _shared.PendingRoof = _sphereReader.CurrentRoof;
                _shared.PendingTerrain = _sphereReader.CurrentTerrain;
                _shared.PendingSnapshot = snap;
                bool wantCloudsOrSun = (snap.HasCloudPlanet && _config.EnableClouds)
                    || _config.EnableSun
                    || (snap.RainbowMoisture > 0.01f && _config.EnableRainbow && !snap.SkipWhenSubmerged);
                bool wantSpotlights = snap.HasPlanet && _config.EnableSpotlights;
                bool wantMeteorGpu = snap.LightningSegmentCount > 0 || snap.LightningLightCount > 0;
                bool wantImprints = _shared.PendingImprintsActive;
                if (externalRoomMaskDemand || snap.HasAnyActiveWeather || wantCloudsOrSun || wantSpotlights || wantMeteorGpu
                    || wantAurora || wantAero || wantImprints || snap.LocalCockpitPlasma01 > VisorPassCbData.PlasmaDrawThreshold
                    || SkyCloudOctaPass.WantsEnvironment(snap, _config)
                    || SharedGpuResources.WantsShoreUpload(snap, _config)
                    || _shared.HasUploadedOnce || (_shared.GpuReady && _shared.Timer.HasPending))
                {
                    _shared.RequestImmediateSync();
                }
            }
            _lastSnapshot = snap;

            if (session.Ready)
                UpdateBloomAndLensDirt(snap, input);
            TerrainStencilTagHooks.RequestStateInit();
            UpdateSuppressionGates();

            if (nowSec >= _nextPeriodicLogSec)
            {
                _nextPeriodicLogSec = nowSec + LogPeriodicIntervalSec;
                if ((snap.HasAnyActiveWeather || (snap.HasCloudPlanet && _config.EnableClouds) || (snap.HasPlanet && _config.EnableSpotlights)) && HasAnyActiveDraws())
                {
                    Log(ChatCommands.FormatStatus(BuildStatusInfo(), _config));
                }
            }
        }

        void UpdateBloomAndLensDirt(WeatherFrameSnapshot snap, WeatherInput input)
        {
            if (_isDedicated || snap == null || _config == null)
                return;

            bool allowDirt = VisorWeatherState.ShouldAllowLensDirt(
                snap.IsFirstPerson,
                input.IsSpectatorOrExternalCamera,
                snap.HelmetEnabled,
                snap.InClosedCockpit,
                _config.SuppressOpenVisorLensDirt);

            float curDirt;
            float curMult;
            try
            {
                curDirt = MyPostprocessSettingsWrapper.Settings.Data.BloomDirtRatio;
                curMult = MyPostprocessSettingsWrapper.Settings.Data.BloomMult;
            }
            catch
            {
                return;
            }

            bool shouldWrite;
            float outDirt;
            float outMult;
            VisorWeatherState.StepBloomControl(
                ref _bloomState,
                curDirt,
                curMult,
                allowDirt,
                _config.BloomScale,
                out shouldWrite,
                out outDirt,
                out outMult);

            if (!shouldWrite)
                return;

            try
            {
                MyPostprocessSettingsWrapper.Settings.Data.BloomDirtRatio = outDirt;
                MyPostprocessSettingsWrapper.Settings.Data.BloomMult = outMult;
            }
            catch
            {
            }
        }

        void RestoreBloomSettings()
        {
            if (!_bloomState.Owned)
                return;

            float curDirt;
            float curMult;
            try
            {
                curDirt = MyPostprocessSettingsWrapper.Settings.Data.BloomDirtRatio;
                curMult = MyPostprocessSettingsWrapper.Settings.Data.BloomMult;
            }
            catch
            {
                _bloomState.Owned = false;
                return;
            }

            bool writeDirt;
            float restoreDirt;
            bool writeMult;
            float restoreMult;
            VisorWeatherState.ComputeRestoreBloom(
                ref _bloomState,
                curDirt,
                curMult,
                out writeDirt,
                out restoreDirt,
                out writeMult,
                out restoreMult);

            try
            {
                if (writeDirt)
                    MyPostprocessSettingsWrapper.Settings.Data.BloomDirtRatio = restoreDirt;
                if (writeMult)
                    MyPostprocessSettingsWrapper.Settings.Data.BloomMult = restoreMult;
            }
            catch
            {
            }
        }

        void OnSessionUnloaded()
        {
            RestoreBloomSettings();
            DetachChat();
            _hookedSession = null;
            _lastSnapshot = null;
            WeatherSkyStatePublisher.Clear();
            WeatherSurfacePrecipPublisher.Clear();

            LightOpticsSync.DetachSession();
            LightOpticsRenderHooks.ResetSessionState();
            if (_scheduler != null) _scheduler.OnSessionUnloading();
            if (_meteorController != null) _meteorController.DetachSession();
            if (_imprintController != null)
            {
                _imprintController.DetachSession();
                _imprintController.ResetSession();
            }
            if (_imprintAtlasPass != null) _imprintAtlasPass.ResetSession();
            if (_gridWearPass != null) _gridWearPass.ResetSession();
            if (_trailDepressionPass != null) _trailDepressionPass.ResetSession();
            if (_imprintKickPass != null) _imprintKickPass.ResetSession();
            if (_aeroController != null) _aeroController.ResetSession();
            AeroWindBridge.SetSuppressPlasmaVisuals(false, _isDedicated);
            if (_auroraPass != null) _auroraPass.ResetSession();
            if (_config != null)
            {
                _config.AuroraOverride = -1.0f;
                _config.AuroraLocalPreview = false;
            }
            if (_aeroPass != null) _aeroPass.ResetSession();
            if (_sphereReader != null) _sphereReader.Reset();
            _driver.ClearOverride();
            _driver.ResetAccumulation();
            if (_audio != null) _audio.Clear();

            VanillaWeatherSuppression.SyncExternalSunInterop(false);
            VanillaWeatherSuppression.ResetAllGates();
            ImprintSuppressionHooks.ResetAllGates();
            VanillaWeatherSuppression.ResetCapturedFog();
            VanillaWeatherSuppression.UpdateAmbientContext(null);

            if (_shared != null)
            {
                _shared.PendingSnapshot = null;
                _shared.PendingRooms = RoomMaskSnapshot.Empty;
                _shared.PendingExternalRoomMaskDemand = false;
                _shared.PendingAeroActive = false;
                _shared.PendingImprintsActive = false;
                _shared.PendingRoof = null;
                _shared.PendingTerrain = null;
                _shared.RevokeRoomMask();
            }
            if (_cloudPass != null) _cloudPass.RequestTemporalReset();
            if (_skyOctaPass != null) _skyOctaPass.ResetSession();
        }

        /// <summary>
        /// Game-thread copy of the live "RevaleTidewright/OceanShoreState" meta row (RenderBus shared-resource lookups are
        /// lock-guarded in the host registry). Double-read guards against a publisher mutating the row in place mid-copy.
        /// </summary>
        static bool ReadOceanShoreBus(float[] dst)
        {
            if (dst == null || dst.Length < OceanShoreState.MetaLength || !RenderBus.SupportsSharedResources)
                return false;
            long gen = RenderBus.CurrentFrameGen;
            long minGen = gen > 0L ? gen - 1L : 0L;
            object[] bag = RenderBus.TryAcquireSharedResource(OceanShoreState.BusKey, minGen)
                ?? RenderBus.TryAcquireSharedResource("RevaleTidewright/OceanShoreState", minGen);
            if (bag == null)
                return false;
            float[] src = bag[SharedResourceBag.IdxMetadata] as float[];
            if (src == null || src.Length < OceanShoreState.MetaLength)
                return false;
            // Copy min(src,dst) elements; zero-clear any tail beyond the producer's layout (prevents stale swash
            // values when switching planets or falling back to a 7-float Tidewright producer).
            int copyCount = System.Math.Min(src.Length, dst.Length);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                for (int i = 0; i < copyCount; i++)
                    dst[i] = src[i];
                for (int i = copyCount; i < dst.Length; i++)
                    dst[i] = 0f;
                System.Threading.Thread.MemoryBarrier();
                bool same = true;
                for (int i = 0; i < copyCount; i++)
                {
                    if (dst[i] != src[i]) { same = false; break; }
                }
                if (same)
                    return true;
            }
            return false;
        }
        object _msaaHandles;
        Func<bool> _msaaGetter;

        /// <summary>IsMsaa() without the per-call boxed bool of MethodInfo.Invoke (typed delegate cached per handles instance).</summary>
        bool IsMsaaNoAlloc()
        {
            var handles = RenderBus.Handles;
            if (handles == null)
                return false;
            if (!ReferenceEquals(handles, _msaaHandles))
            {
                _msaaHandles = handles;
                _msaaGetter = ReflectionFastPaths.StaticBoolGetter(handles.MultisamplingEnabledGet);
            }
            Func<bool> g = _msaaGetter;
            return g != null ? g() : handles.IsMsaa();
        }

        void UpdateSuppressionGates()
        {
            bool installed = VanillaWeatherSuppression.IsInstalled && !_isDedicated;
            bool msaaActive = IsMsaaNoAlloc();
            bool busAfterTransActive = RenderBus.Ready
                && RenderBus.IsStageHooked(RenderStage.AfterTransparent)
                && !msaaActive;
            bool busAfterAtmoActive = RenderBus.Ready
                && RenderBus.IsStageHooked(RenderStage.AfterAtmosphere)
                && !msaaActive;

            bool combinedTripped = _config.EnableGpuSafetyCutoff && _shared != null && _shared.Timer.CombinedBudget.IsTripped;
            bool precipHealthy = _precipPass != null && _precipPass.IsHealthy;
            bool fogHealthy = _fogPass != null && _fogPass.IsHealthy;
            bool lightHealthy = _lightningPass != null && _lightningPass.IsHealthy;
            bool cloudsHealthy = _cloudPass != null && _cloudPass.IsHealthy;

            bool activeWeatherFogAtCam = _lastSnapshot != null && _lastSnapshot.HasActiveWeatherFogAtCamera;
            VanillaWeatherSuppression.SuppressParticles = installed && busAfterTransActive && _config.EnablePrecipitation && precipHealthy && !combinedTripped;
            // ApplyCurrentWeatherPostfix yields atomically whenever IMyWeatherEffects.Fog*Override is active
            // (Tidewright/Hydro underwater optical fog & DryRoom.Glass), avoiding waterline double-fog pop
            // and keeping vanilla storm fog out of submerged dry submarine hulls.
            // Keep vanilla storm fog on MP clients unless the configured density is fully opaque.
            bool fogScaleVisible = Sync.IsServer || _config.FogDensityScale >= 1.0f;
            VanillaWeatherSuppression.SuppressFog = installed && busAfterTransActive && _config.EnableFog && fogHealthy && !combinedTripped && activeWeatherFogAtCam && fogScaleVisible;
            AeroWindBridge.SetSuppressPlasmaVisuals(
                busAfterTransActive && _config.EnableReentryPlasma && _aeroPass != null && _aeroPass.IsHealthy && !_isDedicated,
                _isDedicated);
            VanillaWeatherSuppression.SuppressLightningDraw = installed && busAfterAtmoActive && _config.EnableLightning && lightHealthy && !combinedTripped;
            VanillaWeatherSuppression.SuppressInstantThunder = VanillaWeatherSuppression.CanRunDelayedThunder(
                _config.EnableAudio,
                VanillaWeatherSuppression.IsInstalled,
                _isDedicated);
            VanillaWeatherSuppression.SuppressAmbientAudio = installed && _config.EnableAudio;

            uint cloudSuppId = VanillaWeatherSuppression.ComputeCloudSuppressionAtmosphereId(
                installed: installed,
                busAfterAtmoActive: busAfterAtmoActive,
                enableClouds: _config.EnableClouds,
                cloudsHealthy: cloudsHealthy,
                combinedTripped: combinedTripped,
                hasCloudPlanet: _lastSnapshot != null && _lastSnapshot.HasCloudPlanet,
                cloudAtmosphereId: _lastSnapshot != null ? _lastSnapshot.CloudAtmosphereId : uint.MaxValue,
                cloudOrbitFade: _lastSnapshot != null ? _lastSnapshot.CloudOrbitFade : 0f,
                allowSmoothCrossfade: VanillaWeatherSuppression.IsCloudAlphaBlendHooked);
            VanillaWeatherSuppression.SuppressCloudOrbitFade = (cloudSuppId != uint.MaxValue && _lastSnapshot != null)
                ? _lastSnapshot.CloudOrbitFade
                : 0f;
            VanillaWeatherSuppression.SuppressCloudAtmosphereId = cloudSuppId;

            bool takeOverSun = installed && busAfterAtmoActive && _config.EnableSun && cloudsHealthy && !combinedTripped;
            VanillaWeatherSuppression.SuppressVanillaSun = takeOverSun;
            VanillaWeatherSuppression.SyncExternalSunInterop(takeOverSun);

            bool busBeforeLightingActive = RenderBus.Ready
                && RenderBus.IsStageHooked(RenderStage.BeforeLighting)
                && !msaaActive;
            bool kickHealthy = _imprintKickPass != null && _imprintKickPass.IsHealthy;
            bool kickTripped = _imprintKickPass != null && _imprintKickPass.SafetyTripped;

            bool imprintHooksReady = ImprintSuppressionHooks.IsInstalled
                && (ImprintSuppressionHooks.TrailHooked || ImprintSuppressionHooks.ScreenDecalsHooked)
                && (ImprintSuppressionHooks.WheelDustHooked || ImprintSuppressionHooks.CharDustHooked);
            bool coatingHealthy = _coatingPass != null && _coatingPass.IsHealthy;

            ImprintSuppressionHooks.CaptureEventsActive = installed
                && imprintHooksReady
                && coatingHealthy
                && (_config.EnableImprints || _config.EnableBattleWear || _config.EnableKickDust);
            // v0.5.2: NEVER suppress vanilla footprints/tire tracks - enhance native MyScreenDecals instead!
            ImprintSuppressionHooks.SuppressVanillaTrails = false;
            ImprintSuppressionHooks.EnhanceVanillaTrails = ImprintSuppressionHooks.IsInstalled
                && ImprintSuppressionHooks.ScreenDecalsHooked
                && ImprintSuppressionHooks.ShouldEnhanceVanillaTrails(
                    installed,
                    _isDedicated,
                    busBeforeLightingActive,
                    _config.EnableImprints,
                    // v0.5.5: native stencil trail/footprint enhancement (MyScreenDecals) does NOT
                    // require GridWearPass (scorch/battlewear) to be healthy - decouple them!
                    imprintsHealthy: ImprintSuppressionHooks.ScreenDecalsHooked,
                    combinedTripped: combinedTripped);
            ImprintSuppressionHooks.SuppressVanillaKickDust = imprintHooksReady && coatingHealthy && ImprintSuppressionHooks.ShouldSuppressVanillaKickDust(
                installed,
                _isDedicated,
                busAfterTransActive,
                _config.EnableKickDust,
                _config.SuppressVanillaKickDust,
                kickHealthy && !kickTripped,
                combinedTripped || kickTripped);
            ImprintSuppressionHooks.CaptureTrailBatches = ImprintSuppressionHooks.EnhanceVanillaTrails
                && _trailDepressionPass != null
                && _trailDepressionPass.IsHealthy
                && !_trailDepressionPass.SafetyTripped;
        }

        void PublishImprintGpuBuffers(WeatherFrameSnapshot snap)
        {
            if (_shared == null || snap == null || _imprintController == null)
                return;

            ImprintAtlasCore core = _imprintController.AtlasCore;
            bool atlasEnabled = _config.EnableImprints && snap.HasPlanet && !snap.SkipWhenSubmerged;
            float strength = _config.ImprintStrength;
            bool atlasDrawEnabled = core.HasActiveContent || _imprintController.PendingStampUploadCount > 0;
            if (_imprintAtlasPass != null)
            {
                bool stencilOn = TerrainStencilTagHooks.IsStencilTagActive;
                bool debugImprints = _driver.DebugMode == DebugOverlayMode.Imprints;
                bool atlasActive = atlasEnabled && atlasDrawEnabled;
                var atlasCb = core.BuildAtlasCb(
                    snap.CameraPos,
                    atlasActive,
                    stencilOn,
                    snap.HasPlanet,
                    debugImprints,
                    strength,
                    (float)snap.TimeSeconds);
                var updateCb = core.BuildUpdateCb(0, (float)snap.TimeSeconds);
                _imprintAtlasPass.PublishUpdate(
                    _imprintController.StampUploadBuffer,
                    atlasEnabled ? _imprintController.PendingStampUploadCount : 0,
                    atlasCb,
                    updateCb,
                    atlasEnabled && core.NeedsFullClear,
                    atlasEnabled && core.NeedsStripClear,
                    atlasEnabled && core.HasActiveContent,
                    core.AtlasSize,
                    atlasEnabled && core.HasActiveContent,
                    atlasEnabled,
                    snap.HasPlanet);
            }

            if (_gridWearPass != null)
            {
                bool publishWear = _config.EnableImprints || _config.EnableBattleWear;
                _gridWearPass.PublishDecals(
                    _imprintController.WearUploadBuffer,
                    publishWear ? _imprintController.PackedWearDecalCount : 0,
                    strength,
                    (float)snap.TimeSeconds,
                    snap.Quality);
            }

            if (_imprintKickPass != null)
            {
                _imprintKickPass.PublishParticles(
                    _imprintController.KickUploadBuffer,
                    _config.EnableKickDust ? _imprintController.PackedKickParticleCount : 0,
                    _config.KickDustIntensity,
                    (float)snap.TimeSeconds,
                    snap.Quality);
            }

            bool pending = _imprintController.HasAtlasContent
                || _imprintController.PendingStampUploadCount > 0
                || _imprintController.PackedWearDecalCount > 0
                || _imprintController.PackedKickParticleCount > 0
                || ImprintSuppressionHooks.TrailBatches.HasActive
                || (_imprintAtlasPass != null && _imprintAtlasPass.HasActiveContent);
            _shared.PendingImprintsActive = pending;
        }

        bool HasAnyActiveDraws()
        {
            return (_coatingPass != null && _coatingPass.ActiveDraws > 0)
                || (_fogPass != null && _fogPass.ActiveDraws > 0)
                || (_precipPass != null && _precipPass.ActiveDraws > 0)
                || (_lightningPass != null && _lightningPass.ActiveDraws > 0)
                || (_auroraPass != null && _auroraPass.ActiveDraws > 0)
                || (_aeroPass != null && _aeroPass.ActiveDraws > 0)
                || (_cloudPass != null && _cloudPass.ActiveDraws > 0)
                || (_worldGlassPatch != null && _worldGlassPatch.ActiveDraws > 0)
                || (_visorPass != null && _visorPass.ActiveDraws > 0)
                || (_spotlightPass != null && _spotlightPass.ActiveDraws > 0)
                || (_gridWearPass != null && _gridWearPass.ActiveDraws > 0)
                || (_trailDepressionPass != null && _trailDepressionPass.ActiveDraws > 0)
                || (_imprintKickPass != null && _imprintKickPass.ActiveDraws > 0)
                || (_imprintAtlasPass != null && _imprintAtlasPass.ActiveDispatches > 0);
        }

        void AttachChat()
        {
            if (_chatHooked || _isDedicated || MyAPIGateway.Utilities == null)
                return;
            MyAPIGateway.Utilities.MessageEntered += OnChatMessage;
            _chatHooked = true;
        }

        static bool IsNonAdminMultiplayerClient()
        {
            try
            {
                if (MyAPIGateway.Multiplayer == null || !MyAPIGateway.Multiplayer.MultiplayerActive)
                    return false;
                if (Sync.IsServer)
                    return false;
                if (MyAPIGateway.Session != null && MyAPIGateway.Session.PromoteLevel >= MyPromoteLevel.Admin)
                    return false;
                return true;
            }
            catch
            {
                return false;
            }
        }

        void DetachChat()
        {
            if (!_chatHooked)
                return;
            try
            {
                if (MyAPIGateway.Utilities != null)
                    MyAPIGateway.Utilities.MessageEntered -= OnChatMessage;
            }
            catch
            {
            }
            _chatHooked = false;
        }

        void OnChatMessage(string messageText, ref bool sendToOthers)
        {
            ChatStatusInfo status = BuildStatusInfo();
            status.DisallowManualWeatherPreview = IsNonAdminMultiplayerClient();
            bool prevLightOptics = _config.EnableLightOptics;
            string reply;
            bool configChanged;
            bool resetCutoffs;
            if (!ChatCommands.TryHandle(messageText, _config, _driver, status, HandleServerChatCommand, out reply, out configChanged, out resetCutoffs))
                return;

            sendToOthers = false;

            if (configChanged && _shared != null)
                _shared.Timer.SetCutoffEnabled(_config.EnableGpuSafetyCutoff);

            if (resetCutoffs)
            {
                if (_shared != null) _shared.ResetSafety();
                if (_coatingPass != null) _coatingPass.ResetSafety();
                if (_fogPass != null) _fogPass.ResetSafety();
                if (_precipPass != null) _precipPass.ResetSafety();
                if (_auroraPass != null) _auroraPass.ResetSafety();
                if (_lightningPass != null) _lightningPass.ResetSafety();
                if (_aeroPass != null) _aeroPass.ResetSafety();
                if (_cloudPass != null) _cloudPass.ResetSafety();
                if (_skyOctaPass != null) _skyOctaPass.ResetSafety();
                if (_worldGlassPatch != null) _worldGlassPatch.ResetSafety();
                if (_visorPass != null) _visorPass.ResetSafety();
                if (_spotlightPass != null) _spotlightPass.ResetSafety();
                if (_imprintAtlasPass != null) _imprintAtlasPass.ResetSafety();
                if (_gridWearPass != null) _gridWearPass.ResetSafety();
                if (_trailDepressionPass != null) _trailDepressionPass.ResetSafety();
                if (_imprintKickPass != null) _imprintKickPass.ResetSafety();
            }

            if (configChanged)
            {
                EnvironmentalTemperatureHooks.SetEnabled(_config.EnableRealisticTemperature);
                if (!_config.EnableClouds && _cloudPass != null) _cloudPass.RequestTemporalReset();
                if (!_config.AnyLayerEnabled && _skyOctaPass != null) _skyOctaPass.ResetSession();
                SaveConfigSafe();
                if (_scheduler != null)
                    _scheduler.SyncConfigFlags(Sync.IsServer);
                else
                    VanillaWeatherSuppression.SuppressRandomWeather = _config.EnableSynopticScheduler && Sync.IsServer;

                LightOpticsHooks.UpdateConfig(_config);
                LightOpticsRenderHooks.UpdateConfig(_config);
                if (_config.EnableLightOptics != prevLightOptics)
                {
                    if (Sync.IsServer)
                        LightOpticsSync.BroadcastServerLimits(_config, reclampExistingBlocks: false);
                    LightOpticsHooks.RefreshAllLoadedLights();
                }
            }

            UpdateSuppressionGates();
            Log("CMD '" + messageText + "' -> " + reply);

            try
            {
                if (MyAPIGateway.Utilities != null && !string.IsNullOrEmpty(reply))
                    MyAPIGateway.Utilities.ShowMessage("RevaleWeather", reply);
            }
            catch
            {
            }
        }

        string HandleServerChatCommand(string command, string[] args)
        {
            if (_scheduler == null)
                return "RevaleWeather: synoptic scheduler is not initialized.";

            bool isServer = Sync.IsServer;
            MySession session = MySession.Static;
            bool isAdminOrSp = isServer
                && session != null
                && (session.OnlineMode == MyOnlineModeEnum.OFFLINE
                    || session.IsUserAdmin(Sync.MyId));

            Vector3D? callerPos = TryGetLocalCallerPosition();
            string reply;

            if (string.Equals(command, "forecast", StringComparison.OrdinalIgnoreCase))
            {
                if (!isServer)
                    return "RevaleWeather: /rw forecast runs on SP/Listen Host (on Dedicated/Torch servers, use !rw forecast).";

                if (!isAdminOrSp && !_config.AllowPublicForecastCommand)
                    return "RevaleWeather: public forecast queries are disabled in configuration.";

                _scheduler.HandleForecastCommand(args, callerPos, allowExport: isAdminOrSp, out reply);
                return reply;
            }

            if (string.Equals(command, "schedule", StringComparison.OrdinalIgnoreCase))
            {
                if (!isServer)
                    return "RevaleWeather: /rw schedule requires SP/Listen Host (on Dedicated/Torch servers, use !rw schedule as Admin).";

                if (!isAdminOrSp)
                    return "RevaleWeather: /rw schedule requires Admin permissions.";

                _scheduler.HandleScheduleCommand(args, callerPos, out reply);
                return reply;
            }

            return "RevaleWeather: unsupported server command '" + command + "'.";
        }

        static Vector3D? TryGetLocalCallerPosition()
        {
            try
            {
                MySession session = MySession.Static;
                if (session != null && session.LocalCharacter != null && session.LocalCharacter.PositionComp != null)
                    return session.LocalCharacter.PositionComp.GetPosition();
                if (MySector.MainCamera != null)
                    return MySector.MainCamera.Position;
            }
            catch
            {
            }
            return null;
        }

        ChatStatusInfo BuildStatusInfo()
        {
            WeatherFrameSnapshot snap = _lastSnapshot;
            double coatMs = _coatingPass != null ? _coatingPass.AverageGpuMs : 0.0;
            double fogMs = _fogPass != null ? _fogPass.AverageGpuMs : 0.0;
            double precipMs = _precipPass != null ? _precipPass.AverageGpuMs : 0.0;
            double lightMs = _lightningPass != null ? _lightningPass.AverageGpuMs : 0.0;
            double cloudMs = _cloudPass != null ? _cloudPass.AverageGpuMs : 0.0;
            double visorMs = _visorPass != null ? _visorPass.AverageGpuMs : 0.0;
            double lightsMs = _spotlightPass != null ? _spotlightPass.AverageGpuMs : 0.0;
            double auroraMs = _auroraPass != null ? _auroraPass.AverageGpuMs : 0.0;
            double aeroMs = _aeroPass != null ? _aeroPass.AverageGpuMs : 0.0;
            double imprintsMs = (_imprintAtlasPass != null ? _imprintAtlasPass.AverageGpuMs : (_gridWearPass != null ? _gridWearPass.AverageGpuMs : 0.0))
                + (_trailDepressionPass != null ? _trailDepressionPass.AverageGpuMs : 0.0);
            double kickMs = _imprintKickPass != null ? _imprintKickPass.AverageGpuMs : 0.0;
            double totalMs = coatMs + fogMs + precipMs + lightMs + cloudMs + visorMs + lightsMs + auroraMs + aeroMs + imprintsMs + kickMs;

            bool msaaActive = IsMsaaNoAlloc();
            string initErr = FirstNonEmpty(
                msaaActive ? "MSAA enabled (GPU passes bypassed; vanilla restored)" : null,
                _shared != null ? _shared.InitError : null,
                _coatingPass != null ? _coatingPass.InitError : null,
                _fogPass != null ? _fogPass.InitError : null,
                _precipPass != null ? _precipPass.InitError : null,
                _auroraPass != null ? _auroraPass.InitError : null,
                _lightningPass != null ? _lightningPass.InitError : null,
                _aeroPass != null ? _aeroPass.InitError : null,
                _cloudPass != null ? _cloudPass.InitError : null,
                _skyOctaPass != null ? _skyOctaPass.InitError : null,
                _worldGlassPatch != null ? _worldGlassPatch.InitError : null,
                _visorPass != null ? _visorPass.InitError : null,
                _spotlightPass != null ? _spotlightPass.InitError : null,
                _lightOpticsShaderPatch != null ? _lightOpticsShaderPatch.InitError : null,
                _imprintAtlasPass != null ? _imprintAtlasPass.InitError : null,
                _gridWearPass != null ? _gridWearPass.InitError : null,
                _imprintKickPass != null ? _imprintKickPass.InitError : null,
                _trailDepressionPass != null ? _trailDepressionPass.InitError : null);

            bool opticsEnabled = LightOpticsHooks.IsOpticsEnabled()
                && LightOpticsHooks.IsInstalled
                && LightOpticsRenderHooks.IsInstalled;

            return new ChatStatusInfo
            {
                ActiveArchetype = snap != null ? snap.EffectiveArchetype : WeatherArchetype.Clear,
                LiveWeatherName = snap != null ? snap.LiveWeatherName : "Clear",
                IsManualOverride = _driver.IsManualOverride,
                Intensity = snap != null ? snap.SmoothedIntensity : 0f,
                ShelterState = snap != null ? snap.ShelterState : CameraShelterState.OpenOutdoors,
                HelmetEnabled = snap != null && snap.HelmetEnabled,
                IsFirstPerson = snap != null && snap.IsFirstPerson,
                InClosedCockpit = snap != null && snap.InClosedCockpit,
                SuppressParticles = VanillaWeatherSuppression.SuppressParticles,
                SuppressFog = VanillaWeatherSuppression.SuppressFog,
                SuppressLightning = VanillaWeatherSuppression.SuppressLightningDraw,
                SuppressAudio = VanillaWeatherSuppression.SuppressInstantThunder || VanillaWeatherSuppression.SuppressAmbientAudio,
                SuppressClouds = VanillaWeatherSuppression.SuppressCloudAtmosphereId != uint.MaxValue,
                SuppressSun = VanillaWeatherSuppression.SuppressVanillaSun,
                GlassEnabled = _config.EnableWorldGlass && (_worldGlassPatch != null && _worldGlassPatch.IsHealthy),
                VisorEnabled = _config.EnableVisor && (_visorPass != null && _visorPass.IsHealthy),
                SpotlightsEnabled = _config.EnableSpotlights && (_spotlightPass != null && _spotlightPass.IsHealthy),
                LightOpticsEnabled = opticsEnabled,
                MaxVisibleSpotlights = opticsEnabled ? LightOpticsRenderHooks.GetEffectiveMaxVisibleSpotlights() : 32,
                MaxShadowedSpotlights = opticsEnabled ? _config.MaxShadowedSpotlights : 4,
                SynopticActive = _scheduler != null && _scheduler.IsSynopticRunning,
                AeroBridgeActive = _scheduler != null && _scheduler.IsAeroBridgeActive,
                HasCloudRegime = snap != null && snap.HasCloudPlanet && snap.CloudRegimeBlend >= 0f,
                CloudRegime = snap != null ? snap.CloudRegime : SynopticRegime.Clear,
                CloudBaseCoverage = snap != null ? snap.CloudBaseCoverage : 0f,
                CoatGpuMs = coatMs,
                FogGpuMs = fogMs,
                PrecipGpuMs = precipMs,
                LightGpuMs = lightMs,
                CloudGpuMs = cloudMs,
                VisorGpuMs = visorMs,
                LightsGpuMs = lightsMs,
                AuroraGpuMs = auroraMs,
                AeroGpuMs = aeroMs,
                ImprintsGpuMs = imprintsMs,
                KickGpuMs = kickMs,
                LocalCockpitPlasma01 = snap != null ? snap.LocalCockpitPlasma01 : 0f,
                TotalGpuMs = totalMs,
                ActiveBattleDecals = _imprintController != null ? _imprintController.ActiveDecalCount : 0,
                ActiveKickParticles = _imprintController != null ? _imprintController.ActiveKickCount : 0,
                HasAtlasContent = _imprintController != null && _imprintController.HasAtlasContent,
                SuppressVanillaTrails = ImprintSuppressionHooks.SuppressVanillaTrails,
                SuppressVanillaKickDust = ImprintSuppressionHooks.SuppressVanillaKickDust,
                StencilTagStatus = TerrainStencilTagHooks.StatusString()
                    + " shoreCoat=" + (_coatingPass != null ? _coatingPass.ShoreStatus : "n/a"),
                CombinedTripped = _config.EnableGpuSafetyCutoff && _shared != null && _shared.Timer.CombinedBudget.IsTripped,
                CoatTripped = _coatingPass != null && _coatingPass.SafetyTripped,
                FogTripped = _fogPass != null && _fogPass.SafetyTripped,
                PrecipTripped = _precipPass != null && _precipPass.SafetyTripped,
                LightTripped = _lightningPass != null && _lightningPass.SafetyTripped,
                CloudTripped = _cloudPass != null && _cloudPass.SafetyTripped,
                VisorTripped = _visorPass != null && _visorPass.SafetyTripped,
                LightsTripped = _spotlightPass != null && _spotlightPass.SafetyTripped,
                AuroraTripped = _auroraPass != null && _auroraPass.SafetyTripped,
                AeroTripped = _aeroPass != null && _aeroPass.SafetyTripped,
                ImprintsTripped = (_imprintAtlasPass != null && _imprintAtlasPass.SafetyTripped)
                    || (_gridWearPass != null && _gridWearPass.SafetyTripped)
                    || (_trailDepressionPass != null && _trailDepressionPass.SafetyTripped),
                KickTripped = _imprintKickPass != null && _imprintKickPass.SafetyTripped,
                InitError = initErr,
                Quality = _config.Quality,
                HasQuality = true,
                PreGlassSplits = _preGlassSplit != null ? _preGlassSplit.SplitCount : 0L,
                HasPreGlassSplitInfo = _preGlassSplit != null,
            };
        }

        static string FirstNonEmpty(params string[] values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (!string.IsNullOrEmpty(values[i]))
                    return values[i];
            }
            return null;
        }

        void LoadOrMigrateConfig()
        {
            try
            {
                bool existed = !string.IsNullOrEmpty(_configPath) && File.Exists(_configPath);
                _config = WeatherConfig.LoadOrMigrate(_configPath, _legacyConfigPath);
                if (!existed || _config.Migrated)
                {
                    SaveConfigSafe();
                    if (_config.Migrated)
                        Log("Migrated legacy configuration to " + _configPath + " (v" + WeatherConfig.CurrentConfigVersion + ")");
                }
            }
            catch (Exception ex)
            {
                Log("Config load/migrate failed (using defaults): " + ex.Message);
                _config = WeatherConfig.CreateDefault();
            }
        }

        void SaveConfigSafe()
        {
            if (string.IsNullOrEmpty(_configPath))
                return;
            try
            {
                _config.Save(_configPath);
            }
            catch (Exception ex)
            {
                Log("Config save failed: " + ex.Message);
            }
        }

        void Log(string msg)
        {
            try { MyLog.Default.WriteLineAndConsole("[RevaleWeather] " + msg); } catch { }
            if (!string.IsNullOrEmpty(_logPath))
            {
                try { File.AppendAllText(_logPath, DateTime.Now.ToString("HH:mm:ss.fff") + " " + msg + Environment.NewLine); }
                catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            EnvironmentalTemperatureHooks.Uninstall();

            try { WeatherSkyStatePublisher.Unregister(); } catch { }
            try { WeatherSurfacePrecipPublisher.Unregister(); } catch { }
            DisposeObj(ref _scheduler);

            if ((_isDedicated || Sync.IsDedicated || MySandboxGame.IsDedicated) && !_clientSubsystemsInitialized)
            {
                try { LightOpticsSync.DetachSession(); } catch { }
                if (_harmony != null)
                {
                    try { LightOpticsHooks.Uninstall(_harmony); } catch { }
                    try { VanillaWeatherSuppression.UninstallServerHooks(_harmony); } catch { }
                    _harmony = null;
                }
                else
                {
                    VanillaWeatherSuppression.SuppressRandomWeather = false;
                }
                Log("Disposed cleanly (headless server mode).");
                return;
            }

            DisposeClientSubsystems();
            Log("Disposed cleanly.");
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        void DisposeClientSubsystems()
        {
            if (_sessionUnloadingHooked)
            {
                try { MySession.OnUnloading -= OnSessionUnloaded; } catch { }
                _sessionUnloadingHooked = false;
            }

            DetachChat();

            try { LightOpticsSync.DetachSession(); } catch { }
            LightOpticsHooks.OnLightRenderOpticsUpdated = null;
            LightOpticsHooks.OnLightRenderObjectClosed = null;
            LightOpticsHooks.OnEffectiveOpticsStateChanged = null;

            VanillaWeatherSuppression.SyncExternalSunInterop(false);

            try { TerrainStencilTagHooks.Uninstall(); } catch { }
            OceanShoreState.MetaReader = null;
            if (_harmony != null)
            {
                try { LightOpticsRenderHooks.Uninstall(_harmony); } catch { }
                try { LightOpticsHooks.Uninstall(_harmony); } catch { }
                try { VanillaWeatherSuppression.Uninstall(_harmony); } catch { }
                try { ImprintSuppressionHooks.Uninstall(_harmony); } catch { }
                _harmony = null;
            }
            ImprintSuppressionHooks.ResetAllGates();
            if (_harmony == null)
                VanillaWeatherSuppression.ResetAllGates();

            if (_audio != null)
            {
                try { _audio.Clear(); } catch { }
                _audio = null;
            }

            DisposeObj(ref _meteorController);
            DisposeObj(ref _aeroController);
            if (_coatingPass != null)
                _coatingPass.ImprintAtlas = null;

            if (RenderBus.Ready)
            {
                try { RenderBus.UnregisterOwner(SharedGpuResources.Owner); } catch { }
            }

            RestoreBloomSettings();
            DisposeObj(ref _imprintKickPass);
            DisposeObj(ref _trailDepressionPass);
            DisposeObj(ref _gridWearPass);
            DisposeObj(ref _imprintAtlasPass);
            DisposeObj(ref _imprintController);

            if (_sphereReader != null)
            {
                try { _sphereReader.Dispose(); } catch { }
                _sphereReader = null;
            }

            if (_shared != null)
            {
                try { _shared.MarkDisposed(); } catch { }
            }

            DisposeObj(ref _lightOpticsShaderPatch);
            DisposeObj(ref _spotlightPass);
            DisposeObj(ref _visorPass);
            DisposeObj(ref _worldGlassPatch);
            DisposeObj(ref _skyOctaPass);
            DisposeObj(ref _cloudPass);
            DisposeObj(ref _aeroPass);
            DisposeObj(ref _lightningPass);
            DisposeObj(ref _auroraPass);
            DisposeObj(ref _preGlassSplit);
            DisposeObj(ref _precipPass);
            DisposeObj(ref _fogPass);
            DisposeObj(ref _coatingPass);
            DisposeObj(ref _shared);
        }

        static void DisposeObj<T>(ref T obj) where T : class, IDisposable
        {
            if (obj == null) return;
            try { obj.Dispose(); } catch { }
            obj = null;
        }
    }
}
