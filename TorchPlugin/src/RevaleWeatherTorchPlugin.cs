using System;
using System.Diagnostics;
using System.IO;
using HarmonyLib;
using NLog;
using Torch;
using Torch.API;
using Torch.API.Managers;
using Torch.API.Session;

namespace Revale.Weather.Torch
{
    /// <summary>
    /// Dedicated headless Torch server plugin for RevaleWeather. Runs ONLY server-authoritative
    /// synoptic weather scheduling, dual-clock RP schedules, long-term forecast bulletins,
    /// vanilla random-weather suppression, and the Aerodynamic Physics (571920453) wind bridge.
    /// Zero SharpDX, RevRenderBus, client audio, shelter raycast, or client HUD code is ever
    /// initialized on the server.
    /// </summary>
    public sealed class RevaleWeatherTorchPlugin : TorchPluginBase
    {
        public const string PluginVersion = "0.5.29";
        public const string ServerHarmonyId = "rev.revaleweather.torch.server";
        const double ErrorLogIntervalSec = 30.0;

        static readonly Logger Log = LogManager.GetCurrentClassLogger();

        public static RevaleWeatherTorchPlugin Instance { get; private set; }

        readonly Stopwatch _clock = Stopwatch.StartNew();

        WeatherConfig _config = WeatherConfig.CreateDefault();
        SynopticWeatherScheduler _scheduler;
        Harmony _harmony;
        ITorchSessionManager _sessionManager;

        string _storageDir;
        string _configPath;
        double _lastTickSec;
        double _nextErrorLogSec;
        int _suppressedTickErrors;
        volatile bool _sessionLoaded;
        volatile bool _disposed;

        public WeatherConfig Config { get { return _config; } }
        public SynopticWeatherScheduler Scheduler { get { return _scheduler; } }
        public string StorageDir { get { return _storageDir; } }
        public string ConfigPath { get { return _configPath; } }

        public override void Init(ITorchBase torch)
        {
            base.Init(torch);
            Instance = this;
            _disposed = false;
            _sessionLoaded = false;

            string baseStorage = !string.IsNullOrWhiteSpace(StoragePath)
                ? StoragePath
                : AppDomain.CurrentDomain.BaseDirectory;
            _storageDir = Path.Combine(baseStorage, "RevWeather");

            try
            {
                Directory.CreateDirectory(_storageDir);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RevWeather-Torch: failed creating storage directory '{0}'.", _storageDir);
            }

            _configPath = Path.Combine(_storageDir, "RevWeather.cfg");
            LoadOrCreateConfig();

            try
            {
                _harmony = new Harmony(ServerHarmonyId);
                VanillaWeatherSuppression.InstallServerHooks(_harmony, WriteLog);
                EnvironmentalTemperatureHooks.Install(_harmony, WriteLog);
                EnvironmentalTemperatureHooks.SetEnabled(_config.EnableRealisticTemperature);
                LightOpticsHooks.Install(_harmony, _config, WriteLog);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RevaleWeather-Torch: failed installing server Harmony hooks.");
            }

            _scheduler = new SynopticWeatherScheduler(_config, _storageDir, WriteLog);

            _sessionManager = torch != null && torch.Managers != null
                ? torch.Managers.GetManager<ITorchSessionManager>()
                : null;
            if (_sessionManager != null)
            {
                _sessionManager.SessionStateChanged += OnSessionStateChanged;
                if (_sessionManager.CurrentSession != null
                    && _sessionManager.CurrentSession.State == TorchSessionState.Loaded)
                {
                    OnSessionLoadedSafe();
                }
            }
            else
            {
                Log.Warn("RevaleWeather-Torch: ITorchSessionManager unavailable during Init; session hooks not attached.");
            }

            _lastTickSec = _clock.Elapsed.TotalSeconds;
            Log.Info(
                "RevaleWeather-Torch v{0} initialized (headless server â€” visuals/RevRenderBus stay client-side). Storage={1}, Synoptic={2}, AeroBridge={3}, PublicForecast={4}, LightOptics={5}, ServerHooks={6}, LightOpticsHooks={7}",
                PluginVersion,
                _storageDir,
                _config.EnableSynopticScheduler ? "ON" : "OFF",
                _config.EnableAeroWindBridge ? "ON" : "OFF",
                _config.AllowPublicForecastCommand ? "ON" : "OFF",
                _config.EnableLightOptics ? "ON" : "OFF",
                VanillaWeatherSuppression.IsServerHooksInstalled,
                LightOpticsHooks.IsInstalled);
        }

