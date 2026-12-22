using System;
using RevRenderBus;
using SharpDX.Direct3D;
using SharpDX.Direct3D11;
using DxDevice = SharpDX.Direct3D11.Device;

namespace Revale.Weather
{
    /// <summary>
    /// Layer 4a+4b (AfterTransparent): Two-tier zero-overdraw GPU precipitation pass.
    /// Runs right after AtmosphericFogPass (Order 20) so crisp glistening raindrops draw in front
    /// of background fog while opaque geometry still depth-occludes via t66 and RoomMask/RoofHeightmap
    /// keep interiors dry. Draws mid/far depth-clipped cylindrical parallax sheets
    /// (PrecipitationSheets.hlsl) followed by world-locked, VS roof/room-culled near-field instanced
    /// quads (PrecipitationNear.hlsl) into LBuffer with read-only depth (t66, no DSV bound).
    /// </summary>
    public sealed class PrecipitationPass : IDisposable
    {
        public const int NearParticlesLow = 2400;
        public const int NearParticlesBalanced = 4200;
        public const int NearParticlesHigh = 6000;

        readonly SharedGpuResources _shared;
        readonly Action<string> _log;
        readonly string _owner;
        readonly string _passId;
        PreGlassWeatherSplit _preGlassSplit;

        public PreGlassWeatherSplit PreGlassSplit
        {
            get { return _preGlassSplit; }
            set { _preGlassSplit = value; }
        }

        public void PrewarmShaders()
        {
            if (_shadersReady && !SharedGpuResources.SameDevice(_shared.Device, _shaderDevice))
                DisposeShaders();
            if (_shadersReady)
                return;
            if (CanDrawNow())
            {
                EnsureShaders();
                return;
            }
            if (_shared.GpuReady && !SharedGpuResources.SameDevice(_shared.Device, _warmCacheDevice))
            {
                _warmCacheDevice = _shared.Device;
                if (_shared.HasCachedShader("PrecipitationSheets.hlsl", "__vertex_shader", "vs_5_0")
                    && _shared.HasCachedShader("PrecipitationSheets.hlsl", "__pixel_shader", "ps_5_0")
                    && _shared.HasCachedShader("PrecipitationNear.hlsl", "__vertex_shader", "vs_5_0")
                    && _shared.HasCachedShader("PrecipitationNear.hlsl", "__pixel_shader", "ps_5_0"))
                {
                    EnsureShaders();
                }
            }
        }

        bool _registered;
        bool _shadersReady;
        DxDevice _warmCacheDevice;
        bool _initFailed;
        bool _faulted;
        string _initError;
        DxDevice _shaderDevice;
        VertexShader _sheetsVs;
        PixelShader _sheetsPs;
        VertexShader _nearVs;
        PixelShader _nearPs;

        long _activeDraws;
        long _idleSkips;

        public bool IsHealthy
        {
            get
            {
                return _registered
                    && !_initFailed
                    && !_faulted
                    && _shared != null
                    && !_shared.InitFailed
                    && !_shared.Timer.IsLayerTripped(GpuLayerId.Precipitation);
            }
        }