        public override void Update()
        {
            if (_disposed || _scheduler == null)
                return;

            double nowSec = _clock.Elapsed.TotalSeconds;
            if (_sessionManager != null && !_sessionLoaded)
            {
                _lastTickSec = nowSec;
                return;
            }

            double dt = nowSec - _lastTickSec;
            _lastTickSec = nowSec;

            try
            {
                _scheduler.Tick(dt, isServer: true, isDedicated: true);
            }
            catch (Exception ex)
            {
                if (nowSec >= _nextErrorLogSec)
                {
                    int suppressed = _suppressedTickErrors;
                    _suppressedTickErrors = 0;
                    _nextErrorLogSec = nowSec + ErrorLogIntervalSec;
                    if (suppressed > 0)
                        Log.Error(ex, "RevaleWeather-Torch: scheduler tick failed ({0} similar errors suppressed).", suppressed);
                    else
                        Log.Error(ex, "RevaleWeather-Torch: scheduler tick failed.");
                }
                else
                {
                    _suppressedTickErrors++;
                }
            }
        }

        public bool SaveConfig()
        {
            if (string.IsNullOrEmpty(_configPath) || _config == null)
                return false;

            try
            {
                _config.Save(_configPath);
                EnvironmentalTemperatureHooks.SetEnabled(_config.EnableRealisticTemperature);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RevaleWeather-Torch: failed saving config to '{0}'.", _configPath);
                return false;
            }
        }

        public void WriteLog(string message)
        {
            if (string.IsNullOrEmpty(message))
                return;
            Log.Info("[RevWeather] " + message);
        }

        void LoadOrCreateConfig()
        {
            try
            {
                bool existed = File.Exists(_configPath);
                _config = WeatherConfig.Load(_configPath);
                if (!existed || _config.Migrated)
                    SaveConfig();
            }
            catch (Exception ex)
            {
                Log.Warn(ex, "RevaleWeather-Torch: failed loading '{0}'; using defaults.", _configPath);
                _config = WeatherConfig.CreateDefault();
                SaveConfig();
            }
        }

        void OnSessionStateChanged(ITorchSession session, TorchSessionState newState)
        {
            if (_disposed)
                return;

            switch (newState)
            {
                case TorchSessionState.Loaded:
                    OnSessionLoadedSafe();
                    break;
                case TorchSessionState.Unloading:
                    OnSessionUnloadingSafe();
                    break;
            }
        }

        void OnSessionLoadedSafe()
        {
            if (_scheduler == null)
                return;

            try
            {
                _lastTickSec = _clock.Elapsed.TotalSeconds;
                _scheduler.OnSessionLoaded();
                _scheduler.SyncConfigFlags(isServer: true);
                EnvironmentalTemperatureHooks.SetEnabled(_config.EnableRealisticTemperature);
                LightOpticsHooks.UpdateConfig(_config);
                LightOpticsSync.AttachSession(_config, WriteLog);
                _sessionLoaded = true;
                Log.Info("RevaleWeather-Torch: session loaded ({0}, LightOptics={1}).",
                    _scheduler.GetStatusSummary(),
                    _config.EnableLightOptics ? "ON" : "OFF");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RevaleWeather-Torch: error during session load.");
            }
        }

        void OnSessionUnloadingSafe()
        {
            _sessionLoaded = false;

            try
            {
                LightOpticsSync.DetachSession();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RevaleWeather-Torch: error detaching LightOpticsSync during session unload.");
            }

            if (_scheduler == null)
                return;

            try
            {
                _scheduler.OnSessionUnloading();
            }
            catch (Exception ex)
            {
                Log.Error(ex, "RevaleWeather-Torch: error during session unload.");
            }
        }

        public override void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _sessionLoaded = false;

            if (_sessionManager != null)
            {
                try { _sessionManager.SessionStateChanged -= OnSessionStateChanged; }
                catch { }
                _sessionManager = null;
            }

            try { LightOpticsSync.DetachSession(); }
            catch (Exception ex) { Log.Warn(ex, "RevaleWeather-Torch: LightOpticsSync detach error."); }

            if (_scheduler != null)
            {
                try { _scheduler.Dispose(); }
                catch (Exception ex) { Log.Warn(ex, "RevaleWeather-Torch: scheduler dispose error."); }
                _scheduler = null;
            }

            if (_harmony != null)
            {
                try { LightOpticsHooks.Uninstall(_harmony); }
                catch (Exception ex) { Log.Warn(ex, "RevaleWeather-Torch: LightOpticsHooks uninstall error."); }

                try { EnvironmentalTemperatureHooks.Uninstall(); }
                catch (Exception ex) { Log.Warn(ex, "RevaleWeather-Torch: EnvironmentalTemperatureHooks uninstall error."); }

                try { VanillaWeatherSuppression.UninstallServerHooks(_harmony); }
                catch (Exception ex) { Log.Warn(ex, "RevaleWeather-Torch: server hook uninstall error."); }

                try { _harmony.UnpatchAll(ServerHarmonyId); }
                catch (Exception ex) { Log.Warn(ex, "RevaleWeather-Torch: Harmony unpatch error."); }

                _harmony = null;
            }
            else
            {
                VanillaWeatherSuppression.SuppressRandomWeather = false;
            }

            if (ReferenceEquals(Instance, this))
                Instance = null;

            Log.Info("RevaleWeather-Torch v{0} disposed cleanly.", PluginVersion);
            base.Dispose();
        }
    }
}