        public double AverageGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetLayerAverageMs(GpuLayerId.Precipitation) : 0.0; }
        }

        public double LastGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Precipitation).LastMs : 0.0; }
        }

        public double PeakGpuMs
        {
            get { return _shared != null ? _shared.Timer.GetBudget(GpuLayerId.Precipitation).PeakMs : 0.0; }
        }

        public bool SafetyTripped
        {
            get { return _shared != null && _shared.Timer.IsLayerTripped(GpuLayerId.Precipitation); }
        }

        public string SafetyReason
        {
            get
            {
                if (_shared == null || !_shared.Timer.CutoffEnabled) return null;
                var b = _shared.Timer.GetBudget(GpuLayerId.Precipitation);
                if (b.IsTripped) return b.TripReason;
                if (_shared.Timer.PrecipAndLightningBudget.IsTripped) return _shared.Timer.PrecipAndLightningBudget.TripReason;
                if (_shared.Timer.CombinedBudget.IsTripped) return _shared.Timer.CombinedBudget.TripReason;
                return null;
            }
        }

        public bool GpuReady { get { return _shadersReady && _shared != null && _shared.GpuReady; } }
        public string InitError { get { return _initError ?? (_shared != null ? _shared.InitError : null); } }
        public long DrawCount { get { return _activeDraws; } }
        public long ActiveDraws { get { return _activeDraws; } }
        public long IdleSkips { get { return _idleSkips; } }

        public PrecipitationPass(SharedGpuResources shared, Action<string> log, string owner = SharedGpuResources.Owner)
        {
            if (shared == null) throw new ArgumentNullException("shared");
            _shared = shared;
            _log = log;
            _owner = string.IsNullOrEmpty(owner) ? SharedGpuResources.Owner : owner;
            _passId = _owner + ".AfterTransparent.Precipitation";
        }

        public static int GetNearParticleCount(QualityPreset quality)
        {
            switch (quality)
            {
                case QualityPreset.Low: return NearParticlesLow;
                case QualityPreset.High: return NearParticlesHigh;
                default: return NearParticlesBalanced;
            }
        }

        public bool InitBus()
        {
            if (_registered) return true;
            if (!RenderBus.Init(_owner, _log))
            {
                _initFailed = true;
                _initError = "RevRenderBus failed to initialize";
                Log(_initError);
                return false;
            }

            try
            {
                _shared.ReserveSharedSlots(_owner);
                _shared.RegisterRenderThreadTick(_owner);

                RenderBus.RegisterPass(
                    id: _passId,
                    owner: _owner,
                    stage: RenderStage.AfterTransparent,
                    order: 20,
                    needs: PassNeeds.NonMsaa | PassNeeds.WriteLBuffer,
                    callback: DrawAfterTransparent,
                    maxFaults: 3);

                _registered = true;
                Log("PrecipitationPass registered on RevRenderBus (AfterTransparent hooked=" + RenderBus.IsStageHooked(RenderStage.AfterTransparent) + ")");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = "PrecipitationPass registration failed: " + ex.Message;
                Log(_initError);
                return false;
            }
        }

        public void ResetSafety()
        {
            _faulted = false;
            _initError = null;
            if (_shared != null)
                _shared.Timer.ResetLayer(GpuLayerId.Precipitation);
        }

        bool EnsureShaders()
        {
            if (_initFailed) return false;
            if (!_shared.GpuReady)
                return false;

            DxDevice dev = _shared.Device;
            if (dev == null) return false;
            if (_shadersReady && SharedGpuResources.SameDevice(dev, _shaderDevice))
                return true;

            DisposeShaders();
            _shaderDevice = dev;

            try
            {
                string err;
                byte[] sheetsVsBytes = _shared.CompileShader("PrecipitationSheets.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (sheetsVsBytes == null)
                    throw new Exception("PrecipitationSheets.hlsl VS compile failed: " + err);

                byte[] sheetsPsBytes = _shared.CompileShader("PrecipitationSheets.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (sheetsPsBytes == null)
                    throw new Exception("PrecipitationSheets.hlsl PS compile failed: " + err);

                byte[] nearVsBytes = _shared.CompileShader("PrecipitationNear.hlsl", "__vertex_shader", "vs_5_0", out err);
                if (nearVsBytes == null)
                    throw new Exception("PrecipitationNear.hlsl VS compile failed: " + err);

                byte[] nearPsBytes = _shared.CompileShader("PrecipitationNear.hlsl", "__pixel_shader", "ps_5_0", out err);
                if (nearPsBytes == null)
                    throw new Exception("PrecipitationNear.hlsl PS compile failed: " + err);

                _sheetsVs = new VertexShader(dev, sheetsVsBytes);
                _sheetsPs = new PixelShader(dev, sheetsPsBytes);
                _nearVs = new VertexShader(dev, nearVsBytes);
                _nearPs = new PixelShader(dev, nearPsBytes);
                _shadersReady = true;
                _initError = null;
                Log("PrecipitationPass shaders compiled (PrecipitationSheets.hlsl + PrecipitationNear.hlsl)");
                return true;
            }
            catch (Exception ex)
            {
                _initFailed = true;
                _initError = ex.Message;
                Log("PrecipitationPass shader init FAILED (layer disabled): " + ex);
                DisposeShaders();
                return false;
            }
        }

        public bool CanDrawNow(bool requirePrewarmedShaders = false)
        {
            WeatherConfig cfg = _shared.PendingConfig;
            WeatherFrameSnapshot snap = _shared.PendingSnapshot;

            bool isDebug = snap != null && snap.DebugMode == DebugOverlayMode.Precip;
            float precipScale = cfg != null ? cfg.PrecipIntensityScale : (snap != null ? snap.PrecipIntensityScale : 0f);
            bool precipScaledOff = snap != null
                && !isDebug
                && snap.SmoothedIntensity * precipScale <= 1e-5f;

            if (cfg == null
                || !cfg.EnablePrecipitation
                || snap == null
                || !snap.HasPlanet
                || snap.SkipWhenSubmerged
                || !snap.HasActivePrecipitation
                || precipScaledOff
                || !IsHealthy)
            {
                return false;
            }

            if (!_shared.GpuReady || !_shared.HasUploadedOnce)
                return false;

            if (requirePrewarmedShaders && (!_shadersReady || !SharedGpuResources.SameDevice(_shared.Device, _shaderDevice)))
                return false;

            return true;
        }

        void DrawAfterTransparent(StageContext sc)
        {
            if (_preGlassSplit != null && _preGlassSplit.ConsumePrecipRanBeforeGlass())
                return;

            DrawIntoCurrentLBuffer(sc);
        }

        public bool DrawIntoCurrentLBuffer(StageContext sc)
        {
            if (!CanDrawNow(requirePrewarmedShaders: false))
            {
                _idleSkips++;
                return false;
            }

            WeatherConfig cfg = _shared.PendingConfig;
            var ctx = sc.DeviceContext;
            if (ctx == null || sc.RenderContext == null || ctx.NativePointer == IntPtr.Zero)
                return false;

            DxDevice frameDev = RenderBus.GetDevice();
            bool sameDev;
            if (frameDev != null)
            {
                sameDev = SharedGpuResources.SameDevice(frameDev, _shared.Device);
            }
            else
            {
                DxDevice devWrapper = ctx.Device;
                sameDev = devWrapper != null && SharedGpuResources.SameDevice(devWrapper, _shared.Device);
            }
            if (!sameDev)
            {
                _shared.RequestImmediateSync();
                return false;
            }

            if (!EnsureShaders())
                return false;

            var h = RenderBus.Handles;
            if (h == null) return false;

            object gb = h.GetGBufferMain();
            object lbuffer = sc.LBuffer ?? h.GetLiveLBuffer(gb);
            object depthStencil = sc.DepthStencil ?? h.GetLiveDepth(gb);
            var depthSrv = h.GetLiveDepthRawSrv(depthStencil);
            if (lbuffer == null || depthSrv == null)
                return false;

            int nearCount = GetNearParticleCount(cfg.Quality);
            int timerSlot = -1;
            bool drew = false;
            bool boundAny = false;
            bool boundNearVs = false;
            try
            {
                timerSlot = _shared.Timer.Begin(GpuLayerId.Precipitation, ctx);
                boundAny = true;

                // Bind ONLY LBuffer RTV (no DSV!) before binding depth SRV t66 to prevent D3D11 SRV/DSV hazard.
                h.SetScreenViewport(sc.RenderContext);
                h.SetRtv(sc.RenderContext, lbuffer);
                h.SetBlendAlphaPremult(sc.RenderContext);
                h.SetDepthIgnore(sc.RenderContext);
                h.SetRasterNocull(sc.RenderContext);
                h.SetTopologyAndLayout(sc.RenderContext, PrimitiveTopology.TriangleList, null);
                h.SetFrameConstants(sc.RenderContext);

                _shared.BindSharedPixelResources(ctx);
                ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, depthSrv);
                WeatherFrameSnapshot precipSnap = _shared.PendingSnapshot;
                _shared.BindWaterSurfaceMap(ctx, frameDev ?? _shared.Device, RenderBus.CurrentFrameGen, precipSnap != null ? precipSnap.PlanetEntityId : 0L, bindVs: true);

                // Sub-pass 1: Mid/Far parallax storm curtains (fullscreen 1x overdraw)
                h.SetShaders(sc.RenderContext, _sheetsVs, _sheetsPs);
                h.Draw(sc.RenderContext, 3, 0);

                // Sub-pass 2: Near-field roof/room-culled instanced particles
                boundNearVs = true;
                _shared.BindSharedVertexResources(ctx);
                h.SetShaders(sc.RenderContext, _nearVs, _nearPs);
                h.DrawInstanced(sc.RenderContext, 6, nearCount, 0, 0);

                _activeDraws++;
                drew = true;
            }
            catch (Exception ex)
            {
                _faulted = true;
                _initError = ex.Message;
                Log("PrecipitationPass runtime fault (layer disabled): " + ex);
            }
            finally
            {
                if (timerSlot >= 0) _shared.Timer.End(GpuLayerId.Precipitation, ctx, timerSlot);
                // Scoped cleanup (PUL-75): exactly t66 + the shared VS/PS sets this pass binds; tracked s10/s11 replayed.
                if (boundAny)
                {
                    try { ctx.PixelShader.SetShaderResource(SharedGpuResources.SlotDepth, null); } catch { }
                    try { _shared.UnbindWaterSurfaceMap(ctx, unbindVs: true); } catch { }
                    try { h.SetRtvNull(sc.RenderContext); } catch { }
                    try
                    {
                        if (h.SetBlendState != null)
                            h.SetBlendState.Invoke(sc.RenderContext, RenderReflectionCache.NullBlendArgs);
                        if (h.SetDepthStencilState != null)
                            h.SetDepthStencilState.Invoke(sc.RenderContext, RenderReflectionCache.NullDepthStencilArgs);
                        if (h.SetRasterizerState != null)
                            h.SetRasterizerState.Invoke(sc.RenderContext, RenderReflectionCache.NullRasterizerArgs);
                    }
                    catch { }
                    if (boundNearVs)
                    {
                        SamplerState[] trackedVs = RenderReflectionCache.ReadTrackedVertexSamplers(ref _trackedVertexSamplerGetter, h.GetPs, sc.RenderContext);
                        try { _shared.UnbindSharedVertexResources(ctx, trackedVs); } catch { }
                    }
                    SamplerState[] tracked = RenderReflectionCache.ReadTrackedPixelSamplers(ref _trackedSamplerGetter, h.GetPs, sc.RenderContext);
                    try { _shared.UnbindSharedPixelResources(ctx, tracked); } catch { }
                }
            }
            return drew;
        }

        Func<object, SamplerState[]> _trackedSamplerGetter;
        Func<object, SamplerState[]> _trackedVertexSamplerGetter;

        void DisposeShaders()
        {
            _shadersReady = false;
            DisposeObj(ref _sheetsVs);
            DisposeObj(ref _sheetsPs);
            DisposeObj(ref _nearVs);
            DisposeObj(ref _nearPs);
            _shaderDevice = null;
            _warmCacheDevice = null;
        }

        static void DisposeObj<T>(ref T obj) where T : class, IDisposable
        {
            if (obj == null) return;
            try { obj.Dispose(); } catch { }
            obj = null;
        }

        public void Dispose()
        {
            if (_registered)
            {
                try { RenderBus.UnregisterPass(_passId); } catch { }
                _registered = false;
            }
            DisposeShaders();
        }

        void Log(string msg)
        {
            if (_log != null) _log(msg);
        }
    }
}
